// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.DTOs;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services.Publishing;
using Gaeco.Guideline.Api.Validation;
using Microsoft.Extensions.Options;

namespace Gaeco.Guideline.Api.Services;

/// <summary>
/// The result of a guideline create or update operation.
/// </summary>
public class GuidelineOperationResult
{
	/// <summary>Gets a value indicating whether the operation succeeded.</summary>
	public bool Success
	{
		get; init;
	}

	/// <summary>Gets a value indicating whether the guideline belongs to another owner; nothing was stored.</summary>
	public bool Conflict
	{
		get; init;
	}

	/// <summary>Gets the owner of the guideline when <see cref="Conflict"/> is set.</summary>
	public string? Owner
	{
		get; init;
	}

	/// <summary>Gets a value indicating whether the operation created a new guideline rather than replacing an existing one.</summary>
	public bool Created
	{
		get; init;
	}

	/// <summary>Gets the error message when the operation failed validation.</summary>
	public string? Error
	{
		get; init;
	}

	/// <summary>Gets the reasons the operation failed, one by one; empty on success.</summary>
	public IReadOnlyList<GuidelineIssue> Issues
	{
		get; init;
	} = [];

	/// <summary>Gets the resulting guideline metadata on success.</summary>
	public GuidelineMetadata? Guideline
	{
		get; init;
	}

	/// <summary>Creates a successful result wrapping the given guideline.</summary>
	/// <param name="guideline">The stored guideline metadata.</param>
	/// <param name="created"><c>true</c> when the guideline was newly created; <c>false</c> when an existing one was replaced.</param>
	public static GuidelineOperationResult Ok(GuidelineMetadata guideline, bool created) =>
		new() { Success = true, Created = created, Guideline = guideline };

	/// <summary>Creates a validation-failure result with the given message and the reasons behind it.</summary>
	public static GuidelineOperationResult Invalid(string error, IReadOnlyList<GuidelineIssue> issues) =>
		new() { Success = false, Error = error, Issues = issues };

	/// <summary>Creates a result for a guideline another owner holds.</summary>
	public static GuidelineOperationResult OwnedByOther(GuidelineIssue issue, string owner) =>
		new() { Success = false, Conflict = true, Owner = owner, Error = issue.Message, Issues = [issue] };

	/// <summary>Creates a validation-failure result for a single reason.</summary>
	public static GuidelineOperationResult Invalid(string code, string error) =>
		Invalid(error, [new GuidelineIssue(code, error)]);
}

/// <summary>
/// The downloadable content of a guideline file together with its metadata.
/// </summary>
/// <param name="Content">The file content stream.</param>
/// <param name="ContentType">The content type of the file.</param>
/// <param name="FileName">The original file name.</param>
/// <param name="Length">The size of the file in bytes, if known.</param>
public record GuidelineFileResult(Stream Content, string ContentType, string FileName, long? Length = null);

/// <summary>
/// Orchestrates guideline uploads and deletes: validates the file, stores it in object storage,
/// persists its metadata and signals the background publication of the Gaeco.Guideline.Contracts events.
/// </summary>
/// <remarks>
/// The stored file serves the download and the Guideline Editor; consumers get the content from
/// the events (<see cref="GuidelinePublisher"/>).
/// </remarks>
public class GuidelineAppService
{
	private const string GuidelineContentType = "application/json";

	private readonly IGuidelineStorageRepository _storage;
	private readonly IGuidelineMetadataRepository _metadata;
	private readonly IGuidelinePublicationRepository _publications;
	private readonly GuidelineFileReader _fileReader;
	private readonly GuidelineParseGate _parseGate;
	private readonly GuidelinePublicationSignal _publicationSignal;
	private readonly ILogger<GuidelineAppService> _logger;
	private readonly string _bucket;

	/// <summary>
	/// Initializes a new instance of the <see cref="GuidelineAppService"/> class.
	/// </summary>
	/// <param name="storage">The object storage repository for guideline files.</param>
	/// <param name="metadata">The metadata repository for guideline entries.</param>
	/// <param name="publications">The publication state, which a check compares with.</param>
	/// <param name="fileReader">Reads uploaded guideline files.</param>
	/// <param name="parseGate">The gate that lets one guideline at a time be read.</param>
	/// <param name="publicationSignal">The signal that starts publishing a stored or deleted guideline.</param>
	/// <param name="s3Options">The object storage configuration options.</param>
	/// <param name="logger">The logger.</param>
	public GuidelineAppService(
		IGuidelineStorageRepository storage,
		IGuidelineMetadataRepository metadata,
		IGuidelinePublicationRepository publications,
		GuidelineFileReader fileReader,
		GuidelineParseGate parseGate,
		GuidelinePublicationSignal publicationSignal,
		IOptions<S3Options> s3Options,
		ILogger<GuidelineAppService> logger)
	{
		_storage = storage;
		_metadata = metadata;
		_publications = publications;
		_fileReader = fileReader;
		_parseGate = parseGate;
		_publicationSignal = publicationSignal;
		_logger = logger;
		_bucket = s3Options.Value.BucketName;
	}

	/// <summary>
	/// Returns metadata for all stored guidelines.
	/// </summary>
	public Task<List<GuidelineMetadata>> GetAllAsync(CancellationToken ct = default) => _metadata.GetAllAsync(ct);

	/// <summary>
	/// Returns the identifiers of the classifications published of any guideline, distinct and sorted.
	/// </summary>
	public Task<List<string>> GetClassificationIdentifiersAsync(CancellationToken ct = default) =>
		_publications.GetClassificationIdentifiersAsync(ct);

	/// <summary>
	/// What deleting the guideline would take out of the data model: its published classifications
	/// that no other guideline declares, with their properties, and those that stay. <c>null</c> if
	/// the guideline does not exist.
	/// </summary>
	public async Task<GuidelineRemovalDto?> GetRemovalAsync(Guid id, CancellationToken ct = default)
	{
		if (await _metadata.GetByIdAsync(id, ct) is null)
			return null;

		var published = await _publications.GetClassificationsAsync(id, ct);
		var shared = await _publications.GetSharedClassificationIdentifiersAsync(id, ct);
		var kept = shared.ToHashSet(StringComparer.Ordinal);
		var leaving = published.Values.Where(c => !kept.Contains(c.ClassificationIdentifier)).ToList();
		var propertiesKnown = leaving.All(c => c.PropertyIdentifierList is not null);
		return new GuidelineRemovalDto
		{
			ClassificationCount = leaving.Count,
			Removed = Sorted(leaving.Select(c => c.ClassificationIdentifier)),
			PropertyCount = propertiesKnown ? leaving.Sum(c => c.PropertyIdentifierList!.Count) : null,
			KeptCount = shared.Count,
			Kept = [.. shared.Take(GuidelineRemovalDto.MaxListed)],
		};
	}

	/// <summary>
	/// Returns metadata for a single guideline, or <c>null</c> if it does not exist.
	/// </summary>
	public Task<GuidelineMetadata?> GetByIdAsync(Guid id, CancellationToken ct = default) => _metadata.GetByIdAsync(id, ct);

	/// <summary>
	/// Downloads the raw guideline file together with its content type and file name.
	/// </summary>
	/// <returns>The file result, or <c>null</c> if the guideline does not exist.</returns>
	public async Task<GuidelineFileResult?> GetFileAsync(Guid id, CancellationToken ct = default)
	{
		var guideline = await _metadata.GetByIdAsync(id, ct);
		if (guideline is null)
			return null;

		var content = await _storage.GetAsync(guideline.Bucket, guideline.ObjectKey);
		return new GuidelineFileResult(content, guideline.ContentType, guideline.FileName, guideline.Size);
	}

	/// <summary>
	/// Validates an uploaded guideline file and stores it under the identifier carried by the guideline
	/// itself. When no guideline with that identifier exists yet it is created; otherwise its file is
	/// replaced. Either way the guideline read is handed to the publication, which is signalled.
	/// </summary>
	/// <param name="file">The guideline JSON file to store.</param>
	/// <param name="owner">The owner (<see cref="GuidelineOwner.Of"/>); a guideline of another owner is not changed.</param>
	/// <param name="ct">The cancellation token.</param>
	/// <returns>
	/// A result carrying the stored metadata, with <see cref="GuidelineOperationResult.Created"/>
	/// indicating whether a new guideline was created or an existing one replaced.
	/// </returns>
	public async Task<GuidelineOperationResult> UpsertAsync(IFormFile file, string owner, CancellationToken ct = default)
	{
		if (file == null || file.Length == 0)
			return GuidelineOperationResult.Invalid(GuidelineIssueCodes.Unreadable, "File is null or empty.");

		// One guideline read at a time in this process, shared with the publication. The gate stays
		// held while the guideline is stored, as it is kept for the hand-over.
		using var lease = await _parseGate.EnterAsync(ct);
		var (failure, parsed, _) = await ParseAndValidateAsync(file, ct);
		if (failure is not null)
			return failure;

		try
		{
			var existing = await _metadata.GetByIdAsync(parsed!.GuidelineId, ct);
			if (existing is not null && !GuidelineOwner.MayChange(existing, owner))
				return GuidelineOperationResult.OwnedByOther(OwnerConflict(existing, owner), existing.Owner);

			var result = existing is null
				? await CreateAsync(parsed, file, owner, ct)
				: await ReplaceFileAsync(existing, parsed, file, owner, ct);

			if (result.Success)
			{
				// The publication takes the guideline read here instead of reading the file again; if
				// it is busy waiting for the gate, it reads the file.
				if (lease.HandOver(parsed))
					parsed = null;
				_publicationSignal.Notify();
			}
			return result;
		}
		finally
		{
			parsed?.Dispose();
		}
	}

	/// <summary>
	/// Works out what uploading the file would do, without storing or publishing anything: whether it
	/// can be uploaded and why not, which guideline it updates, and which classifications it adds,
	/// changes and removes against what is published of that guideline.
	/// </summary>
	/// <remarks>
	/// A guideline of another owner than <paramref name="owner"/> is reported as an
	/// <see cref="GuidelineIssueCodes.OwnerConflict"/>. Read under the same gate as an upload, so a check costs no more memory than an upload; the
	/// guideline read is dropped afterwards.
	/// </remarks>
	public async Task<GuidelineCheckDto> CheckAsync(IFormFile file, string owner, CancellationToken ct = default)
	{
		if (file == null || file.Length == 0)
			return new GuidelineCheckDto { Issues = [new GuidelineIssue(GuidelineIssueCodes.Unreadable, "File is null or empty.")] };

		using var lease = await _parseGate.EnterAsync(ct);
		var (failure, validated, listed) = await ParseAndValidateAsync(file, ct);
		if (failure is not null)
			return new GuidelineCheckDto { Issues = failure.Issues, ClassificationIdentifiers = Sorted(listed ?? []) };

		using var parsed = validated!;
		var id = parsed.GuidelineId;
		var check = parsed.Check;
		var existing = await _metadata.GetByIdAsync(id, ct);
		// What the publisher compares with: the published state, also of a guideline without metadata.
		var published = await _publications.GetClassificationsAsync(id, ct);

		var added = new List<ClassificationRef>();
		var changed = new List<ClassificationRef>();
		var removedProperties = new List<RemovedProperty>();
		foreach (var (identifier, hash) in check.ClassificationHashes.OrderBy(c => c.Key, StringComparer.Ordinal))
		{
			var classification = new ClassificationRef(identifier, check.ClassificationNames.GetValueOrDefault(identifier));
			if (!published.TryGetValue(identifier, out var previous))
			{
				added.Add(classification);
				continue;
			}
			if (previous.Hash == hash)
				continue;
			changed.Add(classification);
			if (previous.PropertyIdentifierList is { } before)
			{
				var now = check.ClassificationProperties.GetValueOrDefault(identifier) ?? [];
				removedProperties.AddRange(before.Except(now, StringComparer.Ordinal).Select(property => new RemovedProperty(identifier, property)));
			}
		}
		var removed = published.Keys
			.Where(identifier => !check.ClassificationHashes.ContainsKey(identifier))
			.Order(StringComparer.Ordinal)
			.Select(identifier => new ClassificationRef(identifier, null))
			.ToList();

		var counts = parsed.Content.Counts;
		return new GuidelineCheckDto
		{
			Issues = existing is null || GuidelineOwner.MayChange(existing, owner) ? [] : [OwnerConflict(existing, owner)],
			GuidelineId = id,
			Updates = existing?.Name,
			ClassificationCount = counts.Classifications,
			PropertyCount = counts.Properties,
			PropertySetCount = counts.PropertySets,
			Added = Listed(added),
			Changed = Listed(changed),
			Removed = Listed(removed),
			RemovedPropertyCount = removedProperties.Count,
			RemovedProperties = [.. removedProperties.Take(GuidelineCheckDto.MaxListed)],
			ClassificationIdentifiers = Sorted(check.ClassificationHashes.Keys),
		};
	}

	/// <summary>
	/// Hands the guideline to the admin (<see cref="GuidelineMetadata.Archive"/>). Its file and what
	/// is published of it stay; nothing is sent.
	/// </summary>
	/// <returns>The guideline, or <c>null</c> if it does not exist.</returns>
	public async Task<GuidelineMetadata?> ArchiveAsync(Guid id, CancellationToken ct = default)
	{
		var guideline = await _metadata.GetByIdAsync(id, ct);
		if (guideline is null)
			return null;

		guideline.Archive(DateTimeOffset.UtcNow);
		await _metadata.SaveChangesAsync(ct);
		return guideline;
	}

	private static GuidelineIssue OwnerConflict(GuidelineMetadata guideline, string owner) =>
		new(GuidelineIssueCodes.OwnerConflict,
			$"Guideline '{guideline.Name}' ({guideline.Id}) belongs to {GuidelineOwner.Describe(guideline.Owner)}; " +
			$"{GuidelineOwner.Describe(owner)} cannot change it.");

	private static List<string> Sorted(IEnumerable<string> identifiers) => [.. identifiers.Order(StringComparer.Ordinal)];

	private static ClassificationChanges Listed(List<ClassificationRef> classifications) =>
		new(classifications.Count, [.. classifications.Take(GuidelineCheckDto.MaxListed)]);

	/// <summary>
	/// Stores a validated guideline file under a not-yet-known identifier and persists its metadata.
	/// </summary>
	private async Task<GuidelineOperationResult> CreateAsync(ValidatedGuideline parsed, IFormFile file, string owner, CancellationToken ct)
	{
		var id = parsed.GuidelineId;
		var objectKey = parsed.ObjectKey;
		var name = Path.GetFileNameWithoutExtension(file.FileName);

		await using var uploadStream = file.OpenReadStream();
		var response = await _storage.UploadAsync(_bucket, objectKey, uploadStream, GuidelineContentType, file.Length);

		var guideline = new GuidelineMetadata(id, name, file.FileName, GuidelineContentType,
			_bucket, objectKey, response.Etag, file.Length, DateTimeOffset.UtcNow);
		guideline.Declares(parsed.Content.Counts);
		guideline.OwnedBy(owner);

		_metadata.Add(guideline);

		if (!await TryCommitAsync(ct))
		{
			await SafeRemoveAsync(_bucket, objectKey);
			return GuidelineOperationResult.Invalid(GuidelineIssueCodes.NotStored, "Failed to persist guideline metadata.");
		}

		return GuidelineOperationResult.Ok(guideline, created: true);
	}

	/// <summary>
	/// Replaces the file of an existing guideline. The metadata identity (<see cref="GuidelineMetadata.Id"/>
	/// and creation timestamp) is preserved while file-related fields are updated.
	/// </summary>
	private async Task<GuidelineOperationResult> ReplaceFileAsync(
		GuidelineMetadata guideline, ValidatedGuideline parsed, IFormFile file, string owner, CancellationToken ct)
	{
		var previousBucket = guideline.Bucket;
		var previousKey = guideline.ObjectKey;
		var objectKey = parsed.ObjectKey;
		var name = Path.GetFileNameWithoutExtension(file.FileName);

		await using var uploadStream = file.OpenReadStream();
		var response = await _storage.UploadAsync(_bucket, objectKey, uploadStream, GuidelineContentType, file.Length);

		guideline.ReplaceFile(name, file.FileName, objectKey, response.Etag, file.Length, DateTimeOffset.UtcNow);
		guideline.Declares(parsed.Content.Counts);
		guideline.OwnedBy(owner);

		if (!await TryCommitAsync(ct))
		{
			// The previous version is untouched under its own key; only the new upload is discarded.
			await SafeRemoveAsync(_bucket, objectKey);
			return GuidelineOperationResult.Invalid(GuidelineIssueCodes.NotStored, "Failed to persist guideline metadata.");
		}

		// The metadata points at the new version, so the previous one can go.
		await SafeRemoveAsync(previousBucket, previousKey);

		return GuidelineOperationResult.Ok(guideline, created: false);
	}

	/// <summary>
	/// Deletes a guideline: removes its metadata, signals the publication (which sends the
	/// tombstones of its header and classifications), and removes the underlying file from object storage.
	/// </summary>
	/// <returns><c>true</c> if the guideline existed and was deleted; otherwise <c>false</c>.</returns>
	public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
	{
		var guideline = await _metadata.GetByIdAsync(id, ct);
		if (guideline is null)
			return false;

		_metadata.Remove(guideline);
		await _metadata.SaveChangesAsync(ct);
		_publicationSignal.Notify();

		// The publication finds the deletion as publication state without metadata. The file only
		// serves the download, so removing it is best-effort.
		await SafeRemoveAsync(guideline.Bucket, guideline.ObjectKey);

		return true;
	}

	/// <summary>
	/// Parses and validates the uploaded file: deserialization, structure, the guideline's own
	/// identifier (the identity of the stored guideline) and whether it can be published.
	/// </summary>
	/// <returns>
	/// The failure, or the guideline read with the object key its file is to be stored under, which
	/// the caller disposes. A guideline that was read but is refused also gives the classification
	/// identifiers it lists.
	/// </returns>
	private async Task<(GuidelineOperationResult? Failure, ValidatedGuideline? Guideline, IEnumerable<string>? Listed)> ParseAndValidateAsync(IFormFile file, CancellationToken ct)
	{
		// Copied from the upload into a temporary file and read from there, never as a whole into
		// memory (the IFC guideline is ~300 MB). The ids are made stable as the publication does it,
		// so the hashes handed over match its own.
		ParsedGuideline? guideline;
		try
		{
			await using var upload = file.OpenReadStream();
			guideline = await _fileReader.ReadAsync(upload, ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger.LogWarning(ex, "Rejected guideline upload '{Name}': deserialization failed.", file.FileName);
			return (GuidelineOperationResult.Invalid(GuidelineIssueCodes.Unreadable, "Guideline could not be deserialized."), null, null);
		}

		if (guideline is null)
			return (GuidelineOperationResult.Invalid(GuidelineIssueCodes.Unreadable, "Guideline deserialization produced an invalid type."), null, null);

		var kept = false;
		try
		{
			var result = guideline.ValidateStructure();
			if (!result.IsValid)
				return (GuidelineOperationResult.Invalid("Guideline validation failed: " + string.Join("; ", result.Errors),
					[.. result.Errors.Select(error => new GuidelineIssue(GuidelineIssueCodes.Structure, error))]), null, [.. guideline.ListedIdentifiers()]);

			// The guideline carries its own identity; it is reused as the primary key and object key so that
			// re-uploading the same guideline updates it instead of creating a duplicate. Consumers receive
			// this identifier as the GuidelineId of every Gaeco.Guideline.Contracts event and expect a GUID.
			if (!Guid.TryParse(guideline.Identifier, out var id))
			{
				_logger.LogWarning("Rejected guideline upload '{Name}': Identifier '{Identifier}' is not a valid GUID.",
					file.FileName, guideline.Identifier);
				return (GuidelineOperationResult.Invalid(GuidelineIssueCodes.IdentifierNotGuid,
					$"Guideline Identifier '{guideline.Identifier}' is not a valid GUID."), null, [.. guideline.ListedIdentifiers()]);
			}

			// Rejects the upload with the reason instead of failing later in the background.
			var check = GuidelinePublicationValidator.Validate(id, guideline);
			if (check.Errors.Count > 0)
				return (GuidelineOperationResult.Invalid("Guideline cannot be published: " + check.ErrorText, check.Errors), null,
					[.. guideline.ListedIdentifiers()]);

			kept = true;
			return (null, new ValidatedGuideline(id, BuildObjectKey(id), guideline, check), null);
		}
		finally
		{
			if (!kept)
				guideline.Dispose();
		}
	}

	/// <summary>
	/// A new key for every upload, never overwritten. The publication tells file versions apart by it
	/// (<see cref="GuidelinePublication.PublishedObjectKey"/> against the metadata), so a re-upload is
	/// noticed even while the previous version is being published, and a failed commit discards only
	/// the new upload.
	/// </summary>
	private static string BuildObjectKey(Guid id) => $"{id}/{Guid.NewGuid():N}.guideline";

	private async Task<bool> TryCommitAsync(CancellationToken ct)
	{
		var saved = await _metadata.SaveChangesAsync(ct);
		return saved > 0;
	}

	private async Task SafeRemoveAsync(string bucket, string objectKey)
	{
		try
		{
			await _storage.RemoveAsync(bucket, objectKey);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to remove guideline object {ObjectKey} from bucket {Bucket}", objectKey, bucket);
		}
	}
}
