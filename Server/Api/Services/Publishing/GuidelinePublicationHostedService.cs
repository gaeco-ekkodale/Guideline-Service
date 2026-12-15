// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Runtime;
using System.Threading.Channels;
using Gaeco.Guideline.Contracts;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Repositories.Interfaces;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// Wakes the publication up after a guideline was stored or deleted, so its events go out right
/// away instead of at the next periodic check.
/// </summary>
public sealed class GuidelinePublicationSignal
{
	// One pending wake-up is enough: the publication handles everything that is behind.
	private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
		new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

	/// <summary>Requests a publication cycle.</summary>
	public void Notify() => _channel.Writer.TryWrite(true);

	/// <summary>Waits for a request or until <paramref name="timeout"/> has passed.</summary>
	/// <param name="timeout">The longest time to wait.</param>
	/// <param name="ct">A cancellation token to stop waiting.</param>
	public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(timeout);
		try
		{
			await _channel.Reader.ReadAsync(cts.Token);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			// The timeout passed: time for the periodic check.
		}
	}
}

/// <summary>
/// Publishes the stored guidelines on the Gaeco.Guideline.Contracts topic, one guideline per transaction: right
/// after an upload or delete (<see cref="GuidelinePublicationSignal"/>) and every
/// <see cref="Interval"/> for anything still behind.
/// </summary>
/// <remarks>
/// <para>
/// The transactional producer is initialized first, before and without the publishing lock, which
/// aborts a transaction a crashed instance left open; until then, <c>read_committed</c> readers
/// cannot read past it. If that fails, the first cycle initializes it.
/// </para>
/// <para>
/// A cycle (<see cref="RunCycleAsync"/>) holds the publishing lock, so only one instance of the
/// service writes the topic at a time; the others try again after <see cref="LockedRetryDelay"/>.
/// The first cycle of an instance checks the topic before it publishes: it creates the topic if it
/// is missing, sets its settings back if they drifted, and compares the topic (id, end) with the
/// <see cref="Models.TopicPosition"/>. If they disagree, or nothing is recorded yet,
/// <see cref="GuidelineTopicReconciler"/> reads the topic back, which makes every guideline due
/// again. Later cycles do not check: the offsets of the messages sent show a topic that changed
/// (<see cref="TopicDivergedException"/>), which reads it back in the same cycle, and a cycle with
/// nothing to send makes no broker call. The cycle after a failed one checks again, as does any
/// cycle while nothing is recorded; a guideline whose file cannot be read or fails the check is no
/// failure of the topic. A transaction whose outcome the producer cannot tell
/// (<see cref="TransactionOutcomeUnknownException"/>) ends the cycle as failed, so the next one checks
/// the topic and reads it back if the transaction is on it, or its abort marker. After a failed cycle
/// the next one waits the same growing delay as a failed guideline.
/// </para>
/// <para>
/// After a read back (<see cref="Models.TopicPosition.RepublishDue"/>) everything that is behind goes
/// out in one transaction (<see cref="GuidelinePublisher.RepublishAsync"/>), and nothing else until it
/// is committed. A republish that failed is aborted and tried again with the same backoff as a
/// guideline; a guideline whose file is missing, cannot be read or fails the check is left out of it
/// and takes its own backoff.
/// </para>
/// <para>
/// A guideline handed over by its upload (<see cref="GuidelineParseGate"/>) is published first. A
/// hand-over the cycle did not take, e.g. of a guideline waiting out its backoff, is discarded at
/// the end of the cycle, as it keeps the gate closed for every upload.
/// </para>
/// </remarks>
public class GuidelinePublicationHostedService : BackgroundService
{
	/// <summary>The time between two checks for guidelines that are behind.</summary>
	public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

	/// <summary>The wait before trying again while another instance publishes.</summary>
	public static readonly TimeSpan LockedRetryDelay = TimeSpan.FromSeconds(1);

	/// <summary>The read backs one cycle does at most when the topic keeps changing under it.</summary>
	private const int MaxReconcilesPerCycle = 3;

	private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);

	private readonly IServiceScopeFactory _scopeFactory;
	private readonly IKafkaProducer _producer;
	private readonly GuidelinePublicationSignal _signal;
	private readonly GuidelineParseGate _parseGate;
	private readonly GuidelinePublicationProgress _progress;
	private readonly ILogger<GuidelinePublicationHostedService> _logger;

	// A guideline that failed is retried with a growing delay, so a broken file or a broker outage
	// does not parse the same large guideline every 30 seconds.
	private readonly Dictionary<Guid, (int Failures, DateTimeOffset NextAttempt)> _failures = [];

	// The republish after a read back that failed, retried with the same backoff.
	private (int Failures, DateTimeOffset NextAttempt) _republishFailure;

	// Whether a cycle may have held a guideline read or read the topic back, whose memory is to be handed back.
	private bool _parsed;

	// Whether the topic was checked since the start and no cycle failed since.
	private bool _topicChecked;

	// Whether a publication of the running cycle failed for another reason than its file.
	private bool _publicationFailed;

	// The cycles that failed in a row.
	private int _failedCycles;

	/// <summary>
	/// Initializes a new instance of the <see cref="GuidelinePublicationHostedService"/> class.
	/// </summary>
	/// <param name="scopeFactory">The factory for creating service scopes.</param>
	/// <param name="producer">The transactional producer, initialized at start.</param>
	/// <param name="signal">The signal raised after an upload or delete.</param>
	/// <param name="parseGate">The gate that holds the guideline handed over by an upload.</param>
	/// <param name="progress">Tracks the publication for the progress hub.</param>
	/// <param name="logger">The logger.</param>
	public GuidelinePublicationHostedService(
		IServiceScopeFactory scopeFactory,
		IKafkaProducer producer,
		GuidelinePublicationSignal signal,
		GuidelineParseGate parseGate,
		GuidelinePublicationProgress progress,
		ILogger<GuidelinePublicationHostedService> logger)
	{
		_scopeFactory = scopeFactory;
		_producer = producer;
		_signal = signal;
		_parseGate = parseGate;
		_progress = progress;
		_logger = logger;
	}

	/// <inheritdoc />
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		_logger.LogInformation("Guideline publication started");
		await InitializeProducerAsync(stoppingToken);
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				if (!await RunCycleAsync(stoppingToken))
				{
					await Task.Delay(LockedRetryDelay, stoppingToken);
					continue;
				}
				_failedCycles = 0;
				if (_parsed)
				{
					_parsed = false;
					// Continue on a fresh stack: until this frame returns, it still roots the guideline
					// of the finished cycle (its index, about 20 MB for IFC; a guideline only
					// Guideline.Model reads is held whole, about 500 MB for IFC).
					await Task.Yield();
					ReturnMemory();
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex)
			{
				_failedCycles++;
				_logger.LogError(ex, "Guideline publication cycle failed ({Failures}x), next cycle in {Delay}.",
					_failedCycles, Backoff(_failedCycles));
			}

			if (_failedCycles > 0)
				await Task.Delay(Backoff(_failedCycles), stoppingToken);
			else
				await _signal.WaitAsync(Interval, stoppingToken);
		}
		_logger.LogInformation("Guideline publication stopped");
	}

	/// <summary>Initializes the producer; on failure, the first cycle that sends tries again.</summary>
	/// <param name="ct">A cancellation token to stop waiting.</param>
	private async Task InitializeProducerAsync(CancellationToken ct)
	{
		try
		{
			await _producer.InitializeAsync(ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			_logger.LogWarning(ex, "Initializing the transactional producer failed; the first cycle that sends tries again.");
		}
	}

	/// <summary>
	/// One cycle: under the publishing lock, checks the topic at start or after a failed cycle, reads
	/// it back if needed and publishes every guideline that is behind.
	/// </summary>
	/// <param name="ct">A cancellation token to stop the cycle.</param>
	/// <returns>False, with nothing done, if another instance holds the publishing lock.</returns>
	public async Task<bool> RunCycleAsync(CancellationToken ct)
	{
		await using var scope = _scopeFactory.CreateAsyncScope();
		var publications = scope.ServiceProvider.GetRequiredService<IGuidelinePublicationRepository>();
		await using var publishingLock = await publications.TryLockPublishingAsync(ct);
		if (publishingLock is null)
		{
			_logger.LogDebug("Another instance is publishing; skipping this cycle.");
			return false;
		}

		var topics = scope.ServiceProvider.GetRequiredService<ITopicAdmin>();
		var position = await publications.GetPositionAsync(GuidelineTopics.Guidelines, ct);
		var firstReadBack = position is null;
		TopicState? topic = null;
		string? reason = null;
		if (!_topicChecked || position is null)
		{
			// Once the producer is initialized, the commit marker of its last transaction is written.
			await _producer.InitializeAsync(ct);
			topic = await topics.EnsureTopicAsync(GuidelineTopics.Guidelines, ct);
			reason = position is null ? "nothing is recorded of it yet" : position.Disagreement(topic.TopicId, topic.HighWatermark);
		}
		// Set again once the cycle went through.
		_topicChecked = false;
		_publicationFailed = false;

		for (var reconciles = 0; ; )
		{
			if (reason is not null)
			{
				if (++reconciles > MaxReconcilesPerCycle)
					throw new InvalidOperationException($"Topic {GuidelineTopics.Guidelines} keeps changing while it is written: {reason}.");
				await scope.ServiceProvider.GetRequiredService<GuidelineTopicReconciler>().ReconcileAsync(topic!, reason, firstReadBack, ct);
				firstReadBack = false;
				// Reading the topic back went through every body on it.
				_parsed = true;
				// Everything is due again; a guideline waiting out its backoff would only be later.
				_failures.Clear();
			}

			try
			{
				_parsed |= await PublishPendingAsync(ct);
				_topicChecked = !_publicationFailed;
				return true;
			}
			catch (TopicDivergedException ex)
			{
				// The transaction was aborted and nothing of it recorded.
				_parsed = true;
				reason = ex.Message;
				topic = await topics.EnsureTopicAsync(GuidelineTopics.Guidelines, ct);
			}
		}
	}

	/// <summary>Publishes every guideline that is behind; returns whether a parsed guideline may have been held.</summary>
	private async Task<bool> PublishPendingAsync(CancellationToken ct)
	{
		// Read before the pending ids: the upload commits before it hands over, so its guideline is
		// among them.
		var handedOver = _parseGate.HandedOver;
		var parsed = false;
		try
		{
			List<Guid> pending;
			List<Guid> uncounted;
			bool republish;
			using (var scope = _scopeFactory.CreateScope())
			{
				var publications = scope.ServiceProvider.GetRequiredService<IGuidelinePublicationRepository>();
				pending = await publications.GetPendingGuidelineIdsAsync(ct);
				uncounted = await publications.GetUncountedGuidelineIdsAsync(ct);
				republish = (await publications.GetPositionAsync(GuidelineTopics.Guidelines, ct))?.RepublishDue == true;
			}
			if (handedOver is { } first && pending.Remove(first.GuidelineId))
				pending.Insert(0, first.GuidelineId);

			_progress.CycleStarted(pending.Count);
			if (republish)
			{
				var (done, republishParsed) = await RepublishAsync(pending, ct);
				parsed |= republishParsed;
				if (!done)
					return parsed;
			}
			else
			{
				foreach (var guidelineId in pending)
					parsed |= await PublishAsync(guidelineId, ct);
			}
			// Guidelines stored before their counts were kept are read once more to count them; that
			// publishes nothing, so it is not part of the progress.
			foreach (var guidelineId in uncounted.Except(pending))
				parsed |= await PublishAsync(guidelineId, ct);
		}
		finally
		{
			_progress.CycleCompleted();
			if (handedOver is { } untaken)
				parsed |= _parseGate.Discard(untaken.GuidelineId, untaken.ObjectKey);
		}
		return parsed;
	}

	/// <summary>
	/// Publishes every guideline that is behind in one transaction, unless the republish waits out a
	/// backoff; returns whether it was committed and whether a parsed guideline may have been held.
	/// </summary>
	private async Task<(bool Done, bool Parsed)> RepublishAsync(List<Guid> pending, CancellationToken ct)
	{
		var failure = _republishFailure;
		if (failure.Failures > 0 && failure.NextAttempt > DateTimeOffset.UtcNow)
		{
			foreach (var guidelineId in pending)
				_progress.Skipped(guidelineId);
			return (false, false);
		}

		try
		{
			// One scope for the whole republish: its change tracker holds the publication state to
			// record until the commit.
			using var scope = _scopeFactory.CreateScope();
			var result = await scope.ServiceProvider.GetRequiredService<GuidelinePublisher>().RepublishAsync(pending, ct);
			_republishFailure = default;
			foreach (var (guidelineId, error) in result.LeftOut)
			{
				var (failures, delay) = RecordFailure(guidelineId);
				_logger.LogError(error, "Guideline {GuidelineId} was left out of the republish ({Failures}x), next attempt in {Delay}.",
					guidelineId, failures, delay);
			}
			return (true, result.Parsed);
		}
		catch (TransactionOutcomeUnknownException)
		{
			_progress.Failed();
			throw;
		}
		catch (Exception ex) when (ex is not TopicDivergedException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
		{
			_progress.Failed();
			_publicationFailed = true;
			var failures = failure.Failures + 1;
			var delay = Backoff(failures);
			_republishFailure = (failures, DateTimeOffset.UtcNow + delay);
			_logger.LogError(ex, "Publishing {Count} guidelines again in one transaction failed ({Failures}x), next attempt in {Delay}.",
				pending.Count, failures, delay);
			// The republish may have failed with a parsed guideline in memory.
			return (false, true);
		}
	}

	/// <summary>Publishes one guideline unless it waits out a backoff; returns whether a parsed guideline may have been held.</summary>
	private async Task<bool> PublishAsync(Guid guidelineId, CancellationToken ct)
	{
		if (_failures.TryGetValue(guidelineId, out var failure) && failure.NextAttempt > DateTimeOffset.UtcNow)
		{
			_progress.Skipped(guidelineId);
			return false;
		}

		_progress.Started(guidelineId);
		try
		{
			// A fresh scope per guideline: the change tracker never outlives one guideline.
			using var scope = _scopeFactory.CreateScope();
			var parsed = await scope.ServiceProvider.GetRequiredService<GuidelinePublisher>().PublishAsync(guidelineId, ct);
			_failures.Remove(guidelineId);
			_progress.Succeeded();
			return parsed;
		}
		catch (TransactionOutcomeUnknownException)
		{
			_progress.Failed();
			throw;
		}
		catch (Exception ex) when (ex is not TopicDivergedException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
		{
			_progress.Failed();
			_publicationFailed |= ex is not (InvalidDataException or FileNotFoundException);
			var (failures, delay) = RecordFailure(guidelineId);
			_logger.LogError(ex, "Publishing guideline {GuidelineId} failed ({Failures}x), next attempt in {Delay}.",
				guidelineId, failures, delay);
			// The publication may have failed with a parsed guideline in memory.
			return true;
		}
	}

	/// <summary>Lets a guideline that failed wait out a backoff that grows with every failure.</summary>
	private (int Failures, TimeSpan Delay) RecordFailure(Guid guidelineId)
	{
		var failures = (_failures.TryGetValue(guidelineId, out var failure) ? failure.Failures : 0) + 1;
		var delay = Backoff(failures);
		_failures[guidelineId] = (failures, DateTimeOffset.UtcNow + delay);
		return (failures, delay);
	}

	private static TimeSpan Backoff(int failures) =>
		TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, Interval.Ticks << Math.Min(failures - 1, 10)));

	/// <summary>
	/// Hands the memory of the guidelines read and the event bodies sent back to the operating
	/// system. The garbage collector would otherwise keep the heap at its peak until the next large
	/// allocation, which for a container means holding memory it no longer needs.
	/// </summary>
	private static void ReturnMemory()
	{
		// Objects with finalizers (streams, readers) keep what they reference alive for one more
		// collection, so let their finalizers run first.
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
		GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
	}
}
