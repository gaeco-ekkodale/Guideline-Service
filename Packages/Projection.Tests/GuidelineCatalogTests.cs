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
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Gaeco.Guideline.Projection.Tests.TestEvents;

namespace Gaeco.Guideline.Projection.Tests;

public sealed class GuidelineCatalogTests(Containers containers) : IAsyncLifetime
{
    private DbProjection _projection = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _projection = await DbProjection.CreateAsync(containers);

    public async ValueTask DisposeAsync()
    {
        if (_projection is not null)
            await _projection.DisposeAsync();
    }

    [Fact]
    public async Task GetGuidelinesAsync_OrderedOrdinallyByNameThenId_WithTheirVersion()
    {
        await _projection.ApplyAsync(Header(G2, "b guideline") with { Version = 3 }, Header(G1, "B guideline") with { Version = 1 },
            Upsert(G3, Classification("IfcWall")));

        var guidelines = await _projection.CatalogAsync(c => c.GetGuidelinesAsync(Ct));

        // A classification without its header yet has no guideline to list.
        Assert.Equal([(G1, "B guideline", 1L), (G2, "b guideline", 3L)], guidelines.Select(g => (g.GuidelineId, g.Name, g.PublicationVersion)));
        Assert.Null(await _projection.CatalogAsync(c => c.FindGuidelineAsync(Unknown, Ct)));
    }

    [Fact]
    public async Task GetClassificationsAsync_WithAndWithoutGuideline_ReturnsSummariesWithPropertyCounts()
    {
        await _projection.ApplyAsync(Header(G1, "First"), Upsert(G1, Rich()), Upsert(G1, Classification("IfcDoor")), Header(G2, "Second"),
            Upsert(G2, Classification("IfcSlab", ("Width", null))), Upsert(G3, Classification("IfcBeam")));

        var all = await _projection.CatalogAsync(c => c.GetClassificationsAsync(null, Ct));
        var second = await _projection.CatalogAsync(c => c.GetClassificationsAsync(G2, Ct));

        Assert.Equal(
            [
                // A classification whose header has not arrived yet: an empty guideline name.
                new ClassificationSummary(G3, "", "IfcBeam", "IfcBeam name", "IfcBeam", "Active", 0),
                new ClassificationSummary(G1, "First", "IfcDoor", "IfcDoor name", "IfcDoor", "Active", 0),
                // Six entries, one of them a duplicate and one without property identifier: four distinct properties.
                new ClassificationSummary(G1, "First", "IfcWall", "Wall", "IfcWall", "Active", 4),
                new ClassificationSummary(G2, "Second", "IfcSlab", "IfcSlab name", "IfcSlab", "Active", 1),
            ],
            all);
        Assert.Equal(["IfcSlab"], second.Select(s => s.Identifier));
        Assert.Empty(await _projection.CatalogAsync(c => c.GetClassificationsAsync(Unknown, Ct)));
    }

    [Fact]
    public async Task GetPropertiesAsync_DuplicateProperty_ReturnsEveryEntryExactlyAsInTheEvent()
    {
        var rich = Rich();
        await _projection.ApplyAsync(Header(G1), Upsert(G1, rich));

        var properties = await _projection.CatalogAsync(c => c.GetPropertiesAsync("IfcWall", Ct));

        Assert.Equal(Json(rich.Properties), Json(properties));
        Assert.Equal(["Pset_A", "Pset_B"], properties.Where(p => p.Property?.Identifier == "Height").Select(p => p.PropertySet!.Identifier));
    }

    [Fact]
    public async Task GetPropertiesAsync_UnknownOrWithoutProperties_ReturnsEmpty()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcDoor")));

        Assert.Empty(await _projection.CatalogAsync(c => c.GetPropertiesAsync("IfcDoor", Ct)));
        Assert.Empty(await _projection.CatalogAsync(c => c.GetPropertiesAsync("IfcUnknown", Ct)));
        Assert.Null(await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcUnknown", Ct)));
    }

    [Fact]
    public async Task IsClassificationDefinedAsync_KnownAndUnknown_ReturnsWhetherAnyGuidelineDefinesIt()
    {
        await _projection.ApplyAsync(Header(G1), Upsert(G1, Classification("IfcWall")), Header(G2), Upsert(G2, Classification("IfcDoor")));

        Assert.True(await _projection.CatalogAsync(c => c.IsClassificationDefinedAsync("IfcDoor", Ct)));
        Assert.False(await _projection.CatalogAsync(c => c.IsClassificationDefinedAsync("ifcdoor", Ct)));
        Assert.False(await _projection.CatalogAsync(c => c.IsClassificationDefinedAsync("IfcSlab", Ct)));
    }

    [Fact]
    public async Task Lookups_IdentifierRepeatedInTwoGuidelines_ReadTheGivenGuidelineOrElseTheSmallestId()
    {
        // Not expected in real data; the tables keep both, the lookups stay deterministic.
        var first = Classification("IfcWall", ("Height", "Pset_A"));
        var second = Classification("IfcWall", ("Height", "Pset_A"), ("Width", null)) with { Name = "Other wall" };
        second = second with { Properties = [second.Properties![0] with { Property = Property("Height", "Höhe") }, second.Properties[1]] };
        await _projection.ApplyAsync(Header(G2), Upsert(G2, second), Header(G1), Upsert(G1, first), Upsert(G2, second));

        Assert.Equal(2, (await _projection.RowsAsync<ProjectedClassification>()).Count);
        Assert.Equal(Json(first), Json(await _projection.CatalogAsync(c => c.FindClassificationAsync("IfcWall", Ct))));
        Assert.Equal("Height name", (await _projection.CatalogAsync(c => c.GetPropertiesAsync("IfcWall", Ct)))[0].Property!.Name);

        Assert.Equal(Json(second), Json(await _projection.CatalogAsync(c => c.FindClassificationAsync(G2, "IfcWall", Ct))));
        Assert.Equal("Höhe", (await _projection.CatalogAsync(c => c.GetPropertiesAsync(G2, "IfcWall", Ct)))[0].Property!.Name);
        Assert.Null(await _projection.CatalogAsync(c => c.FindClassificationAsync(Unknown, "IfcWall", Ct)));
        Assert.Empty(await _projection.CatalogAsync(c => c.GetPropertiesAsync(G1, "IfcDoor", Ct)));
    }

    [Fact]
    public async Task GuidelineQueries_AreUntracked_ReadOnly_AndJoinWithTheServicesOwnTables()
    {
        await _projection.ApplyAsync(Header(G1, "IFC"), Upsert(G1, Rich()));

        await using var scope = _projection.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IGuidelineQueries>();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();

        var setsOfHeight = await queries.ClassificationProperties
            .Where(p => p.PropertyIdentifier == "Height")
            .Join(queries.PropertySets, p => new { p.GuidelineId, Identifier = p.PropertySetIdentifier! }, s => new { s.GuidelineId, s.Identifier }, (p, s) => s.Name)
            .ToListAsync(Ct);
        var handled = await (
            from h in db.HandledEvents
            join g in queries.Guidelines on h.GuidelineId equals g.GuidelineId
            where h.ClassificationIdentifier != null
            select new { h.ClassificationIdentifier, g.Name }).ToListAsync(Ct);

        Assert.Equal(["Pset_A name", "Pset_B name"], setsOfHeight.Order());
        Assert.Equal([("IfcWall", "IFC")], handled.Select(h => (h.ClassificationIdentifier, h.Name)));
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.False(typeof(ProjectedClassification).GetProperty(nameof(ProjectedClassification.Name))!.SetMethod!.IsPublic);
    }
}
