// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Services.Publishing;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelineParseGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly GuidelineParseGate _gate = new();
    private readonly Guid _id = Guid.NewGuid();

    [Fact]
    public async Task EnterAsync_ForTheHandedOverVersion_TakesTheGuidelineAndHoldsTheGateUntilDisposed()
    {
        var guideline = Validated(_id, "v1");
        using (var upload = await _gate.EnterAsync(Ct))
        {
            Assert.True(upload.HandOver(guideline));
        }

        // Disposing the upload's lease did not open the gate.
        var nextUpload = _gate.EnterAsync(Ct);
        Assert.False(nextUpload.IsCompleted);

        var publisher = await _gate.EnterAsync(_id, Ct);
        Assert.Same(guideline, publisher.HandedOver);
        Assert.Null(_gate.HandedOver);
        Assert.False(nextUpload.IsCompleted);

        publisher.Dispose();
        (await nextUpload.WaitAsync(Timeout, Ct)).Dispose();
    }

    [Fact]
    public async Task EnterAsync_ForAnotherGuideline_DropsTheHandOverAndEnters()
    {
        using (var upload = await _gate.EnterAsync(Ct))
            upload.HandOver(Validated(_id, "v1"));

        using var publisher = await _gate.EnterAsync(Guid.NewGuid(), Ct).WaitAsync(Timeout, Ct);

        Assert.Null(publisher.HandedOver);
        Assert.Null(_gate.HandedOver);
    }

    [Fact]
    public async Task HandOver_WhilePublisherWaits_IsRefusedSoThePublisherEntersAfterTheUpload()
    {
        var upload = await _gate.EnterAsync(Ct);
        var publisher = _gate.EnterAsync(_id, Ct);

        Assert.False(upload.HandOver(Validated(_id, "v1")));
        Assert.Null(_gate.HandedOver);
        Assert.False(publisher.IsCompleted);

        upload.Dispose();
        using var lease = await publisher.WaitAsync(Timeout, Ct);
        Assert.Null(lease.HandedOver);
    }

    [Fact]
    public async Task HandOver_AfterAPublisherStoppedWaiting_IsAccepted()
    {
        var upload = await _gate.EnterAsync(Ct);
        using (var cts = new CancellationTokenSource())
        {
            var publisher = _gate.EnterAsync(_id, cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher);
        }

        Assert.True(upload.HandOver(Validated(_id, "v1")));
    }

    [Fact]
    public async Task Discard_OfTheHandedOverVersion_OpensTheGate()
    {
        using (var upload = await _gate.EnterAsync(Ct))
            upload.HandOver(Validated(_id, "v1"));

        Assert.False(_gate.Discard(_id, "v2"));
        Assert.Equal((_id, "v1"), _gate.HandedOver);

        Assert.True(_gate.Discard(_id, "v1"));
        Assert.Null(_gate.HandedOver);
        (await _gate.EnterAsync(Ct).WaitAsync(Timeout, Ct)).Dispose();
    }

    [Fact]
    public async Task EnterAsync_HandOverNobodyTakes_IsDiscardedOnceItIsOlderThanTheTimeout()
    {
        var gate = new GuidelineParseGate(handOverTimeout: TimeSpan.FromMilliseconds(300));
        using (var upload = await gate.EnterAsync(Ct))
            upload.HandOver(Validated(_id, "v1"));
        var handedOverAt = DateTime.UtcNow;

        using var next = await gate.EnterAsync(Ct).WaitAsync(Timeout, Ct);

        Assert.True(DateTime.UtcNow - handedOverAt >= TimeSpan.FromMilliseconds(250));
        Assert.Null(gate.HandedOver);
    }

    [Fact]
    public async Task EnterAsync_GateHeldByAnUpload_WaitsBeyondTheTimeout()
    {
        var gate = new GuidelineParseGate(handOverTimeout: TimeSpan.FromMilliseconds(100));
        var upload = await gate.EnterAsync(Ct);

        var next = gate.EnterAsync(Ct);
        await Task.Delay(400, Ct);
        Assert.False(next.IsCompleted);

        upload.Dispose();
        (await next.WaitAsync(Timeout, Ct)).Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValidatedGuideline Validated(Guid id, string objectKey) => new(
        id, objectKey, new ModelGuideline(new global::Guideline.Model.Model.Guideline()), new GuidelinePublicationCheck([], new Dictionary<string, string>(), new Dictionary<string, string[]>(), new Dictionary<string, string?>()));
}
