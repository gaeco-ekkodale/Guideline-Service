// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Infrastructure;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Gaeco.Guideline.Api.Repositories;

/// <summary>
/// Implements <see cref="IGuidelinePublicationRepository"/> on the guideline database.
/// </summary>
public class GuidelinePublicationRepository : IGuidelinePublicationRepository
{
	/// <summary>The key of the PostgreSQL advisory lock of the publication ("GLPUBLSH").</summary>
	internal const long PublishingLockKey = 0x474C_5055_424C_5348;

	private readonly GuidelineDbContext _context;

	/// <summary>
	/// Initializes a new instance of the <see cref="GuidelinePublicationRepository"/> class.
	/// </summary>
	/// <param name="context">The database context.</param>
	public GuidelinePublicationRepository(GuidelineDbContext context)
	{
		_context = context;
	}

	/// <inheritdoc />
	/// <remarks>
	/// A session-level PostgreSQL advisory lock on a connection kept open until the result is
	/// disposed. The lock is held across several transactions; if the connection breaks, PostgreSQL
	/// releases it, and the next command of the holder fails.
	/// </remarks>
	public async Task<IAsyncDisposable?> TryLockPublishingAsync(CancellationToken ct = default)
	{
		await _context.Database.OpenConnectionAsync(ct);
		try
		{
			if (await _context.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({PublishingLockKey}) AS \"Value\"").SingleAsync(ct))
				return new PublishingLock(_context);
		}
		catch
		{
			await _context.Database.CloseConnectionAsync();
			throw;
		}
		await _context.Database.CloseConnectionAsync();
		return null;
	}

	/// <inheritdoc />
	public async Task<List<Guid>> GetPendingGuidelineIdsAsync(CancellationToken ct = default)
	{
		// The publication row alone tells: the publisher saves it with the header, and the read back
		// creates one for every guideline on the topic.
		var deleted = await _context.GuidelinePublications
			.Select(p => p.GuidelineId)
			.Where(id => !_context.Guidelines.Any(g => g.Id == id))
			.ToListAsync(ct);

		var behind = await _context.Guidelines
			.Where(g => !_context.GuidelinePublications.Any(p => p.GuidelineId == g.Id && p.PublishedObjectKey == g.ObjectKey))
			.OrderBy(g => g.UpdatedAt)
			.Select(g => g.Id)
			.ToListAsync(ct);

		return [.. deleted, .. behind];
	}

	/// <inheritdoc />
	public Task<List<Guid>> GetUncountedGuidelineIdsAsync(CancellationToken ct = default) =>
		_context.Guidelines
			.Where(g => g.ClassificationCount == null)
			.OrderBy(g => g.UpdatedAt)
			.Select(g => g.Id)
			.ToListAsync(ct);

	/// <inheritdoc />
	public Task<GuidelinePublication?> GetAsync(Guid guidelineId, CancellationToken ct = default) =>
		_context.GuidelinePublications.FirstOrDefaultAsync(p => p.GuidelineId == guidelineId, ct);

	/// <inheritdoc />
	public Task<Dictionary<string, ClassificationPublication>> GetClassificationsAsync(Guid guidelineId, CancellationToken ct = default) =>
		_context.ClassificationPublications
			.Where(c => c.GuidelineId == guidelineId)
			.ToDictionaryAsync(c => c.ClassificationIdentifier, StringComparer.Ordinal, ct);

	/// <inheritdoc />
	public Task<List<string>> GetClassificationIdentifiersAsync(CancellationToken ct = default) =>
		_context.ClassificationPublications
			.AsNoTracking()
			.Select(c => c.ClassificationIdentifier)
			.Distinct()
			.OrderBy(identifier => identifier)
			.ToListAsync(ct);

	/// <inheritdoc />
	public Task<List<string>> GetSharedClassificationIdentifiersAsync(Guid guidelineId, CancellationToken ct = default) =>
		_context.ClassificationPublications
			.AsNoTracking()
			.Where(c => c.GuidelineId == guidelineId
				&& _context.ClassificationPublications.Any(other =>
					other.GuidelineId != guidelineId && other.ClassificationIdentifier == c.ClassificationIdentifier))
			.Select(c => c.ClassificationIdentifier)
			.OrderBy(identifier => identifier)
			.ToListAsync(ct);

	/// <inheritdoc />
	public Task<TopicPosition?> GetPositionAsync(string topic, CancellationToken ct = default) =>
		_context.TopicPositions.SingleOrDefaultAsync(p => p.Topic == topic, ct);

	/// <inheritdoc />
	public void Add(GuidelinePublication publication) => _context.GuidelinePublications.Add(publication);

	/// <inheritdoc />
	public void Add(ClassificationPublication classification) => _context.ClassificationPublications.Add(classification);

	/// <inheritdoc />
	public void Remove(ClassificationPublication classification) => _context.ClassificationPublications.Remove(classification);

	/// <inheritdoc />
	public async Task RemoveAllAsync(Guid guidelineId, CancellationToken ct = default)
	{
		_context.ClassificationPublications.RemoveRange(
			await _context.ClassificationPublications.Where(c => c.GuidelineId == guidelineId).ToListAsync(ct));
		if (await GetAsync(guidelineId, ct) is { } publication)
			_context.GuidelinePublications.Remove(publication);
	}

	/// <inheritdoc />
	public async Task ReadBackAsync(
		IReadOnlyCollection<GuidelinePublication> guidelines,
		IReadOnlyCollection<ClassificationPublication> classifications,
		string topic,
		string? topicId,
		long highWatermark,
		CancellationToken ct = default)
	{
		await using var transaction = await _context.Database.BeginTransactionAsync(ct);
		await _context.ClassificationPublications.ExecuteDeleteAsync(ct);
		await _context.GuidelinePublications.ExecuteDeleteAsync(ct);
		_context.ChangeTracker.Clear();

		_context.GuidelinePublications.AddRange(guidelines);
		_context.ClassificationPublications.AddRange(classifications);
		var position = await GetPositionAsync(topic, ct);
		if (position is null)
		{
			position = new TopicPosition(topic);
			_context.TopicPositions.Add(position);
		}
		position.ReadBack(topicId, highWatermark);
		await _context.SaveChangesAsync(ct);
		await transaction.CommitAsync(ct);
		_context.ChangeTracker.Clear();
	}

	/// <inheritdoc />
	public Task<int> SaveChangesAsync(CancellationToken ct = default) => _context.SaveChangesAsync(ct);

	/// <summary>Releases the advisory lock and closes the connection that holds it.</summary>
	private sealed class PublishingLock(GuidelineDbContext context) : IAsyncDisposable
	{
		public async ValueTask DisposeAsync()
		{
			try
			{
				await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({PublishingLockKey})");
			}
			finally
			{
				// Closing returns the connection to the pool; the session stays. If the unlock failed, a
				// broken connection has lost the lock already; a pooled one loses it with Npgsql's reset
				// (DISCARD ALL) when it is used next.
				await context.Database.CloseConnectionAsync();
			}
		}
	}
}
