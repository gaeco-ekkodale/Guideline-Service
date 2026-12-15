// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Contracts;

namespace Gaeco.Guideline.Projection;

/// <summary>
/// A service-specific reaction to projection changes, e.g. deleting access rights or instances of
/// a removed classification. Register implementations with
/// <see cref="GuidelineProjectionServiceCollectionExtensions.AddGuidelineProjectionHandler{THandler}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Called once per applied batch with what it changed: of each key only the last message of the batch
/// counts, compared with what was stored before it, so an unchanged upsert (the same projected
/// content) or a tombstone of a key not stored raises nothing, and a batch without changes raises no
/// call.
/// </para>
/// <para>
/// A batch may hold part of a publication: a poll can cut a Kafka transaction, e.g. the republish of
/// a restored GuidelineService. The changes are therefore facts about their own keys only. Answer a
/// question across keys (does another guideline still define the classification identifier, does any
/// classification still use a property) in <see cref="OnCaughtUpAsync"/>, against the projection,
/// and do anything destructive that follows from it there, not per batch.
/// </para>
/// <para>
/// A rebuild raises no call while it reads. At its end it reports, per header and classification, the
/// net change against the state before the rebuild, in id order, up to 1000 per call.
/// </para>
/// <para>
/// Handlers are scoped and run after the batch is saved, in its scope and transaction: queries through
/// the injected DbContext see the projection as the batch leaves it, and what a handler changes
/// through it is saved after the last handler and commits with the batch and its read position, or
/// not at all. A handler that throws rolls the batch back; the reader restarts and applies it again.
/// Side effects outside the database (a graph database, HTTP calls, another Kafka topic) can
/// therefore happen again and have to be idempotent.
/// </para>
/// </remarks>
public interface IGuidelineProjectionHandler
{
    /// <summary>A batch changed the projection.</summary>
    /// <param name="changes">What changed, each list in message order; the order between the lists is not kept.</param>
    /// <param name="cancellationToken">Cancelled on shutdown.</param>
    Task OnBatchAppliedAsync(GuidelineChanges changes, CancellationToken cancellationToken);

    /// <summary>
    /// The reader is at the end of the topic: the projection holds every publication the topic shows
    /// a reader, none of them in part. The place for questions across keys and for what follows from
    /// them.
    /// </summary>
    /// <remarks>
    /// Called each time the reader reaches the end, also after a start and at the end of a rebuild, so
    /// more than once for the same state. Runs after the last batch is saved, in a scope and
    /// transaction of its own; what a handler changes through the DbContext is saved after the last
    /// handler. A handler that throws restarts the reader, which calls again.
    /// </remarks>
    /// <param name="topic">The topic the reader is at the end of.</param>
    /// <param name="cancellationToken">Cancelled on shutdown.</param>
    Task OnCaughtUpAsync(string topic, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>What one batch changed. Passed to <see cref="IGuidelineProjectionHandler.OnBatchAppliedAsync"/>.</summary>
public sealed record GuidelineChanges
{
    /// <summary>The guideline headers created or changed.</summary>
    public IReadOnlyList<GuidelineUpsertedChange> UpsertedGuidelines { get; init; } = [];

    /// <summary>
    /// The guideline headers deleted: by a tombstone, or because a rebuild did not find them. Their
    /// classifications have tombstones of their own.
    /// </summary>
    public IReadOnlyList<GuidelineDeletedChange> DeletedGuidelines { get; init; } = [];

    /// <summary>
    /// The classifications created or replaced. A classification may arrive before its guideline's
    /// header.
    /// </summary>
    public IReadOnlyList<ClassificationUpsertedChange> UpsertedClassifications { get; init; } = [];

    /// <summary>
    /// The classifications that left the projection: deleted by a tombstone, upserted as
    /// referenced-only, or not found by a rebuild (see <see cref="ClassificationDeletedChange.Reason"/>).
    /// </summary>
    public IReadOnlyList<ClassificationDeletedChange> DeletedClassifications { get; init; } = [];

    internal bool IsEmpty =>
        UpsertedGuidelines.Count == 0 && DeletedGuidelines.Count == 0
        && UpsertedClassifications.Count == 0 && DeletedClassifications.Count == 0;
}

/// <summary>A guideline header was created or changed.</summary>
public sealed record GuidelineUpsertedChange
{
    /// <summary>The GuidelineService id of the guideline.</summary>
    public required Guid GuidelineId { get; init; }

    /// <summary>The display name as projected.</summary>
    public required string Name { get; init; }

    /// <summary>True when the projection held no header for the guideline before.</summary>
    public bool IsNew { get; init; }

    /// <summary>The display name the projection held before, or null when <see cref="IsNew"/>.</summary>
    public string? PreviousName { get; init; }

    /// <summary>The <see cref="GuidelineUpserted.Version"/> of the header.</summary>
    public long Version { get; init; }

    /// <summary>
    /// The header in the form of the event: in a batch, the header of the message; at the end of a
    /// rebuild, the header as stored.
    /// </summary>
    public required GuidelineUpserted Guideline { get; init; }
}

/// <summary>A classification was created or replaced.</summary>
/// <remarks>
/// Property identifiers here are the identifiers of the assigned properties
/// (<c>ClassificationPropertyContent.Property.Identifier</c>), the key a value is stored under,
/// not the classification property identifiers.
/// </remarks>
public sealed record ClassificationUpsertedChange
{
    /// <summary>The GuidelineService id of the guideline.</summary>
    public required Guid GuidelineId { get; init; }

    /// <summary>The identifier of the classification.</summary>
    public required string ClassificationIdentifier { get; init; }

    /// <summary>True when the projection did not hold the classification.</summary>
    public bool IsNew { get; init; }

    /// <summary>
    /// The classification in the form of the event: in a batch, the content of the message, with the
    /// definitions it carries; at the end of a rebuild, the content as stored. A definition shared by
    /// several classifications is stored once, the last copy read winning, so the stored one may differ
    /// from the copy of a message; read it through <see cref="IGuidelineCatalog"/> where that matters.
    /// </summary>
    public required ClassificationContent Classification { get; init; }

    /// <summary>
    /// The property identifiers the projected classification used that it no longer uses, ordinally
    /// sorted. Another guideline may still use them for the same identifier; ask in
    /// <see cref="IGuidelineProjectionHandler.OnCaughtUpAsync"/>.
    /// </summary>
    public IReadOnlyList<string> RemovedPropertyIdentifiers { get; init; } = [];
}

/// <summary>Why a classification left the projection.</summary>
public enum ClassificationRemovalReason
{
    /// <summary>A <see cref="ClassificationDeleted"/> tombstone, or not found by a rebuild.</summary>
    Deleted,

    /// <summary>
    /// A <see cref="ClassificationUpserted"/> with <see cref="ClassificationContent.ReferencedOnly"/>:
    /// the guideline does not list it in its domain, and the projection holds only classifications it
    /// lists.
    /// </summary>
    ReferencedOnly,
}

/// <summary>A classification left the projection.</summary>
public sealed record ClassificationDeletedChange
{
    /// <summary>The GuidelineService id of the guideline.</summary>
    public required Guid GuidelineId { get; init; }

    /// <summary>The identifier of the classification.</summary>
    public required string ClassificationIdentifier { get; init; }

    /// <summary>Why it was removed; the end of a rebuild reports <see cref="ClassificationRemovalReason.Deleted"/>.</summary>
    public ClassificationRemovalReason Reason { get; init; }

    /// <summary>
    /// The property identifiers the removed classification used, ordinally sorted. Whether another
    /// guideline still defines the identifier or uses a property is a question across keys: ask in
    /// <see cref="IGuidelineProjectionHandler.OnCaughtUpAsync"/>.
    /// </summary>
    public IReadOnlyList<string> RemovedPropertyIdentifiers { get; init; } = [];
}

/// <summary>The header of a guideline was deleted.</summary>
public sealed record GuidelineDeletedChange
{
    /// <summary>The GuidelineService id of the guideline.</summary>
    public required Guid GuidelineId { get; init; }

    /// <summary>The display name the projection held.</summary>
    public required string Name { get; init; }
}
