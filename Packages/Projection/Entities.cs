// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Contracts;

namespace Gaeco.Guideline.Projection.Entities;

/// <summary>
/// The header of a guideline, from its last <see cref="GuidelineUpserted"/>. Table
/// <c>{prefix}guideline</c>, primary key <see cref="GuidelineId"/>.
/// </summary>
/// <remarks>
/// The contract nests the guideline's and the domain's metadata in two
/// <see cref="GuidelineElement"/> objects; here they are flattened into columns prefixed with
/// <c>Guideline</c> and <c>Domain</c>, so they can be queried and indexed.
/// </remarks>
public class ProjectedGuideline
{
    /// <summary>The GuidelineService id of the guideline (<c>uuid</c>); the primary key.</summary>
    public Guid GuidelineId { get; internal set; }

    /// <summary>The display name of the guideline in gaeco.</summary>
    public string Name { get; internal set; } = string.Empty;

    /// <summary>The schema version of the uploaded guideline file.</summary>
    public string? SchemaVersion { get; internal set; }

    /// <summary><see cref="GuidelineElement.Id"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineElementId { get; internal set; }

    /// <summary><see cref="GuidelineElement.Identifier"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineIdentifier { get; internal set; }

    /// <summary><see cref="GuidelineElement.Name"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineName { get; internal set; }

    /// <summary><see cref="GuidelineElement.Description"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineDescription { get; internal set; }

    /// <summary><see cref="GuidelineElement.Definition"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineDefinition { get; internal set; }

    /// <summary><see cref="GuidelineElement.Status"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineStatus { get; internal set; }

    /// <summary><see cref="GuidelineElement.Version"/> of <see cref="GuidelineUpserted.Guideline"/>.</summary>
    public string? GuidelineVersion { get; internal set; }

    /// <summary><see cref="GuidelineElement.Id"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainId { get; internal set; }

    /// <summary>
    /// <see cref="GuidelineElement.Identifier"/> of <see cref="GuidelineUpserted.Domain"/>. Mapping
    /// documents address a guideline by it and <see cref="DomainVersion"/>.
    /// </summary>
    public string? DomainIdentifier { get; internal set; }

    /// <summary><see cref="GuidelineElement.Name"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainName { get; internal set; }

    /// <summary><see cref="GuidelineElement.Description"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainDescription { get; internal set; }

    /// <summary><see cref="GuidelineElement.Definition"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainDefinition { get; internal set; }

    /// <summary><see cref="GuidelineElement.Status"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainStatus { get; internal set; }

    /// <summary><see cref="GuidelineElement.Version"/> of <see cref="GuidelineUpserted.Domain"/>.</summary>
    public string? DomainVersion { get; internal set; }

    /// <summary>
    /// <see cref="GuidelineUpserted.ComplexData"/> as JSON (a <see cref="GuidelineElement"/>), <c>jsonb</c>.
    /// Rarely present, so it does not get columns of its own.
    /// </summary>
    public string? ComplexData { get; internal set; }

    /// <summary>When the projection last changed the content of the header.</summary>
    public DateTimeOffset UpdatedAt { get; internal set; }

    /// <summary><see cref="GuidelineUpserted.Version"/> of the header.</summary>
    public long PublicationVersion { get; internal set; }
}

/// <summary>
/// A classification of a guideline, from its last <see cref="ClassificationUpserted"/>. Table
/// <c>{prefix}classification</c>, primary key (<see cref="GuidelineId"/>, <see cref="Identifier"/>).
/// </summary>
/// <remarks>
/// Only classifications the guideline lists in its domain are projected: an event with
/// <see cref="ClassificationContent.ReferencedOnly"/> removes the classification like a tombstone,
/// which is why there is no such column. A classification may be stored before its guideline's
/// header: the topic has no order between keys.
/// </remarks>
public class ProjectedClassification
{
    /// <summary>The GuidelineService id of the guideline (<c>uuid</c>).</summary>
    public Guid GuidelineId { get; internal set; }

    /// <summary>The identifier, unique within the guideline.</summary>
    public string Identifier { get; internal set; } = string.Empty;

    /// <summary>The element's id in the guideline file (<see cref="GuidelineElement.Id"/>).</summary>
    public string? Id { get; internal set; }

    /// <summary>The name.</summary>
    public string? Name { get; internal set; }

    /// <summary>The description.</summary>
    public string? Description { get; internal set; }

    /// <summary>The definition, usually a URI.</summary>
    public string? Definition { get; internal set; }

    /// <summary>The Guideline.Model status name.</summary>
    public string? Status { get; internal set; }

    /// <summary>The element version.</summary>
    public string? Version { get; internal set; }

    /// <summary>The code, e.g. the IFC class name.</summary>
    public string? Code { get; internal set; }

    /// <summary>The identifier of the parent classification.</summary>
    public string? Parent { get; internal set; }

    /// <summary>The identifiers of the child classifications in guideline order, as a JSON array (<c>jsonb</c>).</summary>
    public string? Children { get; internal set; }

    /// <summary>
    /// The number of distinct properties the classification uses (classification properties with a
    /// property identifier, each property counted once). Stored when the classification is written,
    /// because counting distinct identifiers over a large guideline on every listing takes seconds.
    /// </summary>
    public int PropertyCount { get; internal set; }

    /// <summary>When the projection last changed the content of the classification.</summary>
    public DateTimeOffset UpdatedAt { get; internal set; }
}

/// <summary>
/// A classification property: a property as assigned to a classification. Table
/// <c>{prefix}classification_property</c>, primary key (<see cref="GuidelineId"/>,
/// <see cref="ClassificationIdentifier"/>, <see cref="Position"/>).
/// </summary>
/// <remarks>
/// <para>
/// Keyed by position rather than identifier because classification property identifiers are not
/// unique within a classification: IFC lists the same property in different property sets of one
/// classification about 4,300 times. Every entry of the event is kept.
/// </para>
/// <para>
/// The property and property set are referenced by identifier (<see cref="PropertyIdentifier"/>,
/// <see cref="PropertySetIdentifier"/>) and stored once per guideline in
/// <see cref="ProjectedProperty"/> and <see cref="ProjectedPropertySet"/>. The assignment is
/// flattened into the <c>Assignment*</c> columns.
/// </para>
/// </remarks>
public class ProjectedClassificationProperty
{
    /// <summary>The GuidelineService id of the guideline (<c>uuid</c>).</summary>
    public Guid GuidelineId { get; internal set; }

    /// <summary>The identifier of the classification that holds it.</summary>
    public string ClassificationIdentifier { get; internal set; } = string.Empty;

    /// <summary>The index in <see cref="ClassificationContent.Properties"/>, i.e. the guideline order.</summary>
    public int Position { get; internal set; }

    /// <summary>
    /// The id in the guideline file, unique within the classification; super-enum parents
    /// reference it.
    /// </summary>
    public string? Id { get; internal set; }

    /// <summary>The identifier; not necessarily unique within the classification.</summary>
    public string? Identifier { get; internal set; }

    /// <summary>
    /// The definition as the event carries it: null when it equals the property's definition,
    /// empty when the classification property explicitly has none. Use
    /// <see cref="ClassificationPropertyContent.EffectiveDefinition"/> on the rebuilt content, or
    /// apply the same rule, to get the definition that applies.
    /// </summary>
    public string? Definition { get; internal set; }

    /// <summary>The Guideline.Model status name.</summary>
    public string? Status { get; internal set; }

    /// <summary>The version.</summary>
    public string? Version { get; internal set; }

    /// <summary>Whether a value is required.</summary>
    public bool IsRequired { get; internal set; }

    /// <summary>Whether the value is read-only.</summary>
    public bool IsReadonly { get; internal set; }

    /// <summary>The sort number.</summary>
    public int SortNumber { get; internal set; }

    /// <summary>The default value.</summary>
    public string? DefaultValue { get; internal set; }

    /// <summary>The reference, usually a URI.</summary>
    public string? Reference { get; internal set; }

    /// <summary>
    /// The identifier of the assigned property (<see cref="ProjectedProperty.Identifier"/>): the key
    /// a value of this classification property is stored under. Null when the classification
    /// property has no property, or one without an identifier (then see <see cref="UnkeyedProperty"/>).
    /// </summary>
    public string? PropertyIdentifier { get; internal set; }

    /// <summary>
    /// The identifier of the property set (<see cref="ProjectedPropertySet.Identifier"/>). Null when
    /// there is none, or one without an identifier (then see <see cref="UnkeyedPropertySet"/>).
    /// </summary>
    public string? PropertySetIdentifier { get; internal set; }

    /// <summary>
    /// The property as JSON (a <see cref="PropertyContent"/>, <c>jsonb</c>), only when it has no identifier and
    /// therefore cannot live in <see cref="ProjectedProperty"/>. Some guidelines (e.g. ISH) have such
    /// properties; keeping them here means nothing the event carries is lost.
    /// </summary>
    public string? UnkeyedProperty { get; internal set; }

    /// <summary>The property set as JSON (a <see cref="PropertySetContent"/>, <c>jsonb</c>), only when it has no identifier.</summary>
    public string? UnkeyedPropertySet { get; internal set; }

    /// <summary>Whether the classification property has an assignment; false means all <c>Assignment*</c> columns are unset.</summary>
    public bool HasAssignment { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.Id"/>.</summary>
    public string? AssignmentId { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.Kind"/>, one of <see cref="AssignmentKinds"/>.</summary>
    public string? AssignmentKind { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.Min"/>.</summary>
    public string? AssignmentMin { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.MinIsInclusive"/>.</summary>
    public bool AssignmentMinIsInclusive { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.Max"/>.</summary>
    public string? AssignmentMax { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.MaxIsInclusive"/>.</summary>
    public bool AssignmentMaxIsInclusive { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.SelectedEnumId"/>.</summary>
    public string? AssignmentSelectedEnumId { get; internal set; }

    /// <summary><see cref="PropertyAssignmentContent.FreeTextEnabled"/>.</summary>
    public bool AssignmentFreeTextEnabled { get; internal set; }

    /// <summary>Whether the assignment has a super-enum <see cref="PropertyAssignmentContent.Parent"/>.</summary>
    public bool HasAssignmentParent { get; internal set; }

    /// <summary><see cref="ClassificationPropertyReference.ClassificationIdentifier"/> of the super-enum parent.</summary>
    public string? AssignmentParentClassificationIdentifier { get; internal set; }

    /// <summary><see cref="ClassificationPropertyReference.ClassificationPropertyId"/> of the super-enum parent.</summary>
    public string? AssignmentParentClassificationPropertyId { get; internal set; }
}

/// <summary>
/// A property definition, once per guideline. Table <c>{prefix}property</c>, primary key
/// (<see cref="GuidelineId"/>, <see cref="Identifier"/>).
/// </summary>
/// <remarks>
/// The events embed the property in every classification property that uses it; the row holds the
/// content of the last event that carried it. It exists as long as a classification property of
/// the guideline references it.
/// </remarks>
public class ProjectedProperty
{
    /// <summary>The GuidelineService id of the guideline (<c>uuid</c>).</summary>
    public Guid GuidelineId { get; internal set; }

    /// <summary>The identifier, unique within the guideline.</summary>
    public string Identifier { get; internal set; } = string.Empty;

    /// <summary>The element's id in the guideline file.</summary>
    public string? Id { get; internal set; }

    /// <summary>The name.</summary>
    public string? Name { get; internal set; }

    /// <summary>The description.</summary>
    public string? Description { get; internal set; }

    /// <summary>The definition, usually a URI.</summary>
    public string? Definition { get; internal set; }

    /// <summary>The Guideline.Model status name.</summary>
    public string? Status { get; internal set; }

    /// <summary>The element version.</summary>
    public string? Version { get; internal set; }

    /// <summary>One of <see cref="PropertyKinds"/>.</summary>
    public string Kind { get; internal set; } = PropertyKinds.Simple;

    /// <summary>The Guideline.Model storage type name, e.g. <c>String</c> or <c>Real</c>.</summary>
    public string? StorageType { get; internal set; }

    /// <summary>The unit type.</summary>
    public string? UnitType { get; internal set; }

    /// <summary>The unit abbreviation.</summary>
    public string? UnitAbbreviation { get; internal set; }

    /// <summary>The code, e.g. the IFC property name.</summary>
    public string? Code { get; internal set; }

    /// <summary>The lower bound of a simple property.</summary>
    public string? Min { get; internal set; }

    /// <summary>Whether <see cref="Min"/> is inclusive.</summary>
    public bool MinIsInclusive { get; internal set; }

    /// <summary>The upper bound of a simple property.</summary>
    public string? Max { get; internal set; }

    /// <summary>Whether <see cref="Max"/> is inclusive.</summary>
    public bool MaxIsInclusive { get; internal set; }

    /// <summary>The allowed values of an enum property in guideline order, as JSON (<see cref="EnumItemContent"/> array, <c>jsonb</c>).</summary>
    public string? Enums { get; internal set; }

    /// <summary>The complex data item of a tree or super-enum property, as JSON (a <see cref="ComplexDataItemContent"/>, <c>jsonb</c>).</summary>
    public string? Item { get; internal set; }

    /// <summary>The level of a super-enum property.</summary>
    public int Level { get; internal set; }

    /// <summary>True when the guideline does not list the property in its domain.</summary>
    public bool ReferencedOnly { get; internal set; }
}

/// <summary>
/// A property set, once per guideline. Table <c>{prefix}property_set</c>, primary key
/// (<see cref="GuidelineId"/>, <see cref="Identifier"/>).
/// </summary>
/// <remarks>
/// Like <see cref="ProjectedProperty"/>: holds the content of the last event that carried it and
/// exists as long as a classification property of the guideline references it.
/// </remarks>
public class ProjectedPropertySet
{
    /// <summary>The GuidelineService id of the guideline (<c>uuid</c>).</summary>
    public Guid GuidelineId { get; internal set; }

    /// <summary>The identifier, unique within the guideline.</summary>
    public string Identifier { get; internal set; } = string.Empty;

    /// <summary>The element's id in the guideline file.</summary>
    public string? Id { get; internal set; }

    /// <summary>The name.</summary>
    public string? Name { get; internal set; }

    /// <summary>The description.</summary>
    public string? Description { get; internal set; }

    /// <summary>The definition, usually a URI.</summary>
    public string? Definition { get; internal set; }

    /// <summary>The Guideline.Model status name.</summary>
    public string? Status { get; internal set; }

    /// <summary>The element version.</summary>
    public string? Version { get; internal set; }

    /// <summary>True when the guideline does not list the property set in its domain.</summary>
    public bool ReferencedOnly { get; internal set; }
}

/// <summary>
/// The read position in one partition, written in the same transaction as the data. Table
/// <c>{prefix}checkpoint</c>, key (<see cref="Topic"/>, <see cref="Partition"/>).
/// </summary>
internal sealed class GuidelineCheckpoint
{
    public string Topic { get; set; } = string.Empty;

    public int Partition { get; set; }

    /// <summary>The offset of the next message to read.</summary>
    public long NextOffset { get; set; }

    /// <summary>The Kafka topic id the offset belongs to, or null for a broker without topic ids.</summary>
    public string? TopicId { get; set; }

    /// <summary>
    /// Written into every guideline and classification row the reader writes. A rebuild takes a higher
    /// one; at its end the rows with a lower one were not on the topic and are deleted.
    /// </summary>
    public long Generation { get; set; }

    /// <summary>True from the start of a rebuild until its end.</summary>
    public bool Rebuilding { get; set; }

    /// <summary>The consumer group of the reader that wrote the checkpoint; information only.</summary>
    public string ConsumerGroup { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// How many classification properties of the guideline reference a property. Table
/// <c>{prefix}property_references</c>, one row per <see cref="ProjectedProperty"/>; the property goes
/// with its last reference.
/// </summary>
internal sealed class PropertyReferences
{
    public Guid GuidelineId { get; set; }

    public string Identifier { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>
/// How many classification properties of the guideline reference a property set. Table
/// <c>{prefix}property_set_references</c>, one row per <see cref="ProjectedPropertySet"/>.
/// </summary>
internal sealed class PropertySetReferences
{
    public Guid GuidelineId { get; set; }

    public string Identifier { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>
/// The state of a guideline header before the running rebuild first wrote it, so that the rebuild
/// reports only net changes. Table <c>{prefix}guideline_rebuild</c>; empty outside a rebuild.
/// </summary>
internal sealed class GuidelineRebuildEntry
{
    public Guid GuidelineId { get; set; }

    /// <summary>The content hash before the rebuild, or null if the header did not exist.</summary>
    public string? ContentHash { get; set; }

    /// <summary>The name before the rebuild.</summary>
    public string? Name { get; set; }
}

/// <summary>
/// The state of a classification before the running rebuild first wrote it. Table
/// <c>{prefix}classification_rebuild</c>; empty outside a rebuild.
/// </summary>
internal sealed class ClassificationRebuildEntry
{
    public Guid GuidelineId { get; set; }

    public string Identifier { get; set; } = string.Empty;

    /// <summary>The content hash before the rebuild, or null if the classification did not exist.</summary>
    public string? ContentHash { get; set; }

    /// <summary>The property identifiers the classification used before the rebuild.</summary>
    public string[]? PropertyIdentifiers { get; set; }
}
