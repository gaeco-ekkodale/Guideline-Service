// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Guideline.Model.Model;
using GuidelineModelIO;
using Gaeco.Guideline.Api.DTOs;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services;
using Gaeco.Guideline.Api.Services.Publishing;
using Gaeco.Guideline.Api.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Services;

public class GuidelineAppServiceTests
{
    private IGuidelineStorageRepository _storage = null!;
    private IGuidelineMetadataRepository _metadata = null!;
    private IGuidelinePublicationRepository _publications = null!;
    private GuidelineReaderWriter _readerWriter = null!;
    private ILogger<GuidelineAppService> _logger = null!;
    private IOptions<S3Options> _s3Options = null!;
    private GuidelinePublicationSignal _publicationSignal = null!;
    private GuidelineParseGate _parseGate = null!;
    private GuidelineAppService _service = null!;

    private void SetupDependencies()
    {
        _storage = Substitute.For<IGuidelineStorageRepository>();
        _metadata = Substitute.For<IGuidelineMetadataRepository>();
        _publications = Substitute.For<IGuidelinePublicationRepository>();
        _readerWriter = Substitute.For<GuidelineReaderWriter>();
        _logger = Substitute.For<ILogger<GuidelineAppService>>();
        _publicationSignal = new GuidelinePublicationSignal();
        _parseGate = new GuidelineParseGate();

        _s3Options = Microsoft.Extensions.Options.Options.Create(new S3Options { BucketName = "guidelines" });

        _service = new GuidelineAppService(
            _storage,
            _metadata,
            _publications,
            new GuidelineFileReader(_readerWriter),
            _parseGate,
            _publicationSignal,
            _s3Options,
            _logger);
    }

    [Fact]
    public async Task UpsertAsync_WithNullFile_ReturnsValidationError()
    {
        SetupDependencies();
        var result = await _service.UpsertAsync(null!, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("null or empty", result.Error);
    }

    [Fact]
    public async Task UpsertAsync_WithEmptyFile_ReturnsValidationError()
    {
        SetupDependencies();
        var mockFile = CreateMockFormFile("test.json", "");

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("null or empty", result.Error);
    }

    [Fact]
    public async Task CheckAsync_WithUnknownIdentifier_AddsEveryClassificationAndStoresNothing()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        _metadata.GetByIdAsync(identifier, Arg.Any<CancellationToken>()).Returns((GuidelineMetadata?)null);
        _publications.GetClassificationsAsync(identifier, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ClassificationPublication>());

        var check = await _service.CheckAsync(
            CreateMockFormFile("new.json", BuildCheckedGuidelineJson(identifier, ("urn:c:A", ["urn:p:1"]))),
            GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(check.CanPublish);
        Assert.Equal(identifier, check.GuidelineId);
        Assert.Null(check.Updates);
        Assert.Equal(["urn:c:A"], check.Added.Items.Select(c => c.Identifier));
        Assert.Equal(0, check.Changed.Count);
        Assert.Equal(0, check.Removed.Count);
        Assert.Equal(["urn:c:A"], check.ClassificationIdentifiers);
        await _storage.DidNotReceiveWithAnyArgs().UploadAsync(default!, default!, default!, default!, default);
        _metadata.DidNotReceiveWithAnyArgs().Add(default!);
        Assert.False(WasSignalled());
        Assert.True(GateIsOpen());
    }

    [Fact]
    public async Task CheckAsync_WithKnownIdentifier_ComparesWithThePublishedClassifications()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        var existing = new GuidelineMetadata(identifier, "Known", "Known.json", "application/json",
            "guidelines", $"{identifier}.guideline", "etag", 100, DateTimeOffset.UtcNow);
        _metadata.GetByIdAsync(identifier, Arg.Any<CancellationToken>()).Returns(existing);
        _publications.GetClassificationsAsync(identifier, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ClassificationPublication>
        {
            ["urn:c:A"] = new(identifier, "urn:c:A", "an older hash", ["urn:p:1", "urn:p:gone"]),
            ["urn:c:Gone"] = new(identifier, "urn:c:Gone", "hash"),
        });

        var check = await _service.CheckAsync(
            CreateMockFormFile("Known.json", BuildCheckedGuidelineJson(identifier, ("urn:c:A", ["urn:p:1"]), ("urn:c:B", []))),
            GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(check.CanPublish);
        Assert.Equal("Known", check.Updates);
        Assert.Equal(["urn:c:B"], check.Added.Items.Select(c => c.Identifier));
        Assert.Equal(["urn:c:A"], check.Changed.Items.Select(c => c.Identifier));
        Assert.Equal(["urn:c:Gone"], check.Removed.Items.Select(c => c.Identifier));
        Assert.Equal(new RemovedProperty("urn:c:A", "urn:p:gone"), Assert.Single(check.RemovedProperties));
        Assert.Equal(1, check.RemovedPropertyCount);
        Assert.Equal(["urn:c:A", "urn:c:B"], check.ClassificationIdentifiers);
    }

    /// <summary>The publisher compares with the published state, also of a guideline whose metadata is gone; so does the check.</summary>
    [Fact]
    public async Task CheckAsync_WithoutMetadata_ComparesWithThePublishedClassifications()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        _metadata.GetByIdAsync(identifier, Arg.Any<CancellationToken>()).Returns((GuidelineMetadata?)null);
        _publications.GetClassificationsAsync(identifier, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ClassificationPublication>
        {
            ["urn:c:Gone"] = new(identifier, "urn:c:Gone", "hash"),
        });

        var check = await _service.CheckAsync(
            CreateMockFormFile("new.json", BuildCheckedGuidelineJson(identifier, ("urn:c:A", []))),
            GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.Null(check.Updates);
        Assert.Equal(["urn:c:A"], check.Added.Items.Select(c => c.Identifier));
        Assert.Equal(["urn:c:Gone"], check.Removed.Items.Select(c => c.Identifier));
    }

    [Fact]
    public async Task CheckAsync_WithARefusedFile_StillListsItsClassificationIdentifiers()
    {
        SetupDependencies();

        var check = await _service.CheckAsync(
            CreateMockFormFile("duplicate.json", BuildCheckedGuidelineJson(Guid.NewGuid(), ("urn:c:B", []), ("urn:c:A", []), ("urn:c:A", []))),
            GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(check.CanPublish);
        Assert.Contains(check.Issues, issue => issue.Message.Contains("urn:c:A"));
        Assert.Equal(["urn:c:A", "urn:c:B"], check.ClassificationIdentifiers);
        Assert.True(GateIsOpen());
    }

    [Fact]
    public async Task CheckAsync_WithUnreadableFile_ReturnsTheIssue()
    {
        SetupDependencies();

        var check = await _service.CheckAsync(CreateMockFormFile("invalid.json", "invalid"), GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(check.CanPublish);
        Assert.Equal(GuidelineIssueCodes.Unreadable, Assert.Single(check.Issues).Code);
        Assert.Null(check.GuidelineId);
        Assert.Empty(check.ClassificationIdentifiers);
        Assert.True(GateIsOpen());
    }

    [Fact]
    public async Task UpsertAsync_WithUnknownIdentifier_CreatesGuidelineUnderThatIdentifier()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        var mockFile = CreateMockFormFile("new.json", BuildGuidelineJson(identifier));

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((GuidelineMetadata?)null);
        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(CreatePutObjectResponse("etag-new"));
        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(1);

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.Created);
        Assert.Equal(identifier, result.Guideline!.Id);

        _metadata.Received(1).Add(Arg.Is<GuidelineMetadata>(g => g.Id == identifier));
        await _storage.Received(1).UploadAsync("guidelines",
            Arg.Is<string>(key => IsVersionKey(key, identifier)),
            Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>());
        Assert.True(WasSignalled());
        // The parsed guideline waits for the publication and keeps the gate closed until then.
        Assert.Equal((identifier, result.Guideline.ObjectKey), _parseGate.HandedOver);
        Assert.False(GateIsOpen());
    }

    [Fact]
    public async Task UpsertAsync_WithKnownIdentifier_ReplacesExistingGuideline()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddDays(-1);
        var existing = new GuidelineMetadata(identifier, "old", "old.json", "application/json",
            "guidelines", $"{identifier}.guideline", "etag-old", 100, createdAt);
        var mockFile = CreateMockFormFile("new.json", BuildGuidelineJson(identifier));

        _metadata.GetByIdAsync(identifier, Arg.Any<CancellationToken>()).Returns(existing);
        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(CreatePutObjectResponse("etag-new"));
        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(1);

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.False(result.Created);
        Assert.Equal(identifier, result.Guideline!.Id);
        Assert.Equal("new", result.Guideline.Name);
        Assert.Equal("etag-new", result.Guideline.Etag);
        Assert.Equal(createdAt, result.Guideline.CreatedAt);

        _metadata.DidNotReceive().Add(Arg.Any<GuidelineMetadata>());

        // A new version gets its own key; the previous one is removed once the metadata is committed.
        Assert.True(IsVersionKey(result.Guideline.ObjectKey, identifier));
        await _storage.Received(1).RemoveAsync("guidelines", $"{identifier}.guideline");
        Assert.True(WasSignalled());
        Assert.Equal((identifier, result.Guideline.ObjectKey), _parseGate.HandedOver);
    }

    [Fact]
    public async Task UpsertAsync_WhenReplaceCommitFails_KeepsPreviousVersionAndDiscardsNewUpload()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        var previousKey = $"{identifier}/{Guid.NewGuid():N}.guideline";
        var existing = new GuidelineMetadata(identifier, "old", "old.json", "application/json",
            "guidelines", previousKey, "etag-old", 100, DateTimeOffset.UtcNow.AddDays(-1));
        var mockFile = CreateMockFormFile("new.json", BuildGuidelineJson(identifier));

        _metadata.GetByIdAsync(identifier, Arg.Any<CancellationToken>()).Returns(existing);
        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(CreatePutObjectResponse("etag-new"));
        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(0);

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        await _storage.DidNotReceive().RemoveAsync(Arg.Any<string>(), previousKey);
        await _storage.Received(1).RemoveAsync("guidelines",
            Arg.Is<string>(key => key != previousKey && IsVersionKey(key, identifier)));
        Assert.False(WasSignalled());
        Assert.Null(_parseGate.HandedOver);
        Assert.True(GateIsOpen());
    }

    [Fact]
    public async Task UpsertAsync_WhilePublisherWaitsForTheGate_StoresWithoutHandOver()
    {
        SetupDependencies();
        var identifier = Guid.NewGuid();
        var mockFile = CreateMockFormFile("new.json", BuildGuidelineJson(identifier));
        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((GuidelineMetadata?)null);
        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(1);

        // The publisher queues up for the gate while the upload holds it.
        Task<GuidelineParseGate.Lease>? publisher = null;
        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(_ =>
            {
                publisher = _parseGate.EnterAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
                return CreatePutObjectResponse("etag-new");
            });

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(WasSignalled());
        Assert.Null(_parseGate.HandedOver);
        using var lease = await publisher!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(lease.HandedOver);
    }

    /// <summary>Whether the publication was asked to run; takes the pending request.</summary>
    private bool WasSignalled()
    {
        // A pending request completes the wait synchronously; without one it would wait.
        using var cts = new CancellationTokenSource();
        var wait = _publicationSignal.WaitAsync(TimeSpan.FromMinutes(1), cts.Token);
        var signalled = wait.IsCompletedSuccessfully;
        cts.Cancel();
        return signalled;
    }

    /// <summary>Whether an upload could enter the gate right away.</summary>
    private bool GateIsOpen()
    {
        using var cts = new CancellationTokenSource();
        var enter = _parseGate.EnterAsync(cts.Token);
        if (enter.IsCompletedSuccessfully)
        {
            enter.Result.Dispose();
            return true;
        }
        cts.Cancel();
        return false;
    }

    private static bool IsVersionKey(string key, Guid identifier) =>
        System.Text.RegularExpressions.Regex.IsMatch(key, $@"^{identifier}/[0-9a-f]{{32}}\.guideline$");

    [Fact]
    public async Task UpsertAsync_WithNonGuidIdentifier_ReturnsValidationError()
    {
        SetupDependencies();
        var mockFile = CreateMockFormFile("new.json", BuildGuidelineJson("not-a-guid"));

        var result = await _service.UpsertAsync(mockFile, GuidelineOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("not a valid GUID", result.Error);

        _metadata.DidNotReceive().Add(Arg.Any<GuidelineMetadata>());
        await _storage.DidNotReceive().UploadAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task DeleteAsync_WithExistingGuideline_RemovesMetadataAndSignalsPublication()
    {
        SetupDependencies();
        var id = Guid.NewGuid();
        var guideline = new GuidelineMetadata(id, "name", "name.json", "application/json",
            "guidelines", "id.json", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guideline);

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.True(result);

        _metadata.Received(1).Remove(guideline);
        await _metadata.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        Assert.True(WasSignalled());
        await _storage.Received(1).RemoveAsync("guidelines", "id.json");
    }

    [Fact]
    public async Task DeleteAsync_WithNonExistentId_ReturnsFalse()
    {
        SetupDependencies();
        var id = Guid.NewGuid();

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((GuidelineMetadata?)null);

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.False(result);

        _metadata.DidNotReceive().Remove(Arg.Any<GuidelineMetadata>());
        Assert.False(WasSignalled());
    }

    [Fact]
    public async Task DeleteAsync_WhenStorageRemovalFails_LogsErrorButSucceeds()
    {
        SetupDependencies();
        var id = Guid.NewGuid();
        var guideline = new GuidelineMetadata(id, "name", "name.json", "application/json",
            "guidelines", "id.json", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guideline);

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        _storage.RemoveAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromException(new Exception("Storage error")));

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.True(result);
        _logger.Received().Log(LogLevel.Error, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception>(), Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task GetByIdAsync_WithExistingGuideline_ReturnsGuideline()
    {
        SetupDependencies();
        var id = Guid.NewGuid();
        var guideline = new GuidelineMetadata(id, "name", "name.json", "application/json",
            "guidelines", "id.json", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guideline);

        var result = await _service.GetByIdAsync(id, TestContext.Current.CancellationToken);

        Assert.Equal(guideline, result);
    }

    [Fact]
    public async Task GetAllAsync_ReturnsAllGuidelines()
    {
        SetupDependencies();
        var guidelines = new List<GuidelineMetadata>
        {
            new(Guid.NewGuid(), "name1", "name1.json", "application/json", "guidelines", "id1.json", "etag1", 100, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), "name2", "name2.json", "application/json", "guidelines", "id2.json", "etag2", 200, DateTimeOffset.UtcNow)
        };

        _metadata.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(guidelines);

        var result = await _service.GetAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(guidelines, result);
    }

    [Fact]
    public async Task GetFileAsync_WithExistingGuideline_ReturnsFileContent()
    {
        SetupDependencies();
        var id = Guid.NewGuid();
        var guideline = new GuidelineMetadata(id, "name", "name.json", "application/json",
            "guidelines", "id.json", "etag1", 100, DateTimeOffset.UtcNow);

        var fileContent = "{}";
        var fileStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(fileContent));

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(guideline);

        _storage.GetAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(fileStream);

        var result = await _service.GetFileAsync(id, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("name.json", result!.FileName);
        Assert.Equal("application/json", result.ContentType);
    }

    [Fact]
    public async Task GetFileAsync_WithNonExistentGuideline_ReturnsNull()
    {
        SetupDependencies();
        var id = Guid.NewGuid();

        _metadata.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((GuidelineMetadata?)null);

        var result = await _service.GetFileAsync(id, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    /// <summary>
    /// Serializes a minimal guideline that passes structural validation, carrying the given identifier,
    /// using the real reader/writer so the produced JSON matches the on-the-wire format.
    /// </summary>
    private static string BuildGuidelineJson(object identifier)
    {
        var guideline = new global::Guideline.Model.Model.Guideline
        {
            Identifier = identifier.ToString()
        };
        var domain = new Domain { Name = "TestDomain" };
        guideline.Domain = domain;

        var classification = new Classification { Name = "TestClassification" };
        domain.Classifications.Add(classification);

        var prop = new PropertySimple
        {
            Name = "TestProperty",
            StorageType = global::Guideline.Model.Enums.StorageType.String
        };
        domain.Properties.Add(prop);

        classification.ClassificationProperties.Add(new ClassificationProperty
        {
            PropertyAssignment = new PropertySimpleAssignment { Property = prop }
        });

        return new GuidelineReaderWriter().GetGuidelineAsString(guideline);
    }

    /// <summary>A guideline whose classifications and classification properties have the given identifiers.</summary>
    private static string BuildCheckedGuidelineJson(Guid identifier, params (string Classification, string[] Properties)[] classifications)
    {
        var guideline = new global::Guideline.Model.Model.Guideline { Identifier = identifier.ToString() };
        var domain = new Domain { Name = "TestDomain" };
        guideline.Domain = domain;
        var prop = new PropertySimple { Name = "TestProperty", StorageType = global::Guideline.Model.Enums.StorageType.String };
        domain.Properties.Add(prop);
        foreach (var (classificationIdentifier, properties) in classifications)
        {
            var classification = new Classification { Identifier = classificationIdentifier, Name = classificationIdentifier };
            foreach (var property in properties)
                classification.ClassificationProperties.Add(new ClassificationProperty
                {
                    Identifier = property,
                    PropertyAssignment = new PropertySimpleAssignment { Property = prop },
                });
            domain.Classifications.Add(classification);
        }
        return new GuidelineReaderWriter().GetGuidelineAsString(guideline);
    }

    private static StoredObject CreatePutObjectResponse(string etag) => new("key", etag);

    private static IFormFile CreateMockFormFile(string fileName, string content)
    {
        var mock = Substitute.For<IFormFile>();
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);

        mock.FileName.Returns(fileName);
        mock.Length.Returns(bytes.Length);
        mock.OpenReadStream().Returns(_ => new MemoryStream(bytes));
        mock.ContentType.Returns("application/json");

        return mock;
    }
}
