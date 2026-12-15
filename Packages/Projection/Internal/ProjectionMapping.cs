// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using Gaeco.Guideline.Contracts;
using static Gaeco.Guideline.Projection.Internal.ProjectionDb;

namespace Gaeco.Guideline.Projection.Internal;

/// <summary>Translates between the event contents and the projection rows, both ways.</summary>
internal static class ProjectionMapping
{
    /// <summary>A list or nested object as the JSON of a <c>jsonb</c> column.</summary>
    public static string? Json<T>(T? value) where T : class =>
        value is null ? null : GuidelineEventJson.Serialize(value);

    private static T? FromJson<T>(string? json) where T : class =>
        json is null ? null : GuidelineEventJson.Deserialize<T>(json);

    /// <summary>
    /// Whether an element can be stored in its own table: references between elements go by
    /// identifier, so one without an identifier stays embedded in its classification property.
    /// </summary>
    public static bool IsKeyed(GuidelineElement? element) => !string.IsNullOrEmpty(element?.Identifier);

    /// <summary>
    /// Adds the classification property rows of <paramref name="content"/> to <paramref name="rows"/>
    /// and returns the property and property-set definitions it embeds, by identifier.
    /// </summary>
    /// <remarks>
    /// The position stays the index in the event, so a (contract-violating) null entry leaves a gap
    /// instead of shifting the rest. A property identifier is unique within a guideline, so every
    /// embedded copy is the same definition; the first one is as good as any.
    /// </remarks>
    public static (Dictionary<string, PropertyContent> Properties, Dictionary<string, PropertySetContent> Sets) Rows(
        Guid guidelineId, ClassificationContent content, List<ProjectedClassificationProperty> rows)
    {
        var properties = new Dictionary<string, PropertyContent>(StringComparer.Ordinal);
        var sets = new Dictionary<string, PropertySetContent>(StringComparer.Ordinal);
        var position = 0;
        foreach (var cp in content.Properties ?? [])
        {
            var index = position++;
            if (cp is null)
                continue;

            rows.Add(ToRow(guidelineId, content.Identifier!, index, cp));
            if (IsKeyed(cp.Property))
                properties.TryAdd(cp.Property!.Identifier!, cp.Property);
            if (IsKeyed(cp.PropertySet))
                sets.TryAdd(cp.PropertySet!.Identifier!, cp.PropertySet);
        }
        return (properties, sets);
    }

    public static ProjectedClassificationProperty ToRow(
        Guid guidelineId, string classificationIdentifier, int position, ClassificationPropertyContent cp)
    {
        var assignment = cp.Assignment;
        return new ProjectedClassificationProperty
        {
            GuidelineId = guidelineId,
            ClassificationIdentifier = classificationIdentifier,
            Position = position,
            Id = cp.Id,
            Identifier = cp.Identifier,
            Definition = cp.Definition,
            Status = cp.Status,
            Version = cp.Version,
            IsRequired = cp.IsRequired,
            IsReadonly = cp.IsReadonly,
            SortNumber = cp.SortNumber,
            DefaultValue = cp.DefaultValue,
            Reference = cp.Reference,
            PropertyIdentifier = IsKeyed(cp.Property) ? cp.Property!.Identifier : null,
            PropertySetIdentifier = IsKeyed(cp.PropertySet) ? cp.PropertySet!.Identifier : null,
            UnkeyedProperty = IsKeyed(cp.Property) ? null : Json(cp.Property),
            UnkeyedPropertySet = IsKeyed(cp.PropertySet) ? null : Json(cp.PropertySet),
            HasAssignment = assignment is not null,
            AssignmentId = assignment?.Id,
            AssignmentKind = assignment?.Kind,
            AssignmentMin = assignment?.Min,
            AssignmentMinIsInclusive = assignment?.MinIsInclusive ?? false,
            AssignmentMax = assignment?.Max,
            AssignmentMaxIsInclusive = assignment?.MaxIsInclusive ?? false,
            AssignmentSelectedEnumId = assignment?.SelectedEnumId,
            AssignmentFreeTextEnabled = assignment?.FreeTextEnabled ?? false,
            HasAssignmentParent = assignment?.Parent is not null,
            AssignmentParentClassificationIdentifier = assignment?.Parent?.ClassificationIdentifier,
            AssignmentParentClassificationPropertyId = assignment?.Parent?.ClassificationPropertyId,
        };
    }

    /// <summary>
    /// The classification as the projection stores it and <see cref="LoadContentsAsync"/> returns it,
    /// built in memory from the rows it would write: what its content hash covers.
    /// </summary>
    public static ClassificationContent Projected(Guid guidelineId, ClassificationContent content)
    {
        var cps = new List<ProjectedClassificationProperty>();
        var (properties, sets) = Rows(guidelineId, content, cps);
        var row = new ProjectedClassification { GuidelineId = guidelineId, Identifier = content.Identifier! };
        Fill(row, content);
        return ToContent(row, cps,
            properties.ToDictionary(p => p.Key, p => PropertyRow(guidelineId, p.Key, p.Value), StringComparer.Ordinal),
            sets.ToDictionary(s => s.Key, s => PropertySetRow(guidelineId, s.Key, s.Value), StringComparer.Ordinal));
    }

    /// <summary>The header as the projection stores it and returns it: what its content hash covers.</summary>
    public static GuidelineUpserted Projected(GuidelineUpserted header)
    {
        var row = new ProjectedGuideline { GuidelineId = header.GuidelineId };
        Fill(row, header);
        return ToEvent(row);
    }

    public static ProjectedProperty PropertyRow(Guid guidelineId, string identifier, PropertyContent content)
    {
        var row = new ProjectedProperty { GuidelineId = guidelineId, Identifier = identifier };
        Fill(row, content);
        return row;
    }

    public static ProjectedPropertySet PropertySetRow(Guid guidelineId, string identifier, PropertySetContent content)
    {
        var row = new ProjectedPropertySet { GuidelineId = guidelineId, Identifier = identifier };
        Fill(row, content);
        return row;
    }

    public static void Fill(ProjectedClassification row, ClassificationContent content)
    {
        row.Id = content.Id;
        row.Name = content.Name;
        row.Description = content.Description;
        row.Definition = content.Definition;
        row.Status = content.Status;
        row.Version = content.Version;
        row.Code = content.Code;
        row.Parent = content.Parent;
        row.Children = Json(content.Children);
    }

    public static void Fill(ProjectedProperty row, PropertyContent content)
    {
        row.Id = content.Id;
        row.Name = content.Name;
        row.Description = content.Description;
        row.Definition = content.Definition;
        row.Status = content.Status;
        row.Version = content.Version;
        // An explicit JSON null would otherwise violate the NOT NULL column; absent means Simple anyway.
        row.Kind = content.Kind ?? PropertyKinds.Simple;
        row.StorageType = content.StorageType;
        row.UnitType = content.UnitType;
        row.UnitAbbreviation = content.UnitAbbreviation;
        row.Code = content.Code;
        row.Min = content.Min;
        row.MinIsInclusive = content.MinIsInclusive;
        row.Max = content.Max;
        row.MaxIsInclusive = content.MaxIsInclusive;
        row.Enums = Json(content.Enums);
        row.Item = Json(content.Item);
        row.Level = content.Level;
        row.ReferencedOnly = content.ReferencedOnly;
    }

    public static void Fill(ProjectedPropertySet row, PropertySetContent content)
    {
        row.Id = content.Id;
        row.Name = content.Name;
        row.Description = content.Description;
        row.Definition = content.Definition;
        row.Status = content.Status;
        row.Version = content.Version;
        row.ReferencedOnly = content.ReferencedOnly;
    }

    public static void Fill(ProjectedGuideline row, GuidelineUpserted header)
    {
        var guideline = header.Guideline ?? new GuidelineElement();
        var domain = header.Domain ?? new GuidelineElement();
        row.Name = header.Name ?? string.Empty;
        row.SchemaVersion = header.SchemaVersion;
        row.GuidelineElementId = guideline.Id;
        row.GuidelineIdentifier = guideline.Identifier;
        row.GuidelineName = guideline.Name;
        row.GuidelineDescription = guideline.Description;
        row.GuidelineDefinition = guideline.Definition;
        row.GuidelineStatus = guideline.Status;
        row.GuidelineVersion = guideline.Version;
        row.DomainId = domain.Id;
        row.DomainIdentifier = domain.Identifier;
        row.DomainName = domain.Name;
        row.DomainDescription = domain.Description;
        row.DomainDefinition = domain.Definition;
        row.DomainStatus = domain.Status;
        row.DomainVersion = domain.Version;
        row.ComplexData = Json(header.ComplexData);
        row.PublicationVersion = header.Version;
    }

    /// <summary>The header as the event carried it.</summary>
    public static GuidelineUpserted ToEvent(ProjectedGuideline row) => new()
    {
        GuidelineId = row.GuidelineId,
        Version = row.PublicationVersion,
        Name = row.Name,
        SchemaVersion = row.SchemaVersion,
        Guideline = new GuidelineElement
        {
            Id = row.GuidelineElementId,
            Identifier = row.GuidelineIdentifier,
            Name = row.GuidelineName,
            Description = row.GuidelineDescription,
            Definition = row.GuidelineDefinition,
            Status = row.GuidelineStatus,
            Version = row.GuidelineVersion,
        },
        Domain = new GuidelineElement
        {
            Id = row.DomainId,
            Identifier = row.DomainIdentifier,
            Name = row.DomainName,
            Description = row.DomainDescription,
            Definition = row.DomainDefinition,
            Status = row.DomainStatus,
            Version = row.DomainVersion,
        },
        ComplexData = FromJson<GuidelineElement>(row.ComplexData),
    };

    /// <summary>
    /// Rebuilds a classification as the event carried it. A classification without classification
    /// properties comes back with <c>Properties</c> null, as the GuidelineService sends it.
    /// </summary>
    public static ClassificationContent ToContent(
        ProjectedClassification row,
        IReadOnlyList<ProjectedClassificationProperty> cps,
        IReadOnlyDictionary<string, ProjectedProperty> properties,
        IReadOnlyDictionary<string, ProjectedPropertySet> propertySets) => new()
    {
        Id = row.Id,
        Identifier = row.Identifier,
        Name = row.Name,
        Description = row.Description,
        Definition = row.Definition,
        Status = row.Status,
        Version = row.Version,
        Code = row.Code,
        Parent = row.Parent,
        Children = FromJson<IReadOnlyList<string?>>(row.Children),
        ReferencedOnly = false,
        Properties = cps.Count == 0 ? null : cps.Select(cp => ToContent(cp, properties, propertySets)).ToList(),
    };

    private static ClassificationPropertyContent ToContent(
        ProjectedClassificationProperty cp,
        IReadOnlyDictionary<string, ProjectedProperty> properties,
        IReadOnlyDictionary<string, ProjectedPropertySet> propertySets) => new()
    {
        Id = cp.Id,
        Identifier = cp.Identifier,
        Definition = cp.Definition,
        Status = cp.Status,
        Version = cp.Version,
        IsRequired = cp.IsRequired,
        IsReadonly = cp.IsReadonly,
        SortNumber = cp.SortNumber,
        DefaultValue = cp.DefaultValue,
        Reference = cp.Reference,
        // The rows are kept as long as a classification property references them; the fallback only
        // guards against a database edited by hand and at least keeps the key.
        Property = cp.PropertyIdentifier is { } propertyId
            ? properties.TryGetValue(propertyId, out var property) ? ToContent(property) : new PropertyContent { Identifier = propertyId }
            : FromJson<PropertyContent>(cp.UnkeyedProperty),
        PropertySet = cp.PropertySetIdentifier is { } setId
            ? propertySets.TryGetValue(setId, out var set) ? ToContent(set) : new PropertySetContent { Identifier = setId }
            : FromJson<PropertySetContent>(cp.UnkeyedPropertySet),
        Assignment = !cp.HasAssignment ? null : new PropertyAssignmentContent
        {
            Id = cp.AssignmentId,
            Kind = cp.AssignmentKind ?? AssignmentKinds.Simple,
            Min = cp.AssignmentMin,
            MinIsInclusive = cp.AssignmentMinIsInclusive,
            Max = cp.AssignmentMax,
            MaxIsInclusive = cp.AssignmentMaxIsInclusive,
            SelectedEnumId = cp.AssignmentSelectedEnumId,
            FreeTextEnabled = cp.AssignmentFreeTextEnabled,
            Parent = !cp.HasAssignmentParent ? null : new ClassificationPropertyReference
            {
                ClassificationIdentifier = cp.AssignmentParentClassificationIdentifier,
                ClassificationPropertyId = cp.AssignmentParentClassificationPropertyId,
            },
        },
    };

    /// <summary>The property as the events carry it.</summary>
    public static PropertyContent ToContent(ProjectedProperty row) => new()
    {
        Id = row.Id,
        Identifier = row.Identifier,
        Name = row.Name,
        Description = row.Description,
        Definition = row.Definition,
        Status = row.Status,
        Version = row.Version,
        Kind = row.Kind,
        StorageType = row.StorageType,
        UnitType = row.UnitType,
        UnitAbbreviation = row.UnitAbbreviation,
        Code = row.Code,
        Min = row.Min,
        MinIsInclusive = row.MinIsInclusive,
        Max = row.Max,
        MaxIsInclusive = row.MaxIsInclusive,
        Enums = FromJson<IReadOnlyList<EnumItemContent>>(row.Enums),
        Item = FromJson<ComplexDataItemContent>(row.Item),
        Level = row.Level,
        ReferencedOnly = row.ReferencedOnly,
    };

    /// <summary>The property set as the events carry it.</summary>
    public static PropertySetContent ToContent(ProjectedPropertySet row) => new()
    {
        Id = row.Id,
        Identifier = row.Identifier,
        Name = row.Name,
        Description = row.Description,
        Definition = row.Definition,
        Status = row.Status,
        Version = row.Version,
        ReferencedOnly = row.ReferencedOnly,
    };

    /// <summary>The property or property-set definitions of the given keys; keys without identifier are skipped.</summary>
    private static Task<List<T>> LoadDefinitionsAsync<T>(
        DbContext db, IEnumerable<(Guid GuidelineId, string? Identifier)> keys, CancellationToken ct) where T : class
    {
        var distinct = keys.Where(k => k.Identifier is not null).Distinct().ToList();
        if (distinct.Count == 0)
            return Task.FromResult(new List<T>());
        return db.Set<T>().FromSqlRaw($"""
            SELECT t.* FROM {db.Table<T>()} t JOIN unnest(@gids, @ids) AS k(guideline_id, identifier)
                ON t.guideline_id = k.guideline_id AND t.identifier = k.identifier
            """,
            Parameter("gids", distinct.Select(k => k.GuidelineId).ToArray()),
            Parameter("ids", distinct.Select(k => k.Identifier!).ToArray())).AsNoTracking().ToListAsync(ct);
    }

    /// <summary>
    /// Rebuilds classifications as the events carried them, with their classification properties and
    /// the definitions these reference, in four queries; a key without a row is left out.
    /// </summary>
    public static async Task<Dictionary<(Guid GuidelineId, string Identifier), ClassificationContent>> LoadContentsAsync(
        DbContext db, IReadOnlyList<(Guid GuidelineId, string Identifier)> keys, CancellationToken ct)
    {
        var contents = new Dictionary<(Guid, string), ClassificationContent>();
        if (keys.Count == 0)
            return contents;
        object[] parameters = [Parameter("gids", keys.Select(k => k.GuidelineId).ToArray()), Parameter("ids", keys.Select(k => k.Identifier).ToArray())];
        const string Keys = "unnest(@gids, @ids) AS k(guideline_id, identifier)";
        var cpTable = db.Table<ProjectedClassificationProperty>();

        var classifications = await db.Set<ProjectedClassification>().FromSqlRaw($"""
            SELECT t.* FROM {db.Table<ProjectedClassification>()} t JOIN {Keys} ON t.guideline_id = k.guideline_id AND t.identifier = k.identifier
            """, parameters).AsNoTracking().ToListAsync(ct);
        var cpRows = await db.Set<ProjectedClassificationProperty>().FromSqlRaw($"""
            SELECT p.* FROM {cpTable} p JOIN {Keys} ON p.guideline_id = k.guideline_id AND p.classification_identifier = k.identifier
            """, parameters).AsNoTracking().ToListAsync(ct);
        var cps = cpRows.OrderBy(p => p.Position).ToLookup(p => (p.GuidelineId, p.ClassificationIdentifier));

        // The definitions by the keys the classification properties name, through the primary keys. A
        // subquery on the classification properties instead lets the planner probe them once per
        // definition, all classification properties of the guideline each time.
        var properties = (await LoadDefinitionsAsync<ProjectedProperty>(
                db, cpRows.Select(p => (p.GuidelineId, p.PropertyIdentifier)), ct))
            .GroupBy(p => p.GuidelineId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(p => p.Identifier, StringComparer.Ordinal));
        var sets = (await LoadDefinitionsAsync<ProjectedPropertySet>(
                db, cpRows.Select(p => (p.GuidelineId, p.PropertySetIdentifier)), ct))
            .GroupBy(s => s.GuidelineId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(s => s.Identifier, StringComparer.Ordinal));

        foreach (var classification in classifications)
        {
            var guidelineId = classification.GuidelineId;
            contents[(guidelineId, classification.Identifier)] = ToContent(
                classification,
                [.. cps[(guidelineId, classification.Identifier)]],
                properties.GetValueOrDefault(guidelineId) ?? new(),
                sets.GetValueOrDefault(guidelineId) ?? new());
        }
        return contents;
    }
}
