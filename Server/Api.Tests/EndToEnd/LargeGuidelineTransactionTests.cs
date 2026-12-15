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
using Gaeco.Guideline.Api.Messaging;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.EndToEnd;

/// <summary>
/// A real large guideline (e.g. IFC 4.3, about 1,400 classifications) published in one transaction,
/// which has to commit well within the broker's <c>transaction.max.timeout.ms</c> (15 minutes by
/// default). Runs only with <c>GAECO_LARGE_GUIDELINE</c> set to the path of a guideline file.
/// </summary>
public sealed class LargeGuidelineTransactionTests(KafkaPostgresFixture fixture) : IClassFixture<KafkaPostgresFixture>
{
    [Fact]
    public async Task LargeGuideline_IsPublishedInOneTransactionWithinTheTransactionTimeout()
    {
        var path = Environment.GetEnvironmentVariable("GAECO_LARGE_GUIDELINE");
        if (string.IsNullOrEmpty(path))
            Assert.Skip("Set GAECO_LARGE_GUIDELINE to the path of a large guideline file.");
        if (fixture.SkipReason is not null)
            Assert.Skip(fixture.SkipReason);

        await using var world = await GuidelineTopicWorld.CreateAsync(fixture);
        await world.UploadFileAsync(Guid.NewGuid(), path, "IFC 4.3");

        var watch = Stopwatch.StartNew();
        Assert.True(await world.PublishAsync());
        var publication = watch.Elapsed;

        var (transaction, messages) = world.Producer.LastTransaction;
        var topic = await world.ReadTopicAsync();
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"{new FileInfo(path).Length / 1024 / 1024} MB file: {messages} messages in one transaction of {transaction.TotalSeconds:F1} s " +
            $"(begin to commit); the whole publication, reading and checking the file included, {publication.TotalSeconds:F1} s; " +
            $"largest body {topic.Max(r => r.Message is null ? 0 : Gaeco.Guideline.Contracts.GuidelineEventJson.SerializeToUtf8Bytes(r.Message).Length) / 1024} KiB.");
        Assert.Equal(messages, topic.Count);
        Assert.True(transaction < KafkaProducer.TransactionTimeout / 3, $"The transaction took {transaction}.");
    }

    /// <summary>
    /// The republish after a read back with <c>GAECO_LARGE_GUIDELINE_COUNT</c> (default 3) copies of the
    /// large guideline: every file is read and checked inside the one transaction.
    /// </summary>
    [Fact]
    public async Task LargeGuidelines_AreRepublishedInOneTransactionWithinTheTransactionTimeout()
    {
        var path = Environment.GetEnvironmentVariable("GAECO_LARGE_GUIDELINE");
        if (string.IsNullOrEmpty(path))
            Assert.Skip("Set GAECO_LARGE_GUIDELINE to the path of a large guideline file.");
        if (fixture.SkipReason is not null)
            Assert.Skip(fixture.SkipReason);
        var count = int.TryParse(Environment.GetEnvironmentVariable("GAECO_LARGE_GUIDELINE_COUNT"), out var n) ? n : 3;

        await using var world = await GuidelineTopicWorld.CreateAsync(fixture);
        foreach (var i in Enumerable.Range(1, count))
            await world.UploadFileAsync(Guid.NewGuid(), path, $"IFC 4.3 ({i})");
        await world.PublishAsync();
        await world.RecreateTopicAsync();
        var commits = world.Producer.Commits;

        var watch = Stopwatch.StartNew();
        Assert.True(await world.SecondInstance().RunCycleAsync(TestContext.Current.CancellationToken));
        var cycle = watch.Elapsed;

        var (transaction, messages) = world.Producer.LastTransaction;
        var topic = await world.ReadTopicAsync();
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"{count} x {new FileInfo(path).Length / 1024 / 1024} MB: {messages} messages in one transaction of {transaction.TotalSeconds:F1} s " +
            $"(begin to commit); the whole cycle, reading the topic back included, {cycle.TotalSeconds:F1} s; " +
            $"peak working set of the test process {Process.GetCurrentProcess().PeakWorkingSet64 / 1024 / 1024} MB.");
        Assert.Equal(commits + 1, world.Producer.Commits);
        Assert.Equal(messages, topic.Count);
        Assert.True(transaction < KafkaProducer.TransactionTimeout / 3, $"The transaction took {transaction}.");
    }
}
