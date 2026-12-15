// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Gaeco.Guideline.Contracts;
using static Gaeco.Guideline.Projection.Tests.TestEvents;

namespace Gaeco.Guideline.Projection.Tests;

/// <summary>Batches, rebuilds and the checkpoint as the reader runs them, on PostgreSQL without Kafka.</summary>
public sealed class GuidelineProjectorTests(Containers containers) : IAsyncLifetime
{
    private const string Topic = GuidelineTopics.Guidelines;
    private const int BlockSize = GuidelineProjector<SampleDbContext>.BlockSize;

    private DbProjection _projection = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HandlerLog Log => _projection.Log;

    public async ValueTask InitializeAsync() => _projection = await DbProjection.CreateAsync(containers);

    public async ValueTask DisposeAsync()
    {
        if (_projection is not null)
            await _projection.DisposeAsync();
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public async Task Batch_UpsertsAndTombstones_AreSavedWithThePosition_TheLastMessagePerKeyCounts(QueryTrackingBehavior tracking)
    {
        await _projection.DisposeAsync();
        _projection = await DbProjection.CreateAsync(containers, tracking);
        await ReadingAsync();

        await ApplyBatchAsync(4, Header(G1, "IFC"), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Upsert(G1, Classification("IfcDoor")),
            Upsert(G1, Classification("IfcSlab", ("Width", null))));
        await ApplyBatchAsync(10, Header(G1, "IFC 4.3"), Delete(G1, "IfcDoor"), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))),
            Delete(G1, "IfcSlab"), Upsert(G1, Classification("IfcSlab", ("Depth", "Pset_B"))), Header(G1, "IFC 4.3"));

        Assert.Equal((10L, false), await CheckpointAsync());
        Assert.Equal("IFC 4.3", Assert.Single(await _projection.RowsAsync<ProjectedGuideline>()).Name);
        Assert.Equal([(G1, "IfcSlab"), (G1, "IfcWall")], (await RowsAsync()).Select(r => (r.GuidelineId, r.Identifier)));
        Assert.Equal(["Depth", "Height"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier).Order());
        Assert.Equal(["Pset_A", "Pset_B"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(p => p.Identifier).Order());
        Assert.Equal(
            [("IfcWall", true), ("IfcDoor", true), ("IfcSlab", true), ("IfcSlab", false)],
            Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        Assert.Equal(["IfcDoor"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal([(true, (string?)null), (false, "IFC")], Log.Of<GuidelineUpsertedChange>().Select(c => (c.IsNew, c.PreviousName)));
        Assert.Equal(7, (await _projection.RowsAsync<HandledEvent>()).Count);
    }

    [Fact]
    public async Task HookLists_AreInMessageOrder_OneCallPerBatch_NoCallWithoutChanges()
    {
        await ReadingAsync();
        await ApplyBatchAsync(3, Header(G1), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        Log.Clear();

        await ApplyBatchAsync(9, Upsert(G1, Classification("IfcDoor")), Delete(G1, "IfcWall"), Upsert(G1, Classification("IfcSlab")),
            Header(G2), Upsert(G1, Classification("IfcBeam")), Delete(G1, "IfcDoor"));

        var changes = Assert.Single(Log.Batches);
        Assert.Equal(["IfcSlab", "IfcBeam"], changes.UpsertedClassifications.Select(c => c.ClassificationIdentifier));
        Assert.Equal(["IfcWall", "IfcDoor"], changes.DeletedClassifications.Select(c => c.ClassificationIdentifier));
        Assert.Equal([G2], changes.UpsertedGuidelines.Select(c => c.GuidelineId));

        // Nothing changed: no call, but the position moves.
        await ApplyBatchAsync(11, Upsert(G1, Classification("IfcSlab")), Delete(G1, "IfcUnknown"), Header(G2));
        Assert.Single(Log.Batches);
        Assert.Equal((11L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task Batch_HandlerQueriesTheProjectionAsTheBatchLeavesIt_AndItsChangesCommitWithIt()
    {
        await ReadingAsync();
        await ApplyBatchAsync(1, Upsert(G1, Classification("IfcWall")));
        List<string> seen = [];
        Log.OnCall = async (db, _) => seen = await db.Set<ProjectedClassification>().Select(c => c.Identifier).OrderBy(id => id).ToListAsync(Ct);

        await ApplyBatchAsync(3, Delete(G1, "IfcWall"), Upsert(G1, Classification("IfcDoor")));

        Assert.Equal(["IfcDoor"], seen);
        Assert.Equal([Hooks.ClassificationUpserted, Hooks.ClassificationUpserted, Hooks.ClassificationDeleted],
            (await _projection.RowsAsync<HandledEvent>()).OrderBy(h => h.Id).Select(h => h.Hook));
    }

    [Fact]
    public async Task Batch_HandlerFails_RollsBackTheBatchAndThePosition()
    {
        await ReadingAsync();
        await ApplyBatchAsync(1, Header(G1));
        Log.FailuresLeft = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyBatchAsync(2, Upsert(G1, Rich())));

        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedClassificationProperty>());
        Assert.Empty(await _projection.RowsAsync<ProjectedProperty>());
        Assert.Equal([Hooks.GuidelineUpserted], (await _projection.RowsAsync<HandledEvent>()).Select(h => h.Hook));
        Assert.Equal((1L, false), await CheckpointAsync());

        await ApplyBatchAsync(2, Upsert(G1, Rich()));
        Assert.Single(await RowsAsync());
        Assert.Equal(2, (await _projection.RowsAsync<HandledEvent>()).Count);
    }

    [Fact]
    public async Task Batch_WithoutCheckpoint_FailsAndWritesNothing()
    {
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 1, 0, false, Upsert(G1, Classification("IfcWall")))], Ct)));

        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task TwoReaders_OnOneDatabase_SecondFailsCleanly_NoDoubleHooks()
    {
        await ReadingAsync();
        var seen = await _projection.ProjectorAsync(p => p.ReadCheckpointAsync(Topic, Ct));

        // Both readers read the checkpoint at 0 and the same messages.
        await _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 2, seen!.Generation, false, Upsert(G1, Classification("IfcWall")))], Ct));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 2, seen!.Generation, false, Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")))], Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.SavePositionAsync(Topic, 0, seen!.Generation, 3, Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, seen, Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, null, Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.FinishRebuildAsync(Topic, 0, seen!.Generation, 2, Ct)));

        Assert.Equal(["IfcWall"], (await RowsAsync()).Select(r => r.Identifier));
        Assert.Equal(["IfcWall"], (await _projection.RowsAsync<HandledEvent>()).Select(h => h.ClassificationIdentifier));
        Assert.Equal((2L, false), await CheckpointAsync());
        var checkpoint = Assert.Single(await _projection.RowsAsync<GuidelineCheckpoint>());
        Assert.Equal((DbProjection.ConsumerGroup, Topic, 0), (checkpoint.ConsumerGroup, checkpoint.Topic, checkpoint.Partition));
    }

    [Fact]
    public async Task TwoReaders_OneEndsTheRebuildOfAnEmptyTopic_TheOtherStillRebuildingFails()
    {
        await StartRebuildAsync("a");
        var seen = (await _projection.ProjectorAsync(p => p.ReadCheckpointAsync(Topic, Ct)))!;

        // The first reader ends the rebuild at the same position; the second still takes it for a rebuild.
        await FinishRebuildAsync(0);
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 1, seen.Generation, rebuilding: true, Upsert(G1, Classification("IfcWall")))], Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, seen, Ct)));

        // Its batch would have kept the state before it and raised no hook.
        await ApplyBatchAsync(1, Upsert(G1, Classification("IfcWall")));
        Assert.Equal([("IfcWall", true)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
    }

    [Fact]
    public async Task Unchanged_GetsOnlyTheNewGeneration_WithoutHook_AndTheSameGenerationWritesNothing()
    {
        await ReadingAsync();
        await ApplyBatchAsync(2, Header(G1), Upsert(G1, Rich()));
        var (written, _) = await StampAsync();
        Log.Clear();

        var second = await StartRebuildAsync("b");
        await ApplyBatchAsync(2, Header(G1), Upsert(G1, Rich()));
        await FinishRebuildAsync(3);

        Assert.Empty(Log.Batches);
        Assert.Equal((G1, "IfcWall", second), Assert.Single(await RowsAsync()));
        Assert.Equal(second, await _projection.DbAsync(db => db.Set<ProjectedGuideline>().Select(g => EF.Property<long>(g, "Generation")).SingleAsync(Ct)));
        var (updatedAt, version) = await StampAsync();
        Assert.Equal(written, updatedAt);

        // The same content and generation again: the rows are not written at all.
        await ApplyBatchAsync(5, Header(G1), Upsert(G1, Rich()));
        Assert.Equal(version, (await StampAsync()).Version);
    }

    [Fact]
    public async Task Rebuild_OverUncompactedHistory_EmitsOnlyNetChanges()
    {
        await ReadingAsync();
        await ApplyBatchAsync(6, Header(G1, "IFC"), Header(G2, "Old"),
            Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Width", "Pset_A"))), Upsert(G1, Classification("IfcDoor", ("Width", null))),
            Upsert(G1, Classification("IfcSlab")), Upsert(G1, Classification("IfcBeam")));
        Log.Clear();

        // The topic again from its start, with every intermediate state of the last hour.
        await StartRebuildAsync("b");
        await ApplyBatchAsync(5, Header(G1, "IFC old"), Upsert(G1, Classification("IfcWall")), Delete(G1, "IfcDoor"),
            Upsert(G1, Classification("IfcColumn", ("Height", null))), Upsert(G1, Classification("IfcSlab", ("Depth", null))));
        await ApplyBatchAsync(12, Header(G1, "IFC"), Delete(G1, "IfcWall"), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Depth", null))),
            Upsert(G1, Classification("IfcDoor", ("Width", null))), Delete(G1, "IfcColumn"), Upsert(G1, Classification("IfcSlab")), Upsert(G1, Classification("IfcRoof")));
        Assert.Empty(Log.Batches);

        await FinishRebuildAsync(13);

        // Header G1 renamed and back; G2 not on the topic. Wall: Width dropped, Depth added. Door deleted and
        // recreated as before, column created and deleted, slab changed and changed back, beam not on the topic.
        Assert.Equal(2, Log.Batches.Count);
        Assert.Empty(Log.Of<GuidelineUpsertedChange>());
        Assert.Equal([(G2, "Old")], Log.Of<GuidelineDeletedChange>().Select(c => (c.GuidelineId, c.Name)));
        Assert.Equal([("IfcRoof", true), ("IfcWall", false)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        var wall = Log.Of<ClassificationUpsertedChange>().Single(c => c.ClassificationIdentifier == "IfcWall");
        Assert.Equal(["Width"], wall.RemovedPropertyIdentifiers);
        Assert.Equal(["Height", "Depth"], wall.Classification.Properties!.Select(p => p.Property!.Identifier));
        var beam = Assert.Single(Log.Of<ClassificationDeletedChange>());
        Assert.Equal(("IfcBeam", ClassificationRemovalReason.Deleted), (beam.ClassificationIdentifier, beam.Reason));
        Assert.Equal(["IfcDoor", "IfcRoof", "IfcSlab", "IfcWall"], (await RowsAsync()).Select(r => r.Identifier));
        Assert.Equal(["Depth", "Height", "Width"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier).Order());
        Assert.Equal((13L, false), await CheckpointAsync());
        Assert.Empty(await _projection.RowsAsync<GuidelineRebuildEntry>());
        Assert.Empty(await _projection.RowsAsync<ClassificationRebuildEntry>());
    }

    [Fact]
    public async Task CrashMidRebuild_ThenResume_EmitsTheCorrectNetChanges()
    {
        await ReadingAsync();
        await ApplyBatchAsync(3, Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor", ("Width", null))), Upsert(G1, Classification("IfcSlab")));
        Log.Clear();
        await StartRebuildAsync("b");
        await ApplyBatchAsync(3, Delete(G1, "IfcWall"), Upsert(G1, Classification("IfcDoor")), Upsert(G1, Classification("IfcBeam")));

        // The process stops here; the reader resumes the rebuild at its saved position, in its generation.
        Assert.Equal((3L, true), await CheckpointAsync());
        await ApplyBatchAsync(6, Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor", ("Width", null))), Delete(G1, "IfcBeam"));
        await FinishRebuildAsync(7);

        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedClassifications);
        Assert.Equal(["IfcSlab"], call.DeletedClassifications.Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task CrashMidRebuild_ThenANewRebuild_EmitsTheNetChangesAgainstTheStateBeforeTheFirst()
    {
        await ReadingAsync();
        await ApplyBatchAsync(4, Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor", ("Width", null))), Upsert(G1, Classification("IfcSlab")));
        Log.Clear();
        var first = await StartRebuildAsync("b");
        await ApplyBatchAsync(4, Header(G1, "IFC tmp"), Delete(G1, "IfcWall"), Upsert(G1, Classification("IfcDoor")), Upsert(G1, Classification("IfcBeam", ("Depth", null))));

        // The topic was recreated meanwhile: another rebuild, over the remains of the first.
        var second = await StartRebuildAsync("c");
        Assert.True(second > first);
        await ApplyBatchAsync(4, Header(G1, "IFC 2"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")), Upsert(G1, Classification("IfcBeam")));
        await FinishRebuildAsync(5);

        Assert.Equal([(G1, false, "IFC")], Log.Of<GuidelineUpsertedChange>().Select(c => (c.GuidelineId, c.IsNew, c.PreviousName)));
        Assert.Equal([("IfcBeam", true), ("IfcDoor", false)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        Assert.Equal(["Width"], Log.Of<ClassificationUpsertedChange>().Single(c => c.ClassificationIdentifier == "IfcDoor").RemovedPropertyIdentifiers);
        Assert.Equal(["IfcSlab"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal(["IfcBeam", "IfcDoor", "IfcWall"], (await RowsAsync()).Select(r => r.Identifier));
    }

    [Fact]
    public async Task FinishRebuild_InBlocks_AHandlerFailingInALaterBlock_ResumesWithoutLosingOrRepeatingChanges()
    {
        var gone = Identifiers(BlockSize + 2);
        await ReadingAsync();
        await ApplyBatchAsync(5, [Upsert(G1, Classification("IfcWall")), .. gone.Select(id => Upsert(G1, Classification(id)))]);
        Log.Clear();
        await StartRebuildAsync("b");
        await ApplyBatchAsync(1, Upsert(G1, Classification("IfcWall", ("Height", null))));
        Log.FailWhen = c => c is ClassificationDeletedChange { ClassificationIdentifier: var id } && id == gone[^1];

        await Assert.ThrowsAsync<InvalidOperationException>(() => FinishRebuildAsync(2));

        // The first block is reported and committed; the rest, and the end of the rebuild, are not.
        Assert.Equal([BlockSize], Log.Batches.Select(b => b.UpsertedClassifications.Count + b.DeletedClassifications.Count));
        Assert.Equal((1L, true), await CheckpointAsync());

        Log.FailWhen = null;
        await FinishRebuildAsync(2);

        Assert.Equal(["IfcWall"], Log.Of<ClassificationUpsertedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal(gone, Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier).Order(StringComparer.Ordinal));
        Assert.Equal(2, Log.Batches.Count);
        Assert.Equal(["IfcWall"], (await RowsAsync()).Select(r => r.Identifier));
        Assert.Equal((2L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task FinishRebuild_ManyChangedProperties_AreReportedInCallsOfBoundedSize()
    {
        const int Properties = GuidelineProjector<SampleDbContext>.MaxReportedProperties / 2 + 1;
        ClassificationContent Large(string identifier, string set) =>
            Classification(identifier, [.. Enumerable.Range(0, Properties).Select(i => ($"P{i:D5}", (string?)set))]);
        await ReadingAsync();
        await ApplyBatchAsync(3, Upsert(G1, Large("IfcA", "Pset_A")), Upsert(G1, Large("IfcB", "Pset_A")), Upsert(G1, Large("IfcC", "Pset_A")));
        Log.Clear();
        await StartRebuildAsync("b");
        await ApplyBatchAsync(3, Upsert(G1, Large("IfcA", "Pset_B")), Upsert(G1, Large("IfcB", "Pset_B")), Upsert(G1, Large("IfcC", "Pset_B")));

        await FinishRebuildAsync(4);

        Assert.Equal(["IfcA", "IfcB", "IfcC"], Log.Batches.Select(b => Assert.Single(b.UpsertedClassifications).ClassificationIdentifier));
        Assert.All(Log.Of<ClassificationUpsertedChange>(), c => Assert.Equal(Properties, c.Classification.Properties!.Count));
        Assert.Equal(["Pset_B"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(s => s.Identifier));
    }

    [Fact]
    public async Task Rebuild_ThatWritesNothing_DeletesEverything_WhenFinished()
    {
        await ReadingAsync();
        await ApplyBatchAsync(3, Header(G1, "IFC"), Upsert(G1, Classification("IfcDoor", ("Width", "Pset_D"))), Upsert(G1, Rich()));
        Log.Clear();
        await StartRebuildAsync("b");

        await FinishRebuildAsync(4);

        Assert.Equal([(G1, "IFC")], Log.Of<GuidelineDeletedChange>().Select(c => (c.GuidelineId, c.Name)));
        Assert.Equal(["IfcDoor", "IfcWall"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedGuideline>());
        Assert.Empty(await _projection.RowsAsync<ProjectedClassificationProperty>());
        Assert.Empty(await _projection.RowsAsync<ProjectedProperty>());
        Assert.Empty(await _projection.RowsAsync<ProjectedPropertySet>());
        Assert.Equal((4L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task StartRebuild_TakesAGenerationAboveTheCheckpointAndEveryRow()
    {
        Assert.Equal(1, await StartRebuildAsync("a"));
        await _projection.DbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE guideline_checkpoint SET generation = 7", Ct));
        await ApplyBatchAsync(1, Header(G1));

        Assert.Equal(8, await StartRebuildAsync("a"));
        Assert.Equal(9, await StartRebuildAsync("a"));
        // A checkpoint deleted by hand: still above the rows.
        await _projection.DbAsync(db => db.Database.ExecuteSqlRawAsync("DELETE FROM guideline_checkpoint", Ct));
        Assert.Equal(8, await StartRebuildAsync("a"));
    }

    [Fact]
    public void LastPerKey_KeepsTheLastMessageOfEachKeyInItsOrder()
    {
        var messages = new GuidelineEvent[] { Header(G1, "a"), Upsert(G1, Classification("IfcWall")), Delete(G1, "IfcWall"), Header(G1, "b"), Upsert(G2, Classification("IfcWall")) }
            .Select(Message).ToList();

        var last = GuidelineProjector<SampleDbContext>.LastPerKey(messages, m => m.Key);

        Assert.Equal([messages[2], messages[3], messages[4]], last);
    }

    [Fact]
    public async Task FindClassificationAsync_AfterUpsert_ReturnsExactlyTheEventContent()
    {
        var rich = Rich();
        await _projection.ApplyAsync(Header(G1), Upsert(G1, rich));

        var stored = await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcWall", Ct));

        Assert.Equal(Json(rich), Json(stored));
        Assert.Equal("", stored!.Properties![2].Definition);
        Assert.Null(stored.Properties[2].EffectiveDefinition);
        Assert.Equal("https://example.org/Height", stored.Properties[0].EffectiveDefinition);
        Assert.Null(stored.Properties[4].Assignment);
    }

    [Fact]
    public async Task ClassificationUpserted_DuplicatePropertyIdentifier_KeepsEveryEntryAndOneDefinition()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Rich()));

        var cps = (await _projection.RowsAsync<ProjectedClassificationProperty>()).OrderBy(p => p.Position).ToList();

        Assert.Equal([0, 1, 2, 3, 4, 5], cps.Select(p => p.Position));
        Assert.Equal(["Pset_A", "Pset_B"], cps.Where(p => p.PropertyIdentifier == "Height").Select(p => p.PropertySetIdentifier));
        Assert.Equal(["Color", "Height", "Level", "Note"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier).Order());
        Assert.Equal(["Pset_A", "Pset_B", "Pset_C"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(s => s.Identifier).Order());
        Assert.Equal(4, Assert.Single(await _projection.RowsAsync<ProjectedClassification>()).PropertyCount);
        // Without an identifier there is no row to reference; the content stays on the classification property.
        Assert.Null(cps[5].PropertyIdentifier);
        Assert.Equal("No identifier", GuidelineEventJson.Deserialize<PropertyContent>(cps[5].UnkeyedProperty!)!.Name);
        Assert.NotNull(cps[5].UnkeyedPropertySet);
        Assert.Null(cps[0].UnkeyedProperty);
    }

    [Fact]
    public async Task ClassificationUpserted_Replace_DropsClassificationPropertiesAndUnreferencedDefinitions()
    {
        await _projection.ApplyAsync(
            Header(G1),
            Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Width", "Pset_B"))),
            Upsert(G1, Classification("IfcDoor", ("Width", "Pset_C"))));

        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        Assert.Equal(["Height", "Width"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier).Order());
        Assert.Equal(["Pset_A", "Pset_C"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(s => s.Identifier).Order());
        var wall = await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcWall", Ct));
        Assert.Equal(["Height"], wall!.Properties!.Select(p => p.Property!.Identifier));

        await _projection.ApplyAsync(Upsert(G1, Classification("IfcDoor")));

        Assert.Equal(["Height"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier));
        Assert.Equal(["Pset_A"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(s => s.Identifier));
        Assert.Null((await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcDoor", Ct)))!.Properties);
    }

    [Fact]
    public async Task Batch_DeletesAndReplacements_RemoveExactlyWhatNothingReferencesAnyMore()
    {
        await ReadingAsync();
        await ApplyBatchAsync(4, Header(G1),
            Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Height", "Pset_A"), ("Width", "Pset_B"))),
            Upsert(G1, Classification("IfcDoor", ("Height", "Pset_A"))),
            Upsert(G1, Classification("IfcSlab", ("Width", "Pset_B"))));

        // Wall and slab let go of Width and Pset_B together; the door still uses Height and Pset_A.
        await ApplyBatchAsync(6, Delete(G1, "IfcWall"), Delete(G1, "IfcSlab"));

        Assert.Equal(["Height"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier));
        Assert.Equal(["Pset_A"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(p => p.Identifier));

        // Replaced, and the definition it drops comes back in another classification of the same batch.
        await ApplyBatchAsync(8, Upsert(G1, Classification("IfcDoor", ("Depth", "Pset_C"))), Upsert(G1, Classification("IfcBeam", ("Height", "Pset_A"))));

        Assert.Equal(["Depth", "Height"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier).Order());
        Assert.Equal(["Pset_A", "Pset_C"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(p => p.Identifier).Order());
        Assert.Equal(2, (await _projection.RowsAsync<ProjectedClassificationProperty>()).Count);
    }

    [Fact]
    public async Task ClassificationUpserted_ChangedPropertyDefinition_UpdatesTheSharedRow()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        var changed = Classification("IfcWall", ("Height", "Pset_A"));
        changed = changed with { Properties = [changed.Properties![0] with { Property = Property("Height", name: "Renamed") }] };
        await _projection.ApplyAsync(Upsert(G1, changed));

        Assert.Equal("Renamed", Assert.Single(await _projection.RowsAsync<ProjectedProperty>()).Name);
    }

    [Fact]
    public async Task ClassificationUpserted_ReferencedOnly_RemovesTheClassificationLikeADelete()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A")) with { ReferencedOnly = true }));

        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedClassificationProperty>());
        Assert.Empty(await _projection.RowsAsync<ProjectedProperty>());
        Assert.Empty(await _projection.RowsAsync<ProjectedPropertySet>());
        var removed = Assert.Single(Log.Of<ClassificationDeletedChange>());
        Assert.Equal(ClassificationRemovalReason.ReferencedOnly, removed.Reason);
        Assert.Equal(["Height"], removed.RemovedPropertyIdentifiers);
    }

    [Fact]
    public async Task ClassificationUpserted_ReferencedOnlyNeverProjected_ChangesNothing()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcRoot", ("Name", null)) with { ReferencedOnly = true }));

        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedProperty>());
        Assert.Empty(Log.Of<ClassificationDeletedChange>());
    }

    [Fact]
    public async Task GuidelineDeleted_RemovesOnlyTheHeader()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Rich()), Header(G2), Upsert(G2, Rich()));

        await _projection.ApplyAsync(DeleteGuideline(G1));

        // The classifications of the guideline have tombstones of their own.
        Assert.Equal([G2], (await _projection.RowsAsync<ProjectedGuideline>()).Select(g => g.GuidelineId));
        Assert.Equal(2, (await RowsAsync()).Count);
        Assert.Equal(Json(Rich()), Json(await _projection.CatalogAsync(c => c.FindClassificationAsync(G1, "IfcWall", Ct))));
        Assert.Equal([(G1, "Guideline")], Log.Of<GuidelineDeletedChange>().Select(c => (c.GuidelineId, c.Name)));
    }

    [Fact]
    public async Task GuidelineDeletedWithItsClassifications_RemovesEverythingOfTheGuidelineOnly()
    {
        await _projection.ApplyAsync(
            Header(G1), Upsert(G1, Rich()),
            Header(G2), Upsert(G2, Rich()), Upsert(G2, Classification("IfcDoor", ("Width", "Pset_D"))));

        await _projection.ApplyAsync(Delete(G1, "IfcWall"), DeleteGuideline(G1));

        Assert.Equal([G2], (await _projection.RowsAsync<ProjectedGuideline>()).Select(g => g.GuidelineId));
        Assert.All(await RowsAsync(), c => Assert.Equal(G2, c.GuidelineId));
        Assert.All(await _projection.RowsAsync<ProjectedClassificationProperty>(), c => Assert.Equal(G2, c.GuidelineId));
        Assert.All(await _projection.RowsAsync<ProjectedProperty>(), p => Assert.Equal(G2, p.GuidelineId));
        Assert.All(await _projection.RowsAsync<ProjectedPropertySet>(), s => Assert.Equal(G2, s.GuidelineId));
        Assert.Equal(Json(Rich()), Json(await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcWall", Ct))));
    }

    [Fact]
    public async Task ClassificationUpserted_BeforeItsHeader_IsStoredWithoutAHeader()
    {
        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        Assert.Empty(await _projection.RowsAsync<ProjectedGuideline>());
        Assert.Single(await RowsAsync());

        var header = Header(G1, "IFC 4.3") with { Version = 4 };
        await _projection.ApplyAsync(header);

        var info = await _projection.CatalogAsync(c => c.FindGuidelineAsync(G1, Ct));
        Assert.Equal((G1, "IFC 4.3", "G", "1.2", "Active", "IFC", "Domain", "4.3", 4L),
            (info!.GuidelineId, info.Name, info.Identifier, info.Version, info.Status, info.DomainIdentifier, info.DomainName, info.DomainVersion, info.PublicationVersion));
        var filled = Assert.Single(await _projection.RowsAsync<ProjectedGuideline>());
        Assert.Equal("3.0", filled.SchemaVersion);
        Assert.Equal(header, ProjectionMapping.ToEvent(filled));
    }

    [Fact]
    public async Task EveryEventDeliveredTwice_LeavesTheSameState()
    {
        GuidelineEvent[] events =
        [
            Header(G1), Upsert(G1, Rich()), Upsert(G1, Classification("IfcDoor", ("Width", "Pset_D"))),
            Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Delete(G1, "IfcDoor"),
            Header(G2), Upsert(G2, Rich()), DeleteGuideline(G2),
        ];
        await _projection.ApplyAsync(events);
        var once = await _projection.DumpAsync();

        foreach (var guidelineEvent in events)
            await _projection.ApplyAsync(guidelineEvent, guidelineEvent);

        Assert.Equal(once, await _projection.DumpAsync());
    }

    [Fact]
    public async Task Hooks_NewRenamedAndAfterAClassification_ReportIsNewAndThePreviousName()
    {
        var header = Header(G1, "IFC");
        await _projection.ApplyAsync(header, Header(G1, "IFC 4.3"), Upsert(G2, Classification("IfcWall")), Header(G2, "Second"));

        (Guid, string, bool, string?)[] expected = [(G1, "IFC", true, null), (G1, "IFC 4.3", false, "IFC"), (G2, "Second", true, null)];
        Assert.Equal(expected, Log.Of<GuidelineUpsertedChange>().Select(c => (c.GuidelineId, c.Name, c.IsNew, c.PreviousName)));
        Assert.Same(header, Log.Of<GuidelineUpsertedChange>()[0].Guideline);
    }

    [Fact]
    public async Task Hooks_ClassificationReplaced_ReportIsNewAndRemovedProperties()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Width", "Pset_A"))));
        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Depth", "Pset_A"))));

        var changes = Log.Of<ClassificationUpsertedChange>();
        Assert.Equal([true, false], changes.Select(c => c.IsNew));
        Assert.Empty(changes[0].RemovedPropertyIdentifiers);
        Assert.Equal(["Width"], changes[1].RemovedPropertyIdentifiers);
        Assert.Equal("IfcWall", changes[1].Classification.Identifier);
    }

    [Fact]
    public async Task Hooks_RemovedProperties_AreAFactOfTheirOwnKey_WhateverOtherGuidelinesUse()
    {
        await _projection.ApplyAsync(
            Header(G1), Upsert(G1, Classification("IfcWall", ("Height", null), ("Width", null), ("Depth", null))),
            Header(G2), Upsert(G2, Classification("IfcWall", ("Width", null))),
            Upsert(G1, Classification("IfcDoor", ("Depth", null))));

        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall")));

        Assert.Equal(["Depth", "Height", "Width"], Log.Of<ClassificationUpsertedChange>()[^1].RemovedPropertyIdentifiers);
    }

    [Fact]
    public async Task Hooks_DuplicateDropped_ReportNothingRemoved()
    {
        // The same property in two property sets; dropping one entry keeps the property in use.
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"), ("Height", "Pset_B"))));
        await _projection.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        Assert.Empty(Log.Of<ClassificationUpsertedChange>()[^1].RemovedPropertyIdentifiers);
        Assert.Equal(["Pset_A"], (await _projection.RowsAsync<ProjectedPropertySet>()).Select(s => s.Identifier));
    }

    [Fact]
    public async Task Hooks_DeletedClassification_ReportsTheRemovedPropertiesOnceAndTheCatalogAnswersAcrossKeys()
    {
        await _projection.ApplyAsync(
            Header(G1), Upsert(G1, Classification("IfcWall", ("Height", null), ("Width", null))),
            Header(G2), Upsert(G2, Classification("IfcWall", ("Width", null))));

        await _projection.ApplyAsync(Delete(G1, "IfcWall"), Delete(G2, "IfcWall"), Delete(G2, "IfcWall"));

        var removals = Log.Of<ClassificationDeletedChange>();
        Assert.Equal(
            [(G1, ClassificationRemovalReason.Deleted, "Height,Width"), (G2, ClassificationRemovalReason.Deleted, "Width")],
            removals.Select(r => (r.GuidelineId, r.Reason, string.Join(",", r.RemovedPropertyIdentifiers))));
        // Whether another guideline still defines the identifier is a question across keys, for OnCaughtUpAsync.
        Assert.False(await _projection.CatalogAsync(c => c.IsClassificationDefinedAsync("IfcWall", TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Hooks_UnchangedContentWrittenDifferently_IsNoChange_AChangedEmbeddedDefinitionIs()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));
        var stored = GuidelineEventJson.SerializeToUtf8Bytes(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));
        var node = System.Text.Json.Nodes.JsonNode.Parse(stored)!.AsObject();
        // Other property order and a property of a newer contract version.
        var reordered = new System.Text.Json.Nodes.JsonObject { ["Classification"] = node["Classification"]!.DeepClone(), ["GuidelineId"] = node["GuidelineId"]!.DeepClone(), ["Since"] = "2027" };
        Log.Clear();

        await _projection.ApplyAsync((ClassificationUpserted)GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "IfcWall"), GuidelineEventTypes.ClassificationUpserted,
            System.Text.Encoding.UTF8.GetBytes(reordered.ToJsonString()))!);
        Assert.Empty(Log.Batches);

        var renamed = Classification("IfcWall", ("Height", "Pset_A"));
        renamed = renamed with { Properties = [renamed.Properties![0] with { Property = renamed.Properties[0].Property! with { Name = "Height, renamed" } }] };
        await _projection.ApplyAsync(Upsert(G1, renamed));
        Assert.Equal("Height, renamed", Assert.Single(Log.Of<ClassificationUpsertedChange>()).Classification.Properties![0].Property!.Name);
    }

    [Fact]
    public async Task TestApi_Upserted_StoresTheGuidelineAndRaisesTheHook()
    {
        await _projection.ApplyAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))));

        var header = Assert.Single(await _projection.RowsAsync<ProjectedGuideline>());
        Assert.Equal((G1, "IFC"), (header.GuidelineId, header.Name));
        Assert.Equal([(G1, "IfcWall", 0L)], await RowsAsync());
        Assert.Equal([(G1, "IFC", true)], Log.Of<GuidelineUpsertedChange>().Select(c => (c.GuidelineId, c.Name, c.IsNew)));
        Assert.Equal([(G1, "IfcWall", true)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.GuidelineId, c.ClassificationIdentifier, c.IsNew)));
    }

    [Fact]
    public async Task TestApi_UpsertedAgain_ReplacesOnlyChangedContent_AndRaisesTheHookOnlyThen()
    {
        await _projection.ApplyAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Upsert(G1, Classification("IfcDoor")));

        await _projection.ApplyAsync(Header(G1, "IFC 4.3"), Upsert(G1, Classification("IfcWall", ("Width", "Pset_A"))), Upsert(G1, Classification("IfcDoor")));

        Assert.Equal("IFC 4.3", Assert.Single(await _projection.RowsAsync<ProjectedGuideline>()).Name);
        Assert.Equal(["Width"], (await _projection.RowsAsync<ProjectedProperty>()).Select(p => p.Identifier));
        Assert.Equal([(true, (string?)null), (false, "IFC")], Log.Of<GuidelineUpsertedChange>().Select(c => (c.IsNew, c.PreviousName)));
        Assert.Equal([("IfcWall", true), ("IfcDoor", true), ("IfcWall", false)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
    }

    [Fact]
    public async Task TestApi_Deleted_RemovesTheRows_AndRaisesTheHookOnlyWhenHeld()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Upsert(G1, Classification("IfcDoor")));

        await _projection.ApplyAsync(Delete(G1, "IfcWall"), Delete(G1, "IfcSlab"), DeleteGuideline(G1), DeleteGuideline(G2));

        Assert.Equal(["IfcDoor"], (await RowsAsync()).Select(r => r.Identifier));
        Assert.Empty(await _projection.RowsAsync<ProjectedGuideline>());
        Assert.Empty(await _projection.RowsAsync<ProjectedProperty>());
        Assert.Equal(["IfcWall"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal([G1], Log.Of<GuidelineDeletedChange>().Select(c => c.GuidelineId));
    }

    [Fact]
    public async Task TestApi_HandlerFails_RollsBackTheProjectionAndTheHandlersWrites()
    {
        Log.FailuresLeft = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _projection.ApplyAsync(Upsert(G1, Rich())));

        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedClassificationProperty>());
        Assert.Empty(await _projection.RowsAsync<HandledEvent>());
    }

    [Fact]
    public async Task Hook_ThrowsATransientException_ReachesTheCallerWrappedInAnInvalidOperationException()
    {
        Log.OnCall = (_, _) => throw new TimeoutException("Simulated timeout.");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => _projection.ApplyAsync(Upsert(G1, Rich())));

        Assert.IsType<TimeoutException>(exception.GetBaseException());
        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<HandledEvent>());
    }

    [Fact]
    public async Task Hook_ThrowsAnotherException_ReachesTheCallerAsIs()
    {
        Log.OnCall = (_, _) => throw new ArgumentException("Simulated failure.");

        await Assert.ThrowsAsync<ArgumentException>(() => _projection.ApplyAsync(Upsert(G1, Rich())));

        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Hook_WithRetryOnFailure_ATransientExceptionRetriesTheWholeBatchHooksIncluded()
    {
        await _projection.DisposeAsync();
        _projection = await DbProjection.CreateAsync(containers, retryOnFailure: true);
        var calls = 0;
        Log.OnCall = (_, _) => ++calls == 1 ? throw new TimeoutException("Simulated timeout.") : Task.CompletedTask;

        await _projection.ApplyAsync(Upsert(G1, Rich()));

        Assert.Equal(2, calls);
        Assert.Equal([(G1, "IfcWall", 0L)], await RowsAsync());
        Assert.Single(await _projection.RowsAsync<HandledEvent>(), h => h.Hook == Hooks.ClassificationUpserted);
        Assert.Single(Log.Batches);
    }

    [Fact]
    public async Task TestApi_FailedAndRetriedInOneScope_WritesTheEventAndTheHandlerRowOnce()
    {
        await _projection.ApplyAsync(Header(G1));
        Log.FailuresLeft = 1;

        await using (var scope = _projection.Services.CreateAsyncScope())
        {
            var projector = scope.ServiceProvider.GetRequiredService<Testing.IGuidelineProjector>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => projector.ApplyAsync(Upsert(G1, Rich()), Ct));
            await projector.ApplyAsync(Upsert(G1, Rich()), Ct);
        }

        Assert.Equal(Json(Rich()), Json(await _projection.CatalogAsync(c => c.FindClassificationAsync(G1, "IfcWall", Ct))));
        Assert.Single(await _projection.RowsAsync<HandledEvent>(), h => h.Hook == Hooks.ClassificationUpserted);
    }

    [Fact]
    public async Task TestApi_InTheCallersTransaction_KeepsItOpen()
    {
        await using var scope = _projection.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var projector = scope.ServiceProvider.GetRequiredService<Testing.IGuidelineProjector>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);

        await projector.ApplyAsync(Header(G1), Ct);
        await projector.ApplyAsync(Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Ct);
        await projector.ApplyAsync(Delete(G1, "IfcWall"), Ct);
        await projector.ApplyAsync(Upsert(G1, Classification("IfcDoor")), Ct);

        Assert.Same(transaction, db.Database.CurrentTransaction);
        await transaction.RollbackAsync(Ct);
        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedGuideline>());
    }

    [Fact]
    public async Task TestApi_DuringARebuild_WritesItsGeneration_SoTheSweepKeepsIt()
    {
        var generation = await StartRebuildAsync("a");

        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall")));
        Assert.Empty(Log.Batches);
        await FinishRebuildAsync(1);

        Assert.Equal([(G1, "IfcWall", generation)], await RowsAsync());
        Assert.Equal([("IfcWall", true)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        Assert.Equal([(G1, true)], Log.Of<GuidelineUpsertedChange>().Select(c => (c.GuidelineId, c.IsNew)));
    }

    [Fact]
    public async Task CaughtUp_TellsTheHandlersTheTopic()
    {
        await ReadingAsync();

        await _projection.ProjectorAsync(p => p.CaughtUpAsync(Topic, Ct));

        Assert.Equal([Topic], Log.CaughtUp);
    }

    public static TheoryData<GuidelineEvent> SkippedEvents() =>
    [
        new GuidelineUpserted(),
        new GuidelineUpserted { Name = "IFC" },
        new ClassificationUpserted { GuidelineId = G1, Classification = new ClassificationContent() },
        new ClassificationUpserted { Classification = Classification("IfcWall") },
        new ClassificationUpserted { GuidelineId = G1, Classification = null! },
        new ClassificationDeleted { GuidelineId = G1 },
        new ClassificationDeleted { ClassificationIdentifier = "IfcWall" },
        new GuidelineDeleted(),
    ];

    [Theory]
    [MemberData(nameof(SkippedEvents))]
    public async Task TestApi_EventTheReaderWouldSkip_ThrowsFormatException(GuidelineEvent guidelineEvent)
    {
        await Assert.ThrowsAsync<FormatException>(() => _projection.ApplyAsync(guidelineEvent));

        Assert.Empty(await _projection.RowsAsync<ProjectedGuideline>());
    }

    /// <summary>A checkpoint at 0 that is not rebuilding, as after a rebuild of an empty topic.</summary>
    private async Task ReadingAsync()
    {
        await StartRebuildAsync("a");
        await FinishRebuildAsync(0);
        Log.Clear();
    }

    private Task<long> StartRebuildAsync(string topicId) => _projection.ProjectorAsync(async p =>
        await p.StartRebuildAsync(Topic, topicId, 0, await p.ReadCheckpointAsync(Topic, Ct), Ct));

    /// <summary>Applies a batch from the stored position to <paramref name="next"/>, as the reader does.</summary>
    private Task ApplyBatchAsync(long next, params GuidelineEvent[] events) => _projection.ProjectorAsync(async p =>
    {
        var checkpoint = (await p.ReadCheckpointAsync(Topic, Ct))!;
        await p.ApplyAsync([Batch(checkpoint.NextOffset, next, checkpoint.Generation, checkpoint.Rebuilding, events)], Ct);
    });

    private Task FinishRebuildAsync(long next) => _projection.ProjectorAsync(async p =>
    {
        var checkpoint = (await p.ReadCheckpointAsync(Topic, Ct))!;
        await p.FinishRebuildAsync(Topic, checkpoint.NextOffset, checkpoint.Generation, next, Ct);
    });

    private static TopicBatch Batch(long from, long next, long generation, bool rebuilding, params GuidelineEvent[] events) =>
        new(Topic, from, next, generation, rebuilding, events.Select(Message).ToList());

    private async Task<(long Next, bool Rebuilding)> CheckpointAsync()
    {
        var checkpoint = Assert.Single(await _projection.RowsAsync<GuidelineCheckpoint>());
        return (checkpoint.NextOffset, checkpoint.Rebuilding);
    }

    /// <summary>When the classification last changed its content, and the row versions of the classification and the header.</summary>
    private async Task<(DateTimeOffset UpdatedAt, string Version)> StampAsync()
    {
        var updatedAt = Assert.Single(await _projection.RowsAsync<ProjectedClassification>()).UpdatedAt;
        var version = await _projection.DbAsync(db => db.Database.SqlQueryRaw<string>(
            "SELECT (SELECT string_agg(xmin::text, ',') FROM guideline_classification) || '/' || (SELECT string_agg(xmin::text, ',') FROM guideline_guideline) AS \"Value\"")
            .SingleAsync(Ct));
        return (updatedAt, version);
    }

    private Task<List<(Guid GuidelineId, string Identifier, long Generation)>> RowsAsync() => _projection.DbAsync(async db =>
    {
        var rows = await db.Set<ProjectedClassification>().OrderBy(c => c.GuidelineId).ThenBy(c => c.Identifier)
            .Select(c => new { c.GuidelineId, c.Identifier, Generation = EF.Property<long>(c, "Generation") })
            .ToListAsync(Ct);
        return rows.Select(r => (r.GuidelineId, r.Identifier, r.Generation)).ToList();
    });
}
