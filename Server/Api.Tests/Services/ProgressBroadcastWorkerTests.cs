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
using Gaeco.Guideline.Api.Hubs;
using Gaeco.Guideline.Api.Services;
using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Services;

public class ProgressBroadcastWorkerTests
{
    private readonly GuidelinePublicationProgress _progress = new();
    private readonly IClientProxy _clients = Substitute.For<IClientProxy>();
    private readonly List<IReadOnlyList<PublicationProgressDto>> _sent = [];

    /// <summary>Sends that fail before the next one gets through.</summary>
    private int _failures;

    public ProgressBroadcastWorkerTests()
    {
        _clients.SendCoreAsync(ProgressHub.ProgressChangedEvent, Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (Interlocked.Decrement(ref _failures) >= 0)
                    return Task.FromException(new InvalidOperationException("hub down"));
                lock (_sent)
                    _sent.Add((IReadOnlyList<PublicationProgressDto>)call.Arg<object?[]>()[0]!);
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task ExecuteAsync_SendsWhenTheProgressReportsAChange()
    {
        await using var worker = await StartAsync();

        // Unchanged since the start: nothing to send.
        await Task.Delay(ProgressBroadcastWorker.Interval * 3, TestContext.Current.CancellationToken);
        Assert.Empty(Sent());

        _progress.CycleStarted(2);
        await WaitUntilAsync(() => Sent().Count == 1);
        await Task.Delay(ProgressBroadcastWorker.Interval * 3, TestContext.Current.CancellationToken);

        var sent = Assert.Single(Sent());
        Assert.Equal([new PublicationProgressDto("guidelines", 2, 0, null, false)], sent);
    }

    [Fact]
    public async Task ExecuteAsync_SendFailed_SendsAgainOnlyWithTheNextChange()
    {
        _failures = 1;
        await using var worker = await StartAsync();

        // The state still differs from what was sent, but nothing compares it on a timer.
        _progress.CycleStarted(2);
        await Task.Delay(ProgressBroadcastWorker.Interval * 3, TestContext.Current.CancellationToken);
        Assert.Empty(Sent());

        _progress.CycleStarted(3);
        await WaitUntilAsync(() => Sent().Count == 1);
        Assert.Equal([new PublicationProgressDto("guidelines", 3, 0, null, false)], Sent()[0]);
    }

    [Fact]
    public async Task ExecuteAsync_ReportedWithoutVisibleChange_SendsNothing()
    {
        await using var worker = await StartAsync();

        // Nothing was being published: reported, but the state is what was sent.
        _progress.CycleCompleted();
        await Task.Delay(ProgressBroadcastWorker.Interval * 2, TestContext.Current.CancellationToken);

        Assert.Empty(Sent());
    }

    [Fact]
    public async Task ExecuteAsync_ManyChanges_SendsAtMostOncePerInterval_AndTheLastState()
    {
        await using var worker = await StartAsync();
        var guideline = Guid.NewGuid();

        _progress.CycleStarted(1);
        _progress.Started(guideline);
        _progress.ChangesKnown(1000);
        _progress.BatchStarted();
        var started = DateTime.UtcNow;
        for (var i = 0; i < 1000; i++)
        {
            _progress.Sent();
            if (i % 100 == 0)
                await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        var elapsed = DateTime.UtcNow - started;
        await WaitUntilAsync(() => Sent().LastOrDefault()?[0].Applied == 1000);

        // The first change goes out at once, then at most one message per interval.
        Assert.True(Sent().Count <= 2 + (int)(elapsed / ProgressBroadcastWorker.Interval), $"{Sent().Count} messages in {elapsed}.");
        Assert.Equal(new PublicationProgressDto("guidelines", 0, 1000, guideline.ToString(), false, BatchOpen: true, BatchEvents: 1000), Sent()[^1][0]);
    }

    private async Task<RunningWorker> StartAsync()
    {
        var hub = Substitute.For<IHubContext<ProgressHub>>();
        hub.Clients.All.Returns(_clients);
        var worker = new ProgressBroadcastWorker(_progress, hub, NullLogger<ProgressBroadcastWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        // The worker takes its first snapshot and subscribes on a thread of its own.
        await Task.Delay(ProgressBroadcastWorker.Interval, TestContext.Current.CancellationToken);
        return new RunningWorker(worker);
    }

    private sealed class RunningWorker(ProgressBroadcastWorker worker) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await worker.StopAsync(CancellationToken.None);
    }

    private List<IReadOnlyList<PublicationProgressDto>> Sent()
    {
        lock (_sent)
            return [.. _sent];
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
