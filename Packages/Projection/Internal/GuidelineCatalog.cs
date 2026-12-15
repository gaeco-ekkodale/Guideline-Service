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

namespace Gaeco.Guideline.Projection.Internal;

/// <summary>The <see cref="IGuidelineCatalog"/> of <typeparamref name="TDbContext"/>: reads the projection tables, untracked.</summary>
internal sealed class GuidelineCatalog<TDbContext> : IGuidelineCatalog where TDbContext : DbContext
{
    private readonly TDbContext _db;

    public GuidelineCatalog(TDbContext db) => _db = db;

    private IQueryable<ProjectedGuideline> Guidelines => _db.Set<ProjectedGuideline>().AsNoTracking();

    private IQueryable<ProjectedClassification> Classifications => _db.Set<ProjectedClassification>().AsNoTracking();

    private IQueryable<ProjectedClassificationProperty> ClassificationProperties => _db.Set<ProjectedClassificationProperty>().AsNoTracking();

    /// <inheritdoc />
    public async Task<IReadOnlyList<GuidelineInfo>> GetGuidelinesAsync(CancellationToken cancellationToken = default) =>
        (await Guidelines.OrderBy(g => EF.Functions.Collate(g.Name, "C")).ThenBy(g => g.GuidelineId).ToListAsync(cancellationToken))
            .Select(ToInfo)
            .ToList();

    /// <inheritdoc />
    public async Task<GuidelineInfo?> FindGuidelineAsync(Guid guidelineId, CancellationToken cancellationToken = default)
    {
        var guideline = await Guidelines.FirstOrDefaultAsync(g => g.GuidelineId == guidelineId, cancellationToken);
        return guideline is null ? null : ToInfo(guideline);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClassificationSummary>> GetClassificationsAsync(
        Guid? guidelineId = null, CancellationToken cancellationToken = default)
    {
        var classifications = Classifications;
        if (guidelineId is not null)
            classifications = classifications.Where(c => c.GuidelineId == guidelineId);

        // A classification may be projected before its guideline's header; it is listed with an empty name then.
        var rows = await classifications
            .GroupJoin(Guidelines, c => c.GuidelineId, g => g.GuidelineId, (c, g) => new { Classification = c, Guidelines = g })
            .SelectMany(x => x.Guidelines.DefaultIfEmpty(), (x, g) => new { x.Classification, GuidelineName = g == null ? "" : g.Name })
            .OrderBy(x => EF.Functions.Collate(x.GuidelineName, "C"))
            .ThenBy(x => x.Classification.GuidelineId)
            .ThenBy(x => x.Classification.Identifier)
            .Select(x => new
            {
                x.Classification.GuidelineId,
                x.GuidelineName,
                x.Classification.Identifier,
                x.Classification.Name,
                x.Classification.Code,
                x.Classification.Status,
                x.Classification.PropertyCount,
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new ClassificationSummary(r.GuidelineId, r.GuidelineName, r.Identifier, r.Name, r.Code, r.Status, r.PropertyCount))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<ClassificationContent?> FindClassificationAsync(
        Guid guidelineId, string identifier, CancellationToken cancellationToken = default)
    {
        var classification = await Classifications
            .FirstOrDefaultAsync(c => c.GuidelineId == guidelineId && c.Identifier == identifier, cancellationToken);
        return classification is null ? null : await LoadContentAsync(_db, classification, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ClassificationContent?> FindClassificationAsync(string identifier, CancellationToken cancellationToken = default)
    {
        // Normally one row.
        var classification = await Classifications.Where(c => c.Identifier == identifier).OrderBy(c => c.GuidelineId).FirstOrDefaultAsync(cancellationToken);
        return classification is null ? null : await LoadContentAsync(_db, classification, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClassificationPropertyContent>> GetPropertiesAsync(
        Guid guidelineId, string classificationIdentifier, CancellationToken cancellationToken = default) =>
        (await FindClassificationAsync(guidelineId, classificationIdentifier, cancellationToken))?.Properties ?? [];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClassificationPropertyContent>> GetPropertiesAsync(
        string classificationIdentifier, CancellationToken cancellationToken = default) =>
        (await FindClassificationAsync(classificationIdentifier, cancellationToken))?.Properties ?? [];

    /// <inheritdoc />
    public Task<bool> IsClassificationDefinedAsync(string identifier, CancellationToken cancellationToken = default) =>
        Classifications.AnyAsync(c => c.Identifier == identifier, cancellationToken);

    /// <summary>Rebuilds the classification with its classification properties and their definitions.</summary>
    private static async Task<ClassificationContent> LoadContentAsync(DbContext db, ProjectedClassification classification, CancellationToken cancellationToken)
    {
        var (guidelineId, identifier) = (classification.GuidelineId, classification.Identifier);
        var cps = await db.Set<ProjectedClassificationProperty>()
            .AsNoTracking()
            .Where(p => p.GuidelineId == guidelineId && p.ClassificationIdentifier == identifier)
            .OrderBy(p => p.Position)
            .ToListAsync(cancellationToken);

        var propertyIds = cps.Select(p => p.PropertyIdentifier).OfType<string>().Distinct().ToList();
        var properties = propertyIds.Count == 0
            ? new Dictionary<string, ProjectedProperty>()
            : await db.Set<ProjectedProperty>()
                .AsNoTracking()
                .Where(p => p.GuidelineId == guidelineId && propertyIds.Contains(p.Identifier))
                .ToDictionaryAsync(p => p.Identifier, StringComparer.Ordinal, cancellationToken);

        var setIds = cps.Select(p => p.PropertySetIdentifier).OfType<string>().Distinct().ToList();
        var sets = setIds.Count == 0
            ? new Dictionary<string, ProjectedPropertySet>()
            : await db.Set<ProjectedPropertySet>()
                .AsNoTracking()
                .Where(s => s.GuidelineId == guidelineId && setIds.Contains(s.Identifier))
                .ToDictionaryAsync(s => s.Identifier, StringComparer.Ordinal, cancellationToken);

        return ProjectionMapping.ToContent(classification, cps, properties, sets);
    }

    internal static GuidelineInfo ToInfo(ProjectedGuideline g) => new(
        g.GuidelineId, g.Name, g.GuidelineIdentifier, g.GuidelineVersion, g.GuidelineStatus,
        g.DomainIdentifier, g.DomainName, g.DomainVersion, g.UpdatedAt, g.PublicationVersion);
}

/// <summary>The <see cref="IGuidelineQueries"/> of <typeparamref name="TDbContext"/>.</summary>
internal sealed class GuidelineQueries<TDbContext>(TDbContext db) : IGuidelineQueries where TDbContext : DbContext
{
    public IQueryable<ProjectedGuideline> Guidelines => db.Set<ProjectedGuideline>().AsNoTracking();

    public IQueryable<ProjectedClassification> Classifications => db.Set<ProjectedClassification>().AsNoTracking();

    public IQueryable<ProjectedClassificationProperty> ClassificationProperties => db.Set<ProjectedClassificationProperty>().AsNoTracking();

    public IQueryable<ProjectedProperty> Properties => db.Set<ProjectedProperty>().AsNoTracking();

    public IQueryable<ProjectedPropertySet> PropertySets => db.Set<ProjectedPropertySet>().AsNoTracking();
}
