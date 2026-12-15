// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Json.Serialization;

namespace Gaeco.Guideline.Contracts;

/// <summary>
/// The metadata every guideline element has, named as in Guideline.Model.
/// </summary>
/// <remarks>
/// Values that are null in the guideline are left out of the JSON; read an absent value as null.
/// </remarks>
public record GuidelineElement
{
    /// <summary>The element's id in the guideline file.</summary>
    public string? Id { get; init; }

    /// <summary>
    /// The identifier. Unique within its kind in a guideline for classifications, properties and
    /// property sets, so references between elements use it.
    /// </summary>
    public string? Identifier { get; init; }

    /// <summary>The name.</summary>
    public string? Name { get; init; }

    /// <summary>The description.</summary>
    public string? Description { get; init; }

    /// <summary>The definition, usually a URI.</summary>
    public string? Definition { get; init; }

    /// <summary>One of <see cref="ElementStatuses"/>.</summary>
    public string? Status { get; init; }

    /// <summary>The element version.</summary>
    public string? Version { get; init; }
}

/// <summary>A classification with all of its classification properties.</summary>
public sealed record ClassificationContent : GuidelineElement
{
    /// <summary>The code, e.g. the IFC class name.</summary>
    public string? Code { get; init; }

    /// <summary>The identifier of the parent classification.</summary>
    public string? Parent { get; init; }

    /// <summary>
    /// The identifiers of the child classifications, in guideline order. Kept explicitly because
    /// the order cannot be derived from <see cref="Parent"/>.
    /// </summary>
    public IReadOnlyList<string?>? Children { get; init; }

    /// <summary>
    /// True when the guideline does not list the classification in its domain; it is only
    /// reachable as the parent or a child of a listed one.
    /// </summary>
    public bool ReferencedOnly { get; init; }

    /// <summary>The classification properties, in guideline order.</summary>
    public IReadOnlyList<ClassificationPropertyContent>? Properties { get; init; }
}

/// <summary>
/// A property as assigned to a classification, with the full definitions of its property and
/// property set.
/// </summary>
public sealed record ClassificationPropertyContent
{
    /// <summary>
    /// The id in the guideline file. Unlike <see cref="Identifier"/> it is unique within the
    /// classification, which is why super-enum parents reference it.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>The identifier; not necessarily unique within the classification.</summary>
    public string? Identifier { get; init; }

    /// <summary>
    /// The definition. Absent when it equals the definition of <see cref="Property"/>, empty when
    /// the classification property explicitly has none; read <see cref="EffectiveDefinition"/>.
    /// </summary>
    public string? Definition { get; init; }

    /// <summary>The definition that applies to this classification property.</summary>
    [JsonIgnore]
    public string? EffectiveDefinition =>
        Definition is null ? Property?.Definition : Definition.Length == 0 ? null : Definition;

    /// <summary>One of <see cref="ElementStatuses"/>.</summary>
    public string? Status { get; init; }

    /// <summary>The version.</summary>
    public string? Version { get; init; }

    /// <summary>Whether a value is required.</summary>
    public bool IsRequired { get; init; }

    /// <summary>Whether the value is read-only.</summary>
    public bool IsReadonly { get; init; }

    /// <summary>The sort number.</summary>
    public int SortNumber { get; init; }

    /// <summary>The default value.</summary>
    public string? DefaultValue { get; init; }

    /// <summary>The reference, usually a URI.</summary>
    public string? Reference { get; init; }

    /// <summary>The property set the property is filed under.</summary>
    public PropertySetContent? PropertySet { get; init; }

    /// <summary>
    /// The assigned property. Its <see cref="GuidelineElement.Identifier"/> is the key a value of
    /// this classification property is stored under; it can differ from <see cref="Identifier"/>
    /// when several classification properties share one property.
    /// </summary>
    public PropertyContent? Property { get; init; }

    /// <summary>How the property is assigned, with the restrictions of this classification.</summary>
    public PropertyAssignmentContent? Assignment { get; init; }
}

/// <summary>A property set.</summary>
public sealed record PropertySetContent : GuidelineElement
{
    /// <summary>True when the guideline does not list the property set in its domain.</summary>
    public bool ReferencedOnly { get; init; }
}

/// <summary>A property definition.</summary>
public sealed record PropertyContent : GuidelineElement
{
    /// <summary>One of <see cref="PropertyKinds"/>.</summary>
    public string Kind { get; init; } = PropertyKinds.Simple;

    /// <summary>One of <see cref="StorageTypes"/>.</summary>
    public string? StorageType { get; init; }

    /// <summary>The unit type.</summary>
    public string? UnitType { get; init; }

    /// <summary>The unit abbreviation.</summary>
    public string? UnitAbbreviation { get; init; }

    /// <summary>The code, e.g. the IFC property name.</summary>
    public string? Code { get; init; }

    /// <summary>The lower bound of a simple property.</summary>
    public string? Min { get; init; }

    /// <summary>Whether <see cref="Min"/> is inclusive.</summary>
    public bool MinIsInclusive { get; init; }

    /// <summary>The upper bound of a simple property.</summary>
    public string? Max { get; init; }

    /// <summary>Whether <see cref="Max"/> is inclusive.</summary>
    public bool MaxIsInclusive { get; init; }

    /// <summary>The allowed values of an enum property, in guideline order.</summary>
    public IReadOnlyList<EnumItemContent>? Enums { get; init; }

    /// <summary>The complex data item of a tree or super-enum property.</summary>
    public ComplexDataItemContent? Item { get; init; }

    /// <summary>The level of a super-enum property.</summary>
    public int Level { get; init; }

    /// <summary>True when the guideline does not list the property in its domain.</summary>
    public bool ReferencedOnly { get; init; }
}

/// <summary>
/// The values of <see cref="GuidelineElement.Status"/> and
/// <see cref="ClassificationPropertyContent.Status"/>: the names of the Guideline.Model status.
/// </summary>
/// <remarks>A newer contract version may add values; treat an unknown one like a missing status.</remarks>
public static class ElementStatuses
{
    /// <summary>The element is in use.</summary>
    public const string Active = "Active";

    /// <summary>The element is kept but no longer in use.</summary>
    public const string Inactive = "Inactive";
}

/// <summary>
/// The values of <see cref="PropertyContent.StorageType"/>: the names of the Guideline.Model storage
/// type, i.e. how a value of the property is stored.
/// </summary>
/// <remarks>A newer contract version may add values; treat an unknown one as text.</remarks>
public static class StorageTypes
{
    /// <summary><c>true</c> or <c>false</c>.</summary>
    public const string Boolean = "Boolean";

    /// <summary>A single character.</summary>
    public const string Character = "Character";

    /// <summary>A whole number.</summary>
    public const string Integer = "Integer";

    /// <summary>A floating-point number.</summary>
    public const string Real = "Real";

    /// <summary>Text.</summary>
    public const string String = "String";

    /// <summary>A time of day.</summary>
    public const string Time = "Time";

    /// <summary>A date.</summary>
    public const string Date = "Date";
}

/// <summary>The values of <see cref="PropertyContent.Kind"/>: the Guideline.Model property types.</summary>
public static class PropertyKinds
{
    /// <summary><c>PropertySimple</c>: a value, optionally bounded by Min and Max.</summary>
    public const string Simple = "Simple";

    /// <summary><c>PropertyEnum</c>: one of <see cref="PropertyContent.Enums"/>.</summary>
    public const string Enum = "Enum";

    /// <summary><c>PropertyTree</c>: a node of the complex data tree.</summary>
    public const string Tree = "Tree";

    /// <summary><c>PropertySuperEnum</c>: a level of the complex data tree.</summary>
    public const string SuperEnum = "SuperEnum";
}

/// <summary>An allowed value of an enum property.</summary>
public sealed record EnumItemContent
{
    /// <summary>The id, referenced by <see cref="PropertyAssignmentContent.SelectedEnumId"/>.</summary>
    public string? Id { get; init; }

    /// <summary>The name.</summary>
    public string? Name { get; init; }

    /// <summary>The values by key, e.g. by language.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; init; }
}

/// <summary>A complex data item referenced by a tree or super-enum property.</summary>
public sealed record ComplexDataItemContent : GuidelineElement
{
    /// <summary>The path of the CSV file the item's tree comes from.</summary>
    public string? Path { get; init; }
}

/// <summary>How a property is assigned to a classification.</summary>
public sealed record PropertyAssignmentContent
{
    /// <summary>The id in the guideline file.</summary>
    public string? Id { get; init; }

    /// <summary>One of <see cref="AssignmentKinds"/>.</summary>
    public string Kind { get; init; } = AssignmentKinds.Simple;

    /// <summary>The lower bound of a simple assignment.</summary>
    public string? Min { get; init; }

    /// <summary>Whether <see cref="Min"/> is inclusive.</summary>
    public bool MinIsInclusive { get; init; }

    /// <summary>The upper bound of a simple assignment.</summary>
    public string? Max { get; init; }

    /// <summary>Whether <see cref="Max"/> is inclusive.</summary>
    public bool MaxIsInclusive { get; init; }

    /// <summary>The <see cref="EnumItemContent.Id"/> preselected by an enum assignment.</summary>
    public string? SelectedEnumId { get; init; }

    /// <summary>Whether an enum assignment also accepts free text.</summary>
    public bool FreeTextEnabled { get; init; }

    /// <summary>The parent of a super-enum assignment.</summary>
    public ClassificationPropertyReference? Parent { get; init; }
}

/// <summary>The values of <see cref="PropertyAssignmentContent.Kind"/>: the Guideline.Model property assignment types.</summary>
public static class AssignmentKinds
{
    /// <summary><c>PropertySimpleAssignment</c>.</summary>
    public const string Simple = "Simple";

    /// <summary><c>PropertyEnumAssignment</c>.</summary>
    public const string Enum = "Enum";

    /// <summary><c>PropertySuperEnumAssignment</c>.</summary>
    public const string SuperEnum = "SuperEnum";

    /// <summary>The plain <c>PropertyAssignment</c> base type.</summary>
    public const string Plain = "Plain";
}

/// <summary>A classification property in some classification of the same guideline.</summary>
public sealed record ClassificationPropertyReference
{
    /// <summary>The identifier of the classification that holds it.</summary>
    public string? ClassificationIdentifier { get; init; }

    /// <summary>Its <see cref="ClassificationPropertyContent.Id"/>.</summary>
    public string? ClassificationPropertyId { get; init; }
}
