// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.Concurrent;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Gaeco.Guideline.Contracts;
using static Gaeco.Guideline.Projection.Tests.TestEvents;

namespace Gaeco.Guideline.Projection.Tests;

/// <summary>The reader against a real broker with transactions, and PostgreSQL. One topic: the tests of this class run one by one.</summary>
public sealed class GuidelineProjectionKafkaTests(Containers containers) : IAsyncLifetime
{
    /// <summary>What the reader logs while an empty topic is kept from replacing the guidelines.</summary>
    private const string HoldMessage = "holds no message";

    private const string Topic = GuidelineTopics.Guidelines;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly string _connectionString = containers.SkipReason is null ? containers.NewDatabase() : "";
    private readonly string _group = $"group_{Guid.NewGuid():N}";
    private readonly List<IHost> _hosts = [];
    private IHost? _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HandlerLog Log { get; } = new();

    private LogCapture Logs { get; } = new();

    private GuidelineProjectionProgress Progress => _host!.Services.GetRequiredService<IGuidelineProjectionProgress>().Current;

    private GuidelineTopicProgress TopicProgress => Progress.Topics[Topic];

    public async ValueTask InitializeAsync()
    {
        if (containers.SkipReason is not null)
            return;
        await DeleteTopicAsync();
        await CreateTopicAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }

    [Fact]
    public async Task AbortedTransaction_StaysInvisible()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendAsync(Header(G1), Upsert(G1, Classification("IfcWall")));
        await SendAsync(abort: true, Upsert(G1, Classification("IfcDoor")), Delete(G1, "IfcWall"));
        await SendAsync(Upsert(G1, Classification("IfcSlab")));

        await WaitUntilAsync(Key(G1, "IfcSlab"), Key(G1, "IfcWall"));
        Assert.Empty(Log.Of<ClassificationDeletedChange>());
        Assert.DoesNotContain("IfcDoor", Log.Of<ClassificationUpsertedChange>().Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task OpenTransaction_IsNotCaughtUpUntilItIsCommitted()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1));
        await WaitUntilAsync();

        using var producer = Producer();
        producer.BeginTransaction();
        await ProduceAsync(producer, Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        // read_committed: nothing of the open transaction is delivered.
        Assert.Empty(await ProjectedAsync());

        producer.CommitTransaction();
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
    }

    [Fact]
    public async Task Tombstones_DeleteTheHeaderAndEveryClassification_AndFireTheDeletionHooks()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1), Upsert(G1, Classification("IfcWall", ("Height", "Pset_A"))), Upsert(G1, Classification("IfcDoor")));
        await SendAsync(Header(G2), Upsert(G2, Classification("IfcWall", ("Height", "Pset_A"))));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"), Key(G2, "IfcWall"));

        await SendAsync(Delete(G1, "IfcDoor"), Delete(G1, "IfcWall"), DeleteGuideline(G1));

        await WaitUntilAsync(Key(G2, "IfcWall"));
        await using var db = NewDb();
        Assert.Equal([G2], await db.Set<ProjectedGuideline>().Select(g => g.GuidelineId).ToListAsync(Ct));
        Assert.Equal([G2], await db.Set<ProjectedProperty>().Select(p => p.GuidelineId).ToListAsync(Ct));
        var call = Log.Batches[^1];
        Assert.Equal(["IfcDoor", "IfcWall"], call.DeletedClassifications.Select(c => c.ClassificationIdentifier));
        Assert.Equal([G1], call.DeletedGuidelines.Select(c => c.GuidelineId));
    }

    [Fact]
    public async Task ClassificationBeforeItsHeader_IsStored()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));
        await SendAsync(Header(G1, "IFC"));

        await WaitForAsync(async () => (await ProjectedHeadersAsync()).SequenceEqual([(G1, "IFC")]), "the header");
    }

    [Fact]
    public async Task UnknownEventType_IsSkippedQuietly()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(GuidelineEventKeys.Guideline(G1), "GuidelinePublished", "{}");
        await SendAsync(Upsert(G1, Classification("IfcWall")));

        await WaitUntilAsync(Key(G1, "IfcWall"));
        Assert.DoesNotContain(Logs.Messages, m => m.Contains("Skipping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UndecodableMessage_IsSkipped_ReaderContinues()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(GuidelineEventKeys.Classification(G1, "IfcWall"), GuidelineEventTypes.ClassificationUpserted, "not json");
        await SendRawAsync("node/x", GuidelineEventTypes.ClassificationUpserted, "{\"Classification\":{\"Identifier\":\"x\"}}");
        await SendRawAsync(GuidelineEventKeys.Classification(G1, "IfcDoor"), GuidelineEventTypes.ClassificationUpserted, "{\"Classification\":null}");
        await SendAsync(Upsert(G1, Classification("IfcSlab")));

        await WaitUntilAsync(Key(G1, "IfcSlab"));
        Assert.Equal(3, Logs.Messages.Count(m => m.StartsWith($"Skipping {Topic} [[0]] @", StringComparison.Ordinal)));
        Assert.Contains(Logs.Messages, m => m.Contains("(ClassificationUpserted, key node/x)", StringComparison.Ordinal) && m.Contains("no classification key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeyNotBodyId_IsSkipped()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(GuidelineEventKeys.Classification(G1, "IfcWall"), GuidelineEventTypes.ClassificationUpserted, Json(Upsert(G2, Classification("IfcWall"))));
        await SendAsync(Upsert(G1, Classification("IfcSlab")));

        await WaitUntilAsync(Key(G1, "IfcSlab"));
        Assert.Contains(Logs.Messages, m => m.Contains($"key {GuidelineEventKeys.Classification(G1, "IfcWall")}): The body names classification IfcWall of guideline {G2}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rebuild_OverUncompactedHistory_EmitsOnlyNetChanges()
    {
        containers.SkipWithoutDocker();
        // Deleted and recreated, changed and changed back: the topic keeps it all until compaction.
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await SendAsync(Delete(G1, "IfcWall"));
        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await SendAsync(Upsert(G1, Classification("IfcDoor") with { Name = "Changed" }), Header(G1, "IFC changed"));
        await SendAsync(Upsert(G1, Classification("IfcDoor")), Header(G1, "IFC"));
        await StartAsync();
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Assert.Equal([("IfcDoor", true), ("IfcWall", true)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        Assert.Equal([(G1, "IFC")], Log.Of<GuidelineUpsertedChange>().Select(c => (c.GuidelineId, c.Name)));
        Assert.Empty(Log.Of<ClassificationDeletedChange>());
        await StopAsync();

        // Another topic id: the next start reads all of it again.
        await ExecuteAsync("UPDATE guideline_checkpoint SET topic_id = 'another'");
        await SendAsync(Upsert(G1, Classification("IfcSlab")), Delete(G1, "IfcDoor"));
        Log.Clear();
        await StartAsync();

        await WaitUntilAsync(Key(G1, "IfcSlab"), Key(G1, "IfcWall"));
        Assert.Empty(Log.Of<GuidelineUpsertedChange>());
        Assert.Equal([("IfcSlab", true)], Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
        Assert.Equal(["IfcDoor"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task CrashMidRebuild_ThenRestart_EmitsTheCorrectNetChanges()
    {
        containers.SkipWithoutDocker();
        await SendAsync(Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await StartAsync();
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        await StopAsync();
        await ExecuteAsync("UPDATE guideline_checkpoint SET topic_id = 'another'");
        await SendAsync(Upsert(G1, Classification("IfcSlab")), Delete(G1, "IfcWall"));
        Log.Clear();

        // The end of the rebuild fails once; the reader restarts and resumes the rebuild.
        Log.FailuresLeft = 1;
        await StartAsync();

        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcSlab"));
        Assert.Equal(["IfcSlab"], Log.Of<ClassificationUpsertedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal(["IfcWall"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Contains(Logs.Messages, m => m.Contains("restarting in 1 s", StringComparison.Ordinal));
        Assert.Null(Progress.LastError);
        // The failed call's writes were rolled back.
        var handled = await HandledAsync();
        Assert.Equal(["IfcWall"], handled.Where(h => h.Hook == Hooks.ClassificationDeleted).Select(h => h.ClassificationIdentifier));
        Assert.Single(handled, h => h.ClassificationIdentifier == "IfcSlab");
    }

    [Fact]
    public async Task TwoReaders_OnOneDatabase_NoDoubleHooks()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        var second = await StartHostAsync();
        var identifiers = Identifiers(20);

        foreach (var identifier in identifiers)
            await SendAsync(Upsert(G1, Classification(identifier)));
        await SendAsync(Delete(G1, identifiers[0]));

        await WaitUntilAsync([.. identifiers.Skip(1).Select(id => Key(G1, id))]);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        var handled = await HandledAsync();
        Assert.Equal(identifiers.Count + 1, handled.Count);
        Assert.Equal(identifiers, handled.Where(h => h.Hook == Hooks.ClassificationUpserted).Select(h => h.ClassificationIdentifier!).Order(StringComparer.Ordinal));
        Assert.Contains(Logs.Messages, m => m.Contains("Another reader moved the read position", StringComparison.Ordinal));
        Assert.False(second.Services.GetRequiredService<IGuidelineProjectionProgress>().Current.Rebuilding);
    }

    [Fact]
    public async Task RecreatedTopic_KeepsWhatComesBack_AndDeletesWhatIsGoneOnlyAtTheEnd()
    {
        containers.SkipWithoutDocker();
        var kept = Identifiers(1200);
        var gone = Identifiers(50, start: 1200);
        await StartAsync();
        await SendAsync([Header(G1, "IFC"), .. kept.Concat(gone).Select(id => Upsert(G1, Classification(id)))]);
        await WaitUntilCaughtUpAsync(kept.Count + gone.Count);
        var oldTopicId = (await CheckpointAsync()).TopicId;
        await StopAsync();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        Log.Clear();

        // Watches the classifications that come back: none may be missing at any time.
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fewest = int.MaxValue;
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                await using var db = NewDb();
                var count = await db.Set<ProjectedClassification>().CountAsync(c => kept.Contains(c.Identifier), CancellationToken.None);
                fewest = Math.Min(fewest, count);
                await Task.Delay(10, CancellationToken.None);
            }
        }, CancellationToken.None);
        // A deletion before the whole republish was applied would see fewer of it.
        var republishedAtDeletion = new ConcurrentBag<int>();
        Log.OnCall = async (db, call) =>
        {
            if (call.DeletedClassifications.Count > 0)
                republishedAtDeletion.Add(await db.Set<ProjectedClassification>().CountAsync(c => c.Name!.StartsWith("Republished "), CancellationToken.None));
        };

        await StartAsync();
        await WaitForLogAsync(HoldMessage);
        Assert.Equal(new GuidelineTopicProgress { Rebuilding = true }, TopicProgress);

        // The GuidelineService republishes in one transaction, read in several batches.
        await SendAsync([Header(G1, "IFC"), .. kept.Select(id => Upsert(G1, Classification(id) with { Name = "Republished " + id }))]);
        await WaitUntilCaughtUpAsync(kept.Count);
        watching.Cancel();
        await watcher;

        Assert.Equal(kept.Count, fewest);
        Assert.Equal(gone, Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.NotEmpty(republishedAtDeletion);
        Assert.All(republishedAtDeletion, count => Assert.Equal(kept.Count, count));
        Assert.Equal(kept, Log.Of<ClassificationUpsertedChange>().Where(c => !c.IsNew).Select(c => c.ClassificationIdentifier));
        Assert.Empty(Log.Of<GuidelineUpsertedChange>());
        var checkpoint = await CheckpointAsync();
        Assert.NotEqual(oldTopicId, checkpoint.TopicId);
        Assert.False(checkpoint.Rebuilding);
        Assert.Equal(new GuidelineTopicProgress { CaughtUp = true, Position = checkpoint.NextOffset }, TopicProgress);
    }

    [Fact]
    public async Task RecreatedEmptyTopic_DeletesNothing_UntilTheServiceRepublishes()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        // Past the rebuild of the empty topic, so the hooks report in message order.
        await WaitUntilAsync();
        await SendAsync(Header(G1), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")), Upsert(G1, Classification("IfcSlab")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcSlab"), Key(G1, "IfcWall"));
        await StopAsync();
        await DeleteTopicAsync();
        await CreateTopicAsync();

        await StartAsync();
        await WaitForLogAsync(HoldMessage);
        // An aborted transaction is no message either.
        await SendAsync(abort: true, Upsert(G1, Classification("IfcBeam")));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        Assert.Equal([Key(G1, "IfcDoor"), Key(G1, "IfcSlab"), Key(G1, "IfcWall")], await ProjectedAsync());
        Assert.Empty(Log.Of<ClassificationDeletedChange>());
        Assert.Equal(new GuidelineTopicProgress { Rebuilding = true }, TopicProgress);
        Assert.True((await CheckpointAsync()).Rebuilding);

        await SendAsync(Header(G1), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor") with { Name = "Changed" }));

        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Assert.Equal(["IfcSlab"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal(
            [("IfcWall", true), ("IfcDoor", true), ("IfcSlab", true), ("IfcDoor", false)],
            Log.Of<ClassificationUpsertedChange>().Select(c => (c.ClassificationIdentifier, c.IsNew)));
    }

    [Fact]
    public async Task RecreatedTopicWithOnlyATombstone_IsNotEmpty()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        await StopAsync();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync(Delete(G1, "IfcWall"));
        await StartAsync();

        await WaitUntilAsync();
        Assert.Equal(["IfcDoor", "IfcWall"], Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier));
        Assert.Equal([G1], Log.Of<GuidelineDeletedChange>().Select(c => c.GuidelineId));
    }

    [Fact]
    public async Task TopicRecreatedWhileReading_IsRebuilt()
    {
        containers.SkipWithoutDocker();
        var old = Identifiers(600);
        var fresh = Identifiers(700, start: 1000);
        await SendAsync(Upsert(G1, Classification(old[0])));
        // Small fetches: the rest of the old topic waits in the broker while the reader is held.
        await StartAsync(o => o.ConfigureKafka = c => c.Set("queued.max.messages.kbytes", "1"));
        await WaitUntilAsync(Key(G1, old[0]));
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Log.OnCall = async (_, _) =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        await SendAsync([.. old.Skip(1).Select(id => Upsert(G1, Classification(id)))]);
        await blocked.Task.WaitAsync(Timeout, Ct);

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync([.. fresh.Select(id => Upsert(G1, Classification(id)))]);
        Log.OnCall = null;
        release.TrySetResult();

        // A fetch while the new topic is shorter than the read position fails and restarts the reader;
        // otherwise the reader reads on at the old position, and only a restart compares the topic id.
        await WaitForAsync(() => Task.FromResult(TopicProgress.Position == 701), "the reader to reach the end of the new topic");
        await StopAsync();
        await StartAsync();

        await WaitUntilAsync([.. fresh.Select(id => Key(G1, id))]);
        Assert.Contains(Logs.Messages, m => m.Contains("the topic was recreated", StringComparison.Ordinal));
        var deleted = Log.Of<ClassificationDeletedChange>().Select(c => c.ClassificationIdentifier).ToList();
        Assert.Equal(deleted.Count, deleted.Distinct().Count());
        Assert.All(deleted, id => Assert.Contains(id, old));
        Assert.Contains(old[0], deleted);
    }

    [Fact]
    public async Task TopicDeleted_WhileCaughtUpAndIdle_KeepsTheGuidelines_UntilTheTopicIsBack()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Log.Clear();

        await DeleteTopicAsync();

        // The client reports the topic gone once topic.metadata.propagation.max.ms (30 s) has passed.
        await WaitForAsync(() => Task.FromResult(TopicProgress is { Rebuilding: true, CaughtUp: false }), "the reader to see the topic gone");
        Assert.Contains(Logs.Messages, m => m.Contains("An assigned topic is gone", StringComparison.Ordinal));
        Assert.False(Progress.CaughtUp);
        Assert.Equal([Key(G1, "IfcDoor"), Key(G1, "IfcWall")], await ProjectedAsync());
        Assert.Empty(Log.Batches);

        await CreateTopicAsync();
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")));

        await WaitUntilAsync(Key(G1, "IfcWall"));
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedGuidelines);
        Assert.Empty(call.UpsertedClassifications);
        Assert.Equal(["IfcDoor"], call.DeletedClassifications.Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task TopicRecreatedEmpty_WhileIdle_KeepsTheGuidelines_UntilTheServiceRepublishes()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Log.Clear();

        await DeleteTopicAsync();
        await CreateTopicAsync();

        // The fetch at the old position is out of range.
        await WaitForLogAsync(HoldMessage);
        Assert.Contains(Logs.Messages, m => m.Contains("outside its partition", StringComparison.Ordinal));
        Assert.Equal([Key(G1, "IfcDoor"), Key(G1, "IfcWall")], await ProjectedAsync());
        Assert.Empty(Log.Batches);
        Assert.Equal(new GuidelineTopicProgress { Rebuilding = true }, TopicProgress);

        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")));

        await WaitUntilAsync(Key(G1, "IfcWall"));
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedGuidelines);
        Assert.Empty(call.UpsertedClassifications);
        Assert.Equal(["IfcDoor"], call.DeletedClassifications.Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task TopicRecreatedShorter_WhileIdle_IsRebuilt()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")), Upsert(G1, Classification("IfcSlab")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcSlab"), Key(G1, "IfcWall"));
        Log.Clear();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")));

        await WaitUntilAsync(Key(G1, "IfcWall"));
        Assert.Contains(Logs.Messages, m => m.Contains("outside its partition", StringComparison.Ordinal));
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedClassifications);
        Assert.Equal(["IfcDoor", "IfcSlab"], call.DeletedClassifications.Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task TopicRecreatedLonger_WhileIdle_IsReadOnAtTheOldPosition_UntilTheReaderRestarts()
    {
        containers.SkipWithoutDocker();
        // After the failed fetch of the deleted topic, the client waits until the new one holds more than
        // the old position, and reads on there without an error.
        await StartAsync(o => o.ConfigureKafka = c => c.Set("fetch.error.backoff.ms", "10000"));
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));
        Assert.Equal(3, TopicProgress.Position);

        await DeleteTopicAsync();
        await CreateTopicAsync();
        string[] fresh = ["IfcBeam", "IfcColumn", "IfcRoof", "IfcStair"];
        await SendAsync([Header(G2, "Brick"), .. fresh.Select(c => Upsert(G2, Classification(c)))]);

        // The topic id is compared only when the reader assigns the topic.
        await WaitUntilAsync(Key(G1, "IfcWall"), Key(G2, "IfcRoof"), Key(G2, "IfcStair"));
        Log.Clear();

        await StopAsync();
        await StartAsync();

        await WaitUntilAsync([.. fresh.Select(c => Key(G2, c))]);
        Assert.Contains(Logs.Messages, m => m.Contains("the topic was recreated", StringComparison.Ordinal));
        // Only the end of the rebuild reports, guidelines first.
        var calls = Log.Batches;
        Assert.Equal([G1], calls[0].DeletedGuidelines.Select(c => c.GuidelineId));
        Assert.Equal([G2], calls.SelectMany(c => c.UpsertedGuidelines).Select(c => c.GuidelineId));
        Assert.Equal(["IfcBeam", "IfcColumn"], calls.SelectMany(c => c.UpsertedClassifications).Select(c => c.ClassificationIdentifier).Order());
        Assert.Equal(["IfcWall"], calls.SelectMany(c => c.DeletedClassifications).Select(c => c.ClassificationIdentifier));
    }

    [Fact]
    public async Task CaughtUp_WithoutWaitingForAnEmptyFetchAnswer()
    {
        containers.SkipWithoutDocker();
        // The broker holds an empty fetch for fetch.wait.max.ms (5 s); the end is known before.
        var quick = TimeSpan.FromSeconds(4.5);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await StartAsync();
        await WaitUntilWithinAsync(quick);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, quick);

        // How soon the broker answers a held fetch once messages arrive is up to the broker, not the reader.
        await SendAsync(Header(G1, "IFC"), Upsert(G1, Classification("IfcWall")));
        await WaitUntilWithinAsync(Timeout, Key(G1, "IfcWall"));
        Assert.Equal(3, (await CheckpointAsync()).NextOffset);

        await SendAsync(Upsert(G1, Classification("IfcDoor")));
        await WaitUntilWithinAsync(Timeout, Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Assert.Equal(5, (await CheckpointAsync()).NextOffset);

        // Stopping does not wait for the fetch the broker holds.
        clock.Restart();
        await StopAsync();
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CleanStart_OnAnEmptyTopic_IsCaughtUpAtOnce()
    {
        containers.SkipWithoutDocker();
        await SendAsync(abort: true, Upsert(G1, Classification("IfcWall")));

        await StartAsync();

        await WaitUntilAsync();
        Assert.Equal(new GuidelineTopicProgress { CaughtUp = true, Position = 2 }, TopicProgress);
        var checkpoint = await CheckpointAsync();
        Assert.Equal(2, checkpoint.NextOffset);
        Assert.NotNull(checkpoint.TopicId);
        Assert.False(checkpoint.Rebuilding);
        Assert.Equal(_group, checkpoint.ConsumerGroup);
        Assert.Empty(Log.Batches);
        Assert.DoesNotContain(Logs.Messages, m => m.Contains(HoldMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CleanStart_OnAMissingTopic_IsCaughtUp_AndReadsTheTopicOnceItExists()
    {
        containers.SkipWithoutDocker();
        await DeleteTopicAsync();

        await StartAsync();

        await WaitUntilAsync();
        await using (var db = NewDb())
            Assert.Empty(await db.Set<GuidelineCheckpoint>().ToListAsync(Ct));

        await CreateTopicAsync();
        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));
    }

    [Fact]
    public async Task Restart_ResumesAtTheStoredPosition()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));
        await StopAsync();

        await SendAsync(Upsert(G1, Classification("IfcDoor")));
        await StartAsync();

        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Assert.Equal(["IfcWall", "IfcDoor"], Log.Of<ClassificationUpsertedChange>().Select(c => c.ClassificationIdentifier));
        Assert.DoesNotContain(Logs.Messages, m => m.Contains("Rebuilding", StringComparison.Ordinal) && !m.Contains("no position is stored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handlers_AreToldEachTimeTheReaderReachesTheEnd()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await WaitUntilAsync();
        var atStart = Log.CaughtUp.Count;
        Assert.True(atStart >= 1);

        await SendAsync(Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));

        Assert.True(Log.CaughtUp.Count > atStart);
        Assert.All(Log.CaughtUp, topic => Assert.Equal(GuidelineTopics.Guidelines, topic));
    }

    [Fact]
    public async Task CaughtUp_OnlyAtTheSavedEnd_AndFalseWhileABatchIsSaved()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await WaitUntilAsync();
        Assert.Equal(0, TopicProgress.Position);
        var caughtUpInHooks = new ConcurrentQueue<bool>();
        Log.OnCall = (_, _) =>
        {
            caughtUpInHooks.Enqueue(Progress.CaughtUp);
            return Task.CompletedTask;
        };

        // Each transaction ends with a commit marker: the end lies behind it.
        await SendAsync(Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));
        Assert.Equal((3L, 3L), ((await CheckpointAsync()).NextOffset, TopicProgress.Position));

        await SendAsync(Upsert(G1, Classification("IfcSlab")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcSlab"), Key(G1, "IfcWall"));
        Assert.Equal((5L, 5L), ((await CheckpointAsync()).NextOffset, TopicProgress.Position));

        // The handlers run inside the batch's transaction.
        Assert.NotEmpty(caughtUpInHooks);
        Assert.DoesNotContain(true, caughtUpInHooks);
    }

    [Fact]
    public async Task Position_IsLoadedFromTheCheckpoint_WhenTheTopicIsAssigned()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));
        await StopAsync();
        var stored = (await CheckpointAsync()).NextOffset;
        Assert.NotEqual(0, stored);
        await SendAsync(Upsert(G1, Classification("IfcDoor")));

        // Blocks the first batch after the restart, before it is saved.
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Log.OnCall = async (_, _) =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        try
        {
            await StartAsync();
            await blocked.Task.WaitAsync(Timeout, Ct);

            Assert.Equal(new GuidelineTopicProgress { Pending = 4 - stored, Position = stored }, TopicProgress);
        }
        finally
        {
            release.TrySetResult();
        }
        await WaitForAsync(() => Task.FromResult(TopicProgress.Position == 4), "the position 4");
    }

    [Fact]
    public async Task ConsumerGroup_GetsTheReadPosition_ForMonitoring()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(G1, Classification("IfcWall")), Upsert(G1, Classification("IfcDoor")));
        await WaitUntilAsync(Key(G1, "IfcDoor"), Key(G1, "IfcWall"));

        // The end of the topic, past the commit marker at 2.
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        var partition = new ConsumerGroupTopicPartitions(_group, [new TopicPartition(Topic, 0)]);
        var deadline = DateTime.UtcNow + Timeout;
        long committed;
        while ((committed = (await admin.ListConsumerGroupOffsetsAsync([partition])).Single().Partitions.Single().Offset.Value) != 3)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"The consumer group is at {committed}, expected 3.");
            await Task.Delay(200, Ct);
        }
        Assert.Equal((await CheckpointAsync()).NextOffset, TopicProgress.Position);
    }

    [Fact]
    public async Task Pending_ComesFromTheHighWatermark()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(G1, Classification("IfcWall")));
        await WaitUntilAsync(Key(G1, "IfcWall"));

        // The reader is stopped while the messages are produced, so that its first fetch already
        // answers with the end of the topic; a reader that fetches while they arrive knows only part of it.
        await StopAsync();

        // Blocks the second batch, after the first was saved.
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var calls = 0;
        Log.OnCall = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                blocked.TrySetResult();
                await release.Task;
            }
        };
        // Outside a transaction, so that the high watermark has no commit marker.
        using (var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build())
        {
            foreach (var identifier in Identifiers(3000))
            {
                var upserted = Upsert(G1, Classification(identifier));
                producer.Produce(Topic, new Message<string, byte[]>
                {
                    Key = upserted.ToKey(),
                    Value = GuidelineEventJson.SerializeToUtf8Bytes(upserted),
                    Headers = new Headers { { GuidelineEventHeaders.Type, Encoding.UTF8.GetBytes(GuidelineEventTypes.ClassificationUpserted) } },
                });
            }
            producer.Flush(Ct);
        }
        await StartAsync();
        try
        {
            await blocked.Task.WaitAsync(Timeout, Ct);

            var applied = (await CheckpointAsync()).NextOffset;
            Assert.InRange(applied, 3, 2 + GuidelineProjectionConsumer<SampleDbContext>.MaxBatchSize);
            Assert.Equal(new GuidelineTopicProgress { Pending = 3002 - applied, Position = applied }, TopicProgress);
            Assert.Equal(3002 - applied, Progress.Pending);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilCaughtUpAsync(3001);
        Assert.Equal(0, Progress.Pending);
    }

    private string BootstrapServers => containers.Kafka!.GetBootstrapAddress();

    private static string Key(Guid guidelineId, string identifier) => $"{guidelineId}/{identifier}";

    private SampleDbContext NewDb() => new(new DbContextOptionsBuilder<SampleDbContext>().UseNpgsql(_connectionString).Options);

    private async Task StartAsync(Action<GuidelineProjectionOptions>? configure = null) => _host = await StartHostAsync(configure);

    private async Task<IHost> StartHostAsync(Action<GuidelineProjectionOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddProvider(Logs);
        builder.Services.AddSingleton(Log);
        builder.Services.AddDbContext<SampleDbContext>(o => o.UseNpgsql(_connectionString));
        builder.Services.AddGuidelineProjection<SampleDbContext>(o =>
        {
            o.ConsumerGroup = _group;
            o.BootstrapServers = BootstrapServers;
            configure?.Invoke(o);
        });
        builder.Services.AddGuidelineProjectionHandler<RecordingHandler>();
        var host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync(Ct);
        return host;
    }

    private async Task StopAsync()
    {
        await _host!.StopAsync(Ct);
        _hosts.Remove(_host);
        _host.Dispose();
        _host = null;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = NewDb();
        await db.Database.ExecuteSqlRawAsync(sql, Ct);
    }

    private async Task WaitForLogAsync(string text) =>
        await WaitForAsync(() => Task.FromResult(Logs.Messages.Any(m => m.Contains(text, StringComparison.Ordinal))), $"a log message with \"{text}\"");

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>The projected classifications as guideline id/identifier, ordered.</summary>
    private async Task<List<string>> ProjectedAsync()
    {
        await using var db = NewDb();
        return (await db.Set<ProjectedClassification>().AsNoTracking().OrderBy(c => c.GuidelineId).ThenBy(c => c.Identifier)
            .Select(c => new { c.GuidelineId, c.Identifier }).ToListAsync(Ct)).Select(c => Key(c.GuidelineId, c.Identifier)).ToList();
    }

    private async Task<List<(Guid, string)>> ProjectedHeadersAsync()
    {
        await using var db = NewDb();
        return (await db.Set<ProjectedGuideline>().AsNoTracking().OrderBy(g => g.GuidelineId).ToListAsync(Ct)).Select(g => (g.GuidelineId, g.Name)).ToList();
    }

    private async Task<List<HandledEvent>> HandledAsync()
    {
        await using var db = NewDb();
        return await db.HandledEvents.AsNoTracking().ToListAsync(Ct);
    }

    /// <summary>Waits until the projection is caught up and holds exactly <paramref name="expected"/> classifications, ordered.</summary>
    private Task WaitUntilAsync(params string[] expected) => WaitUntilWithinAsync(Timeout, expected);

    /// <summary>Waits as <see cref="WaitUntilAsync"/>, at most <paramref name="timeout"/>.</summary>
    private async Task WaitUntilWithinAsync(TimeSpan timeout, params string[] expected)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var rows = await ProjectedAsync();
            if (Progress.CaughtUp && rows.SequenceEqual(expected))
                return;
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"The projection holds [{string.Join(", ", rows.Take(5))}{(rows.Count > 5 ? ", ..." : "")}] ({TopicProgress}), expected [{string.Join(", ", expected.Take(5))}].");
            await Task.Delay(200, Ct);
        }
    }

    /// <summary>Waits until the projection is caught up and holds <paramref name="count"/> classifications.</summary>
    private async Task WaitUntilCaughtUpAsync(int count)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            await using (var db = NewDb())
            {
                var rows = await db.Set<ProjectedClassification>().CountAsync(Ct);
                if (Progress.CaughtUp && rows == count)
                    return;
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"The projection holds {rows} classifications ({TopicProgress}), expected {count}.");
            }
            await Task.Delay(200, Ct);
        }
    }

    private async Task<GuidelineCheckpoint> CheckpointAsync()
    {
        await using var db = NewDb();
        return await db.Set<GuidelineCheckpoint>().AsNoTracking().SingleAsync(Ct);
    }

    private IProducer<string, byte[]?> Producer()
    {
        var producer = new ProducerBuilder<string, byte[]?>(new ProducerConfig
        {
            BootstrapServers = BootstrapServers,
            TransactionalId = "core-guideline.test",
        }).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        return producer;
    }

    private static async Task ProduceAsync(IProducer<string, byte[]?> producer, params GuidelineEvent[] events)
    {
        var sent = new List<Task>();
        foreach (var guidelineEvent in events)
        {
            var tombstone = guidelineEvent is GuidelineDeleted or ClassificationDeleted;
            var headers = new Headers();
            foreach (var (name, value) in GuidelineEventHeaders.Create(guidelineEvent.GetType().Name, "core-guideline", DateTimeOffset.UtcNow, tombstone))
                headers.Add(name, Encoding.UTF8.GetBytes(value));
            sent.Add(producer.ProduceAsync(Topic, new Message<string, byte[]?>
            {
                Key = guidelineEvent.ToKey(),
                Value = tombstone ? null : GuidelineEventJson.SerializeToUtf8Bytes(guidelineEvent),
                Headers = headers,
            }, Ct));
        }
        await Task.WhenAll(sent);
    }

    private Task SendAsync(params GuidelineEvent[] events) => SendAsync(abort: false, events);

    /// <summary>Sends the events in one transaction, as the GuidelineService does; aborts it if asked.</summary>
    private async Task SendAsync(bool abort, params GuidelineEvent[] events)
    {
        using var producer = Producer();
        producer.BeginTransaction();
        await ProduceAsync(producer, events);
        if (abort)
            producer.AbortTransaction();
        else
            producer.CommitTransaction();
    }

    private async Task SendRawAsync(string key, string eventType, string body)
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
        await producer.ProduceAsync(Topic, new Message<string, string>
        {
            Key = key,
            Value = body,
            Headers = new Headers { { GuidelineEventHeaders.Type, Encoding.UTF8.GetBytes(eventType) } },
        }, Ct);
    }

    private async Task CreateTopicAsync()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification
        {
            Name = Topic,
            NumPartitions = 1,
            ReplicationFactor = 1,
            Configs = GuidelineTopics.Configs.ToDictionary(),
        }]);
        // A new topic takes a moment to show up in the metadata.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var metadata = admin.GetMetadata(Topic, TimeSpan.FromSeconds(5));
            if (metadata.Topics.Single().Error.Code == ErrorCode.NoError && metadata.Topics.Single().Partitions.Count == 1)
                return;
            await Task.Delay(250, Ct);
        }
    }

    private async Task DeleteTopicAsync()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        try
        {
            await admin.DeleteTopicsAsync([Topic]);
        }
        catch (DeleteTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart))
        {
            return;
        }
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (admin.GetMetadata(TimeSpan.FromSeconds(5)).Topics.All(t => t.Topic != Topic))
                return;
            await Task.Delay(250, Ct);
        }
    }
}
