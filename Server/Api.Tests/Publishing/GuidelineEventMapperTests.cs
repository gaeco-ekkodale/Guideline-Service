// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Security.Cryptography;
using Gaeco.Guideline.Contracts;
using Guideline.Model.Model;
using Gaeco.Guideline.Api.Services.Publishing;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelineEventMapperTests
{
    private static readonly Guid GuidelineId = Guid.NewGuid();

    [Fact]
    public void MapHeader_CarriesDisplayNameAndDomain()
    {
        var test = new TestGuidelines();

        var header = GuidelineEventMapper.MapHeader(GuidelineId, "IFC 4.3", test.Guideline, 1);

        Assert.Equal(GuidelineId, header.GuidelineId);
        Assert.Equal("IFC 4.3", header.Name);
        Assert.Equal(test.Guideline.Identifier, header.Guideline.Identifier);
        Assert.Equal("urn:test:domain", header.Domain.Identifier);
        Assert.Equal("1.0", header.Domain.Version);
    }

    [Fact]
    public void MapClassifications_ListsDomainClassificationsThenReferencedOnlyOnes()
    {
        var test = new TestGuidelines();

        var events = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ToList();

        Assert.Equal([TestGuidelines.Wall, TestGuidelines.Slab, TestGuidelines.WallStandard],
            events.Select(e => e.Classification.Identifier));
        Assert.All(events, e => Assert.Equal(GuidelineId, e.GuidelineId));
        Assert.False(events[0].Classification.ReferencedOnly);
        Assert.True(events[2].Classification.ReferencedOnly);
        Assert.Equal([TestGuidelines.WallStandard], events[0].Classification.Children!);
        Assert.Equal(TestGuidelines.Wall, events[2].Classification.Parent);
        Assert.Equal("IfcWall", events[0].Classification.Code);
    }

    [Fact]
    public void MapClassifications_EmbedsPropertyAndPropertySet()
    {
        var test = new TestGuidelines();

        var wall = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).First().Classification;
        var height = wall.Properties![0];

        Assert.True(height.IsRequired);
        Assert.Equal(1, height.SortNumber);
        Assert.Equal("Pset_Common", height.PropertySet!.Name);
        Assert.Equal(test.Height.Identifier, height.Property!.Identifier);
        Assert.Equal(PropertyKinds.Simple, height.Property.Kind);
        Assert.Equal("Real", height.Property.StorageType);
        Assert.Equal("0", height.Property.Min);
        Assert.True(height.Property.MinIsInclusive);
        Assert.Equal(AssignmentKinds.Simple, height.Assignment!.Kind);
        Assert.Equal("10", height.Assignment.Max);
    }

    [Fact]
    public void MapClassifications_LeavesOutDefinitionThatRepeatsThePropertys()
    {
        var test = new TestGuidelines();

        var events = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ToList();
        var wallHeight = events[0].Classification.Properties![0];
        var slabThickness = events[1].Classification.Properties![0];

        Assert.Null(wallHeight.Definition);
        Assert.Equal(test.Height.Definition, wallHeight.EffectiveDefinition);
        Assert.Equal("Thickness of the slab", slabThickness.Definition);
        Assert.Equal("Thickness of the slab", slabThickness.EffectiveDefinition);
        // The shared property keeps its own identifier, which is the key values are stored under.
        Assert.Equal("urn:test:cp:SlabThickness", slabThickness.Identifier);
        Assert.Equal(test.Height.Identifier, slabThickness.Property!.Identifier);
    }

    [Fact]
    public void MapClassifications_MapsEnumAndSuperEnumAssignments()
    {
        var test = new TestGuidelines();

        var events = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ToList();
        var status = events[0].Classification.Properties![1];
        var material = events[1].Classification.Properties![1];

        Assert.Equal(PropertyKinds.Enum, status.Property!.Kind);
        Assert.Equal(["Planned", "Built"], status.Property.Enums!.Select(e => e.Name));
        Assert.Equal("Geplant", status.Property.Enums![0].Values!["de"]);
        Assert.Equal(AssignmentKinds.Enum, status.Assignment!.Kind);
        Assert.Equal(test.Planned.ID, status.Assignment.SelectedEnumId);
        Assert.True(status.Assignment.FreeTextEnabled);

        Assert.Equal(PropertyKinds.SuperEnum, material.Property!.Kind);
        Assert.Equal(2, material.Property.Level);
        Assert.Equal("material.csv", material.Property.Item!.Path);
        Assert.Equal(AssignmentKinds.SuperEnum, material.Assignment!.Kind);
        Assert.Equal(TestGuidelines.Wall, material.Assignment.Parent!.ClassificationIdentifier);
        Assert.Equal(test.WallHeight.ID, material.Assignment.Parent.ClassificationPropertyId);
    }

    [Fact]
    public void MapClassifications_ReadsClassificationPropertyWithoutAssignment()
    {
        // Name and Description of such a classification property throw in Guideline.Model.
        var test = new TestGuidelines();
        test.SlabClass.ClassificationProperties.Add(new ClassificationProperty { Identifier = "urn:test:cp:Orphan" });

        var slab = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ElementAt(1).Classification;

        var orphan = slab.Properties!.Last();
        Assert.Equal("urn:test:cp:Orphan", orphan.Identifier);
        Assert.Null(orphan.Property);
        Assert.Null(orphan.Assignment);
    }

    [Fact]
    public void MapClassifications_CopiesOfAnIdentifier_CarryOneMergedDefinitionEverywhere()
    {
        var test = new TestGuidelines();
        test.AddCopies();

        var events = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ToList();

        var properties = events.SelectMany(e => e.Classification.Properties!).ToList();
        var statuses = properties.Where(cp => cp.Property?.Identifier == test.Status.Identifier).Select(cp => cp.Property!).ToList();
        Assert.Equal(2, statuses.Count);
        // The items of the copy with the most, then the missing ones of the other.
        Assert.Equal(["Planned", "Demolished", "Torn down", "Built"], statuses[0].Enums!.Select(e => e.Name));
        Assert.Single(statuses.Select(GuidelineEventJson.Serialize).Distinct());
        // The copies are not listed in the domain, but a property with their identifier is.
        Assert.All(properties.Where(cp => cp.Property is not null), cp => Assert.False(cp.Property!.ReferencedOnly));
        Assert.All(properties.Where(cp => cp.PropertySet is not null), cp => Assert.False(cp.PropertySet!.ReferencedOnly));
        Assert.Single(properties.Where(cp => cp.Property?.Identifier == test.Height.Identifier).Select(cp => GuidelineEventJson.Serialize(cp.Property)).Distinct());
        Assert.Empty(GuidelineEventMapper.ConflictingDefinitions(test.Guideline));
    }

    [Fact]
    public void MapClassifications_IdentifierTheDomainDoesNotList_IsReferencedOnly()
    {
        var test = new TestGuidelines();
        test.Guideline.Domain.Properties.Remove(test.Height);

        var events = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).ToList();

        Assert.All(events.SelectMany(e => e.Classification.Properties!).Where(cp => cp.Property?.Identifier == test.Height.Identifier),
            cp => Assert.True(cp.Property!.ReferencedOnly));
    }

    [Fact]
    public void Serialized_LeavesOutNullsWritesFalseAndReadsBack()
    {
        var test = new TestGuidelines();
        var wall = GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline).First();

        var json = GuidelineEventJson.Serialize(wall);
        var back = GuidelineEventJson.Deserialize<ClassificationUpserted>(json)!;

        Assert.DoesNotContain("null", json);
        Assert.Contains("\"IsReadonly\":false", json);
        Assert.DoesNotContain("EffectiveDefinition", json);
        Assert.Equal(wall.Classification.Identifier, back.Classification.Identifier);
        Assert.Equal(test.Height.Definition, back.Classification.Properties![0].EffectiveDefinition);
        Assert.Equal(test.Planned.ID, back.Classification.Properties[1].Assignment!.SelectedEnumId);
    }

    [Fact]
    public void Measure_EqualsTheSizeAndHashOfTheEncodedBody()
    {
        // Large enough for the serializer to write in several chunks, with multi-byte characters.
        var test = new TestGuidelines();
        test.Height.Description = string.Concat(Enumerable.Repeat("Höhe über Grund \"x\" <y> ", 10_000));

        foreach (var upserted in GuidelineEventMapper.MapClassifications(GuidelineId, test.Guideline))
        {
            var encoded = GuidelineEventMapper.Encode(upserted);

            var (size, hash, hasNul) = GuidelineEventMapper.Measure(upserted);

            Assert.Equal(encoded.Body.Length, size);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(encoded.Body)), hash);
            Assert.Equal(encoded.Hash, hash);
            Assert.False(hasNul);
        }
    }
}
