// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Models;

namespace Gaeco.Guideline.Api.Repositories.Interfaces;

/// <summary>
/// Represents a repository for the publication state of guidelines on the Gaeco.Guideline.Contracts topic.
/// </summary>
/// <remarks>
/// Changes are staged on the underlying unit of work and only persisted when
/// <see cref="SaveChangesAsync"/> is called.
/// </remarks>
public interface IGuidelinePublicationRepository
{
	/// <summary>
	/// Takes the publishing lock, which only one publication cycle at a time, of any instance of the
	/// service, can hold; null if another one holds it. Disposing the result releases it.
	/// </summary>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<IAsyncDisposable?> TryLockPublishingAsync(CancellationToken ct = default);

	/// <summary>
	/// Returns the ids of the guidelines whose publication is behind: guidelines on the topic that
	/// are no longer stored first, then guidelines whose current file is not completely published,
	/// oldest change first.
	/// </summary>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<List<Guid>> GetPendingGuidelineIdsAsync(CancellationToken ct = default);

	/// <summary>The guidelines stored before their counts were kept, oldest first.</summary>
	/// <param name="ct">Cancellation token.</param>
	Task<List<Guid>> GetUncountedGuidelineIdsAsync(CancellationToken ct = default);

	/// <summary>Returns the publication state of a guideline, tracked, or <c>null</c> if the topic has none.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<GuidelinePublication?> GetAsync(Guid guidelineId, CancellationToken ct = default);

	/// <summary>Returns the published classifications of a guideline, tracked, by identifier.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<Dictionary<string, ClassificationPublication>> GetClassificationsAsync(Guid guidelineId, CancellationToken ct = default);

	/// <summary>Returns the identifiers of the classifications published of any guideline, distinct and sorted.</summary>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<List<string>> GetClassificationIdentifiersAsync(CancellationToken ct = default);

	/// <summary>
	/// The identifiers of the classifications published of the guideline that another guideline
	/// publishes as well, sorted.
	/// </summary>
	Task<List<string>> GetSharedClassificationIdentifiersAsync(Guid guidelineId, CancellationToken ct = default);

	/// <summary>Returns the record of <paramref name="topic"/>, tracked, or <c>null</c> if nothing is recorded of it.</summary>
	/// <param name="topic">The name of the topic.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<TopicPosition?> GetPositionAsync(string topic, CancellationToken ct = default);

	/// <summary>Stages a new publication state.</summary>
	void Add(GuidelinePublication publication);

	/// <summary>Stages a newly published classification.</summary>
	void Add(ClassificationPublication classification);

	/// <summary>Stages the removal of a published classification.</summary>
	void Remove(ClassificationPublication classification);

	/// <summary>Stages the removal of the complete publication state of a guideline.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task RemoveAllAsync(Guid guidelineId, CancellationToken ct = default);

	/// <summary>
	/// Replaces the whole publication state with what was read back from the topic, and records the
	/// topic's id and end, in one transaction. Every guideline is then published again: the state has
	/// no published file version.
	/// </summary>
	/// <param name="guidelines">The guidelines on the topic.</param>
	/// <param name="classifications">Their classifications on the topic.</param>
	/// <param name="topic">The name of the topic.</param>
	/// <param name="topicId">The id of the topic, or null if the broker has none.</param>
	/// <param name="highWatermark">The end of the topic as read back.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task ReadBackAsync(
		IReadOnlyCollection<GuidelinePublication> guidelines,
		IReadOnlyCollection<ClassificationPublication> classifications,
		string topic,
		string? topicId,
		long highWatermark,
		CancellationToken ct = default);

	/// <summary>Persists all staged changes to the database, in one transaction.</summary>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	Task<int> SaveChangesAsync(CancellationToken ct = default);
}
