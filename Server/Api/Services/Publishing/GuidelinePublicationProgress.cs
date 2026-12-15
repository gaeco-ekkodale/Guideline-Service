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

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// How far <see cref="GuidelinePublicationHostedService"/> got with the guidelines that are behind,
/// for the progress hub.
/// </summary>
/// <remarks>
/// <para>
/// A guideline counts as one pending event until <see cref="GuidelinePublisher"/> knows its
/// changes, so the progress does not look finished while a file is read or between two
/// guidelines. An event counts as sent once Kafka acknowledged it; the hashes of a batch are recorded
/// once its transaction is committed.
/// </para>
/// <para>
/// A guideline that failed or waits out its backoff stays pending with what it had left, and
/// <see cref="PublicationProgressDto.Retrying"/> is set, until a cycle publishes it.
/// </para>
/// </remarks>
public sealed class GuidelinePublicationProgress
{
	/// <summary>The stream in <see cref="PublicationProgressDto.Source"/>.</summary>
	public const string Source = "guidelines";

	private readonly Lock _lock = new();

	// Guidelines of the cycle not started yet, one event each.
	private long _waiting;
	// Events of the guideline being published that are not sent yet.
	private long _remaining;
	// Events of the guidelines of the cycle that failed or wait out their backoff.
	private long _behind;
	private long _sent;
	private Guid? _guidelineId;
	private bool _retrying;
	// Reading the topic back: the messages read and where the read stops.
	private bool _readingBack;
	private long _read;
	private long _end;
	// Whether a batch is being sent, and its events acknowledged so far.
	private bool _batchOpen;
	private long _batchEvents;

	/// <summary>
	/// Raised after <see cref="Current"/> changed, on the thread that changed it: a handler returns at
	/// once and does not throw.
	/// </summary>
	public event EventHandler? Changed;

	/// <summary>The current state.</summary>
	public PublicationProgressDto Current
	{
		get
		{
			lock (_lock)
				return _readingBack
					? new(Source, Math.Max(0, _end - _read), _read, null, _retrying, Rereading: true)
					: new(Source, Pending, _sent, _guidelineId?.ToString(), _retrying,
						BatchOpen: _batchOpen, BatchEvents: _batchEvents);
		}
	}

	private long Pending => _waiting + _remaining + _behind;

	/// <summary>The current state of every stream, as the progress hub sends it.</summary>
	public IReadOnlyList<PublicationProgressDto> Snapshot() => [Current];

	/// <summary>A publication cycle starts.</summary>
	/// <param name="guidelines">The number of guidelines that are behind.</param>
	public void CycleStarted(int guidelines)
	{
		lock (_lock)
		{
			// The count starts over once everything was published.
			if (Pending == 0 && guidelines > 0)
				_sent = 0;
			_waiting = guidelines;
			_remaining = 0;
			_behind = 0;
		}
		OnChanged();
	}

	/// <summary>A guideline is skipped as it waits out its backoff.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	public void Skipped(Guid guidelineId)
	{
		lock (_lock)
		{
			_waiting = Math.Max(0, _waiting - 1);
			_behind++;
			_guidelineId = guidelineId;
			_retrying = true;
		}
		OnChanged();
	}

	/// <summary>A guideline is being published; until its changes are known it counts as one event.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	public void Started(Guid guidelineId)
	{
		lock (_lock)
		{
			_waiting = Math.Max(0, _waiting - 1);
			_remaining = 1;
			_guidelineId = guidelineId;
			_retrying = _behind > 0;
		}
		OnChanged();
	}

	/// <summary>The changes of the guideline being published are known.</summary>
	/// <param name="events">The number of events to send for it.</param>
	public void ChangesKnown(int events)
	{
		lock (_lock)
			_remaining = events;
		OnChanged();
	}

	/// <summary>The events of the guideline being published go out as one batch.</summary>
	public void BatchStarted()
	{
		lock (_lock)
		{
			_batchOpen = true;
			_batchEvents = 0;
		}
		OnChanged();
	}

	/// <summary>The batch is committed, or aborted.</summary>
	public void BatchEnded()
	{
		lock (_lock)
		{
			_batchOpen = false;
			_batchEvents = 0;
		}
		OnChanged();
	}

	/// <summary>An event of the guideline being published was acknowledged.</summary>
	public void Sent()
	{
		lock (_lock)
		{
			_sent++;
			_remaining = Math.Max(0, _remaining - 1);
			if (_batchOpen)
				_batchEvents++;
		}
		OnChanged();
	}

	/// <summary>The topic is read back up to <paramref name="end"/>.</summary>
	/// <param name="end">The offset the read stops at.</param>
	public void ReadingBack(long end)
	{
		lock (_lock)
		{
			_readingBack = true;
			_read = 0;
			_end = end;
		}
		OnChanged();
	}

	/// <summary>The message at <paramref name="offset"/> was read back.</summary>
	/// <param name="offset">Its offset.</param>
	public void Read(long offset)
	{
		lock (_lock)
			_read = offset + 1;
		OnChanged();
	}

	/// <summary>Reading the topic back is over, done or failed.</summary>
	public void ReadBackEnded()
	{
		lock (_lock)
			_readingBack = false;
		OnChanged();
	}

	/// <summary>The guideline being published is up to date.</summary>
	public void Succeeded()
	{
		lock (_lock)
			_remaining = 0;
		OnChanged();
	}

	/// <summary>Publishing the guideline failed; what it had left stays pending.</summary>
	public void Failed()
	{
		lock (_lock)
		{
			_behind += Math.Max(1, _remaining);
			_remaining = 0;
			_retrying = true;
		}
		OnChanged();
	}

	/// <summary>The publication cycle is over.</summary>
	public void CycleCompleted()
	{
		lock (_lock)
		{
			_waiting = 0;
			_remaining = 0;
			_retrying = _behind > 0;
		}
		OnChanged();
	}

	private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
