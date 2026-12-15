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

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>A guideline file version read and checked on upload, ready to be published.</summary>
/// <param name="GuidelineId">The id of the guideline.</param>
/// <param name="ObjectKey">The object key of the file version.</param>
/// <param name="Content">The guideline read from the file; disposed with this instance.</param>
/// <param name="Check">The publication check of <paramref name="Content"/> under <paramref name="GuidelineId"/>.</param>
public sealed record ValidatedGuideline(
	Guid GuidelineId,
	string ObjectKey,
	ParsedGuideline Content,
	GuidelinePublicationCheck Check) : IDisposable
{
	/// <inheritdoc />
	public void Dispose() => Content.Dispose();
}

/// <summary>
/// Lets one guideline at a time be read in this process, and hands a guideline read on upload to
/// the publisher, so the publisher does not read and check it again.
/// </summary>
/// <remarks>
/// <para>
/// A guideline read holds a copy of its file on disk and its index in memory (about 20 MB for
/// IFC), or, for a file only Guideline.Model reads, the whole object graph (several times the file
/// size), so uploads and publications do not read side by side.
/// </para>
/// <para>
/// A handed-over guideline keeps the gate held until the publisher is done with it or it is
/// discarded; the next upload waits until then. A hand-over is refused while the publisher waits
/// for the gate, as nobody would take it then and the publisher would wait forever. An upload
/// waiting for the gate discards a hand-over older than <see cref="HandOverTimeout"/>, e.g. one
/// left while the publication is stuck on an unreachable broker; the publisher then reads the file.
/// Whoever drops a guideline disposes it: the gate a discarded hand-over, the lease the one it holds.
/// </para>
/// </remarks>
public sealed class GuidelineParseGate
{
	/// <summary>The default of <see cref="HandOverTimeout"/>.</summary>
	public static readonly TimeSpan DefaultHandOverTimeout = TimeSpan.FromSeconds(60);

	private readonly SemaphoreSlim _semaphore = new(1, 1);
	private readonly Lock _lock = new();
	private readonly ILogger<GuidelineParseGate>? _logger;
	private ValidatedGuideline? _handedOver;
	private long _handedOverAt;
	private int _publishersWaiting;

	/// <summary>Initializes a new instance of the <see cref="GuidelineParseGate"/> class.</summary>
	/// <param name="logger">The logger, for discarded hand-overs.</param>
	/// <param name="handOverTimeout">The <see cref="HandOverTimeout"/>; <see cref="DefaultHandOverTimeout"/> if <c>null</c>.</param>
	public GuidelineParseGate(ILogger<GuidelineParseGate>? logger = null, TimeSpan? handOverTimeout = null)
	{
		_logger = logger;
		HandOverTimeout = handOverTimeout ?? DefaultHandOverTimeout;
	}

	/// <summary>How long a hand-over may keep a waiting upload out before it is discarded.</summary>
	public TimeSpan HandOverTimeout { get; }

	/// <summary>
	/// The file version waiting for the publisher, or <c>null</c> if no guideline is handed over.
	/// </summary>
	public (Guid GuidelineId, string ObjectKey)? HandedOver
	{
		get
		{
			lock (_lock)
				return _handedOver is { } h ? (h.GuidelineId, h.ObjectKey) : null;
		}
	}

	/// <summary>
	/// Waits until no other guideline is held; dispose the result to let the next one in. Discards a
	/// hand-over once it is older than <see cref="HandOverTimeout"/>.
	/// </summary>
	/// <param name="ct">A cancellation token to stop waiting.</param>
	public async Task<Lease> EnterAsync(CancellationToken ct = default)
	{
		var wait = DiscardExpiredHandOver();
		while (!await _semaphore.WaitAsync(wait, ct))
			wait = DiscardExpiredHandOver();
		return new Lease(this, null);
	}

	/// <summary>
	/// For the publisher: takes over the handed-over guideline if it belongs to the given guideline
	/// (<see cref="Lease.HandedOver"/>); the caller checks that it is the current file version.
	/// Otherwise drops any hand-over and waits for the gate.
	/// </summary>
	/// <param name="guidelineId">The id of the guideline to publish.</param>
	/// <param name="ct">A cancellation token to stop waiting.</param>
	public async Task<Lease> EnterAsync(Guid guidelineId, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var handedOver = _handedOver;
			_handedOver = null;
			if (handedOver is not null)
			{
				// The hold of the hand-over passes to the new lease, or ends here.
				if (handedOver.GuidelineId == guidelineId)
					return new Lease(this, handedOver);
				handedOver.Dispose();
				_semaphore.Release();
			}
			_publishersWaiting++;
		}

		try
		{
			await _semaphore.WaitAsync(ct);
		}
		finally
		{
			lock (_lock)
				_publishersWaiting--;
		}
		return new Lease(this, null);
	}

	/// <summary>Drops the hand-over of the given file version, if it is still waiting.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="objectKey">The object key of the file version.</param>
	/// <returns><c>true</c> if a guideline was dropped.</returns>
	public bool Discard(Guid guidelineId, string objectKey)
	{
		lock (_lock)
		{
			if (_handedOver is null || _handedOver.GuidelineId != guidelineId || _handedOver.ObjectKey != objectKey)
				return false;
			_handedOver.Dispose();
			_handedOver = null;
			_semaphore.Release();
			return true;
		}
	}

	/// <summary>
	/// Discards the hand-over if it is older than <see cref="HandOverTimeout"/>; returns how long to
	/// wait before checking again.
	/// </summary>
	private TimeSpan DiscardExpiredHandOver()
	{
		ValidatedGuideline discarded;
		lock (_lock)
		{
			if (_handedOver is null)
				return HandOverTimeout;
			var left = HandOverTimeout - Stopwatch.GetElapsedTime(_handedOverAt);
			if (left > TimeSpan.Zero)
				return left;
			discarded = _handedOver;
			_handedOver = null;
			discarded.Dispose();
			_semaphore.Release();
		}
		_logger?.LogWarning(
			"The publication did not take guideline {GuidelineId} ({ObjectKey}) within {Timeout}; " +
			"discarded it so the waiting upload can go on. The publication reads the file instead.",
			discarded.GuidelineId, discarded.ObjectKey, HandOverTimeout);
		return HandOverTimeout;
	}

	/// <summary>The hold of the gate; disposing it lets the next guideline in.</summary>
	public sealed class Lease : IDisposable
	{
		private readonly GuidelineParseGate _gate;
		private int _released;

		internal Lease(GuidelineParseGate gate, ValidatedGuideline? handedOver)
		{
			_gate = gate;
			HandedOver = handedOver;
		}

		/// <summary>
		/// The guideline handed over by the upload, or <c>null</c> if the holder has to read the
		/// file itself. Disposed with the lease.
		/// </summary>
		public ValidatedGuideline? HandedOver { get; }

		/// <summary>
		/// Hands the guideline to the publisher. The gate stays held until the publisher is done with
		/// it; disposing this lease no longer releases it.
		/// </summary>
		/// <param name="guideline">The parsed and checked guideline.</param>
		/// <returns>
		/// <c>false</c> if the publisher is waiting for the gate; the lease then stays as it was.
		/// </returns>
		public bool HandOver(ValidatedGuideline guideline)
		{
			lock (_gate._lock)
			{
				ObjectDisposedException.ThrowIf(_released != 0, this);
				if (_gate._publishersWaiting > 0)
					return false;
				_released = 1;
				_gate._handedOver = guideline;
				_gate._handedOverAt = Stopwatch.GetTimestamp();
				return true;
			}
		}

		/// <inheritdoc />
		public void Dispose()
		{
			HandedOver?.Dispose();
			if (Interlocked.Exchange(ref _released, 1) == 0)
				_gate._semaphore.Release();
		}
	}
}
