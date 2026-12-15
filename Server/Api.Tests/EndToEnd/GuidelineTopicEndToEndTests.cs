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
using Gaeco.Guideline.Api.Messaging;
using Xunit;
using static Gaeco.Guideline.Api.Tests.EndToEnd.GuidelineFile;

namespace Gaeco.Guideline.Api.Tests.EndToEnd;

/// <summary>
/// The publication and the projection package together against a real broker and PostgreSQL: every
/// way the producer's database or the topic can lose or regain state ends with every consumer holding
/// the producer's guidelines, and a consumer that starts from scratch gets the same.
/// </summary>
public sealed class GuidelineTopicEndToEndTests : IClassFixture<KafkaPostgresFixture>
{
    private static readonly Guid G1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid G2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid G3 = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid G4 = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly KafkaPostgresFixture _fixture;

    public GuidelineTopicEndToEndTests(KafkaPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A transaction a crashed instance left open keeps <c>read_committed</c> readers from reading past
    /// it. The publication initializes the producer at start, before and without the publishing lock,
    /// which aborts it at once.
    /// </summary>
    [Fact]
    public async Task Start_InitializesTheProducer_AbortingATransactionACrashedInstanceLeftOpen()
    {
        await using var world = await CreateWorldAsync();
        await world.RecreateTopicAsync();
        using var crashed = await world.LeaveTransactionOpenAsync();
        Assert.Equal(1, await world.EndOffsetAsync());
        // Another instance holds the publishing lock, so no cycle runs.
        await using var publishingLock = await world.LockPublishingAsync();

        using var publication = world.SecondInstance();
        await publication.StartAsync(Ct);
        try
        {
            // The open message at 0, the abort marker at 1. The broker itself would abort only after the
            // transaction timeout (60 s).
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (await world.EndOffsetAsync() != 2)
            {
                Assert.True(DateTime.UtcNow < deadline, "The open transaction was not aborted.");
                await Task.Delay(200, Ct);
            }
        }
        finally
        {
            await publication.StopAsync(CancellationToken.None);
        }
        Assert.Empty(await world.ReadTopicAsync());
    }

    /// <summary>
    /// A transaction right after a commit lands behind its commit marker: Kafka writes the marker
    /// before the next transaction of the same <c>transactional.id</c> can add the partition.
    /// </summary>
    [Fact]
    public async Task PublicationsRightAfterEachOther_ReadNothingBack()
    {
        await using var world = await CreateWorldAsync();
        // Nothing is recorded yet: the first cycle reads the empty topic back.
        await world.PublishAsync();
        var readBacks = world.ReadBacks;
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");

        await world.PublishAsync();
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();

        Assert.Equal(readBacks, world.ReadBacks);
        Assert.Equal(3, world.Producer.Commits);
        // Each closed by its commit marker: 0-1 and 2, 3-4 and 5, 6-7 and 8.
        Assert.Equal([0L, 1, 3, 4, 6, 7], (await world.ReadTopicAsync()).Select(r => r.Offset));
        Assert.Equal(9, (await world.PositionAsync()).NextOffset);
    }

    [Fact]
    public async Task IdleCycle_MakesNoBrokerCall()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();
        var calls = world.BrokerCalls;

        Assert.True(await world.PublishAsync());

        Assert.Equal(calls, world.BrokerCalls);
    }

    /// <summary>
    /// The topic is checked against the record when the service starts. A running instance with
    /// nothing to send does not notice a recreated topic; one that starts reads it back and publishes
    /// every guideline again.
    /// </summary>
    [Fact]
    public async Task Start_TopicDiverged_ReadsItBackAndRepublishes()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        await world.RecreateTopicAsync();
        var readBacks = world.ReadBacks;
        var commits = world.Producer.Commits;

        await world.PublishAsync();
        Assert.Equal((readBacks, commits), (world.ReadBacks, world.Producer.Commits));
        Assert.Empty(await world.ReadTopicAsync());

        Assert.True(await world.SecondInstance().RunCycleAsync(Ct));

        Assert.Equal((readBacks + 1, commits + 1), (world.ReadBacks, world.Producer.Commits));
        Assert.Equal(
            new[] { G1, G2 }.SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")) }).Order(),
            (await world.ReadTopicAsync()).Select(r => r.Key!).Order());
        var position = await world.PositionAsync();
        Assert.Equal((5L, false), (position.NextOffset, position.RepublishDue));
    }

    /// <summary>
    /// A topic recreated while the service runs shows at the next send: the first message does not get
    /// the recorded offset, so the transaction is aborted, the topic read back, and every guideline
    /// published again in one transaction.
    /// </summary>
    [Fact]
    public async Task TopicRecreatedWhileRunning_TheNextSendReadsItBackAndRepublishesInOneTransaction()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 1);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        await world.RecreateTopicAsync();
        var readBacks = world.ReadBacks;
        var commits = world.Producer.Commits;

        await world.UploadAsync(fire.Changed("C0", "changed"), "Fire");
        await world.PublishAsync();

        Assert.Equal((readBacks + 1, commits + 1), (world.ReadBacks, world.Producer.Commits));
        var topic = await world.ReadTopicAsync();
        Assert.Equal(
            new[] { G1, G2, G3 }.SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")) }).Order(),
            topic.Select(r => r.Key!).Order());
        var position = await world.PositionAsync();
        Assert.Equal((await world.EndOffsetAsync(), false), (position.NextOffset, position.RepublishDue));
        await world.WaitUntilConvergedAsync(consumer);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task FirstPublish_CreatesTheCompactedTopicAndSendsEverythingInOneTransaction()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 2), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");

        Assert.True(await world.PublishAsync());
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);

        var (partitions, configs) = await world.DescribeTopicAsync();
        Assert.Equal((1, "compact", "604800000", "3600000", "3600000"),
            (partitions, configs["cleanup.policy"], configs["delete.retention.ms"], configs["segment.ms"], configs["max.compaction.lag.ms"]));
        var topic = await world.ReadTopicAsync();
        Assert.Equal(
            [
                (GuidelineEventTypes.GuidelineUpserted, GuidelineEventKeys.Guideline(G1)),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G1, Urn("C0"))),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G1, Urn("C1"))),
                (GuidelineEventTypes.GuidelineUpserted, GuidelineEventKeys.Guideline(G2)),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G2, Urn("C0"))),
            ],
            topic.Select(r => (r.EventType, r.Key!)));
        Assert.All(topic, r => Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"], r.Headers));
        Assert.All(topic, r => Assert.Equal(("1.0", "core-guideline"), (r.HeaderValues["ce_specversion"], r.HeaderValues["ce_source"])));
        Assert.Equal(1L, Assert.IsType<GuidelineUpserted>(topic[0].Message).Version);
        // Nothing was recorded of the topic: it is read back, and everything goes out in one
        // transaction, closed by its commit marker at 5.
        Assert.Equal([0L, 1, 2, 3, 4], topic.Select(r => r.Offset));
        Assert.Equal(6, (await world.PositionAsync()).NextOffset);
        Assert.Equal(1, world.Producer.Commits);
    }

    [Fact]
    public async Task Uploads_AreOneTransactionPerGuideline()
    {
        await using var world = await CreateWorldAsync();
        await world.PublishAsync();
        await world.UploadAsync(With(G1, 2), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");

        await world.PublishAsync();

        // Each closed by its commit marker: 0-2 and 3, then 4-5 and 6.
        Assert.Equal([0L, 1, 2, 4, 5], (await world.ReadTopicAsync()).Select(r => r.Offset));
        Assert.Equal(7, (await world.PositionAsync()).NextOffset);
        Assert.Equal(2, world.Producer.Commits);
    }

    [Fact]
    public async Task DriftedTopicSettings_AreSetBack()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();

        await world.SetTopicConfigAsync("cleanup.policy", "delete");
        // Set back when the service starts.
        await world.SecondInstance().RunCycleAsync(Ct);

        Assert.Equal("compact", (await world.DescribeTopicAsync()).Configs["cleanup.policy"]);
    }

    /// <summary>
    /// After a cycle in which a publication failed, e.g. as the topic is gone, the next cycle checks the
    /// topic again; the one after that does not.
    /// </summary>
    [Fact]
    public async Task FailedCycle_TheNextCycleChecksTheTopic()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();
        await world.SetTopicConfigAsync("cleanup.policy", "delete");
        await world.UploadAsync(With(G2, 1), "Facility");
        world.Producer.BeforeSend = (_, _) => throw new InvalidOperationException("broker down");
        await world.PublishAsync();
        Assert.Equal("delete", (await world.DescribeTopicAsync()).Configs["cleanup.policy"]);
        world.Producer.BeforeSend = null;
        var readBacks = world.ReadBacks;

        await world.PublishAsync();

        Assert.Equal("compact", (await world.DescribeTopicAsync()).Configs["cleanup.policy"]);
        // The topic agrees with the record.
        Assert.Equal(readBacks, world.ReadBacks);
        var calls = world.BrokerCalls;
        await world.PublishAsync();
        Assert.Equal(calls, world.BrokerCalls);
    }

    [Fact]
    public async Task ConsumerAttachingLater_GetsTheCurrentState()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 2);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        await world.UploadAsync(fire.Without("C0").Changed("C1", "changed"), "Fire");
        await world.DeleteAsync(G2);
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();

        var consumer = await world.StartConsumerAsync("late");
        await world.WaitUntilConvergedAsync(consumer);

        // The rebuild of a new consumer reports what it holds, nothing of the history.
        Assert.Empty(consumer.Hooks.DeletedGuidelines);
        Assert.Empty(consumer.Hooks.DeletedClassifications);
        Assert.Equal([(G1, Urn("C1"), true), (G3, Urn("C0"), true)], consumer.Hooks.UpsertedClassifications.Order());
    }

    [Fact]
    public async Task GuidelineDeleted_SendsATombstoneForTheHeaderAndEachClassification()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 2), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        var end = (await world.ReadTopicAsync()).Count;

        await world.DeleteAsync(G1);
        await world.PublishAsync();

        var tombstones = (await world.ReadTopicAsync()).Skip(end).ToList();
        Assert.Equal(
            [
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(G1, Urn("C0"))),
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(G1, Urn("C1"))),
                (GuidelineEventTypes.GuidelineDeleted, GuidelineEventKeys.Guideline(G1)),
            ],
            tombstones.Select(r => (r.EventType, r.Key!)));
        Assert.All(tombstones, r => Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time"], r.Headers));
        await world.WaitUntilConvergedAsync(consumer);
        Assert.Equal([G1], consumer.Hooks.DeletedGuidelines);
        Assert.Equal([(G1, Urn("C0")), (G1, Urn("C1"))], consumer.Hooks.DeletedClassifications.Order());
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// The producer's database restored from a backup: the classification removed after the backup is
    /// in the restored file again, the guideline deleted after it is stored again, the one created
    /// after it is gone. The topic is ahead of the database: the service, started on it, reads the
    /// topic and sends an upsert for every key that differs and a tombstone for every key it no longer has.
    /// </summary>
    [Fact]
    public async Task ProducerDatabaseRestoredFromABackup_TheReconcileBringsEveryConsumerBack()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 2);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        using var naive = world.StartNaiveConsumer();
        await world.WaitUntilConvergedAsync(consumer);
        await world.BackUpProducerAsync();

        await world.UploadAsync(fire.Without("C1").Changed("C0", "changed"), "Fire");
        await world.UploadAsync(With(G4, 1), "Lighting");
        await world.DeleteAsync(G2);
        await world.PublishAsync();
        await world.WaitUntilConvergedAsync(consumer);
        var end = (await world.ReadTopicAsync()).Count;
        consumer.Hooks.Clear();

        await world.RestoreProducerAsync();
        await world.SecondInstance().RunCycleAsync(Ct);

        // Version 3 of guideline 1 with both classifications as they were, guideline 2 anew, guideline 4 tombstoned.
        var sent = (await world.ReadTopicAsync()).Skip(end).ToList();
        Assert.Equal(
            new[]
            {
                (GuidelineEventTypes.ClassificationDeleted, GuidelineEventKeys.Classification(G4, Urn("C0"))),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G1, Urn("C0"))),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G1, Urn("C1"))),
                (GuidelineEventTypes.ClassificationUpserted, GuidelineEventKeys.Classification(G2, Urn("C0"))),
                (GuidelineEventTypes.GuidelineDeleted, GuidelineEventKeys.Guideline(G4)),
                (GuidelineEventTypes.GuidelineUpserted, GuidelineEventKeys.Guideline(G1)),
                (GuidelineEventTypes.GuidelineUpserted, GuidelineEventKeys.Guideline(G2)),
            }.Order(),
            sent.Select(r => (r.EventType, r.Key!)).Order());
        Assert.Equal(3L, sent.Select(r => r.Message).OfType<GuidelineUpserted>().Single(h => h.GuidelineId == G1).Version);
        await world.WaitUntilConvergedAsync(consumer);
        Assert.Contains((G1, Urn("C1"), true), consumer.Hooks.UpsertedClassifications);
        Assert.Equal([G4], consumer.Hooks.DeletedGuidelines);
        await world.WaitUntilConvergedAsync(naive);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task TopicRecreatedWhileTheConsumerIsOffline_TheConsumerRebuilds()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        await consumer.StopAsync();

        await world.RecreateTopicAsync();
        await world.DeleteAsync(G2);
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();

        await world.StartConsumerAsync("a");
        // Guideline 2 was deleted while the topic was gone: the rebuilt projection does not hold it.
        await world.WaitUntilConvergedAsync(consumer);
        Assert.Equal([G2], consumer.Hooks.DeletedGuidelines);
        Assert.Equal([(G2, Urn("C0"))], consumer.Hooks.DeletedClassifications);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task TopicRecreatedWhileTheConsumerRuns_TheConsumerRebuilds()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);

        await world.RecreateTopicAsync();
        await world.DeleteAsync(G2);
        await world.PublishAsync();

        await world.WaitUntilConvergedAsync(consumer);
        Assert.Equal([G2], consumer.Hooks.DeletedGuidelines);
    }

    /// <summary>
    /// The broker restored from an older backup while the consumer is offline, keeping the topic id
    /// (simulated by giving the checkpoint the id of the truncated topic): the topic lost the creation
    /// of guideline 4, which was then deleted in the database. The consumer finds its checkpoint past
    /// the end of the topic and rebuilds; guideline 4 goes with the swap.
    /// </summary>
    [Fact]
    public async Task TopicLostMessagesWhileTheConsumerIsOffline_TheConsumerRebuilds()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 2);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        var kept = (await world.ReadTopicAsync()).Count;
        await world.UploadAsync(With(G4, 1), "Lighting");
        await world.PublishAsync();
        // Every rename adds a header in a transaction of its own.
        foreach (var i in Enumerable.Range(1, 4))
        {
            await world.UploadAsync(fire, $"Fire {i}");
            await world.PublishAsync();
        }
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        await consumer.StopAsync();
        var checkpoint = (await consumer.CheckpointAsync())!.NextOffset;

        await world.DeleteAsync(G4);
        await world.TruncateTopicAsync(keep: kept);
        await world.UploadAsync(fire.Changed("C0", "changed"), "Fire changed");
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();
        await consumer.SetCheckpointAsync(checkpoint, await world.TopicIdAsync());
        Assert.True(checkpoint > (await world.PositionAsync()).NextOffset);

        await world.StartConsumerAsync("a");

        await world.WaitUntilConvergedAsync(consumer);
        Assert.Equal([G4], consumer.Hooks.DeletedGuidelines);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task CrashBetweenCommitAndSave_TheTopicIsReadBackAndNothingSentTwice()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 1);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(With(G2, 1), "Facility");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);

        await world.UploadAsync(fire.Changed("C0", "changed"), "Fire");
        world.Producer.CrashAfterCommit = true;
        await world.PublishAsync();
        // Without the backoff of the failed guideline.
        await world.SecondInstance().RunCycleAsync(Ct);

        // Version 2 of guideline 1 once: the topic is ahead of the record, the read back finds it complete.
        var topic = await world.ReadTopicAsync();
        Assert.Equal(6, topic.Count);
        Assert.Equal(2, topic.Count(r => r.Key == GuidelineEventKeys.Guideline(G1)));
        await world.WaitUntilConvergedAsync(consumer);
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// A commit that requires an abort is aborted and sent again in a new transaction, which starts
    /// right behind the abort marker: the topic agrees with the record without a read back.
    /// </summary>
    [Fact]
    public async Task CommitRequiringAnAbort_IsSentAgainRightBehindTheAbortMarker()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();
        var readBacks = world.ReadBacks;
        var commits = world.Producer.Commits;

        await world.UploadAsync(With(G2, 1), "Facility");
        world.Producer.CommitsRequiringAnAbort = 1;
        Assert.True(await world.PublishAsync());

        Assert.Equal(commits + 1, world.Producer.Commits);
        // 0-1 and 2; 3-4 aborted and 5; 6-7 and 8.
        Assert.Equal([0L, 1, 6, 7], (await world.ReadTopicAsync()).Select(r => r.Offset));
        Assert.Equal(9, (await world.PositionAsync()).NextOffset);
        // An instance that starts checks the topic: it agrees with the record.
        await world.SecondInstance().RunCycleAsync(Ct);
        Assert.Equal(readBacks, world.ReadBacks);
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// A commit of unknown outcome, as after a fatal error, fails the cycle with nothing recorded. The
    /// next cycle checks the topic and reads it back: the guideline is on the topic once, whether the
    /// commit went through or not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitOfUnknownOutcome_FailsTheCycleAndTheNextChecksTheTopic(bool committed)
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();
        var position = (await world.PositionAsync()).NextOffset;
        var readBacks = world.ReadBacks;

        await world.UploadAsync(With(G2, 1), "Facility");
        world.Producer.CommitOfUnknownOutcome = committed;
        await Assert.ThrowsAsync<TransactionOutcomeUnknownException>(world.PublishAsync);
        Assert.Equal(position, (await world.PositionAsync()).NextOffset);

        Assert.True(await world.PublishAsync());

        Assert.Equal(readBacks + 1, world.ReadBacks);
        Assert.Equal(
            new[] { G1, G2 }.SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")) }).Order(),
            (await world.ReadTopicAsync()).Select(r => r.Key!).Order());
        var recorded = await world.PositionAsync();
        Assert.False(recorded.RepublishDue);
        Assert.Equal(await world.EndOffsetAsync(), recorded.NextOffset);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task TopicRecreatedDuringAPublication_TheCycleReadsItBackAndSendsEverything()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 1);
        var facility = With(G2, 1);
        await world.UploadAsync(fire, "Fire");
        await world.UploadAsync(facility, "Facility");
        await world.UploadAsync(With(G3, 1), "Acoustics");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        await world.UploadAsync(fire.Changed("C0", "changed"), "Fire");
        await world.UploadAsync(facility.Changed("C0", "changed"), "Facility");

        // Between the two guidelines the topic loses everything.
        world.Producer.BeforeSend = async (key, _) =>
        {
            if (key != GuidelineEventKeys.Guideline(G2))
                return;
            world.Producer.BeforeSend = null;
            await world.RecreateTopicAsync();
        };
        await world.PublishAsync();
        await world.SecondInstance().RunCycleAsync(Ct);

        // The new topic holds every guideline, each sent again.
        var topic = await world.ReadTopicAsync();
        Assert.Equal(
            new[] { G1, G2, G3 }.SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")) }).Order(),
            topic.Select(r => r.Key!).Order());
        await world.WaitUntilConvergedAsync(consumer);
        await world.AssertReplayConvergesAsync();
    }

    [Fact]
    public async Task TwoPublicationsAtOnce_OnlyOneSendsAndTheOrderHolds()
    {
        await using var world = await CreateWorldAsync();
        foreach (var i in Enumerable.Range(1, 8))
            await world.UploadAsync(With(new Guid(i, 0, 0, new byte[8]), 1), $"Guideline {i}");
        world.Producer.Delay = TimeSpan.FromMilliseconds(25);

        var cycles = await Task.WhenAll(world.PublishAsync(), world.SecondInstance().RunCycleAsync(Ct));

        Assert.Single(cycles, ran => ran);
        Assert.Equal(16, (await world.ReadTopicAsync()).Count);
        // The first cycle sends everything in one transaction: sixteen messages and the commit marker.
        Assert.Equal(17, (await world.PositionAsync()).NextOffset);
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
    }

    [Fact]
    public async Task LargePublication_StaysInvisibleUntilItIsCommitted()
    {
        await using var world = await CreateWorldAsync();
        // The topic first, and the consumer assigned to it, so that it reads along while the guideline goes out.
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await WaitUntilAsync(() => consumer.Progress.Current.CaughtUp);
        await world.UploadAsync(With(G1, 40), "IFC");
        world.Producer.Delay = TimeSpan.FromMilliseconds(40);

        var publish = world.PublishAsync();
        var observed = new HashSet<bool>();
        while (!publish.IsCompleted)
        {
            // Readers see nothing of the guideline while it goes out.
            observed.Add((await consumer.GuidelinesAsync()).Any(g => g.GuidelineId == G1));
            await Task.Delay(50, Ct);
        }
        await publish;

        Assert.Equal([false], observed);
        await world.WaitUntilConvergedAsync(consumer);
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// A publication that fails in the middle is aborted: no reader sees any of it, also not a plain
    /// consumer group, and the retry sends the whole publication again.
    /// </summary>
    [Fact]
    public async Task PublicationFailingInTheMiddle_IsAbortedAndSentAgainAsAWhole()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 1), "Fire");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        using var naive = world.StartNaiveConsumer();
        await world.WaitUntilConvergedAsync(consumer);

        await world.UploadAsync(With(G2, 5), "Facility");
        var sends = 0;
        world.Producer.BeforeSend = (_, _) => ++sends == 3 ? throw new InvalidOperationException("broker down") : Task.CompletedTask;
        await world.PublishAsync();
        Assert.Equal(2, (await world.ReadTopicAsync()).Count);
        world.Producer.BeforeSend = null;
        // Without the backoff of the failed guideline.
        await world.SecondInstance().RunCycleAsync(Ct);

        // The header and five classifications, once.
        Assert.Equal(8, (await world.ReadTopicAsync()).Count);
        await world.WaitUntilConvergedAsync(consumer);
        await world.WaitUntilConvergedAsync(naive);
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// The same messages on a topic with a new id: the consumer rebuilds, and as nothing differs from
    /// what it holds, it reports nothing.
    /// </summary>
    [Fact]
    public async Task Rebuild_SameContent_RaisesNoHook()
    {
        await using var world = await CreateWorldAsync();
        var fire = With(G1, 2);
        await world.UploadAsync(fire, "Fire");
        await world.PublishAsync();
        await world.UploadAsync(fire.Without("C1"), "Fire");
        await world.PublishAsync();
        await world.UploadAsync(fire, "Fire");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        await consumer.StopAsync();
        consumer.Hooks.Clear();

        await world.TruncateTopicAsync(keep: (await world.ReadTopicAsync()).Count);
        await world.SecondInstance().RunCycleAsync(Ct);
        await world.StartConsumerAsync("a");

        await world.WaitUntilConvergedAsync(consumer);
        Assert.Empty(consumer.Hooks.DeletedClassifications);
        Assert.Empty(consumer.Hooks.UpsertedClassifications);
        Assert.Empty(consumer.Hooks.DeletedGuidelines);
    }

    /// <summary>
    /// A file without element ids, read back after the topic was recreated with the same messages:
    /// the same file gives the same events, so nothing is sent and no new version is opened.
    /// </summary>
    [Fact]
    public async Task ReadBackWithoutContentChange_FileWithoutIds_SendsNoNewVersion()
    {
        await using var world = await CreateWorldAsync();
        await world.UploadAsync(With(G1, 3) with { WithoutIds = true }, "Foreign");
        await world.PublishAsync();
        var sent = (await world.ReadTopicAsync()).Count;

        await world.TruncateTopicAsync(keep: sent);
        await world.SecondInstance().RunCycleAsync(Ct);

        var topic = await world.ReadTopicAsync();
        Assert.Equal(sent, topic.Count);
        Assert.Equal(sent, (await world.PositionAsync()).NextOffset);
        var header = Assert.IsType<GuidelineUpserted>(topic[0].Message);
        Assert.StartsWith("gaeco:", header.Guideline.Id);
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
    }

    /// <summary>
    /// After a read back every guideline goes out again in one transaction: a reader with
    /// <c>read_committed</c> sees none of it or all of it.
    /// </summary>
    [Fact]
    public async Task Republish_OfSeveralGuidelines_IsOneTransaction()
    {
        await using var world = await CreateWorldAsync();
        foreach (var id in new[] { G1, G2, G3, G4 })
            await world.UploadAsync(With(id, 3), $"Guideline {id}");
        await world.PublishAsync();
        await world.RecreateTopicAsync();
        var commits = world.Producer.Commits;
        world.Producer.Delay = TimeSpan.FromMilliseconds(100);

        var publish = world.SecondInstance().RunCycleAsync(Ct);
        var seen = new HashSet<int>();
        while (!publish.IsCompleted)
            seen.Add((await world.ReadTopicAsync()).Count);
        await publish;
        seen.Add((await world.ReadTopicAsync()).Count);

        // Four headers and twelve classifications, committed at once.
        Assert.Equal([0, 16], seen.Order());
        Assert.Equal(commits + 1, world.Producer.Commits);
        var position = await world.PositionAsync();
        Assert.Equal((17L, false), (position.NextOffset, position.RepublishDue));
    }

    /// <summary>
    /// A consumer that holds data rebuilds on the recreated topic. The empty topic replaces nothing,
    /// and the republish arrives as one transaction, so the rebuild ends once, with every guideline:
    /// only the guideline deleted meanwhile gets a delete handler.
    /// </summary>
    [Fact]
    public async Task TopicRecreated_TheRebuildEndsOnceAndDeletesNoGuidelineThatComesBack()
    {
        await using var world = await CreateWorldAsync();
        foreach (var id in new[] { G1, G2, G3, G4 })
            await world.UploadAsync(With(id, 2), $"Guideline {id}");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        var before = string.Join("; ", await consumer.GuidelinesAsync());
        consumer.Hooks.Clear();

        await world.DeleteTopicAsync();
        await world.DeleteAsync(G4);
        await world.RecreateTopicAsync();
        await WaitUntilAsync(() => consumer.Progress.Current is { Rebuilding: true });
        // Time for the consumer to reach the end of the committed data between two guidelines.
        world.Producer.BeforeSend = (_, eventType) =>
            eventType == GuidelineEventTypes.GuidelineUpserted ? Task.Delay(1500, Ct) : Task.CompletedTask;

        var ends = 0;
        var rebuilding = true;
        var states = new HashSet<string>();
        var publish = world.PublishAsync();
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!publish.IsCompleted || rebuilding)
        {
            Assert.True(DateTime.UtcNow < deadline, "The rebuild did not end in time.");
            var now = consumer.Progress.Current.Rebuilding;
            if (rebuilding && !now)
                ends++;
            rebuilding = now;
            states.Add(string.Join("; ", await consumer.GuidelinesAsync()));
            await Task.Delay(10, Ct);
        }
        await publish;

        await world.WaitUntilConvergedAsync(consumer);
        Assert.Equal(1, ends);
        // The projection held the old state, then the new one, never a part of it.
        Assert.Equal(new[] { before, string.Join("; ", await world.ExpectedAsync()) }.Order(), states.Order());
        Assert.Equal([G4], consumer.Hooks.DeletedGuidelines);
        Assert.Equal([(G4, Urn("C0")), (G4, Urn("C1"))], consumer.Hooks.DeletedClassifications.Order());
        Assert.Empty(consumer.Hooks.UpsertedClassifications);
    }

    /// <summary>
    /// A republish that fails is aborted: no reader sees any of it, and the projection keeps what it
    /// holds. The next cycle sends all of it in one transaction, also after an attempt that failed
    /// before its first message reached the topic.
    /// </summary>
    [Fact]
    public async Task AbortedRepublish_StaysInvisibleAndTheNextCycleCompletesIt()
    {
        await using var world = await CreateWorldAsync();
        foreach (var id in new[] { G1, G2, G3 })
            await world.UploadAsync(With(id, 2), $"Guideline {id}");
        await world.PublishAsync();
        var consumer = await world.StartConsumerAsync("a");
        await world.WaitUntilConvergedAsync(consumer);
        consumer.Hooks.Clear();
        await world.DeleteTopicAsync();
        var commits = world.Producer.Commits;

        // In the middle of the second guideline.
        var sends = 0;
        world.Producer.BeforeSend = (_, _) => ++sends == 5 ? throw new InvalidOperationException("broker down") : Task.CompletedTask;
        await world.SecondInstance().RunCycleAsync(Ct);
        Assert.Empty(await world.ReadTopicAsync());
        Assert.True((await world.PositionAsync()).RepublishDue);

        // At the first message: nothing reaches the topic, which then agrees with the record.
        world.Producer.BeforeSend = (_, _) => throw new InvalidOperationException("broker down");
        await world.SecondInstance().RunCycleAsync(Ct);
        Assert.Empty(await world.ReadTopicAsync());
        Assert.True((await world.PositionAsync()).RepublishDue);
        Assert.Equal(commits, world.Producer.Commits);

        world.Producer.BeforeSend = null;
        await world.SecondInstance().RunCycleAsync(Ct);

        var topic = await world.ReadTopicAsync();
        Assert.Equal(
            new[] { G1, G2, G3 }
                .SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")), GuidelineEventKeys.Classification(g, Urn("C1")) })
                .Order(),
            topic.Select(r => r.Key!).Order());
        Assert.Equal(commits + 1, world.Producer.Commits);
        Assert.False((await world.PositionAsync()).RepublishDue);
        await world.WaitUntilConvergedAsync(consumer);
        Assert.Empty(consumer.Hooks.DeletedGuidelines);
        Assert.Empty(consumer.Hooks.DeletedClassifications);
        Assert.Empty(consumer.Hooks.UpsertedClassifications);
        await world.AssertReplayConvergesAsync();
    }

    /// <summary>
    /// A guideline whose file is missing, e.g. after a restore without the bucket, cannot be
    /// published; the republish leaves it out and commits the others.
    /// </summary>
    [Fact]
    public async Task Republish_FileMissing_LeavesThatGuidelineOut()
    {
        await using var world = await CreateWorldAsync();
        foreach (var id in new[] { G1, G2, G3 })
            await world.UploadAsync(With(id, 1), $"Guideline {id}");
        await world.PublishAsync();
        await world.RecreateTopicAsync();
        world.LoseFilesOf(G2);
        var commits = world.Producer.Commits;

        await world.SecondInstance().RunCycleAsync(Ct);

        Assert.Equal(
            new[] { G1, G3 }.SelectMany(g => new[] { GuidelineEventKeys.Guideline(g), GuidelineEventKeys.Classification(g, Urn("C0")) }).Order(),
            (await world.ReadTopicAsync()).Select(r => r.Key!).Order());
        Assert.Equal(commits + 1, world.Producer.Commits);
        Assert.False((await world.PositionAsync()).RepublishDue);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not become true in time.");
            await Task.Delay(100, Ct);
        }
    }

    private async Task<GuidelineTopicWorld> CreateWorldAsync()
    {
        if (_fixture.SkipReason is not null)
            Assert.Skip(_fixture.SkipReason);
        return await GuidelineTopicWorld.CreateAsync(_fixture);
    }
}
