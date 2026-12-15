// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Diagnostics;
using Gaeco.Guideline.Contracts;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Microsoft.Extensions.Options;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// Brings the Gaeco.Guideline.Contracts topic up to date with the stored guidelines in Kafka transactions: a
/// publication in which anything changed sends the header with the next version, the new and changed
/// classifications, and a tombstone for every classification that is gone; a guideline no longer
/// stored gets a tombstone for its header and each of its classifications. Once the transaction is
/// committed, the hash of every body sent is recorded and the topic position moves past it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="PublishAsync"/> publishes one guideline in one transaction. After a read back,
/// <see cref="RepublishAsync"/> publishes every guideline that is behind in one transaction, so a
/// reader rebuilding from the topic never reaches the end of the committed data with only part of
/// them. It reads and sends one guideline after the other into the open transaction; only the
/// publication state to record is kept until the commit.
/// </para>
/// <para>
/// The metadata is read again once the publisher holds the gate, so a re-upload committed while it
/// waited is published from the new file. The guideline read on upload is taken over from
/// <see cref="GuidelineParseGate"/> if it is that file version. Without it (after a restart, on a
/// retry, or when another file version is current) the file is read from S3
/// (<see cref="GuidelineFileReader"/>) and checked with <see cref="GuidelinePublicationValidator"/>
/// before anything of it is sent, so a guideline is never published in part.
/// </para>
/// <para>
/// The events are built one at a time from the file (<see cref="ParsedGuideline.MapClassifications"/>),
/// and only changed ones are serialized for sending; the hashes of the check tell which. Up to
/// <see cref="MaxInFlightMessages"/> messages or <see cref="MaxInFlightBytes"/> are in flight at once.
/// </para>
/// <para>
/// A failure aborts the transaction: readers never see any of it, nothing is recorded, and the retry
/// sends all of it again. Every acknowledged offset must be the next one of the
/// <see cref="TopicPosition"/>, the first of a transaction the recorded end: Kafka writes the commit
/// marker of a transaction before the next one of the same <c>transactional.id</c> can add the
/// partition. Otherwise the topic was recreated, lost messages or got others meanwhile; the
/// transaction is aborted, and <see cref="TopicDivergedException"/> makes the cycle read the topic back.
/// </para>
/// <para>
/// A commit that requires an abort (<see cref="Confluent.Kafka.KafkaTxnRequiresAbortException"/>) is
/// aborted and the publication done again in a new transaction, up to
/// <see cref="MaxTransactionAttempts"/> times. Its messages and the abort marker took offsets; as
/// every message was acknowledged, the next transaction starts right behind the marker. After a send
/// that failed, where the topic ends is unknown, so that failure is not redone here; the next
/// transaction finds the topic diverged, or the next cycle checks it. If the producer cannot tell
/// whether the transaction is committed (<see cref="TransactionOutcomeUnknownException"/>), nothing
/// is recorded, and the exception ends the cycle.
/// </para>
/// <para>
/// Runs under the publishing lock of <see cref="GuidelinePublicationHostedService"/>; the topic has no
/// other writer.
/// </para>
/// </remarks>
public class GuidelinePublisher
{
	/// <summary>The most messages sent but not yet acknowledged.</summary>
	public const int MaxInFlightMessages = 16;

	/// <summary>The most bytes of message bodies sent but not yet acknowledged.</summary>
	public const long MaxInFlightBytes = 8 * 1024 * 1024;

	/// <summary>The most transactions one publication takes when its commits require an abort.</summary>
	public const int MaxTransactionAttempts = 3;

	private readonly IGuidelineMetadataRepository _metadata;
	private readonly IGuidelinePublicationRepository _publications;
	private readonly IGuidelineStorageRepository _storage;
	private readonly IKafkaProducer _producer;
	private readonly GuidelineFileReader _fileReader;
	private readonly GuidelineParseGate _parseGate;
	private readonly GuidelinePublicationProgress _progress;
	private readonly string _source;
	private readonly ILogger<GuidelinePublisher> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="GuidelinePublisher"/> class.
	/// </summary>
	/// <param name="metadata">The metadata repository for guideline entries.</param>
	/// <param name="publications">The repository for the publication state.</param>
	/// <param name="storage">The object storage repository for guideline files.</param>
	/// <param name="producer">The transactional Kafka producer.</param>
	/// <param name="fileReader">Reads guideline files.</param>
	/// <param name="parseGate">The gate that lets one guideline at a time be read.</param>
	/// <param name="progress">Counts the events to send and the ones sent, for the progress hub.</param>
	/// <param name="client">The service's Keycloak client, the <c>ce_source</c> of the messages.</param>
	/// <param name="logger">The logger.</param>
	public GuidelinePublisher(
		IGuidelineMetadataRepository metadata,
		IGuidelinePublicationRepository publications,
		IGuidelineStorageRepository storage,
		IKafkaProducer producer,
		GuidelineFileReader fileReader,
		GuidelineParseGate parseGate,
		GuidelinePublicationProgress progress,
		IOptions<KeycloakOptions> client,
		ILogger<GuidelinePublisher> logger)
	{
		_metadata = metadata;
		_publications = publications;
		_storage = storage;
		_producer = producer;
		_fileReader = fileReader;
		_parseGate = parseGate;
		_progress = progress;
		_source = KafkaOptions.Source(client.Value);
		_logger = logger;
	}

	/// <summary>Publishes what changed of one guideline since it was last published, in one transaction.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="ct">The cancellation token.</param>
	/// <returns>
	/// <c>true</c> if a guideline was read, which is the case when the content of the current file
	/// was published; <c>false</c> if it was up to date or its deletion was published.
	/// </returns>
	/// <exception cref="TopicDivergedException">The topic does not continue where the position says.</exception>
	public async Task<bool> PublishAsync(Guid guidelineId, CancellationToken ct = default)
	{
		var position = await GetPositionAsync(ct);
		for (var attempt = 1; ; attempt++)
		{
			var batch = new Batch(this, position, ct);
			bool parsed;
			try
			{
				parsed = await AddAsync(guidelineId, batch, ct);
				await batch.CommitAsync();
			}
			catch (Exception ex)
			{
				if (await AbortAsync(batch, ex, attempt))
					continue;
				throw;
			}

			await RecordAsync(batch);
			return parsed;
		}
	}

	/// <summary>
	/// Publishes what changed of every given guideline in one transaction and records that the
	/// republish after the read back is done (<see cref="TopicPosition.RepublishDue"/>).
	/// </summary>
	/// <param name="guidelineIds">The guidelines that are behind, in the order to send them.</param>
	/// <param name="ct">The cancellation token.</param>
	/// <returns>
	/// Whether a guideline was read, and the guidelines left out because their file is missing, cannot
	/// be read or fails the check; nothing of these is in the transaction, and they stay behind.
	/// </returns>
	/// <exception cref="TopicDivergedException">The topic does not continue where the position says.</exception>
	public async Task<RepublishResult> RepublishAsync(IReadOnlyList<Guid> guidelineIds, CancellationToken ct = default)
	{
		var stopwatch = Stopwatch.StartNew();
		var position = await GetPositionAsync(ct);
		var parsed = false;
		for (var attempt = 1; ; attempt++)
		{
			var batch = new Batch(this, position, ct);
			var leftOut = new List<(Guid GuidelineId, Exception Error)>();
			try
			{
				parsed |= await AddAllAsync(guidelineIds, batch, leftOut, ct);
				batch.AfterCommit(position.Republished);
				await batch.CommitAsync();
			}
			catch (Exception ex)
			{
				if (await AbortAsync(batch, ex, attempt))
					continue;
				throw;
			}

			await RecordAsync(batch);
			_logger.LogInformation(
				"Published {Count} guidelines again in one transaction of {Messages} messages in {Seconds:F1} s; {LeftOut} left out.",
				guidelineIds.Count - leftOut.Count, batch.Messages, stopwatch.Elapsed.TotalSeconds, leftOut.Count);
			return new RepublishResult(parsed, leftOut);
		}
	}

	/// <summary>
	/// Sends what changed of every given guideline into the transaction of <paramref name="batch"/>,
	/// leaving out a guideline whose file is missing, cannot be read or fails the check.
	/// </summary>
	/// <returns><c>true</c> if a guideline was read.</returns>
	private async Task<bool> AddAllAsync(
		IReadOnlyList<Guid> guidelineIds, Batch batch, List<(Guid GuidelineId, Exception Error)> leftOut, CancellationToken ct)
	{
		var parsed = false;
		foreach (var guidelineId in guidelineIds)
		{
			_progress.Started(guidelineId);
			var sent = batch.Messages;
			try
			{
				parsed |= await AddAsync(guidelineId, batch, ct);
			}
			catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException && batch.Messages == sent)
			{
				parsed = true;
				leftOut.Add((guidelineId, ex));
				_progress.Failed();
				continue;
			}
			// Acknowledged before the next guideline, so the progress counts each one's events.
			await batch.DrainAsync();
			_progress.Succeeded();
		}
		return parsed;
	}

	/// <summary>Aborts the transaction of <paramref name="batch"/>, which failed with <paramref name="error"/>.</summary>
	/// <returns>Whether the publication is done again in a new transaction.</returns>
	private async Task<bool> AbortAsync(Batch batch, Exception error, int attempt)
	{
		bool endKnown;
		try
		{
			endKnown = await batch.AbortAsync();
		}
		catch (TransactionOutcomeUnknownException)
		{
			_logger.LogWarning(error, "The transaction failed, and aborting it failed too.");
			throw;
		}
		if (!endKnown || error is not Confluent.Kafka.KafkaTxnRequiresAbortException || attempt >= MaxTransactionAttempts)
			return false;
		_logger.LogWarning(error, "The transaction required an abort ({Attempt}x); sending it again in a new one.", attempt);
		return true;
	}

	private async Task<TopicPosition> GetPositionAsync(CancellationToken ct) =>
		await _publications.GetPositionAsync(GuidelineTopics.Guidelines, ct)
			?? throw new TopicDivergedException("nothing is recorded of the topic");

	/// <summary>Sends what changed of one guideline into the transaction of <paramref name="batch"/>.</summary>
	/// <returns><c>true</c> if a guideline was read.</returns>
	private async Task<bool> AddAsync(Guid guidelineId, Batch batch, CancellationToken ct)
	{
		var stored = await _metadata.GetCurrentAsync(guidelineId, ct);
		var publication = await _publications.GetAsync(guidelineId, ct);

		if (stored is null)
		{
			if (publication is not null)
				await AddDeletionAsync(guidelineId, batch, ct);
			return false;
		}

		// A guideline stored before its counts were kept is read once more to count it.
		if (publication?.PublishedObjectKey == stored.ObjectKey && stored.ClassificationCount is not null)
			return false;

		using var lease = await _parseGate.EnterAsync(guidelineId, ct);

		// A re-upload or a delete may have been committed while waiting for the gate; the file read
		// above is gone then.
		stored = await _metadata.GetCurrentAsync(guidelineId, ct);
		if (stored is null)
			return lease.HandedOver is not null;
		var published = publication?.PublishedObjectKey == stored.ObjectKey;
		if (published && stored.ClassificationCount is not null)
			return lease.HandedOver is not null;

		// The lease disposes the guideline handed over; one read here is disposed here.
		using var read = lease.HandedOver is { } handedOver && handedOver.ObjectKey == stored.ObjectKey
			? null
			: await ReadAndCheckAsync(stored, ct);
		var guideline = read ?? lease.HandedOver!;
		if (stored.ClassificationCount is null)
			await _metadata.RecordCountsAsync(stored.Id, stored.ObjectKey, guideline.Content.Counts, ct);
		if (!published)
			await AddContentAsync(stored, publication, guideline, batch, ct);
		return true;
	}

	/// <summary>
	/// Reads the file from S3 and checks it. The file was checked on upload, but maybe not by this
	/// process; nothing is sent before the check passed.
	/// </summary>
	private async Task<ValidatedGuideline> ReadAndCheckAsync(GuidelineMetadata stored, CancellationToken ct)
	{
		ParsedGuideline? guideline;
		await using (var stream = await _storage.GetAsync(stored.Bucket, stored.ObjectKey))
			guideline = await _fileReader.ReadAsync(stream, ct);
		if (guideline is null)
			throw new InvalidDataException($"Guideline file {stored.ObjectKey} could not be read.");

		try
		{
			var check = GuidelinePublicationValidator.Validate(stored.Id, guideline);
			if (check.Errors.Count > 0)
				throw new InvalidDataException($"Guideline {stored.Id} cannot be published: {check.ErrorText}");
			return new ValidatedGuideline(stored.Id, stored.ObjectKey, guideline, check);
		}
		catch
		{
			guideline.Dispose();
			throw;
		}
	}

	/// <summary>A tombstone for every classification of the guideline the topic has, and one for its header.</summary>
	private async Task AddDeletionAsync(Guid guidelineId, Batch batch, CancellationToken ct)
	{
		var classifications = await _publications.GetClassificationsAsync(guidelineId, ct);
		_progress.ChangesKnown(classifications.Count + 1);
		foreach (var identifier in classifications.Keys.Order(StringComparer.Ordinal))
			await batch.SendAsync(GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(guidelineId, identifier), null, () => { });
		await batch.SendAsync(GuidelineEventTypes.GuidelineDeleted, GuidelineEventKeys.Guideline(guidelineId), null, () => { });

		var count = classifications.Count;
		batch.AfterCommit(async () =>
		{
			await _publications.RemoveAllAsync(guidelineId, CancellationToken.None);
			_logger.LogInformation("Published the deletion of guideline {GuidelineId} with {Count} classifications.", guidelineId, count);
		});
	}

	private async Task AddContentAsync(
		GuidelineMetadata stored, GuidelinePublication? publication, ValidatedGuideline guideline, Batch batch, CancellationToken ct)
	{
		var stopwatch = Stopwatch.StartNew();
		var id = stored.Id;
		var name = stored.Name;
		var objectKey = stored.ObjectKey;
		var current = guideline.Check.ClassificationHashes;
		var published = await _publications.GetClassificationsAsync(id, ct);
		var classificationChanges = current.Count(c => !published.TryGetValue(c.Key, out var previous) || previous.Hash != c.Value)
			+ published.Keys.Count(identifier => !current.ContainsKey(identifier));

		var version = publication?.Version ?? 0;
		var changed = publication is null || classificationChanges > 0
			|| GuidelineEventMapper.Encode(guideline.Content.MapHeader(id, name, version)).Hash != publication.HeaderHash;
		if (!changed)
		{
			var unchanged = publication!;
			batch.AfterCommit(() => unchanged.Completed(objectKey));
			_logger.LogInformation("Guideline {GuidelineId} ({Name}) is unchanged on the topic.", id, name);
			return;
		}
		version++;

		var header = GuidelineEventMapper.Encode(guideline.Content.MapHeader(id, name, version));
		var headerHash = header.Hash;
		var state = publication ?? new GuidelinePublication(id);
		_progress.ChangesKnown(1 + classificationChanges);

		// The header first: a reader that applies the messages as they come knows the guideline
		// before its classifications.
		await batch.SendAsync(GuidelineEventTypes.GuidelineUpserted, GuidelineEventKeys.Guideline(id), header.Body, () =>
		{
			if (publication is null)
				_publications.Add(state);
			state.HeaderPublished(headerHash, version);
		});

		var upserted = 0;
		foreach (var classification in guideline.Content.MapClassifications(id))
		{
			var identifier = classification.Classification.Identifier!;
			var hash = current[identifier];
			guideline.Check.ClassificationProperties.TryGetValue(identifier, out var properties);
			published.TryGetValue(identifier, out var previous);
			if (previous?.Hash == hash)
				continue;

			var body = GuidelineEventJson.SerializeToUtf8Bytes(classification);
			await batch.SendAsync(GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(id, identifier), body, () =>
			{
				if (previous is null)
					_publications.Add(new ClassificationPublication(id, identifier, hash, properties));
				else
					previous.Published(hash, properties);
			});
			upserted++;
		}

		var deleted = 0;
		foreach (var (identifier, previous) in published)
		{
			if (current.ContainsKey(identifier))
				continue;

			await batch.SendAsync(GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(id, identifier), null,
				() => _publications.Remove(previous));
			deleted++;
		}

		var unchangedCount = current.Count - upserted;
		var seconds = stopwatch.Elapsed.TotalSeconds;
		batch.AfterCommit(() =>
		{
			state.Completed(objectKey);
			_logger.LogInformation(
				"Published version {Version} of guideline {GuidelineId} ({Name}): {Upserted} classifications upserted, " +
				"{Deleted} deleted, {Unchanged} unchanged, sent in {Seconds:F1} s.",
				version, id, name, upserted, deleted, unchangedCount, seconds);
		});
	}

	/// <summary>
	/// Records what a committed batch changes and saves it, with the end of the topic from the offsets:
	/// the last one acknowledged + 2, behind the commit marker (<see cref="TopicPosition.Committed"/>).
	/// </summary>
	private async Task RecordAsync(Batch batch)
	{
		await batch.RecordAsync();
		await _publications.SaveChangesAsync(CancellationToken.None);
	}

	/// <summary>Records an acknowledged event in the position.</summary>
	/// <exception cref="TopicDivergedException">Its offset is not the next one.</exception>
	private static void Advance(TopicPosition position, DeliveredPosition delivered)
	{
		if (!position.TryAdvance(delivered.Offset))
			throw new TopicDivergedException(
				$"the broker acknowledged offset {delivered.Offset} where {position.NextOffset} was next: the topic lost messages or got others meanwhile");
	}

	/// <summary>
	/// The messages of one transaction, begun with the first of them: sent with a bound on what is in
	/// flight, recorded in the order sent once the transaction is committed, followed by the steps
	/// after the commit. Without a message no transaction is begun, and only those steps are recorded.
	/// </summary>
	private sealed class Batch(GuidelinePublisher publisher, TopicPosition position, CancellationToken ct)
	{
		// Sent, not yet acknowledged; then acknowledged, recorded once the transaction is committed.
		private readonly Queue<(Task<DeliveredPosition> Delivery, int Size, Action Record)> _inFlight = new();
		private readonly List<Action> _acknowledged = [];
		private readonly List<Func<Task>> _afterCommit = [];
		private long _inFlightBytes;
		private bool _open;
		// Whether a send failed or was acknowledged at another offset than the next.
		private bool _endUnknown;

		public TopicPosition Position => position;

		/// <summary>The messages sent.</summary>
		public int Messages { get; private set; }

		/// <summary>Whether a transaction was committed.</summary>
		public bool Committed { get; private set; }

		public void AfterCommit(Action step) => _afterCommit.Add(() =>
		{
			step();
			return Task.CompletedTask;
		});

		public void AfterCommit(Func<Task> step) => _afterCommit.Add(step);

		public async Task SendAsync(string eventType, string key, byte[]? body, Action record)
		{
			if (!_open)
				await BeginAsync();
			var size = body?.Length ?? 0;
			while (_inFlight.Count >= MaxInFlightMessages || (_inFlight.Count > 0 && _inFlightBytes + size > MaxInFlightBytes))
				await RecordOldestAsync();
			var headers = GuidelineEventHeaders.Create(eventType, publisher._source, DateTimeOffset.UtcNow, tombstone: body is null);
			_inFlight.Enqueue((publisher._producer.ProduceAsync(GuidelineTopics.Guidelines, key, body, headers, ct), size, record));
			_inFlightBytes += size;
			Messages++;
		}

		/// <summary>Waits until every message sent is acknowledged.</summary>
		public async Task DrainAsync()
		{
			while (_inFlight.Count > 0)
				await RecordOldestAsync();
		}

		/// <summary>Commits the transaction, if one was begun, once everything is acknowledged.</summary>
		public async Task CommitAsync()
		{
			if (!_open)
				return;
			await DrainAsync();
			try
			{
				await publisher._producer.CommitTransactionAsync(ct);
			}
			catch (TransactionOutcomeUnknownException)
			{
				// The producer is gone with the transaction; there is nothing left to abort.
				_open = false;
				_endUnknown = true;
				publisher._progress.BatchEnded();
				throw;
			}
			_open = false;
			Committed = true;
			publisher._progress.BatchEnded();
			position.Committed();
		}

		/// <summary>After the commit: what the messages change, in the order sent, then the steps after the commit.</summary>
		public async Task RecordAsync()
		{
			foreach (var record in _acknowledged)
				record();
			foreach (var step in _afterCommit)
				await step();
		}

		/// <summary>Aborts the open transaction, if any, once nothing is in flight any more; nothing is recorded.</summary>
		/// <returns>
		/// Whether the position is where the topic ends after the abort: every message sent was
		/// acknowledged at the next offset, and the abort marker follows them.
		/// </returns>
		public async Task<bool> AbortAsync()
		{
			if (!_open)
				return !_endUnknown;
			await Task.WhenAll(_inFlight.Select(f => (Task)f.Delivery)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
			_open = false;
			while (_inFlight.Count > 0 && !_endUnknown)
			{
				var delivery = _inFlight.Dequeue().Delivery;
				_endUnknown = !delivery.IsCompletedSuccessfully || !position.TryAdvance(delivery.Result.Offset);
			}
			try
			{
				await publisher._producer.AbortTransactionAsync();
			}
			finally
			{
				publisher._progress.BatchEnded();
			}
			if (_endUnknown)
				return false;
			// The abort marker, on the partition the messages added to the transaction.
			if (Messages > 0)
				position.Committed();
			return true;
		}

		private async Task BeginAsync()
		{
			publisher._progress.BatchStarted();
			try
			{
				await publisher._producer.BeginTransactionAsync(ct);
			}
			catch
			{
				publisher._progress.BatchEnded();
				throw;
			}
			_open = true;
		}

		private async Task RecordOldestAsync()
		{
			var (delivery, size, record) = _inFlight.Dequeue();
			_inFlightBytes -= size;
			_endUnknown = true;
			Advance(position, await delivery);
			_endUnknown = false;
			_acknowledged.Add(record);
			publisher._progress.Sent();
		}
	}
}

/// <summary>What <see cref="GuidelinePublisher.RepublishAsync"/> did.</summary>
/// <param name="Parsed">Whether a guideline was read.</param>
/// <param name="LeftOut">The guidelines left out because their file is missing, cannot be read or fails the check, with the error.</param>
public sealed record RepublishResult(bool Parsed, IReadOnlyList<(Guid GuidelineId, Exception Error)> LeftOut);

/// <summary>
/// The topic does not continue where the <see cref="TopicPosition"/> says; the publication cycle reads
/// it back.
/// </summary>
/// <param name="reason">What disagrees.</param>
public sealed class TopicDivergedException(string reason) : Exception(reason);
