// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Models;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class TopicPositionTests
{
    [Theory]
    [InlineData("id-a", 7L, true)]
    [InlineData("id-a", 6L, false)]
    [InlineData("id-a", 8L, false)]
    [InlineData("id-b", 7L, false)]
    public void Disagreement_ComparesTheIdAndTheEnd(string topicId, long highWatermark, bool agrees)
    {
        var position = new TopicPosition("topic");
        position.ReadBack("id-a", 4);
        Assert.True(position.TryAdvance(4));
        Assert.True(position.TryAdvance(5));
        position.Committed();

        Assert.Equal(agrees, position.Disagreement(topicId, highWatermark) is null);
    }
}
