// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text;
using Confluent.Kafka;
using Gaeco.Guideline.Contracts;
using Guideline.Model.Model;
using GuidelineModelIO;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelinePublisherTests
{
    private readonly Guid _id = Guid.NewGuid();
    private readonly IGuidelineMetadataRepository _metadata = Substitute.For<IGuidelineMetadataRepository>();
    private readonly IGuidelineStorageRepository _storage = Substitute.For<IGuidelineStorageRepository>();
    private readonly FakePublicationRepository _publications = new();
    private readonly FakeProducer _producer = new();
    private readonly GuidelineParseGate _gate = new();
    private readonly GuidelinePublicationProgress _progress = new();
    private readonly GuidelinePublisher _publisher;
    private readonly Dictionary<string, string> _files = [];

    public GuidelinePublisherTests()
    {
        _storage.GetAsync("guideline", Arg.Any<string>())
            .Returns(call => (Stream)new MemoryStream(Encoding.UTF8.GetBytes(_files[call.ArgAt<string>(1)])));
        _publications.Position.ReadBack("topic-id-a", _producer.NextOffset);

        _publisher = new GuidelinePublisher(_metadata, _publications, _storage, _producer,
            new GuidelineFileReader(new GuidelineReaderWriter()), _gate, _progress,
            Microsoft.Extensions.Options.Options.Create(new KeycloakOptions { ClientId = "core-guideline" }),
            NullLogger<GuidelinePublisher>.Instance);
    }

    private List<Sent> Sent => _producer.Sent;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PublishAsync_NewGuideline_SendsTheHeaderAndEveryClassificationInOneTransaction()
    {
        Store("v1", new TestGuidelines());

        Assert.True(await _publisher.PublishAsync(_id, Ct));

        Assert.Equal(
            [GuidelineEventTypes.GuidelineUpserted, GuidelineEventTypes.ClassificationUpserted,
             GuidelineEventTypes.ClassificationUpserted, GuidelineEventTypes.ClassificationUpserted],
            Sent.Select(s => s.EventType));
        Assert.Equal(["begin", "commit"], _producer.Transactions);
        Assert.Equal(GuidelineEventKeys.Guideline(_id), Sent[0].Key);
        Assert.Equal(
            [TestGuidelines.Wall, TestGuidelines.Slab, TestGuidelines.WallStandard],
            Sent.Skip(1).Select(s => GuidelineEventKeys.TryParseClassification(s.Key, out _, out var identifier) ? identifier : null));
        Assert.All(Sent.Skip(1), s => Assert.Equal(GuidelineEventKeys.Classification(_id, Upserted(s).Classification.Identifier!), s.Key));
        var header = GuidelineEventJson.Deserialize<GuidelineUpserted>(Sent[0].Body)!;
        Assert.Equal(("v1", 1L, _id), (header.Name, header.Version, header.GuidelineId));
        // WallStandard is only reachable as a child: sent, as referenced-only.
        Assert.True(Upserted(Sent[3]).Classification.ReferencedOnly);
        Assert.Equal(("v1", 1L), (_publications.Publication!.PublishedObjectKey, _publications.Publication.Version));
        Assert.Equal(3, _publications.Classifications.Count);
        // Four messages and the commit marker.
        Assert.Equal(45, _publications.Position.NextOffset);
    }

    [Fact]
    public async Task PublishAsync_Messages_CarryCloudEventsHeaders()
    {
        Store("v1", new TestGuidelines());

        await _publisher.PublishAsync(_id, Ct);

        Assert.All(Sent, s =>
        {
            Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"], s.Headers.Keys);
            Assert.Equal(("1.0", s.EventType, "core-guideline", "application/json"),
                (s.Headers["ce_specversion"], s.Headers["ce_type"], s.Headers["ce_source"], s.Headers["content-type"]));
            Assert.True(DateTimeOffset.TryParse(s.Headers["ce_time"], out _));
        });
        Assert.Equal(Sent.Count, Sent.Select(s => s.Headers["ce_id"]).Distinct().Count());
    }

    [Fact]
    public async Task PublishAsync_Hashes_AreTheHashesOfTheBodiesSent()
    {
        Store("v1", new TestGuidelines());

        await _publisher.PublishAsync(_id, Ct);

        var wall = Sent.Single(s => s.EventType == GuidelineEventTypes.ClassificationUpserted && Upserted(s).Classification.Identifier == TestGuidelines.Wall);
        Assert.Equal(GuidelineEventMapper.Hash(wall.Value), _publications.Classifications[TestGuidelines.Wall].Hash);
        Assert.Equal(GuidelineEventMapper.Hash(Sent[0].Value), _publications.Publication!.HeaderHash);
    }

    [Fact]
    public async Task PublishAsync_NewGuideline_CountsEveryEventBeforeTheFirstIsSent()
    {
        Store("v1", new TestGuidelines());
        var atFirstSend = default(DTOs.PublicationProgressDto);
        _producer.Deliver = index =>
        {
            if (index == 0)
                atFirstSend = _progress.Current;
            return null;
        };

        await _publisher.PublishAsync(_id, Ct);

        // Header and three classifications.
        Assert.Equal((4L, 0L), (atFirstSend!.Pending, atFirstSend.Applied));
        Assert.Equal((0L, 4L), (_progress.Current.Pending, _progress.Current.Applied));
        // The batch is open while it goes out, and closed once it is committed.
        Assert.True(atFirstSend.BatchOpen);
        Assert.Equal((false, 0L), (_progress.Current.BatchOpen, _progress.Current.BatchEvents));
    }

    [Fact]
    public async Task PublishAsync_ChangedClassificationsOnly_CountsWhatIsSent()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);
        var progress = new List<DTOs.PublicationProgressDto>();
        _producer.Deliver = _ =>
        {
            progress.Add(_progress.Current);
            return null;
        };

        // The header of version 2, one classification upserted and one deleted.
        test.Status.Description = "Changed";
        test.Guideline.Domain.Classifications.Remove(test.SlabClass);
        Store("v2", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        // Counted on top of the previous publication; the hosted service starts the count over.
        Assert.Equal((3L, 4L), (progress[0].Pending, progress[0].Applied));
        Assert.Equal((0L, 7L), (_progress.Current.Pending, _progress.Current.Applied));
    }

    [Fact]
    public async Task PublishAsync_RemovedClassification_SendsTheNextHeaderAndATombstone()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);
        Sent.Clear();

        test.Guideline.Domain.Classifications.Remove(test.SlabClass);
        Store("v2", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        Assert.Equal([GuidelineEventTypes.GuidelineUpserted, GuidelineEventTypes.ClassificationDeleted], Sent.Select(s => s.EventType));
        Assert.Equal(2L, GuidelineEventJson.Deserialize<GuidelineUpserted>(Sent[0].Body)!.Version);
        var tombstone = Sent[1];
        Assert.Equal((GuidelineEventKeys.Classification(_id, TestGuidelines.Slab), null), (tombstone.Key, tombstone.Value));
        Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time"], tombstone.Headers.Keys);
        Assert.DoesNotContain(TestGuidelines.Slab, _publications.Classifications.Keys);
        Assert.Equal(["begin", "commit", "begin", "commit"], _producer.Transactions);
        Assert.Equal(48, _publications.Position.NextOffset);
    }

    [Fact]
    public async Task PublishAsync_NothingRecordedOfTheTopic_Throws()
    {
        Store("v1", new TestGuidelines());
        _publications.Position = null!;

        await Assert.ThrowsAsync<TopicDivergedException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Empty(Sent);
    }

    [Fact]
    public async Task PublishAsync_AcknowledgedOffsetNotTheNext_AbortsAndRecordsNothing()
    {
        Store("v1", new TestGuidelines());
        // The broker stores Slab where the record expects Wall's successor plus one.
        _producer.Deliver = index => index == 2 ? Task.FromResult(new DeliveredPosition(0, 50)) : null;

        await Assert.ThrowsAsync<TopicDivergedException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "abort"], _producer.Transactions);
        Assert.Empty(_publications.Classifications);
        Assert.Null(_publications.Publication);
        Assert.Equal(0, _publications.Saves);
    }

    [Fact]
    public async Task PublishAsync_SameContentUnderNewObjectKey_SendsNothing()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);
        Sent.Clear();
        _producer.Transactions.Clear();

        Store("v2", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        Assert.Empty(Sent);
        Assert.Empty(_producer.Transactions);
        Assert.Equal("v2", _publications.Publication!.PublishedObjectKey);
    }

    [Fact]
    public async Task PublishAsync_ChangedSharedProperty_ResendsEveryClassificationUsingIt()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);
        Sent.Clear();

        test.Status.Description = "Changed";
        Store("v2", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        // Only Wall uses Status.
        var upserted = Assert.Single(Sent, s => s.EventType == GuidelineEventTypes.ClassificationUpserted);
        Assert.Equal(TestGuidelines.Wall, Upserted(upserted).Classification.Identifier);

        Sent.Clear();
        test.Height.Description = "Changed too";
        Store("v3", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        // Height is used by all three classifications.
        Assert.Equal(3, Sent.Count(s => s.EventType == GuidelineEventTypes.ClassificationUpserted));
    }

    [Fact]
    public async Task PublishAsync_RenamedGuideline_SendsOnlyTheHeader()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Old name");
        await _publisher.PublishAsync(_id, Ct);
        Sent.Clear();

        Store("v2", test, name: "New name");
        await _publisher.PublishAsync(_id, Ct);

        var header = Assert.Single(Sent);
        Assert.Equal(("New name", 2L), (GuidelineEventJson.Deserialize<GuidelineUpserted>(header.Body)!.Name, GuidelineEventJson.Deserialize<GuidelineUpserted>(header.Body)!.Version));
    }

    [Fact]
    public async Task PublishAsync_UnpublishableFile_ThrowsWithTheValidationErrorsAndSendsNothing()
    {
        // A stored file that did not pass the upload check; the structure validator only sees the
        // classifications the domain lists.
        var test = new TestGuidelines();
        test.WallStandardClass.Identifier = TestGuidelines.Slab;
        Store("v1", test);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Contains($"Classification Identifier '{TestGuidelines.Slab}' is not unique.", ex.Message);
        Assert.Empty(Sent);
        Assert.Empty(_producer.Transactions);
        Assert.Null(_publications.Publication);
    }

    [Fact]
    public async Task PublishAsync_HandedOverGuideline_PublishesItWithoutReadingTheFile()
    {
        var test = new TestGuidelines();
        Store("v1", test);
        await HandOverAsync("v1", test);

        Assert.True(await _publisher.PublishAsync(_id, Ct));

        await _storage.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<string>());
        Assert.Equal(4, Sent.Count);
        Assert.Equal(3, _publications.Classifications.Count);
        Assert.Equal("v1", _publications.Publication!.PublishedObjectKey);
        Assert.Null(_gate.HandedOver);
        (await _gate.EnterAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose();
    }

    [Fact]
    public async Task PublishAsync_HandOverOfAnOlderVersion_ReadsTheCurrentFile()
    {
        var test = new TestGuidelines();
        Store("v1", test);
        await HandOverAsync("v1", test);
        test.Guideline.Domain.Classifications.Remove(test.SlabClass);
        Store("v2", test);

        await _publisher.PublishAsync(_id, Ct);

        // Once: copied to a temporary file and read from there.
        await _storage.Received(1).GetAsync("guideline", "v2");
        Assert.Equal("v2", GuidelineEventJson.Deserialize<GuidelineUpserted>(Sent[0].Body)!.Name);
        Assert.DoesNotContain(TestGuidelines.Slab, _publications.Classifications.Keys);
        Assert.Null(_gate.HandedOver);
    }

    [Fact]
    public async Task PublishAsync_ReUploadCommittedWhileWaitingForTheGate_PublishesTheNewFile()
    {
        // v1 is what the publisher saw before the gate; its file is gone once v2 is committed.
        var test = new TestGuidelines();
        Store("v2", test);
        _metadata.GetCurrentAsync(_id, Arg.Any<CancellationToken>()).Returns(Metadata("v1"), Metadata("v2"));

        Assert.True(await _publisher.PublishAsync(_id, Ct));

        await _storage.DidNotReceive().GetAsync(Arg.Any<string>(), "v1");
        Assert.Equal("v2", _publications.Publication!.PublishedObjectKey);
        Assert.Equal("v2", GuidelineEventJson.Deserialize<GuidelineUpserted>(Sent[0].Body)!.Name);
    }

    [Fact]
    public async Task PublishAsync_DeletedWhileWaitingForTheGate_SendsNothing()
    {
        var test = new TestGuidelines();
        Store("v1", test);
        _metadata.GetCurrentAsync(_id, Arg.Any<CancellationToken>()).Returns(Metadata("v1"), (GuidelineMetadata?)null);

        Assert.False(await _publisher.PublishAsync(_id, Ct));

        Assert.Empty(Sent);
        await _storage.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PublishAsync_ManyChangedClassifications_KeepsAtMostTheWindowInFlightAndRecordsInOrder()
    {
        var test = new TestGuidelines();
        for (var i = 0; i < 20; i++)
            test.Guideline.Domain.Classifications.Add(new Classification { Identifier = $"urn:test:class:Extra{i}", Name = $"Extra {i}" });
        Store("v1", test);
        // The listed ones and WallStandard, reachable only as a child.
        var classifications = test.Guideline.Domain.Classifications.Count + 1;

        // Nothing is acknowledged yet.
        var pending = new List<(TaskCompletionSource<DeliveredPosition> Ack, long Offset)>();
        _producer.Deliver = index =>
        {
            var ack = new TaskCompletionSource<DeliveredPosition>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending)
                pending.Add((ack, 40 + index));
            return ack.Task;
        };

        var publication = _publisher.PublishAsync(_id, Ct);

        await WaitUntilAsync(() => SentCount == GuidelinePublisher.MaxInFlightMessages);
        await Task.Delay(100, Ct);
        Assert.Equal(GuidelinePublisher.MaxInFlightMessages, SentCount);
        Assert.Empty(_publications.Classifications);

        // Acknowledgements arriving newest first are still recorded in the order of sending.
        _producer.Deliver = index => Task.FromResult(new DeliveredPosition(0, 40 + index));
        List<(TaskCompletionSource<DeliveredPosition> Ack, long Offset)> waiting;
        lock (pending)
            waiting = [.. pending];
        foreach (var (ack, offset) in Enumerable.Reverse(waiting))
            ack.SetResult(new DeliveredPosition(0, offset));
        await publication.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(1 + classifications, SentCount);
        Assert.Equal(classifications, _publications.Classifications.Count);
        Assert.Equal(40 + 1 + classifications + 1, _publications.Position.NextOffset);
        Assert.Equal("v1", _publications.Publication!.PublishedObjectKey);
    }

    [Fact]
    public async Task PublishAsync_FailedSend_AbortsAndTheRetrySendsAllOfItAgain()
    {
        var test = new TestGuidelines();
        Store("v1", test);
        // Header, Wall, Slab (fails), WallStandard.
        _producer.Deliver = index => index == 2 ? Task.FromException<DeliveredPosition>(new InvalidOperationException("broker down")) : null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "abort"], _producer.Transactions);
        Assert.Empty(_publications.Classifications);
        Assert.Null(_publications.Publication);

        // The aborted messages and their marker took offsets; the cycle reads the topic back first.
        Sent.Clear();
        _producer.Deliver = null;
        _publications.Position.ReadBack("topic-id-a", _producer.NextOffset);
        await _publisher.PublishAsync(_id, Ct);

        Assert.Equal(
            [GuidelineEventTypes.GuidelineUpserted, GuidelineEventTypes.ClassificationUpserted, GuidelineEventTypes.ClassificationUpserted,
             GuidelineEventTypes.ClassificationUpserted],
            Sent.Select(s => s.EventType));
        Assert.Equal(1L, GuidelineEventJson.Deserialize<GuidelineUpserted>(Sent[0].Body)!.Version);
        Assert.Equal("v1", _publications.Publication!.PublishedObjectKey);
        Assert.Equal(3, _publications.Classifications.Count);
    }

    [Fact]
    public async Task PublishAsync_CommitFails_AbortsAndRecordsNothing()
    {
        Store("v1", new TestGuidelines());
        _producer.FailCommit = true;

        await Assert.ThrowsAsync<KafkaCommitException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "abort"], _producer.Transactions);
        Assert.Null(_publications.Publication);
        Assert.Equal((false, 0L), (_progress.Current.BatchOpen, _progress.Current.BatchEvents));
    }

    [Fact]
    public async Task PublishAsync_CommitRequiresAnAbort_AbortsAndSendsItAgainRightBehindTheAbortMarker()
    {
        Store("v1", new TestGuidelines());
        _producer.CommitErrors.Enqueue(RequiresAbort());

        Assert.True(await _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "commit failed", "abort", "begin", "commit"], _producer.Transactions);
        Assert.Equal(8, Sent.Count);
        Assert.Equal(Sent.Take(4).Select(s => (s.EventType, s.Key)), Sent.Skip(4).Select(s => (s.EventType, s.Key)));
        // Recorded once, from the second transaction.
        Assert.Equal(1, _publications.Saves);
        Assert.Equal(("v1", 1L), (_publications.Publication!.PublishedObjectKey, _publications.Publication.Version));
        Assert.Equal(3, _publications.Classifications.Count);
        // Four aborted messages and the abort marker, four messages and the commit marker.
        Assert.Equal(50, _publications.Position.NextOffset);
        Assert.Equal(_producer.NextOffset, _publications.Position.NextOffset);
    }

    [Fact]
    public async Task PublishAsync_EveryCommitRequiresAnAbort_GivesUpAfterTheAttemptsAndRecordsNothing()
    {
        Store("v1", new TestGuidelines());
        for (var i = 0; i < GuidelinePublisher.MaxTransactionAttempts; i++)
            _producer.CommitErrors.Enqueue(RequiresAbort());

        await Assert.ThrowsAsync<KafkaTxnRequiresAbortException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(GuidelinePublisher.MaxTransactionAttempts, _producer.Transactions.Count(t => t == "abort"));
        Assert.DoesNotContain("commit", _producer.Transactions);
        Assert.Equal(0, _publications.Saves);
        Assert.Null(_publications.Publication);
    }

    [Fact]
    public async Task PublishAsync_FailedSendRequiringAnAbort_IsNotSentAgain()
    {
        Store("v1", new TestGuidelines());
        // Where the failed message ended up is unknown, and with it where the topic ends.
        _producer.Deliver = index => index == 1 ? Task.FromException<DeliveredPosition>(RequiresAbort()) : null;

        await Assert.ThrowsAsync<KafkaTxnRequiresAbortException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "abort"], _producer.Transactions);
        Assert.Equal(0, _publications.Saves);
    }

    [Fact]
    public async Task PublishAsync_CommitOfUnknownOutcome_RecordsNothingAndEndsWithoutAnAbort()
    {
        Store("v1", new TestGuidelines());
        _producer.CommitErrors.Enqueue(new TransactionOutcomeUnknownException("fenced", new KafkaException(new Error(ErrorCode.Local_Fatal, "fenced", true))));

        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(() => _publisher.PublishAsync(_id, Ct));

        // The producer is gone with its transaction: there is nothing to abort.
        Assert.Equal(["begin", "commit failed"], _producer.Transactions);
        Assert.Equal(0, _publications.Saves);
        Assert.Null(_publications.Publication);
        Assert.Empty(_publications.Classifications);
        Assert.Equal((false, 0L), (_progress.Current.BatchOpen, _progress.Current.BatchEvents));
    }

    [Fact]
    public async Task PublishAsync_AbortFails_ThrowsThatTheOutcomeIsUnknown()
    {
        Store("v1", new TestGuidelines());
        _producer.CommitErrors.Enqueue(RequiresAbort());
        _producer.AbortError = new TransactionOutcomeUnknownException("abort failed", new KafkaException(ErrorCode.Local_TimedOut));

        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(() => _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "commit failed", "abort failed"], _producer.Transactions);
        Assert.Equal(0, _publications.Saves);
        Assert.Null(_publications.Publication);
    }

    [Fact]
    public async Task RepublishAsync_CommitRequiresAnAbort_SendsAllOfItAgainInOneNewTransaction()
    {
        Store("v1", new TestGuidelines());
        Assert.True(_publications.Position.RepublishDue);
        _producer.CommitErrors.Enqueue(RequiresAbort());

        var result = await _publisher.RepublishAsync([_id], Ct);

        Assert.True(result.Parsed);
        Assert.Empty(result.LeftOut);
        Assert.Equal(["begin", "commit failed", "abort", "begin", "commit"], _producer.Transactions);
        Assert.Equal(8, Sent.Count);
        Assert.Equal(1, _publications.Saves);
        Assert.False(_publications.Position.RepublishDue);
        Assert.Equal(3, _publications.Classifications.Count);
        Assert.Equal(_producer.NextOffset, _publications.Position.NextOffset);
    }

    [Fact]
    public async Task RepublishAsync_CommitOfUnknownOutcome_RecordsNothingAndTheRepublishStaysDue()
    {
        Store("v1", new TestGuidelines());
        _producer.CommitErrors.Enqueue(new TransactionOutcomeUnknownException("timed out", new KafkaException(ErrorCode.Local_TimedOut)));

        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(() => _publisher.RepublishAsync([_id], Ct));

        Assert.Equal(0, _publications.Saves);
        Assert.True(_publications.Position.RepublishDue);
        Assert.Null(_publications.Publication);
    }

    [Fact]
    public async Task PublishAsync_PublishedObjectKey_DoesNotReadTheFile()
    {
        Store("v1", new TestGuidelines());
        await _publisher.PublishAsync(_id, Ct);
        _storage.ClearReceivedCalls();
        Sent.Clear();

        Assert.False(await _publisher.PublishAsync(_id, Ct));
        Assert.Empty(Sent);
        await _storage.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PublishAsync_PublishedButNotCounted_CountsTheFileAndSendsNothing()
    {
        Store("v1", new TestGuidelines());
        await _publisher.PublishAsync(_id, Ct);
        Store("v1", new TestGuidelines(), counted: false);
        Sent.Clear();

        Assert.True(await _publisher.PublishAsync(_id, Ct));
        Assert.Empty(Sent);
        await _metadata.Received(1).RecordCountsAsync(
            _id, "v1", Arg.Is<GuidelineCounts>(counts => counts.Classifications > 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_DeletedGuideline_SendsATombstoneForEveryClassificationAndTheHeaderInOneTransaction()
    {
        Store("v1", new TestGuidelines());
        await _publisher.PublishAsync(_id, Ct);
        Sent.Clear();
        _producer.Transactions.Clear();
        _metadata.GetCurrentAsync(_id, Arg.Any<CancellationToken>()).Returns((GuidelineMetadata?)null);

        Assert.False(await _publisher.PublishAsync(_id, Ct));

        Assert.Equal(["begin", "commit"], _producer.Transactions);
        Assert.Equal(
            [
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(_id, TestGuidelines.Slab)),
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(_id, TestGuidelines.Wall)),
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(_id, TestGuidelines.WallStandard)),
                (GuidelineEventTypes.GuidelineDeleted, GuidelineEventKeys.Guideline(_id)),
            ],
            Sent.Select(s => (s.EventType, s.Key)));
        Assert.All(Sent, s => Assert.Null(s.Value));
        Assert.Null(_publications.Publication);
        Assert.Empty(_publications.Classifications);
        Assert.Equal(45 + 5, _publications.Position.NextOffset);
    }

    [Fact]
    public async Task Fold_SentMessages_GivesThePublicationStateWithTheSameHashes()
    {
        var test = new TestGuidelines();
        Store("v1", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);
        test.Guideline.Domain.Classifications.Remove(test.SlabClass);
        Store("v2", test, name: "Same");
        await _publisher.PublishAsync(_id, Ct);

        var fold = Fold(Sent);
        var (guidelines, classifications) = fold.ToState();

        var guideline = Assert.Single(guidelines);
        var state = _publications.Publication!;
        Assert.Equal((state.HeaderHash, state.Version), (guideline.HeaderHash, guideline.Version));
        Assert.Equal(_publications.Classifications.Values.Select(c => (c.ClassificationIdentifier, c.Hash, c.PropertyIdentifiers)).Order(),
            classifications.Select(c => (c.ClassificationIdentifier, c.Hash, c.PropertyIdentifiers)).Order());

        // Tombstones remove their keys; a key of no guideline contract, or with no GUID, is skipped.
        fold.Add(Message(GuidelineEventKeys.Guideline(_id), null));
        Assert.Equal(2, fold.ToState().Classifications.Count);
        Assert.Null(Assert.Single(fold.ToState().Guidelines).HeaderHash);
        fold.Add(Message(GuidelineEventKeys.Classification(_id, TestGuidelines.Wall), null));
        fold.Add(Message(GuidelineEventKeys.Classification(_id, TestGuidelines.WallStandard), null));
        fold.Add(Message(_id.ToString(), "{}"u8.ToArray()));
        fold.Add(Message("guideline/g", "{}"u8.ToArray()));
        fold.Add(Message("classification/g/x", "{}"u8.ToArray()));
        Assert.Empty(fold.ToState().Guidelines);
    }

    [Fact]
    public void Fold_UnreadableValue_KeepsItsKeyWithAHashThatMatchesNothing()
    {
        var fold = new GuidelineTopicFold(NullLogger.Instance);

        fold.Add(Message(GuidelineEventKeys.Classification(_id, "x"), "{ not json"u8.ToArray()));
        fold.Add(Message(GuidelineEventKeys.Guideline(_id), "[1]"u8.ToArray()));

        var (guidelines, classifications) = fold.ToState();
        Assert.Equal(0L, Assert.Single(guidelines).Version);
        var classification = Assert.Single(classifications);
        Assert.Equal(("x", GuidelineEventMapper.Hash("{ not json"u8), null), (classification.ClassificationIdentifier, classification.Hash, classification.PropertyIdentifiers));
    }

    private static KafkaTxnRequiresAbortException RequiresAbort() =>
        new(new Error(ErrorCode.InvalidProducerEpoch, "the transaction timed out"));

    private static ClassificationUpserted Upserted(Sent sent) => GuidelineEventJson.Deserialize<ClassificationUpserted>(sent.Body)!;

    private static GuidelineTopicFold Fold(IEnumerable<Sent> messages)
    {
        var fold = new GuidelineTopicFold(NullLogger.Instance);
        foreach (var sent in messages)
            fold.Add(Message(sent.Key, sent.Value));
        return fold;
    }

    private static TopicMessage Message(string key, byte[]? value) =>
        new(0, key, new Dictionary<string, string>(), value is null ? (ReadOnlyMemory<byte>?)null : value);

    private int SentCount
    {
        get
        {
            lock (Sent)
                return Sent.Count;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Hands the guideline over as the upload does, checked like on upload.</summary>
    private async Task HandOverAsync(string objectKey, TestGuidelines test)
    {
        using var lease = await _gate.EnterAsync(Ct);
        var check = GuidelinePublicationValidator.Validate(_id, test.Guideline);
        Assert.True(lease.HandOver(new ValidatedGuideline(_id, objectKey, new ModelGuideline(test.Guideline), check)));
    }

    private GuidelineMetadata Metadata(string objectKey, string? name = null, bool counted = true)
    {
        var metadata = new GuidelineMetadata(
            _id, name ?? objectKey, $"{objectKey}.guideline", "application/json", "guideline", objectKey, "etag", 1, DateTimeOffset.UtcNow);
        if (counted)
            metadata.Declares(new GuidelineCounts(1, 1, 0));
        return metadata;
    }

    private void Store(string objectKey, TestGuidelines test, string? name = null, bool counted = true)
    {
        _files[objectKey] = test.ToJson();
        _metadata.GetCurrentAsync(_id, Arg.Any<CancellationToken>()).Returns(Metadata(objectKey, name, counted));
    }

    /// <summary>The publication state of one guideline, held in memory like a change tracker would.</summary>
    private sealed class FakePublicationRepository : IGuidelinePublicationRepository
    {
        public GuidelinePublication? Publication { get; private set; }

        public TopicPosition Position { get; set; } = new(GuidelineTopics.Guidelines);

        public int Saves { get; private set; }

        public Task<IAsyncDisposable?> TryLockPublishingAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TopicPosition?> GetPositionAsync(string topic, CancellationToken ct = default) => Task.FromResult<TopicPosition?>(Position);

        public Dictionary<string, ClassificationPublication> Classifications { get; } = new(StringComparer.Ordinal);

        public Task<List<Guid>> GetPendingGuidelineIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<Guid>> GetUncountedGuidelineIdsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<GuidelinePublication?> GetAsync(Guid guidelineId, CancellationToken ct = default) => Task.FromResult(Publication);

        public Task<Dictionary<string, ClassificationPublication>> GetClassificationsAsync(Guid guidelineId, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, ClassificationPublication>(Classifications, StringComparer.Ordinal));

        public Task<List<string>> GetClassificationIdentifiersAsync(CancellationToken ct = default) =>
            Task.FromResult(Classifications.Keys.Order(StringComparer.Ordinal).ToList());

        public Task<List<string>> GetSharedClassificationIdentifiersAsync(Guid guidelineId, CancellationToken ct = default) =>
            Task.FromResult(new List<string>());

        public void Add(GuidelinePublication publication) => Publication = publication;

        public void Add(ClassificationPublication classification) => Classifications[classification.ClassificationIdentifier] = classification;

        public void Remove(ClassificationPublication classification) => Classifications.Remove(classification.ClassificationIdentifier);

        public Task RemoveAllAsync(Guid guidelineId, CancellationToken ct = default)
        {
            Publication = null;
            Classifications.Clear();
            return Task.CompletedTask;
        }

        public Task ReadBackAsync(
            IReadOnlyCollection<GuidelinePublication> guidelines, IReadOnlyCollection<ClassificationPublication> classifications,
            string topic, string? topicId, long highWatermark, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            Saves++;
            return Task.FromResult(1);
        }
    }
}

/// <summary>A message the producer was given.</summary>
public sealed record Sent(string EventType, string Key, byte[]? Value, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>The value as text; empty for a tombstone.</summary>
    public string Body => Value is null ? "" : Encoding.UTF8.GetString(Value);
}

/// <summary>The commit of a transaction failed.</summary>
public sealed class KafkaCommitException() : Exception("commit failed");

/// <summary>
/// A transactional producer on one partition: offsets count up as on the broker, a commit or an abort
/// takes the offset of its marker.
/// </summary>
public sealed class FakeProducer : IKafkaProducer
{
    private bool _open;

    public List<Sent> Sent { get; } = [];

    public List<string> Transactions { get; } = [];

    public long NextOffset { get; private set; } = 40;

    /// <summary>Decides the delivery of the n-th send; null, or a null result, acknowledges it right away.</summary>
    public Func<int, Task<DeliveredPosition>?>? Deliver { get; set; }

    public bool FailCommit { get; set; }

    /// <summary>
    /// What the next commits throw, one each. After <see cref="TransactionOutcomeUnknownException"/>
    /// the transaction is gone, as with the real producer.
    /// </summary>
    public Queue<Exception> CommitErrors { get; } = new();

    /// <summary>What an abort throws; the transaction is gone then.</summary>
    public Exception? AbortError { get; set; }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        Assert.False(_open);
        _open = true;
        Transactions.Add("begin");
        return Task.CompletedTask;
    }

    public Task<DeliveredPosition> ProduceAsync(
        string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
    {
        Assert.True(_open);
        Assert.Equal(GuidelineTopics.Guidelines, topic);
        int index;
        lock (Sent)
        {
            Sent.Add(new Sent(headers.Single(h => h.Key == GuidelineEventHeaders.Type).Value, key, value, headers.ToDictionary()));
            index = Sent.Count - 1;
        }
        var offset = NextOffset++;
        return Deliver?.Invoke(index) ?? Task.FromResult(new DeliveredPosition(0, offset));
    }

    public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        Assert.True(_open);
        if (FailCommit)
            throw new KafkaCommitException();
        if (CommitErrors.TryDequeue(out var error))
        {
            Transactions.Add("commit failed");
            if (error is TransactionOutcomeUnknownException)
                _open = false;
            throw error;
        }
        _open = false;
        NextOffset++;
        Transactions.Add("commit");
        return Task.CompletedTask;
    }

    public Task AbortTransactionAsync()
    {
        if (!_open)
            return Task.CompletedTask;
        _open = false;
        NextOffset++;
        if (AbortError is { } error)
        {
            Transactions.Add("abort failed");
            throw error;
        }
        Transactions.Add("abort");
        return Task.CompletedTask;
    }
}
