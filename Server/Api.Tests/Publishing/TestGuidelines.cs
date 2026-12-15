// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Guideline.Model.Enums;
using Guideline.Model.Model;
using GuidelineModelIO;

namespace Gaeco.Guideline.Api.Tests.Publishing;

/// <summary>
/// A small guideline that uses every feature the events have to carry: a classification only
/// reachable as a child, a property shared by two classification properties, enum and
/// super-enum assignments, and a classification property with its own definition.
/// </summary>
internal sealed class TestGuidelines
{
    public const string Wall = "urn:test:class:Wall";
    public const string Slab = "urn:test:class:Slab";
    public const string WallStandard = "urn:test:class:WallStandard";

    public global::Guideline.Model.Model.Guideline Guideline { get; } = new() { Identifier = Guid.NewGuid().ToString(), Name = "Test" };
    public PropertySet Common { get; } = new() { Identifier = "urn:test:pset:Common", Name = "Pset_Common" };
    public PropertySimple Height { get; } = new()
    {
        Identifier = "urn:test:prop:Height", Name = "Height", Code = "Height", Definition = "https://example.org/Height",
        StorageType = StorageType.Real, Min = "0", MinIsInclusive = true,
    };
    public PropertyEnum Status { get; } = new() { Identifier = "urn:test:prop:Status", Name = "Status", Code = "Status" };
    public PropertySuperEnum Material { get; } = new() { Identifier = "urn:test:prop:Material", Name = "Material", Level = 2 };
    public Classification WallClass { get; } = new() { Identifier = Wall, Name = "Wall", Code = "IfcWall" };
    public Classification SlabClass { get; } = new() { Identifier = Slab, Name = "Slab", Code = "IfcSlab" };
    public Classification WallStandardClass { get; } = new() { Identifier = WallStandard, Name = "Wall standard", Code = "IfcWallSTANDARD" };
    public ClassificationProperty WallHeight { get; }
    public PropertyEnumItem Planned { get; } = new() { Name = "Planned", Values = new Dictionary<string, string> { ["de"] = "Geplant" } };

    public TestGuidelines()
    {
        Guideline.Domain = new Domain { Identifier = "urn:test:domain", Name = "Test domain", Version = "1.0" };
        Guideline.Domain.PropertySets.Add(Common);
        Guideline.Domain.Properties.Add(Height);
        Guideline.Domain.Properties.Add(Status);
        Guideline.Domain.Properties.Add(Material);
        Status.Enums.Add(Planned);
        Status.Enums.Add(new PropertyEnumItem { Name = "Built" });
        Material.Item = new ComplexDataItem { Identifier = "urn:test:item:Material", Name = "Material", Path = "material.csv" };
        Guideline.ComplexData.Items.Add(Material.Item);

        // WallStandard is not listed in the domain, only reachable as a child of Wall.
        Guideline.Domain.Classifications.Add(WallClass);
        Guideline.Domain.Classifications.Add(SlabClass);
        WallClass.Children.Add(new ClassificationRelation { Item = WallStandardClass });
        WallStandardClass.Parent = new ClassificationRelation { Item = WallClass };

        WallHeight = new ClassificationProperty
        {
            Identifier = Height.Identifier, Definition = Height.Definition, PropertySet = Common, IsRequired = true, SortNumber = 1,
            PropertyAssignment = new PropertySimpleAssignment { Property = Height, Max = "10" },
        };
        WallClass.ClassificationProperties.Add(WallHeight);
        WallClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = Status.Identifier, PropertySet = Common,
            PropertyAssignment = new PropertyEnumAssignment { Property = Status, SelectedEnum = Planned, FreeTextEnabled = true },
        });

        // Slab uses Height under its own identifier and definition, and a super-enum below Wall's height.
        SlabClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = "urn:test:cp:SlabThickness", Definition = "Thickness of the slab", PropertySet = Common,
            PropertyAssignment = new PropertySimpleAssignment { Property = Height },
        });
        SlabClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = Material.Identifier,
            PropertyAssignment = new PropertySuperEnumAssignment { Property = Material, Parent = WallHeight },
        });

        WallStandardClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = Height.Identifier, PropertySet = Common,
            PropertyAssignment = new PropertySimpleAssignment { Property = Height },
        });
    }

    /// <summary>
    /// Gives Slab copies of Height, Status and Common: separate objects with the same identifiers and
    /// values, as a tool that merged guidelines writes them, none listed in the domain. The Status
    /// copy has Planned, two items the original lacks, and not Built.
    /// </summary>
    /// <param name="change">Changes the Height copy.</param>
    public void AddCopies(Action<PropertySimple>? change = null)
    {
        var common = new PropertySet { ID = Common.ID, Identifier = Common.Identifier, Name = Common.Name };
        var height = new PropertySimple
        {
            ID = Height.ID, Identifier = Height.Identifier, Name = Height.Name, Code = Height.Code, Definition = Height.Definition,
            StorageType = Height.StorageType, Min = Height.Min, MinIsInclusive = Height.MinIsInclusive,
        };
        change?.Invoke(height);
        var status = new PropertyEnum { ID = Status.ID, Identifier = Status.Identifier, Name = Status.Name, Code = Status.Code };
        status.Enums.Add(new PropertyEnumItem { ID = Planned.ID, Name = Planned.Name, Values = new Dictionary<string, string>(Planned.Values) });
        status.Enums.Add(new PropertyEnumItem { Name = "Demolished" });
        status.Enums.Add(new PropertyEnumItem { Name = "Torn down" });

        SlabClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = "urn:test:cp:SlabHeight", PropertySet = common,
            PropertyAssignment = new PropertySimpleAssignment { Property = height },
        });
        SlabClass.ClassificationProperties.Add(new ClassificationProperty
        {
            Identifier = "urn:test:cp:SlabStatus", PropertySet = common,
            PropertyAssignment = new PropertyEnumAssignment { Property = status, SelectedEnum = status.Enums[1] },
        });
    }

    /// <summary>The guideline as the file the GuidelineService stores.</summary>
    public string ToJson() => new GuidelineReaderWriter().GetGuidelineAsString(Guideline);
}
