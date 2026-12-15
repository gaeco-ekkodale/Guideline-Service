// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations.Schema;
using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Gaeco.Guideline.Contracts;
using static Gaeco.Guideline.Projection.Internal.ProjectionDb;
using static Gaeco.Guideline.Projection.GuidelineProjectionModelBuilderExtensions;

namespace Gaeco.Guideline.Projection.Internal;

/// <summary>
/// A decoded message: a guideline event and, for an upsert the projection stores, the hash of its
/// projected content.
/// </summary>
internal sealed record GuidelineMessage(GuidelineEvent Event, string? ContentHash)
{
    /// <summary>The guideline id of the event.</summary>
    public Guid GuidelineId => Event.GuidelineId;

    /// <summary>The key: the guideline id, and the classification identifier for a classification.</summary>
    public (Guid GuidelineId, string? Identifier) Key => Event switch
    {
        ClassificationUpserted upserted => (GuidelineId, upserted.Classification.Identifier),
        ClassificationDeleted deleted => (GuidelineId, deleted.ClassificationIdentifier),
        _ => (GuidelineId, null),
    };

    /// <summary>
    /// The message of an event, with the hash of its projected content
    /// (<see cref="ProjectionMapping.Projected(Guid, ClassificationContent)"/>,
    /// <see cref="ProjectionMapping.Projected(GuidelineUpserted)"/>).
    /// </summary>
    /// <exception cref="FormatException">The event lacks an id it needs.</exception>
    public static GuidelineMessage From(GuidelineEvent guidelineEvent)
    {
        var problem = guidelineEvent switch
        {
            { GuidelineId: var id } when id == Guid.Empty => $"{guidelineEvent.GetType().Name} without a GuidelineId.",
            ClassificationUpserted { Classification: null } => $"{nameof(ClassificationUpserted)} without a Classification.",
            ClassificationUpserted { Classification.Identifier: null or "" } => $"{nameof(ClassificationUpserted)} with a classification without an Identifier.",
            ClassificationDeleted { ClassificationIdentifier: null or "" } => $"{nameof(ClassificationDeleted)} without a ClassificationIdentifier.",
            GuidelineUpserted or GuidelineDeleted or ClassificationUpserted or ClassificationDeleted => null,
            _ => $"{guidelineEvent.GetType().Name} is no event of the guideline topic.",
        };
        if (problem is not null)
            throw new FormatException(problem);
        var hash = guidelineEvent switch
        {
            GuidelineUpserted header => Internal.ContentHash.Of(ProjectionMapping.Projected(header)),
            ClassificationUpserted { Classification.ReferencedOnly: false } upserted =>
                Internal.ContentHash.Of(ProjectionMapping.Projected(upserted.GuidelineId, upserted.Classification)),
            _ => null,
        };
        return new GuidelineMessage(guidelineEvent, hash);
    }
}

/// <summary>The decoded messages of one topic in a polled batch, and the read position before and after them.</summary>
internal sealed record TopicBatch(string Topic, long From, long Next, long Generation, bool Rebuilding, IReadOnlyList<GuidelineMessage> Messages);

/// <summary>
/// Writes the projection: batches with their read positions, the start of a rebuild and its end.
/// </summary>
/// <remarks>
/// <para>
/// Every message holds the full state of its key, so within a batch only the last message per key
/// counts. Headers and classifications are written set-based (<c>unnest</c>, <c>ON CONFLICT</c>,
/// <c>RETURNING</c>), each stamped with the generation of the checkpoint; one with the same content
/// hash (of its projected content, <see cref="ContentHash"/>) gets only that, and is no change. A
/// changed classification replaces its classification properties and upserts the property and
/// property-set definitions it embeds: they are stored once per guideline, the last copy written wins,
/// which is correct because the GuidelineService sends every classification that uses a changed
/// definition again. Each definition counts the classification properties that reference it; the ones
/// a batch takes to 0 are deleted. Then the handlers run once with what changed, and
/// <c>SaveChanges</c> writes what they changed.
/// </para>
/// <para>
/// A rebuild runs no handlers while it reads. Before it first writes a header or a classification, it
/// keeps the state before the rebuild in <c>{prefix}guideline_rebuild</c> or
/// <c>{prefix}classification_rebuild</c>. At its end it removes what it did not write, keeping the
/// state the same way, and then compares every kept state with the row now: only the difference
/// reaches the handlers. The kept states commit with the data, so a crash loses nothing; the next
/// rebuild keeps the states already there.
/// </para>
/// </remarks>
internal sealed class GuidelineProjector<TDbContext>(
    TDbContext db,
    IEnumerable<IGuidelineProjectionHandler> handlers,
    IOptions<GuidelineProjectionOptions> options) : IGuidelineProjector
    where TDbContext : DbContext
{
    /// <summary>The most headers or classifications the end of a rebuild deletes or reports in one transaction.</summary>
    internal const int BlockSize = 1000;

    /// <summary>
    /// About the most classification properties the end of a rebuild loads for one handler call; a
    /// block of changed IFC classifications is reported in several calls.
    /// </summary>
    internal const int MaxReportedProperties = 20_000;

    /// <summary>The content columns of the header, in the order of the upsert's arrays.</summary>
    private static readonly string[] HeaderColumns =
    [
        "name", "schema_version", "guideline_element_id", "guideline_identifier", "guideline_name", "guideline_description",
        "guideline_definition", "guideline_status", "guideline_version", "domain_id", "domain_identifier", "domain_name",
        "domain_description", "domain_definition", "domain_status", "domain_version", "complex_data", "publication_version",
        "content_hash",
    ];

    /// <summary>The content columns of the classification, in the order of the upsert's arrays.</summary>
    private static readonly string[] ClassificationColumns =
    [
        "id", "name", "description", "definition", "status", "version", "code", "parent", "children", "property_count", "content_hash",
    ];

    private readonly IGuidelineProjectionHandler[] _handlers = handlers.ToArray();
    private readonly GuidelineCheckpoints _checkpoints = new(db, options.Value.ConsumerGroup!);
    private RowInserter<ProjectedClassificationProperty>? _classificationProperties;
    private RowInserter<ProjectedProperty>? _properties;
    private RowInserter<ProjectedPropertySet>? _propertySets;

    public Task<GuidelineCheckpoint?> ReadCheckpointAsync(string topic, CancellationToken ct) => _checkpoints.ReadAsync(topic, ct);

    /// <summary>Whether the projection holds rows of the topic.</summary>
    public async Task<bool> HasRowsAsync(string topic, CancellationToken ct) =>
        await db.Set<ProjectedGuideline>().AnyAsync(ct) || await db.Set<ProjectedClassification>().AnyAsync(ct);

    /// <inheritdoc cref="GuidelineCheckpoints.StartRebuildAsync"/>
    public Task<long> StartRebuildAsync(string topic, string? topicId, long from, GuidelineCheckpoint? seen, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            var highest = Math.Max(
                await db.Set<ProjectedGuideline>().MaxAsync(g => (long?)EF.Property<long>(g, Generation), token) ?? 0,
                await db.Set<ProjectedClassification>().MaxAsync(c => (long?)EF.Property<long>(c, Generation), token) ?? 0);
            return await _checkpoints.StartRebuildAsync(topic, topicId, from, seen, highest, token);
        }, ct);

    /// <summary>Applies the batches and moves their read positions, in one transaction, with the handlers.</summary>
    /// <exception cref="CheckpointConflictException">Another reader moved a position.</exception>
    public Task ApplyAsync(IReadOnlyList<TopicBatch> batches, CancellationToken ct) => ApplyAsync(batches, new BatchTimings(), ct);

    /// <inheritdoc cref="ApplyAsync(IReadOnlyList{TopicBatch}, CancellationToken)"/>
    /// <param name="batches">The batches, one per topic.</param>
    /// <param name="timings">Collects where the time went.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ApplyAsync(IReadOnlyList<TopicBatch> batches, BatchTimings timings, CancellationToken ct)
    {
        await db.InTransactionAsync(async token =>
        {
            timings.Start();
            foreach (var batch in batches)
            {
                // First: a second reader fails here, before it writes anything.
                await _checkpoints.MoveAsync(batch.Topic, batch.From, batch.Generation, batch.Rebuilding, batch.Next, endRebuild: false, token);
                var changes = await WriteAsync(batch.Messages, batch.Generation, batch.Rebuilding, token);
                timings.Written(batch.Topic);
                await NotifyAsync(changes, token);
                timings.Handled();
            }
        }, ct);
        timings.Committed();
    }

    /// <summary>Tells the handlers that the reader is at the end of the topic and saves what they changed.</summary>
    public Task CaughtUpAsync(string topic, CancellationToken ct) => _handlers.Length == 0 ? Task.CompletedTask
        : db.InTransactionAsync(async token =>
        {
            foreach (var handler in _handlers)
                await handler.OnCaughtUpAsync(topic, token);
            await db.SaveChangesAsync(token);
        }, ct);

    /// <summary>Moves the read position past offsets without data.</summary>
    public Task SavePositionAsync(string topic, long from, long generation, long next, CancellationToken ct) =>
        db.InTransactionAsync(token => _checkpoints.MoveAsync(topic, from, generation, rebuilding: false, next, endRebuild: false, token), ct);

    /// <summary>
    /// Ends a rebuild at the end of the topic: removes the classifications and headers it did not
    /// write, then reports the net change of each header and classification, <see cref="BlockSize"/>
    /// per transaction; the last one sets the read position and ends the rebuild. A crash in between
    /// resumes here.
    /// </summary>
    /// <remarks>
    /// Each block first claims the checkpoint, unchanged: blocks of two readers cannot interleave, and
    /// the one that is no longer at <paramref name="from"/> fails.
    /// </remarks>
    public async Task FinishRebuildAsync(string topic, long from, long generation, long next, CancellationToken ct)
    {
        Task ClaimAsync(CancellationToken token) => _checkpoints.MoveAsync(topic, from, generation, rebuilding: true, from, endRebuild: false, token);
        var classifications = db.Table<ProjectedClassification>();
        var guidelines = db.Table<ProjectedGuideline>();

        // Keyset paging: each block starts after the last one, so deleted rows are not scanned again. A
        // block that has room after the classifications takes headers too: a small rebuild removes
        // what the topic no longer holds in one transaction.
        (Guid GuidelineId, string Identifier)? afterClassification = null;
        Guid? afterGuideline = null;
        var (classificationsDone, headersDone) = (false, false);
        while (!headersDone)
        {
            // What the block changes is taken over only once it committed: a retried attempt starts the same.
            (afterClassification, afterGuideline, classificationsDone, headersDone) = await db.InTransactionAsync(async token =>
            {
                await ClaimAsync(token);
                var (lastKey, lastId, keysDone, idsDone, room) = (afterClassification, afterGuideline, classificationsDone, false, BlockSize);
                if (!keysDone)
                {
                    var keys = await db.Database.SqlQueryRaw<KeyRow>($"""
                        SELECT guideline_id, identifier FROM {classifications}
                        WHERE generation < @g {AfterClassification(lastKey)}
                        ORDER BY guideline_id, identifier LIMIT {BlockSize}
                        """, [Parameter("g", generation), .. AfterClassificationParameters(lastKey)]).ToListAsync(token);
                    await WriteAsync(
                        [.. keys.Select(k => new GuidelineMessage(new ClassificationDeleted { GuidelineId = k.GuidelineId, ClassificationIdentifier = k.Identifier }, null))],
                        generation, rebuilding: true, token);
                    room -= keys.Count;
                    if (keys.Count > 0)
                        lastKey = (keys[^1].GuidelineId, keys[^1].Identifier);
                    keysDone = room > 0;
                }
                if (room > 0)
                {
                    var ids = await db.Database.SqlQueryRaw<Guid>($"""
                        SELECT guideline_id AS "Value" FROM {guidelines}
                        WHERE generation < @g {AfterGuideline(lastId)}
                        ORDER BY guideline_id LIMIT {room}
                        """, [Parameter("g", generation), .. AfterGuidelineParameter(lastId)]).ToListAsync(token);
                    await WriteAsync([.. ids.Select(id => new GuidelineMessage(new GuidelineDeleted { GuidelineId = id }, null))], generation, rebuilding: true, token);
                    if (ids.Count > 0)
                        lastId = ids[^1];
                    idsDone = ids.Count < room;
                }
                return (lastKey, lastId, keysDone, idsDone);
            }, ct);
        }

        afterGuideline = null;
        while (true)
        {
            var reported = await db.InTransactionAsync(async token =>
            {
                await ClaimAsync(token);
                return await ReportGuidelinesAsync(afterGuideline, token);
            }, ct);
            if (reported.Count < BlockSize)
                break;
            afterGuideline = reported[^1];
        }

        afterClassification = null;
        while (true)
        {
            var reported = await db.InTransactionAsync(async token =>
            {
                await ClaimAsync(token);
                var keys = await ReportClassificationsAsync(afterClassification, token);
                if (keys.Count < BlockSize)
                    await _checkpoints.MoveAsync(topic, from, generation, rebuilding: true, next, endRebuild: true, token);
                return keys;
            }, ct);
            if (reported.Count < BlockSize)
                return;
            afterClassification = (reported[^1].GuidelineId, reported[^1].Identifier);
        }
    }

    async Task IGuidelineProjector.ApplyAsync(GuidelineEvent guidelineEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guidelineEvent);
        var message = GuidelineMessage.From(guidelineEvent);
        await db.InTransactionAsync(async ct =>
        {
            var checkpoint = await _checkpoints.ReadAsync(GuidelineTopics.Guidelines, ct);
            await NotifyAsync(await WriteAsync([message], checkpoint?.Generation ?? 0, checkpoint?.Rebuilding ?? false, ct), ct);
        }, cancellationToken);
    }

    /// <summary>
    /// Writes the last message of each key. Returns what changed, each list in message order; nothing
    /// during a rebuild, which keeps the state before it instead.
    /// </summary>
    private async Task<GuidelineChanges> WriteAsync(IReadOnlyList<GuidelineMessage> messages, long generation, bool rebuilding, CancellationToken ct)
    {
        var latest = LastPerKey(messages, m => m.Key);
        if (latest.Count == 0)
            return new GuidelineChanges();
        var headers = await WriteHeadersAsync([.. latest.Where(m => m.Key.Identifier is null)], generation, rebuilding, ct);
        var classifications = await WriteClassificationsAsync([.. latest.Where(m => m.Key.Identifier is not null)], generation, rebuilding, ct);
        if (rebuilding)
            return new GuidelineChanges();

        var changes = latest.Select(m => m.Key.Identifier is null ? headers.GetValueOrDefault(m.Key.GuidelineId) : classifications.GetValueOrDefault(m.Key)).OfType<object>().ToList();
        return new GuidelineChanges
        {
            UpsertedGuidelines = changes.OfType<GuidelineUpsertedChange>().ToList(),
            DeletedGuidelines = changes.OfType<GuidelineDeletedChange>().ToList(),
            UpsertedClassifications = changes.OfType<ClassificationUpsertedChange>().ToList(),
            DeletedClassifications = changes.OfType<ClassificationDeletedChange>().ToList(),
        };
    }

    /// <summary>Writes the last message of each header key; returns the changes by guideline id.</summary>
    private async Task<Dictionary<Guid, object>> WriteHeadersAsync(List<GuidelineMessage> messages, long generation, bool rebuilding, CancellationToken ct)
    {
        var changes = new Dictionary<Guid, object>();
        if (messages.Count == 0)
            return changes;
        var table = db.Table<ProjectedGuideline>();

        if (rebuilding)
        {
            await db.Database.ExecuteSqlRawAsync($"""
                INSERT INTO {db.Table<GuidelineRebuildEntry>()} (guideline_id, content_hash, name)
                SELECT x.id, t.content_hash, t.name FROM unnest(@ids) AS x(id) LEFT JOIN {table} t ON t.guideline_id = x.id
                ON CONFLICT (guideline_id) DO NOTHING
                """, [Parameter("ids", messages.Select(m => m.GuidelineId).ToArray())], ct);
        }

        var tombstones = messages.Where(m => m.Event is GuidelineDeleted).Select(m => m.GuidelineId).ToArray();
        if (tombstones.Length > 0)
        {
            var deleted = await db.Database.SqlQueryRaw<DeletedHeaderRow>(
                $"DELETE FROM {table} WHERE guideline_id = ANY(@ids) RETURNING guideline_id, name",
                Parameter("ids", tombstones)).ToListAsync(ct);
            foreach (var row in deleted)
                changes[row.GuidelineId] = new GuidelineDeletedChange { GuidelineId = row.GuidelineId, Name = row.Name };
        }

        var upserts = messages.Where(m => m.Event is GuidelineUpserted).ToArray();
        if (upserts.Length == 0)
            return changes;
        var live = upserts.Select(m => (GuidelineUpserted)m.Event).ToArray();
        GuidelineElement Guideline(GuidelineUpserted h) => h.Guideline ?? new GuidelineElement();
        GuidelineElement Domain(GuidelineUpserted h) => h.Domain ?? new GuidelineElement();
        object[] values =
        [
            upserts.Select(m => m.GuidelineId).ToArray(),
            live.Select(h => h.Name ?? string.Empty).ToArray(),
            live.Select(h => h.SchemaVersion).ToArray(),
            live.Select(h => Guideline(h).Id).ToArray(),
            live.Select(h => Guideline(h).Identifier).ToArray(),
            live.Select(h => Guideline(h).Name).ToArray(),
            live.Select(h => Guideline(h).Description).ToArray(),
            live.Select(h => Guideline(h).Definition).ToArray(),
            live.Select(h => Guideline(h).Status).ToArray(),
            live.Select(h => Guideline(h).Version).ToArray(),
            live.Select(h => Domain(h).Id).ToArray(),
            live.Select(h => Domain(h).Identifier).ToArray(),
            live.Select(h => Domain(h).Name).ToArray(),
            live.Select(h => Domain(h).Description).ToArray(),
            live.Select(h => Domain(h).Definition).ToArray(),
            live.Select(h => Domain(h).Status).ToArray(),
            live.Select(h => Domain(h).Version).ToArray(),
            live.Select(h => ProjectionMapping.Json(h.ComplexData)).ToArray(),
            live.Select(h => h.Version).ToArray(),
            upserts.Select(m => m.ContentHash!).ToArray(),
        ];
        string[] columns = ["guideline_id", .. HeaderColumns];
        var parameters = columns.Select((c, i) => Parameter(c, values[i])).Append(Parameter("g", generation)).ToArray();

        // A changed or new row is written in full; an unchanged one gets only the generation, if it has another.
        var written = await db.Database.SqlQueryRaw<UpsertedHeaderRow>($"""
            WITH x AS (
                SELECT x.*, t.guideline_id IS NULL AS is_new, t.name AS previous_name
                FROM unnest({string.Join(", ", columns.Select(c => "@" + c))}) AS x({string.Join(", ", columns)})
                LEFT JOIN {table} t ON t.guideline_id = x.guideline_id),
            written AS (
                INSERT INTO {table} AS t ({string.Join(", ", columns)}, updated_at, generation)
                SELECT {string.Join(", ", columns.Select(c => c == "complex_data" ? "x.complex_data::jsonb" : "x." + c))}, now(), @g FROM x
                ON CONFLICT (guideline_id) DO UPDATE SET {string.Join(", ", HeaderColumns.Select(c => $"{c} = excluded.{c}"))},
                    updated_at = excluded.updated_at, generation = excluded.generation
                WHERE t.content_hash IS DISTINCT FROM excluded.content_hash
                RETURNING t.guideline_id),
            stamped AS (
                UPDATE {table} t SET generation = @g FROM x
                WHERE t.guideline_id = x.guideline_id AND t.generation <> @g AND x.guideline_id NOT IN (SELECT guideline_id FROM written))
            SELECT x.guideline_id, x.is_new, x.previous_name FROM x JOIN written w ON w.guideline_id = x.guideline_id
            """, parameters).ToListAsync(ct);
        var headers = upserts.ToDictionary(m => m.GuidelineId, m => (GuidelineUpserted)m.Event);
        foreach (var row in written)
        {
            var header = headers[row.GuidelineId];
            changes[row.GuidelineId] = new GuidelineUpsertedChange
            {
                GuidelineId = row.GuidelineId,
                Name = header.Name ?? string.Empty,
                IsNew = row.IsNew,
                PreviousName = row.IsNew ? null : row.PreviousName,
                Version = header.Version,
                Guideline = header,
            };
        }
        return changes;
    }

    /// <summary>Writes the last message of each classification key; returns the changes by key.</summary>
    private async Task<Dictionary<(Guid, string?), object>> WriteClassificationsAsync(
        List<GuidelineMessage> messages, long generation, bool rebuilding, CancellationToken ct)
    {
        var changes = new Dictionary<(Guid, string?), object>();
        if (messages.Count == 0)
            return changes;
        var table = db.Table<ProjectedClassification>();
        var cpTable = db.Table<ProjectedClassificationProperty>();
        var report = !rebuilding && _handlers.Length > 0;

        if (rebuilding)
        {
            // The property identifiers only of rows not kept yet: what the handlers lose is reported at the end.
            await db.Database.ExecuteSqlRawAsync($"""
                INSERT INTO {db.Table<ClassificationRebuildEntry>()} (guideline_id, identifier, content_hash, property_identifiers)
                SELECT x.guideline_id, x.identifier, t.content_hash,
                    CASE WHEN t.identifier IS NULL THEN NULL ELSE ARRAY(
                        SELECT DISTINCT p.property_identifier FROM {cpTable} p
                        WHERE p.guideline_id = t.guideline_id AND p.classification_identifier = t.identifier AND p.property_identifier IS NOT NULL) END
                FROM unnest(@gids, @ids) AS x(guideline_id, identifier)
                LEFT JOIN {table} t ON t.guideline_id = x.guideline_id AND t.identifier = x.identifier
                WHERE NOT EXISTS (SELECT 1 FROM {db.Table<ClassificationRebuildEntry>()} r WHERE r.guideline_id = x.guideline_id AND r.identifier = x.identifier)
                ON CONFLICT (guideline_id, identifier) DO NOTHING
                """, [Parameter("gids", messages.Select(m => m.GuidelineId).ToArray()), Parameter("ids", messages.Select(m => m.Key.Identifier!).ToArray())], ct);
        }

        // What is stored; an unchanged classification gets only the generation, if it has another.
        var stored = (await db.Database.SqlQueryRaw<StoredClassificationRow>($"""
            WITH x AS (SELECT * FROM unnest(@gids, @ids, @hashes) AS x(guideline_id, identifier, content_hash)),
            stamped AS (
                UPDATE {table} t SET generation = @g FROM x
                WHERE t.guideline_id = x.guideline_id AND t.identifier = x.identifier AND t.content_hash = x.content_hash AND t.generation <> @g)
            SELECT x.guideline_id, x.identifier, t.identifier IS NOT NULL AS stored, t.content_hash = x.content_hash AS unchanged,
                coalesce(t.property_count, 0) AS property_count
            FROM x LEFT JOIN {table} t ON t.guideline_id = x.guideline_id AND t.identifier = x.identifier
            """,
            Parameter("gids", messages.Select(m => m.GuidelineId).ToArray()),
            Parameter("ids", messages.Select(m => m.Key.Identifier!).ToArray()),
            Parameter("hashes", messages.Select(m => m.ContentHash).ToArray()),
            Parameter("g", generation)).ToListAsync(ct))
            .ToDictionary(r => (r.GuidelineId, (string?)r.Identifier));

        var written = new List<(GuidelineMessage Message, ClassificationUpserted Upserted, bool IsNew)>();
        var removed = new List<(GuidelineMessage Message, ClassificationRemovalReason Reason)>();
        foreach (var message in messages)
        {
            var row = stored[message.Key];
            switch (message.Event)
            {
                case ClassificationUpserted { Classification.ReferencedOnly: true } when row.Stored:
                    // The projection holds only the classifications the guideline lists in its domain.
                    removed.Add((message, ClassificationRemovalReason.ReferencedOnly));
                    break;
                case ClassificationUpserted { Classification.ReferencedOnly: false } upserted when row.Unchanged != true:
                    written.Add((message, upserted, !row.Stored));
                    break;
                case ClassificationDeleted when row.Stored:
                    removed.Add((message, ClassificationRemovalReason.Deleted));
                    break;
            }
        }
        var released = written.Where(w => !w.IsNew).Select(w => w.Message.Key).Concat(removed.Select(r => r.Message.Key)).ToList();
        var releasedGuidelineIds = released.Select(k => k.GuidelineId).ToArray();
        var releasedIdentifiers = released.Select(k => k.Identifier!).ToArray();

        // What the replaced and removed classifications used, for the handlers.
        var before = new Dictionary<(Guid, string?), string[]>();
        if (report && released.Count > 0)
        {
            var used = await db.Database.SqlQueryRaw<UsedPropertiesRow>($"""
                SELECT p.guideline_id, p.classification_identifier AS identifier,
                    array_agg(DISTINCT p.property_identifier ORDER BY p.property_identifier) AS property_identifiers
                FROM {cpTable} p JOIN unnest(@gids, @ids) AS k(guideline_id, identifier)
                    ON p.guideline_id = k.guideline_id AND p.classification_identifier = k.identifier
                WHERE p.property_identifier IS NOT NULL
                GROUP BY p.guideline_id, p.classification_identifier
                """, Parameter("gids", releasedGuidelineIds), Parameter("ids", releasedIdentifiers)).ToListAsync(ct);
            foreach (var row in used)
                before[(row.GuidelineId, row.Identifier)] = row.PropertyIdentifiers;
        }

        // The new content: rows, and the definitions it embeds (the last copy of each wins).
        var cps = new List<ProjectedClassificationProperty>();
        var properties = new Dictionary<(Guid, string), ProjectedProperty>();
        var sets = new Dictionary<(Guid, string), ProjectedPropertySet>();
        var propertyCounts = new int[written.Count];
        var usedNow = new Dictionary<(Guid, string?), HashSet<string>>();
        for (var i = 0; i < written.Count; i++)
        {
            var (message, upserted, _) = written[i];
            var guidelineId = message.GuidelineId;
            var definitions = ProjectionMapping.Rows(guidelineId, upserted.Classification, cps);
            propertyCounts[i] = definitions.Properties.Count;
            usedNow[message.Key] = definitions.Properties.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var (identifier, content) in definitions.Properties)
            {
                properties[(guidelineId, identifier)] = ProjectionMapping.PropertyRow(guidelineId, identifier, content);
            }
            foreach (var (identifier, content) in definitions.Sets)
            {
                sets[(guidelineId, identifier)] = ProjectionMapping.PropertySetRow(guidelineId, identifier, content);
            }
        }

        // How many classification properties more or fewer reference each definition after the batch.
        var propertyReferences = new Dictionary<(Guid, string), int>();
        var setReferences = new Dictionary<(Guid, string), int>();
        if (released.Count > 0)
        {
            // In statements of about RowsPerStatement rows, by the classifications' property counts.
            foreach (var part in Parts(released, k => stored[k].PropertyCount, RowInserter<ProjectedClassificationProperty>.RowsPerStatement))
            {
                var references = await db.Database.SqlQueryRaw<ReferenceRow>($"""
                    WITH gone AS (
                        DELETE FROM {cpTable} p USING unnest(@gids, @ids) AS k(guideline_id, identifier)
                        WHERE p.guideline_id = k.guideline_id AND p.classification_identifier = k.identifier
                        RETURNING p.guideline_id, p.property_identifier, p.property_set_identifier)
                    SELECT guideline_id, property_identifier AS identifier, false AS is_set, count(*)::int AS count
                    FROM gone WHERE property_identifier IS NOT NULL GROUP BY guideline_id, property_identifier
                    UNION ALL
                    SELECT guideline_id, property_set_identifier, true, count(*)::int
                    FROM gone WHERE property_set_identifier IS NOT NULL GROUP BY guideline_id, property_set_identifier
                    """, Parameter("gids", part.Select(k => k.GuidelineId).ToArray()), Parameter("ids", part.Select(k => k.Identifier!).ToArray())).ToListAsync(ct);
                foreach (var row in references)
                    Count(row.IsSet ? setReferences : propertyReferences, (row.GuidelineId, row.Identifier), -row.Count);
            }
        }
        if (removed.Count > 0)
        {
            await db.Database.ExecuteSqlRawAsync($"""
                DELETE FROM {table} t USING unnest(@gids, @ids) AS k(guideline_id, identifier)
                WHERE t.guideline_id = k.guideline_id AND t.identifier = k.identifier
                """, [Parameter("gids", removed.Select(r => r.Message.Key.GuidelineId).ToArray()), Parameter("ids", removed.Select(r => r.Message.Key.Identifier!).ToArray())], ct);
        }
        if (written.Count > 0)
        {
            var contents = written.Select(w => w.Upserted.Classification).ToArray();
            object[] values =
            [
                written.Select(w => w.Message.GuidelineId).ToArray(),
                contents.Select(c => c.Identifier!).ToArray(),
                contents.Select(c => c.Id).ToArray(),
                contents.Select(c => c.Name).ToArray(),
                contents.Select(c => c.Description).ToArray(),
                contents.Select(c => c.Definition).ToArray(),
                contents.Select(c => c.Status).ToArray(),
                contents.Select(c => c.Version).ToArray(),
                contents.Select(c => c.Code).ToArray(),
                contents.Select(c => c.Parent).ToArray(),
                contents.Select(c => ProjectionMapping.Json(c.Children)).ToArray(),
                propertyCounts,
                written.Select(w => w.Message.ContentHash).ToArray(),
            ];
            string[] columns = ["guideline_id", "identifier", .. ClassificationColumns];
            await db.Database.ExecuteSqlRawAsync($"""
                INSERT INTO {table} AS t ({string.Join(", ", columns)}, updated_at, generation)
                SELECT {string.Join(", ", columns.Select(c => c == "children" ? "x.children::jsonb" : "x." + c))}, now(), @g
                FROM unnest({string.Join(", ", columns.Select(c => "@" + c))}) AS x({string.Join(", ", columns)})
                ON CONFLICT (guideline_id, identifier) DO UPDATE SET {string.Join(", ", ClassificationColumns.Select(c => $"{c} = excluded.{c}"))},
                    updated_at = excluded.updated_at, generation = excluded.generation
                WHERE t.content_hash IS DISTINCT FROM excluded.content_hash
                """, [.. columns.Select((c, i) => Parameter(c, values[i])), Parameter("g", generation)], ct);
            await (_properties ??= new(db)).UpsertAsync([.. properties.Values], ct);
            await (_propertySets ??= new(db)).UpsertAsync([.. sets.Values], ct);
            await (_classificationProperties ??= new(db)).InsertAsync(cps, ct);
            foreach (var cp in cps)
            {
                if (cp.PropertyIdentifier is { } property)
                    Count(propertyReferences, (cp.GuidelineId, property), 1);
                if (cp.PropertySetIdentifier is { } set)
                    Count(setReferences, (cp.GuidelineId, set), 1);
            }
        }
        await CountReferencesAsync<PropertyReferences, ProjectedProperty>(propertyReferences, ct);
        await CountReferencesAsync<PropertySetReferences, ProjectedPropertySet>(setReferences, ct);

        if (!report)
            return changes;
        foreach (var (message, upserted, isNew) in written)
        {
            changes[message.Key] = new ClassificationUpsertedChange
            {
                GuidelineId = message.GuidelineId,
                ClassificationIdentifier = upserted.Classification.Identifier!,
                IsNew = isNew,
                Classification = upserted.Classification,
                RemovedPropertyIdentifiers = before.GetValueOrDefault(message.Key, []).Where(p => !usedNow[message.Key].Contains(p)).ToList(),
            };
        }
        foreach (var (message, reason) in removed)
        {
            changes[message.Key] = new ClassificationDeletedChange
            {
                GuidelineId = message.Key.GuidelineId,
                ClassificationIdentifier = message.Key.Identifier!,
                Reason = reason,
                RemovedPropertyIdentifiers = before.GetValueOrDefault(message.Key, []),
            };
        }
        return changes;
    }

    private static void Count(Dictionary<(Guid, string), int> references, (Guid, string) key, int delta) =>
        references[key] = references.GetValueOrDefault(key) + delta;

    /// <summary>
    /// Adds the changes to the reference counts (<typeparamref name="TCount"/>) of the definitions
    /// (<typeparamref name="TRow"/>, keyed by guideline id and identifier) and deletes the definitions no
    /// classification property references any more, with their counts. The counts have a narrow table
    /// of their own: a batch changes those of most definitions.
    /// </summary>
    private async Task CountReferencesAsync<TCount, TRow>(Dictionary<(Guid GuidelineId, string Identifier), int> references, CancellationToken ct)
        where TCount : class
        where TRow : class
    {
        var changed = references.Where(r => r.Value != 0).ToList();
        if (changed.Count == 0)
            return;
        var counts = db.Table<TCount>();
        var unused = await db.Database.SqlQueryRaw<KeyRow>($"""
            WITH counted AS (
                INSERT INTO {counts} AS r (guideline_id, identifier, count)
                SELECT * FROM unnest(@gids, @ids, @deltas)
                ON CONFLICT (guideline_id, identifier) DO UPDATE SET count = r.count + excluded.count
                RETURNING r.guideline_id, r.identifier, r.count)
            SELECT guideline_id, identifier FROM counted WHERE count <= 0
            """,
            Parameter("gids", changed.Select(r => r.Key.GuidelineId).ToArray()),
            Parameter("ids", changed.Select(r => r.Key.Identifier).ToArray()),
            Parameter("deltas", changed.Select(r => r.Value).ToArray())).ToListAsync(ct);
        if (unused.Count == 0)
            return;
        object[] keys = [Parameter("gids", unused.Select(r => r.GuidelineId).ToArray()), Parameter("ids", unused.Select(r => r.Identifier).ToArray())];
        await db.Database.ExecuteSqlRawAsync($"""
            WITH k AS (SELECT * FROM unnest(@gids, @ids) AS k(guideline_id, identifier)),
            gone AS (DELETE FROM {counts} r USING k WHERE r.guideline_id = k.guideline_id AND r.identifier = k.identifier)
            DELETE FROM {db.Table<TRow>()} t USING k WHERE t.guideline_id = k.guideline_id AND t.identifier = k.identifier
            """, keys, ct);
    }

    /// <summary>Reports the net change of the next block of headers kept by the rebuild; returns their ids.</summary>
    private async Task<List<Guid>> ReportGuidelinesAsync(Guid? after, CancellationToken ct)
    {
        var table = db.Table<ProjectedGuideline>();
        var rebuild = db.Table<GuidelineRebuildEntry>();
        var rows = await db.Database.SqlQueryRaw<HeaderNetChangeRow>($"""
            WITH done AS (
                DELETE FROM {rebuild} AS r WHERE r.guideline_id IN (
                    SELECT guideline_id FROM {rebuild} WHERE true {AfterGuideline(after)} ORDER BY guideline_id LIMIT {BlockSize})
                RETURNING r.guideline_id, r.content_hash, r.name)
            SELECT d.guideline_id, d.content_hash IS DISTINCT FROM t.content_hash AS changed,
                d.content_hash IS NULL AS was_absent, t.guideline_id IS NULL AS is_absent, d.name AS previous_name
            FROM done d LEFT JOIN {table} t ON t.guideline_id = d.guideline_id
            ORDER BY d.guideline_id
            """, AfterGuidelineParameter(after)).ToListAsync(ct);
        // Without a handler nothing is loaded to report.
        var changed = _handlers.Length == 0 ? [] : rows.Where(r => r.Changed).ToList();
        var ids = changed.Where(r => !r.IsAbsent).Select(r => r.GuidelineId).ToList();
        var headers = ids.Count == 0 ? [] : await db.Set<ProjectedGuideline>().AsNoTracking()
            .Where(g => ids.Contains(g.GuidelineId)).ToDictionaryAsync(g => g.GuidelineId, ct);
        await NotifyAsync(new GuidelineChanges
        {
            UpsertedGuidelines = changed.Where(r => !r.IsAbsent).Select(r => new GuidelineUpsertedChange
            {
                GuidelineId = r.GuidelineId,
                Name = headers[r.GuidelineId].Name,
                IsNew = r.WasAbsent,
                PreviousName = r.WasAbsent ? null : r.PreviousName,
                Version = headers[r.GuidelineId].PublicationVersion,
                Guideline = ProjectionMapping.ToEvent(headers[r.GuidelineId]),
            }).ToList(),
            DeletedGuidelines = changed.Where(r => r.IsAbsent)
                .Select(r => new GuidelineDeletedChange { GuidelineId = r.GuidelineId, Name = r.PreviousName ?? string.Empty }).ToList(),
        }, ct);
        return rows.Select(r => r.GuidelineId).ToList();
    }

    /// <summary>
    /// Reports the net change of the next block of classifications kept by the rebuild, in calls of up
    /// to about <see cref="MaxReportedProperties"/> properties; returns their keys.
    /// </summary>
    private async Task<List<KeyRow>> ReportClassificationsAsync((Guid GuidelineId, string Identifier)? after, CancellationToken ct)
    {
        var table = db.Table<ProjectedClassification>();
        var rebuild = db.Table<ClassificationRebuildEntry>();
        var rows = await db.Database.SqlQueryRaw<ClassificationNetChangeRow>($"""
            WITH done AS (
                DELETE FROM {rebuild} AS r WHERE (r.guideline_id, r.identifier) IN (
                    SELECT guideline_id, identifier FROM {rebuild} WHERE true {AfterClassification(after)} ORDER BY guideline_id, identifier LIMIT {BlockSize})
                RETURNING r.guideline_id, r.identifier, r.content_hash, r.property_identifiers)
            SELECT d.guideline_id, d.identifier, d.content_hash IS DISTINCT FROM t.content_hash AS changed,
                d.content_hash IS NULL AS was_absent, t.identifier IS NULL AS is_absent, d.property_identifiers,
                coalesce(t.property_count, 0) AS property_count
            FROM done d LEFT JOIN {table} t ON t.guideline_id = d.guideline_id AND t.identifier = d.identifier
            ORDER BY d.guideline_id, d.identifier
            """, AfterClassificationParameters(after)).ToListAsync(ct);

        // Without a handler nothing is loaded to report.
        if (_handlers.Length > 0)
        {
            foreach (var part in Parts(rows.Where(r => r.Changed), r => r.PropertyCount, MaxReportedProperties))
                await ReportAsync(part);
        }
        return rows.Select(r => new KeyRow { GuidelineId = r.GuidelineId, Identifier = r.Identifier }).ToList();

        async Task ReportAsync(List<ClassificationNetChangeRow> changed)
        {
            var contents = await ProjectionMapping.LoadContentsAsync(db, [.. changed.Where(r => !r.IsAbsent).Select(r => (r.GuidelineId, r.Identifier))], ct);
            await NotifyAsync(new GuidelineChanges
            {
                UpsertedClassifications = changed.Where(r => !r.IsAbsent).Select(r =>
                {
                    var content = contents[(r.GuidelineId, r.Identifier)];
                    var now = (content.Properties ?? []).Select(cp => cp?.Property?.Identifier).OfType<string>().ToHashSet(StringComparer.Ordinal);
                    return new ClassificationUpsertedChange
                    {
                        GuidelineId = r.GuidelineId,
                        ClassificationIdentifier = r.Identifier,
                        IsNew = r.WasAbsent,
                        Classification = content,
                        RemovedPropertyIdentifiers = Sorted(r.PropertyIdentifiers).Where(p => !now.Contains(p)).ToList(),
                    };
                }).ToList(),
                DeletedClassifications = changed.Where(r => r.IsAbsent).Select(r => new ClassificationDeletedChange
                {
                    GuidelineId = r.GuidelineId,
                    ClassificationIdentifier = r.Identifier,
                    Reason = ClassificationRemovalReason.Deleted,
                    RemovedPropertyIdentifiers = Sorted(r.PropertyIdentifiers),
                }).ToList(),
            }, ct);
        }
    }

    /// <summary>Splits <paramref name="items"/> in order into parts whose weights add up to about <paramref name="limit"/>, at least one item each.</summary>
    private static IEnumerable<List<T>> Parts<T>(IEnumerable<T> items, Func<T, int> weight, int limit)
    {
        var part = new List<T>();
        var total = 0;
        foreach (var item in items)
        {
            var w = weight(item);
            if (part.Count > 0 && total + w > limit)
            {
                yield return part;
                (part, total) = ([], 0);
            }
            part.Add(item);
            total += w;
        }
        if (part.Count > 0)
            yield return part;
    }

    private static List<string> Sorted(string[]? identifiers) => (identifiers ?? []).Order(StringComparer.Ordinal).ToList();

    /// <summary>The last message of each key, in the order of these last messages.</summary>
    internal static List<T> LastPerKey<T, TKey>(IReadOnlyList<T> messages, Func<T, TKey> key) where TKey : notnull
    {
        var seen = new HashSet<TKey>();
        var last = new List<T>(messages.Count);
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (seen.Add(key(messages[i])))
                last.Add(messages[i]);
        }
        last.Reverse();
        return last;
    }

    /// <summary>The keyset condition of a header block after <paramref name="after"/>, parameter <c>@after</c>.</summary>
    private static string AfterGuideline(Guid? after) => after is null ? "" : "AND guideline_id > @after";

    private static object[] AfterGuidelineParameter(Guid? after) => after is null ? [] : [Parameter("after", after.Value)];

    /// <summary>The keyset condition of a classification block after <paramref name="after"/>, parameters <c>@after_g</c>, <c>@after_i</c>.</summary>
    private static string AfterClassification((Guid, string)? after) => after is null ? "" : "AND (guideline_id, identifier) > (@after_g, @after_i)";

    private static object[] AfterClassificationParameters((Guid GuidelineId, string Identifier)? after) => after is not { } key ? []
        : [Parameter("after_g", key.GuidelineId), Parameter("after_i", key.Identifier)];

    /// <summary>Runs the handlers, in registration order, on what a batch changed and saves what they changed.</summary>
    private async Task NotifyAsync(GuidelineChanges changes, CancellationToken ct)
    {
        if (_handlers.Length == 0 || changes.IsEmpty)
            return;
        foreach (var handler in _handlers)
            await handler.OnBatchAppliedAsync(changes, ct);
        // What the handlers changed through the shared DbContext.
        await db.SaveChangesAsync(ct);
    }

    private sealed class ReferenceRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("identifier")]
        public string Identifier { get; set; } = string.Empty;

        [Column("is_set")]
        public bool IsSet { get; set; }

        [Column("count")]
        public int Count { get; set; }
    }

    private sealed class KeyRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("identifier")]
        public string Identifier { get; set; } = string.Empty;
    }

    private sealed class DeletedHeaderRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("name")]
        public string Name { get; set; } = string.Empty;
    }

    private sealed class UpsertedHeaderRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("is_new")]
        public bool IsNew { get; set; }

        [Column("previous_name")]
        public string? PreviousName { get; set; }
    }

    private sealed class StoredClassificationRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("identifier")]
        public string Identifier { get; set; } = string.Empty;

        [Column("stored")]
        public bool Stored { get; set; }

        /// <summary>Null when not stored, or for a message without a hash (a referenced-only classification).</summary>
        [Column("unchanged")]
        public bool? Unchanged { get; set; }

        /// <summary>The stored distinct properties, about the number of classification properties.</summary>
        [Column("property_count")]
        public int PropertyCount { get; set; }
    }

    private sealed class UsedPropertiesRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("identifier")]
        public string Identifier { get; set; } = string.Empty;

        [Column("property_identifiers")]
        public string[] PropertyIdentifiers { get; set; } = [];
    }

    private sealed class HeaderNetChangeRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("changed")]
        public bool Changed { get; set; }

        [Column("was_absent")]
        public bool WasAbsent { get; set; }

        [Column("is_absent")]
        public bool IsAbsent { get; set; }

        [Column("previous_name")]
        public string? PreviousName { get; set; }
    }

    private sealed class ClassificationNetChangeRow
    {
        [Column("guideline_id")]
        public Guid GuidelineId { get; set; }

        [Column("identifier")]
        public string Identifier { get; set; } = string.Empty;

        [Column("changed")]
        public bool Changed { get; set; }

        [Column("was_absent")]
        public bool WasAbsent { get; set; }

        [Column("is_absent")]
        public bool IsAbsent { get; set; }

        [Column("property_identifiers")]
        public string[]? PropertyIdentifiers { get; set; }

        [Column("property_count")]
        public int PropertyCount { get; set; }
    }
}
