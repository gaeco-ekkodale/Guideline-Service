// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text;
using System.Text.Json.Nodes;
using Gaeco.Guideline.Contracts;
using GuidelineModelIO;
using Gaeco.Guideline.Api.Services.Publishing;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelineIdsTests
{
    private static readonly Guid Id = Guid.Parse("50e056c8-2fe9-4b99-8b96-97e11f215a2c");

    [Fact]
    public async Task ReadAsync_FileWithoutIds_GivesTheSameEventsOnEveryParse()
    {
        var file = WithoutIds(new TestGuidelines().ToJson());

        var first = await EventsAsync(file);
        var second = await EventsAsync(file);

        Assert.Equal(first, second);
        // Without this step every parse gives other random ids.
        Assert.NotEqual(await EventsAsync(file, stabilize: false), await EventsAsync(file, stabilize: false));
    }

    [Fact]
    public async Task ReadAsync_FileWithoutIds_DerivesIdsThatStillReferenceEachOther()
    {
        var events = await EventsAsync(WithoutIds(new TestGuidelines().ToJson()));

        var wall = GuidelineEventJson.Deserialize<ClassificationUpserted>(events[1])!.Classification;
        var slab = GuidelineEventJson.Deserialize<ClassificationUpserted>(events[2])!.Classification;
        Assert.StartsWith(GuidelineIds.DerivedPrefix, wall.Id);
        var status = wall.Properties![1];
        Assert.Contains(status.Property!.Enums!, e => e.Id == status.Assignment!.SelectedEnumId);
        // The super-enum assignment of Slab points at Wall's height.
        Assert.Equal(wall.Properties[0].Id, slab.Properties![1].Assignment!.Parent!.ClassificationPropertyId);
        Assert.Equal(wall.Properties[0].Property!.Id, slab.Properties[0].Property!.Id);
    }

    [Fact]
    public async Task ReadAsync_FileWithIds_KeepsThemAndGivesTheEventsAsBefore()
    {
        var file = new TestGuidelines().ToJson();

        Assert.Equal(await EventsAsync(file, stabilize: false), await EventsAsync(file));
    }

    [Fact]
    public async Task ReadFileIdsAsync_LargeFileWithBom_ReadsEveryId()
    {
        var test = new TestGuidelines();
        // Longer than the read buffer, so values straddle its end.
        test.WallClass.Description = new string('x', 200_000);
        var json = test.ToJson();
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();

        var ids = await GuidelineIds.ReadFileIdsAsync(new MemoryStream(bytes), TestContext.Current.CancellationToken);

        Assert.Contains(test.WallHeight.ID, ids);
        Assert.Contains(test.Planned.ID, ids);
        Assert.Equal(Count(JsonNode.Parse(json)), ids.Count);
    }

    /// <summary>The header and the classification events of the file, read as the publication reads it.</summary>
    private static async Task<List<string>> EventsAsync(string file, bool stabilize = true)
    {
        var readerWriter = new GuidelineReaderWriter();
        Func<Task<Stream>> open = () => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(file)));
        var guideline = stabilize
            ? await GuidelineIds.ReadAsync(open, s => readerWriter.GetGuidelineFromStreamAsync(s), TestContext.Current.CancellationToken)
            : await readerWriter.GetGuidelineFromStreamAsync(await open());
        return
        [
            GuidelineEventJson.Serialize(GuidelineEventMapper.MapHeader(Id, "Test", guideline!, 1)),
            .. GuidelineEventMapper.MapClassifications(Id, guideline!).Select(c => GuidelineEventJson.Serialize(c)),
        ];
    }

    private static string WithoutIds(string json)
    {
        var node = JsonNode.Parse(json)!;
        Strip(node);
        return node.ToJsonString();

        static void Strip(JsonNode? node)
        {
            if (node is JsonObject o)
            {
                o.Remove("ID");
                foreach (var (_, value) in o.ToList())
                    Strip(value);
            }
            else if (node is JsonArray a)
            {
                foreach (var item in a)
                    Strip(item);
            }
        }
    }

    /// <summary>The distinct ID values in the JSON.</summary>
    private static int Count(JsonNode? root)
    {
        var ids = new HashSet<string>();
        void Walk(JsonNode? node)
        {
            if (node is JsonObject o)
            {
                if (o["ID"] is JsonValue v && v.TryGetValue<string>(out var id))
                    ids.Add(id);
                foreach (var (_, value) in o)
                    Walk(value);
            }
            else if (node is JsonArray a)
            {
                foreach (var item in a)
                    Walk(item);
            }
        }
        Walk(root);
        return ids.Count;
    }
}
