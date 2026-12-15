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
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelineTopicReconcilerTests
{
    [Fact]
    public async Task ReconcileAsync_ReportsTheMessagesReadAsRereading()
    {
        var progress = new GuidelinePublicationProgress();
        var whileReading = new List<PublicationProgressDto>();
        var reader = Substitute.For<ITopicReader>();
        reader.ReadAsync(Arg.Any<string>(), Arg.Any<Action<TopicMessage>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var onMessage = call.Arg<Action<TopicMessage>>();
                for (var offset = 0; offset < 3; offset++)
                {
                    // No keys of the guideline contract: the fold skips them, which is all this test needs.
                    onMessage(new TopicMessage(offset, null, new Dictionary<string, string>(), null));
                    whileReading.Add(progress.Current);
                }
                return Task.FromResult(4L);
            });
        var reconciler = new GuidelineTopicReconciler(
            Substitute.For<IGuidelinePublicationRepository>(), reader, progress, NullLogger<GuidelineTopicReconciler>.Instance);

        await reconciler.ReconcileAsync(new TopicState("topic", 3), "a test", expected: true, TestContext.Current.CancellationToken);

        Assert.Equal([(true, 2L, 1L), (true, 1L, 2L), (true, 0L, 3L)], whileReading.Select(p => (p.Rereading, p.Pending, p.Applied)));
        Assert.False(progress.Current.Rereading);
    }
}
