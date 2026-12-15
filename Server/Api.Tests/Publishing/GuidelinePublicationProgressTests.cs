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
using Gaeco.Guideline.Api.Services.Publishing;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelinePublicationProgressTests
{
    private readonly GuidelinePublicationProgress _progress = new();
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();

    [Fact]
    public void EveryChange_RaisesChanged_AfterIt()
    {
        var seen = new List<PublicationProgressDto>();
        _progress.Changed += (_, _) => seen.Add(_progress.Current);

        _progress.CycleStarted(2);
        _progress.Skipped(_second);
        _progress.Started(_first);
        _progress.ChangesKnown(2);
        _progress.BatchStarted();
        _progress.Sent();
        _progress.BatchEnded();
        _progress.Failed();
        _progress.ReadingBack(end: 5);
        _progress.Read(1);
        _progress.ReadBackEnded();
        _progress.Succeeded();
        _progress.CycleCompleted();

        Assert.Equal(13, seen.Count);
        Assert.Equal(2, seen[0].Pending);
        Assert.True(seen[1].Retrying);
        Assert.Equal(3, seen[3].Pending);
        Assert.Equal(1, seen[5].BatchEvents);
        Assert.False(seen[6].BatchOpen);
        Assert.True(seen[8].Rereading);
        Assert.Equal(2, seen[9].Applied);
        Assert.False(seen[10].Rereading);
    }

    [Fact]
    public void Current_Initially_IsIdle()
    {
        Assert.Equal(new PublicationProgressDto("guidelines", 0, 0, null, false), _progress.Current);
    }

    [Fact]
    public void Cycle_CountsWaitingGuidelinesAsOneEventUntilTheirChangesAreKnown()
    {
        _progress.CycleStarted(2);
        Assert.Equal(new PublicationProgressDto("guidelines", 2, 0, null, false), _progress.Current);

        _progress.Started(_first);
        Assert.Equal(new PublicationProgressDto("guidelines", 2, 0, _first.ToString(), false), _progress.Current);

        _progress.ChangesKnown(10);
        _progress.Sent();
        _progress.Sent();
        Assert.Equal(new PublicationProgressDto("guidelines", 9, 2, _first.ToString(), false), _progress.Current);

        _progress.Succeeded();
        _progress.Started(_second);
        _progress.ChangesKnown(1);
        _progress.Sent();
        _progress.Succeeded();
        _progress.CycleCompleted();

        // Caught up: the count of the cycle stays until the next one starts.
        Assert.Equal(new PublicationProgressDto("guidelines", 0, 3, _second.ToString(), false), _progress.Current);

        _progress.CycleStarted(1);
        Assert.Equal(new PublicationProgressDto("guidelines", 1, 0, _second.ToString(), false), _progress.Current);
    }

    [Fact]
    public void Cycle_WithNothingBehind_KeepsTheCountOfTheLastRun()
    {
        _progress.CycleStarted(1);
        _progress.Started(_first);
        _progress.ChangesKnown(3);
        _progress.Sent();
        _progress.Succeeded();
        _progress.CycleCompleted();

        _progress.CycleStarted(0);
        _progress.CycleCompleted();

        Assert.Equal(new PublicationProgressDto("guidelines", 0, 1, _first.ToString(), false), _progress.Current);
    }

    [Fact]
    public void FailedGuideline_StaysPendingAndRetryingUntilACyclePublishesIt()
    {
        _progress.CycleStarted(1);
        _progress.Started(_first);
        _progress.ChangesKnown(5);
        _progress.Sent();
        _progress.Failed();
        _progress.CycleCompleted();
        Assert.Equal(new PublicationProgressDto("guidelines", 4, 1, _first.ToString(), true), _progress.Current);

        // Waiting out its backoff, while another guideline goes out.
        _progress.CycleStarted(2);
        _progress.Skipped(_first);
        _progress.Started(_second);
        _progress.ChangesKnown(1);
        Assert.Equal(new PublicationProgressDto("guidelines", 2, 1, _second.ToString(), true), _progress.Current);
        _progress.Sent();
        _progress.Succeeded();
        _progress.CycleCompleted();
        Assert.Equal(new PublicationProgressDto("guidelines", 1, 2, _second.ToString(), true), _progress.Current);

        // The retry gets through: the count goes on, as it was never caught up.
        _progress.CycleStarted(1);
        _progress.Started(_first);
        Assert.False(_progress.Current.Retrying);
        _progress.ChangesKnown(4);
        for (var i = 0; i < 4; i++)
            _progress.Sent();
        _progress.Succeeded();
        _progress.CycleCompleted();

        Assert.Equal(new PublicationProgressDto("guidelines", 0, 6, _first.ToString(), false), _progress.Current);
    }

    [Fact]
    public void Batch_CountsItsEventsWhileItIsOpen()
    {
        _progress.CycleStarted(1);
        _progress.Started(_first);
        _progress.ChangesKnown(4);
        _progress.BatchStarted();
        _progress.Sent();
        _progress.Sent();
        Assert.Equal(new PublicationProgressDto("guidelines", 2, 2, _first.ToString(), false, BatchOpen: true, BatchEvents: 2), _progress.Current);

        _progress.Sent();
        _progress.Sent();
        _progress.BatchEnded();
        Assert.Equal(new PublicationProgressDto("guidelines", 0, 4, _first.ToString(), false), _progress.Current);
    }

    [Fact]
    public void ReadingBack_ReportsTheMessagesReadInsteadOfThePublication()
    {
        _progress.CycleStarted(1);
        _progress.Started(_first);
        _progress.ChangesKnown(1);
        _progress.Sent();
        _progress.Succeeded();
        _progress.CycleCompleted();

        _progress.ReadingBack(end: 10);
        _progress.Read(3);
        Assert.Equal(new PublicationProgressDto("guidelines", 6, 4, null, false, Rereading: true), _progress.Current);

        _progress.ReadBackEnded();
        Assert.Equal(new PublicationProgressDto("guidelines", 0, 1, _first.ToString(), false), _progress.Current);
    }

    [Fact]
    public void FailedBeforeItsChangesWereKnown_StaysPendingAsOneEvent()
    {
        _progress.CycleStarted(1);
        _progress.Started(_first);
        _progress.Failed();
        _progress.CycleCompleted();

        Assert.Equal(new PublicationProgressDto("guidelines", 1, 0, _first.ToString(), true), _progress.Current);
    }
}
