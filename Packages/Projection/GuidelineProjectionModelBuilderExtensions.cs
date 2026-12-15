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
using Gaeco.Guideline.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gaeco.Guideline.Projection;

/// <summary>Maps the projection tables into the service's DbContext.</summary>
public static class GuidelineProjectionModelBuilderExtensions
{
    /// <summary>The column of the rebuild generation, a shadow property of guidelines and classifications.</summary>
    internal const string Generation = "Generation";

    /// <summary>The column of the content hash, a shadow property of guidelines and classifications.</summary>
    internal const string ContentHash = "ContentHash";

    /// <summary>
    /// Maps the projection entities (namespace <c>Gaeco.Guideline.Projection.Entities</c>) to the tables
    /// <c>{tablePrefix}guideline</c>, <c>{tablePrefix}classification</c>,
    /// <c>{tablePrefix}classification_property</c>, <c>{tablePrefix}property</c>,
    /// <c>{tablePrefix}property_set</c>, <c>{tablePrefix}checkpoint</c>, the reference counts
    /// <c>{tablePrefix}property_references</c> and <c>{tablePrefix}property_set_references</c> and the rebuild tables
    /// <c>{tablePrefix}guideline_rebuild</c> and <c>{tablePrefix}classification_rebuild</c>, e.g.
    /// <c>guideline_guideline</c> for <c>"guideline_"</c>. Call it from <c>OnModelCreating</c>, then add a
    /// migration. PostgreSQL only.
    /// </summary>
    /// <remarks>
    /// Table and column names are snake_case whatever naming convention the service uses; constraints
    /// and indexes have EF's default names. There are no foreign keys: the topic has no order between
    /// keys, so a classification may arrive before its guideline's header. Guideline ids are
    /// <c>uuid</c>. Identifiers use the collation <c>"C"</c>: they are case-sensitive and compared byte
    /// by byte. Lists and nested objects are <c>jsonb</c>.
    /// </remarks>
    /// <param name="modelBuilder">The model builder of the DbContext.</param>
    /// <param name="tablePrefix">Lowercase letters, digits and <c>_</c>, ending with <c>_</c>, e.g. <c>"guideline_"</c>.</param>
    /// <param name="schema">The database schema of the tables, or null for the default schema.</param>
    /// <returns>The model builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="tablePrefix"/> is not such a prefix.</exception>
    public static ModelBuilder ApplyGuidelineProjection(this ModelBuilder modelBuilder, string tablePrefix, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ValidateTablePrefix(tablePrefix);

        modelBuilder.Entity<ProjectedGuideline>(e =>
        {
            e.ToTable(tablePrefix + "guideline", schema);
            e.HasKey(g => g.GuidelineId);
            e.Property<long>(Generation);
            e.Property<string>(ContentHash).IsRequired();
            e.Property(g => g.ComplexData).HasColumnType("jsonb");
            SnakeCaseColumns(e);
        });

        modelBuilder.Entity<ProjectedClassification>(e =>
        {
            e.ToTable(tablePrefix + "classification", schema);
            e.HasKey(c => new { c.GuidelineId, c.Identifier });
            // Whether another guideline defines the identifier, and lookups by identifier alone.
            e.HasIndex(c => c.Identifier);
            e.Property<long>(Generation);
            e.Property<string>(ContentHash).IsRequired();
            e.Property(c => c.Children).HasColumnType("jsonb");
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(ProjectedClassification.Identifier));
        });

        modelBuilder.Entity<ProjectedClassificationProperty>(e =>
        {
            e.ToTable(tablePrefix + "classification_property", schema);
            e.HasKey(p => new { p.GuidelineId, p.ClassificationIdentifier, p.Position });
            e.Property(p => p.UnkeyedProperty).HasColumnType("jsonb");
            e.Property(p => p.UnkeyedPropertySet).HasColumnType("jsonb");
            SnakeCaseColumns(e);
            ByteOrder(e,
                nameof(ProjectedClassificationProperty.ClassificationIdentifier),
                nameof(ProjectedClassificationProperty.PropertyIdentifier), nameof(ProjectedClassificationProperty.PropertySetIdentifier));
        });

        modelBuilder.Entity<ProjectedProperty>(e =>
        {
            e.ToTable(tablePrefix + "property", schema);
            e.HasKey(p => new { p.GuidelineId, p.Identifier });
            e.Property(p => p.Enums).HasColumnType("jsonb");
            e.Property(p => p.Item).HasColumnType("jsonb");
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(ProjectedProperty.Identifier));
        });

        modelBuilder.Entity<ProjectedPropertySet>(e =>
        {
            e.ToTable(tablePrefix + "property_set", schema);
            e.HasKey(s => new { s.GuidelineId, s.Identifier });
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(ProjectedPropertySet.Identifier));
        });

        modelBuilder.Entity<PropertyReferences>(e =>
        {
            e.ToTable(tablePrefix + "property_references", schema);
            e.HasKey(r => new { r.GuidelineId, r.Identifier });
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(PropertyReferences.Identifier));
        });

        modelBuilder.Entity<PropertySetReferences>(e =>
        {
            e.ToTable(tablePrefix + "property_set_references", schema);
            e.HasKey(r => new { r.GuidelineId, r.Identifier });
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(PropertySetReferences.Identifier));
        });

        modelBuilder.Entity<GuidelineRebuildEntry>(e =>
        {
            e.ToTable(tablePrefix + "guideline_rebuild", schema);
            e.HasKey(r => r.GuidelineId);
            SnakeCaseColumns(e);
        });

        modelBuilder.Entity<ClassificationRebuildEntry>(e =>
        {
            e.ToTable(tablePrefix + "classification_rebuild", schema);
            e.HasKey(r => new { r.GuidelineId, r.Identifier });
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(ClassificationRebuildEntry.Identifier));
        });

        modelBuilder.Entity<GuidelineCheckpoint>(e =>
        {
            e.ToTable(tablePrefix + "checkpoint", schema);
            e.HasKey(c => new { c.Topic, c.Partition });
            SnakeCaseColumns(e);
            ByteOrder(e, nameof(GuidelineCheckpoint.Topic));
        });

        return modelBuilder;
    }

    /// <summary>Lowercase letters, digits and <c>_</c>, at least one of them before the closing <c>_</c>.</summary>
    internal static void ValidateTablePrefix(string tablePrefix)
    {
        ArgumentNullException.ThrowIfNull(tablePrefix);
        if (tablePrefix.Length < 2 || tablePrefix[^1] != '_'
            || !tablePrefix.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
        {
            throw new ArgumentException(
                $"The table prefix \"{tablePrefix}\" is invalid: use lowercase letters, digits and '_', ending with '_' after at least one other character, e.g. \"guideline_\".",
                nameof(tablePrefix));
        }
    }

    /// <summary>Gives the columns the collation <c>"C"</c>: compared byte by byte, as their indexes are.</summary>
    private static void ByteOrder<T>(EntityTypeBuilder<T> entity, params string[] properties) where T : class
    {
        foreach (var property in properties)
            entity.Property(property).UseCollation("C");
    }

    private static void SnakeCaseColumns<T>(EntityTypeBuilder<T> entity) where T : class
    {
        foreach (var property in entity.Metadata.GetDeclaredProperties())
            entity.Property(property.Name).HasColumnName(ToSnakeCase(property.Name));
    }

    /// <summary><c>AssignmentMinIsInclusive</c> → <c>assignment_min_is_inclusive</c>.</summary>
    internal static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                // A word starts at an upper-case letter after a lower-case one or a digit, and at the
                // last capital of an acronym followed by lower case ("URLValue" → "url_value").
                var startsWord = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                    || (char.IsUpper(name[i - 1]) && i + 1 < name.Length && char.IsLower(name[i + 1])));
                if (startsWord)
                    builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }
}
