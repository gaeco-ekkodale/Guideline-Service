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
using Gaeco.Guideline.Contracts;

namespace Gaeco.Guideline.Projection;

/// <summary>
/// Reads the guideline projection as stored: immutable records and the contract types of
/// <c>Gaeco.Guideline.Contracts</c>, without computed or effective values. Scoped.
/// </summary>
/// <remarks>
/// <para>
/// Classification identifiers are unique only within a guideline; the tables are keyed by guideline.
/// The lookups taking a guideline id read exactly that guideline. Those taking only an identifier
/// are for services that treat identifiers as unique across guidelines: should two guidelines
/// define the same identifier, they read from the guideline with the smallest id, so the result
/// stays deterministic.
/// </para>
/// <para>
/// Identifiers and names are compared and ordered ordinally, in SQL. For joins of your own use <see cref="IGuidelineQueries"/>;
/// the projection is written only by the package's consumer.
/// </para>
/// </remarks>
public interface IGuidelineCatalog
{
    /// <summary>All guideline headers, ordered by name, then id.</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<GuidelineInfo>> GetGuidelinesAsync(CancellationToken cancellationToken = default);

    /// <summary>One guideline header, or null when the projection does not hold the guideline.</summary>
    /// <param name="guidelineId">The GuidelineService id of the guideline.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<GuidelineInfo?> FindGuidelineAsync(Guid guidelineId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Summaries of the classifications, ordered by guideline name, guideline id and identifier. Without
    /// a guideline id: those of all guidelines, one entry per guideline and identifier. A classification
    /// whose guideline's header has not arrived yet has an empty guideline name.
    /// </summary>
    /// <param name="guidelineId">Only the classifications of this guideline; null for all.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<ClassificationSummary>> GetClassificationsAsync(Guid? guidelineId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// A classification of a guideline with all of its classification properties, rebuilt in
    /// guideline order with their embedded property, property set and assignment: the content of the
    /// last event that upserted it.
    /// </summary>
    /// <param name="guidelineId">The GuidelineService id of the guideline.</param>
    /// <param name="identifier">The classification identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The classification, or null when the guideline does not define it.</returns>
    Task<ClassificationContent?> FindClassificationAsync(Guid guidelineId, string identifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="FindClassificationAsync(Guid, string, CancellationToken)"/>, from the guideline
    /// with the smallest id among those defining the identifier.
    /// </summary>
    /// <param name="identifier">The classification identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The classification, or null when no guideline defines it.</returns>
    Task<ClassificationContent?> FindClassificationAsync(string identifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// The classification properties of a classification of a guideline in guideline order, exactly
    /// as the event carried them (embedded property, property set and assignment). A property listed
    /// twice in the classification, e.g. in two property sets, appears twice. Empty when the
    /// classification is unknown or has none.
    /// </summary>
    /// <param name="guidelineId">The GuidelineService id of the guideline.</param>
    /// <param name="classificationIdentifier">The classification identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<ClassificationPropertyContent>> GetPropertiesAsync(
        Guid guidelineId, string classificationIdentifier, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="GetPropertiesAsync(Guid, string, CancellationToken)"/>, from the guideline
    /// with the smallest id among those defining the classification identifier.
    /// </summary>
    /// <param name="classificationIdentifier">The classification identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<ClassificationPropertyContent>> GetPropertiesAsync(string classificationIdentifier, CancellationToken cancellationToken = default);

    /// <summary>Whether any guideline defines a classification with this identifier.</summary>
    /// <param name="identifier">The classification identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<bool> IsClassificationDefinedAsync(string identifier, CancellationToken cancellationToken = default);
}

/// <summary>
/// Untracked queries over the projection tables, for services that join them with their own data
/// in SQL. Scoped. Prefer <see cref="IGuidelineCatalog"/> where it covers the need: it rebuilds
/// classifications in the shape of the contract.
/// </summary>
/// <remarks>
/// The tables are written only by the package's consumer. The entities' setters are internal to
/// the package, and the queries are untracked, so nothing read here can be saved back by accident;
/// do not write the tables through the DbContext either.
/// </remarks>
public interface IGuidelineQueries
{
    /// <summary>The guideline headers.</summary>
    IQueryable<ProjectedGuideline> Guidelines { get; }

    /// <summary>The classifications.</summary>
    IQueryable<ProjectedClassification> Classifications { get; }

    /// <summary>The classification properties; order by <see cref="ProjectedClassificationProperty.Position"/> for the guideline order.</summary>
    IQueryable<ProjectedClassificationProperty> ClassificationProperties { get; }

    /// <summary>The property definitions.</summary>
    IQueryable<ProjectedProperty> Properties { get; }

    /// <summary>The property sets.</summary>
    IQueryable<ProjectedPropertySet> PropertySets { get; }
}

/// <summary>A guideline header, as <see cref="IGuidelineCatalog"/> returns it.</summary>
/// <param name="GuidelineId">The GuidelineService id of the guideline.</param>
/// <param name="Name">The display name in gaeco.</param>
/// <param name="Identifier">The identifier of the guideline element.</param>
/// <param name="Version">The version of the guideline element.</param>
/// <param name="Status">The Guideline.Model status name of the guideline element.</param>
/// <param name="DomainIdentifier">The domain identifier; mapping documents address a guideline by it and <paramref name="DomainVersion"/>.</param>
/// <param name="DomainName">The domain name.</param>
/// <param name="DomainVersion">The domain version.</param>
/// <param name="UpdatedAt">When the header was last upserted.</param>
/// <param name="PublicationVersion">The version of the header (<see cref="GuidelineUpserted.Version"/>).</param>
public sealed record GuidelineInfo(
    Guid GuidelineId,
    string Name,
    string? Identifier,
    string? Version,
    string? Status,
    string? DomainIdentifier,
    string? DomainName,
    string? DomainVersion,
    DateTimeOffset UpdatedAt,
    long PublicationVersion);

/// <summary>A classification without its properties, for lists.</summary>
/// <param name="GuidelineId">The GuidelineService id of the guideline.</param>
/// <param name="GuidelineName">The display name of the guideline.</param>
/// <param name="Identifier">The classification identifier.</param>
/// <param name="Name">The name.</param>
/// <param name="Code">The code.</param>
/// <param name="Status">The Guideline.Model status name.</param>
/// <param name="PropertyCount">The number of distinct properties the classification uses; a property listed twice (e.g. in two property sets) counts once.</param>
public sealed record ClassificationSummary(
    Guid GuidelineId,
    string GuidelineName,
    string Identifier,
    string? Name,
    string? Code,
    string? Status,
    int PropertyCount);
