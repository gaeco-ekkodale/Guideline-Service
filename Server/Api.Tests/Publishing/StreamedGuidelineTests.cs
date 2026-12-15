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
using System.Text.Json;
using System.Text.Json.Nodes;
using Gaeco.Guideline.Contracts;
using GuidelineModelIO;
using Gaeco.Guideline.Api.Services.Publishing;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

/// <summary>
/// The streamed reading gives exactly what Guideline.Model gives (events, counts, structure check),
/// and leaves the files it does not cover to Guideline.Model.
/// </summary>
public class StreamedGuidelineTests
{
    private static readonly Guid Id = Guid.Parse("50e056c8-2fe9-4b99-8b96-97e11f215a2c");

    public static TheoryData<string> Variants() =>
    [
        "as written", "without ids", "with bom", "indented", "large values", "escaped strings", "lower-case names",
        "lists without metadata", "missing lists", "unknown properties", "empty classification", "null values", "type after id",
        "copies", "conflicting copies",
    ];

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task ReadAsync_GivesWhatGuidelineModelGives(string variant)
    {
        var file = Variant(variant);

        using var streamed = await ReadAsync(file);
        using var model = await ReadWithGuidelineModelAsync(file);

        Assert.IsType<StreamedGuideline>(streamed);
        AssertSame(model, streamed);
    }

    [Fact]
    public async Task ConflictingDefinitions_CopiesWithAnotherStorageType_ReportsTheIdentifierOnce()
    {
        using var streamed = await ReadAsync(Variant("conflicting copies"));
        using var merged = await ReadAsync(Variant("copies"));

        Assert.IsType<StreamedGuideline>(streamed);
        var conflict = Assert.Single(streamed.ConflictingDefinitions());
        Assert.Equal(TestGuidelines.Slab, conflict.Classification);
        Assert.Contains("urn:test:prop:Height", conflict.Message);
        Assert.Empty(merged.ConflictingDefinitions());
    }

    [Fact]
    public async Task ReadAsync_GuidelineAcrossTheReadBuffer_GivesWhatGuidelineModelGives()
    {
        // Several megabytes, so elements and values straddle the 1 MB read buffer and the 256 kB window.
        var test = new TestGuidelines();
        for (var i = 0; i < 400; i++)
        {
            var classification = new global::Guideline.Model.Model.Classification { Identifier = $"urn:test:class:C{i}", Name = $"C{i}", Description = new string('d', 10_000 + i) };
            classification.ClassificationProperties.Add(new global::Guideline.Model.Model.ClassificationProperty
            {
                Identifier = test.Height.Identifier,
                PropertySet = test.Common,
                PropertyAssignment = new global::Guideline.Model.Model.PropertySimpleAssignment { Property = test.Height },
            });
            test.Guideline.Domain.Classifications.Add(classification);
        }
        var file = test.ToJson();

        using var streamed = await ReadAsync(file);
        using var model = await ReadWithGuidelineModelAsync(file);

        Assert.IsType<StreamedGuideline>(streamed);
        AssertSame(model, streamed);
    }

    [Theory]
    [InlineData("legacy format")]
    [InlineData("other id casing")]
    [InlineData("duplicate property")]
    public async Task ReadAsync_FileOutsideTheStreamedReading_IsReadWithGuidelineModel(string variant)
    {
        var file = Variant(variant);

        using var read = await ReadAsync(file);
        using var model = await ReadWithGuidelineModelAsync(file);

        Assert.IsType<ModelGuideline>(read);
        AssertSame(model, read);
    }

    [Fact]
    public async Task ReadAsync_NullEntry_IsReadWithGuidelineModel()
    {
        using var read = await ReadAsync(Variant("null entry"));

        Assert.IsType<ModelGuideline>(read);
        // As before: the structure check does not take a null classification property.
        Assert.Throws<NullReferenceException>(() => read.ValidateStructure());
    }

    [Theory]
    [InlineData("legacy mappings")]
    [InlineData("newer schema")]
    [InlineData("not json")]
    [InlineData("short type names")]
    [InlineData("string enum")]
    [InlineData("metadata after a property")]
    public async Task ReadAsync_FileGuidelineModelRefuses_Throws(string variant)
    {
        var file = Variant(variant);

        await Assert.ThrowsAnyAsync<Exception>(() => ReadWithGuidelineModelAsync(file));
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAsync(file));
    }

    [Theory]
    [InlineData("no classifications")]
    [InlineData("empty identifiers")]
    [InlineData("no domain")]
    public async Task ValidateStructure_GivesTheErrorsOfGuidelineModel(string variant)
    {
        var file = Variant(variant);

        using var streamed = await ReadAsync(file);
        using var model = await ReadWithGuidelineModelAsync(file);

        Assert.IsType<StreamedGuideline>(streamed);
        Assert.NotEmpty(model.ValidateStructure().Errors);
        Assert.Equal(model.ValidateStructure().Errors, streamed.ValidateStructure().Errors);
        Assert.Equal(model.Counts, streamed.Counts);
        Assert.Equal(model.ListedIdentifiers(), streamed.ListedIdentifiers());
    }

    [Fact]
    public async Task ReadAsync_MissingIdentifier_IsReadAsAnEmptyOne()
    {
        var file = new TestGuidelines().ToJson();
        var missing = JsonNode.Parse(file)!;
        foreach (var classification in Classifications(missing))
            classification!["ClassificationProperties"]!["$values"]![0]!.AsObject().Remove("Identifier");
        var empty = JsonNode.Parse(file)!;
        foreach (var classification in Classifications(empty))
            classification!["ClassificationProperties"]!["$values"]![0]!["Identifier"] = "";

        using var streamed = await ReadAsync(missing.ToJsonString());
        using var expected = await ReadAsync(empty.ToJsonString());

        Assert.IsType<StreamedGuideline>(streamed);
        Assert.Contains(streamed.ValidateStructure().Errors, e => e.StartsWith("ClassificationProperty has a null or empty Identifier", StringComparison.Ordinal));
        AssertSame(expected, streamed);
    }

    [Fact]
    public async Task ReadAsync_MissingDomainAndComplexData_DerivesTheirIdentifiersFromTheGuideline()
    {
        var test = new TestGuidelines();
        var json = JsonNode.Parse(test.ToJson())!.AsObject();
        json.Remove("Domain");
        json.Remove("ComplexData");

        using var first = await ReadAsync(json.ToJsonString());
        using var second = await ReadAsync(json.ToJsonString());

        Assert.IsType<StreamedGuideline>(first);
        var header = first.MapHeader(Id, "Test", 1);
        Assert.Equal($"{test.Guideline.Identifier}/domain", header.Domain.Identifier);
        Assert.Equal($"{test.Guideline.Identifier}/complex-data", header.ComplexData!.Identifier);
        Assert.Equal(GuidelineEventJson.Serialize(header), GuidelineEventJson.Serialize(second.MapHeader(Id, "Test", 1)));
    }

    [Fact]
    public async Task GuidelineTempFile_Dispose_DeletesTheFile()
    {
        var file = await GuidelineTempFile.CopyAsync(Open(new TestGuidelines().ToJson()), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(file.Path));

        file.Dispose();

        Assert.False(File.Exists(file.Path));
    }

    private static void AssertSame(ParsedGuideline expected, ParsedGuideline actual)
    {
        Assert.Equal(expected.Identifier, actual.Identifier);
        Assert.Equal(expected.Counts, actual.Counts);
        Assert.Equal(expected.ValidateStructure().Errors, actual.ValidateStructure().Errors);
        Assert.Equal(expected.ListedIdentifiers(), actual.ListedIdentifiers());
        Assert.Equal(GuidelineEventJson.Serialize(expected.MapHeader(Id, "Test", 3)), GuidelineEventJson.Serialize(actual.MapHeader(Id, "Test", 3)));
        Assert.Equal(
            expected.MapClassifications(Id).Select(c => GuidelineEventJson.Serialize(c)).ToList(),
            actual.MapClassifications(Id).Select(c => GuidelineEventJson.Serialize(c)).ToList());
        Assert.Equal(expected.ConflictingDefinitions(), actual.ConflictingDefinitions());
    }

    private static async Task<ParsedGuideline> ReadAsync(string file) =>
        (await new GuidelineFileReader(new GuidelineReaderWriter()).ReadAsync(Open(file), TestContext.Current.CancellationToken))!;

    /// <summary>The file read as before the streamed reading: Guideline.Model with stable ids.</summary>
    private static async Task<ParsedGuideline> ReadWithGuidelineModelAsync(string file)
    {
        var readerWriter = new GuidelineReaderWriter();
        var guideline = await GuidelineIds.ReadAsync(() => Task.FromResult(Open(file)),
            stream => readerWriter.GetGuidelineFromStreamAsync(stream), TestContext.Current.CancellationToken);
        return new ModelGuideline(guideline!);
    }

    private static Stream Open(string file) => new MemoryStream(file.StartsWith('\uFEFF')
        ? [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(file[1..])]
        : Encoding.UTF8.GetBytes(file));

    private static string Variant(string variant)
    {
        var test = new TestGuidelines();
        switch (variant)
        {
            case "large values":
                test.WallClass.Description = new string('x', 3_000_000);
                test.Height.Definition = new string('y', 300_000);
                break;
            case "escaped strings":
                test.WallClass.Description = "Quote \" backslash \\ newline \n tab \t umlaut \u00E4 emoji \U0001F600 <html> & 'single'";
                test.Planned.Values["fr"] = "Pr\u00E9vu \"entre guillemets\"";
                break;
            case "empty classification":
                test.Guideline.Domain.Classifications.Add(new global::Guideline.Model.Model.Classification { Identifier = "urn:test:class:Empty" });
                break;
            case "no classifications":
                test.Guideline.Domain.Classifications.Clear();
                break;
            case "empty identifiers":
                test.WallClass.Identifier = "";
                test.WallHeight.Identifier = null!;
                test.Height.Identifier = "";
                test.Guideline.Domain.PropertySets.Add(new global::Guideline.Model.Model.PropertySet { Identifier = test.Common.Identifier, Name = "Twice" });
                break;
            case "short type names":
                return new GuidelineReaderWriter().GetGuidelineAsString(test.Guideline, useStandardSettings: true);
            case "legacy format":
                // As Guideline.Model wrote it with Newtonsoft: $type on every interface-typed value.
                return Newtonsoft.Json.JsonConvert.SerializeObject(test.Guideline, new Newtonsoft.Json.JsonSerializerSettings
                {
                    TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Auto,
                    PreserveReferencesHandling = Newtonsoft.Json.PreserveReferencesHandling.All,
                });
            case "copies":
                test.AddCopies();
                break;
            case "conflicting copies":
                test.AddCopies(height => height.StorageType = global::Guideline.Model.Enums.StorageType.Integer);
                break;
            case "missing lists":
                // Nothing may reference what goes missing.
                test.Guideline.ComplexData.Items.Clear();
                test.Material.Item = null!;
                break;
        }

        var json = test.ToJson();
        var node = JsonNode.Parse(json)!;
        switch (variant)
        {
            case "as written":
            case "large values":
            case "escaped strings":
            case "empty classification":
            case "no classifications":
            case "empty identifiers":
            case "copies":
            case "conflicting copies":
                return json;
            case "with bom":
                return "\uFEFF" + json;
            case "indented":
                return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            case "without ids":
                Walk(node, o => o.Remove("ID"));
                return node.ToJsonString();
            case "lower-case names":
                Walk(node, o =>
                {
                    foreach (var name in o.Select(p => p.Key).Where(k => k is "Name" or "Identifier" or "Status").ToList())
                    {
                        var value = o[name];
                        o.Remove(name);
                        o[name.ToLowerInvariant()] = value;
                    }
                });
                return node.ToJsonString();
            case "lists without metadata":
                Walk(node, o =>
                {
                    foreach (var (name, value) in o.ToList())
                    {
                        if (value is JsonObject list && list["$values"] is JsonArray values && list.Count == 2)
                        {
                            o[name] = values.DeepClone();
                        }
                    }
                });
                return node.ToJsonString();
            case "missing lists":
                node["ComplexData"]!.AsObject().Remove("Items");
                Walk(node, o =>
                {
                    if (o["ClassificationProperties"] is JsonObject { } list && list["$values"] is JsonArray { Count: 0 })
                        o.Remove("ClassificationProperties");
                    if (o["Children"] is JsonObject { } children && children["$values"] is JsonArray { Count: 0 })
                        o.Remove("Children");
                });
                return node.ToJsonString();
            case "unknown properties":
                node.AsObject().Add("Extra", JsonNode.Parse("""{"$id": "x", "Nested": [1, {"ID": "zzz"}], "Classifications": null}"""));
                node["Domain"]!.AsObject().Add("Comment", "not part of the model");
                node.AsObject().Add("Mappings", JsonNode.Parse("""{"$id": "m", "$values": []}"""));
                return node.ToJsonString();
            case "null values":
                Walk(node, o =>
                {
                    if (o.ContainsKey("Description"))
                        o["Description"] = null;
                    if (o["Children"] is JsonObject { } children && children["$values"] is JsonArray { Count: 0 })
                        o["Children"] = null;
                    if (o.ContainsKey("Item") && o.ContainsKey("Path"))
                        o["Path"] = null;
                });
                return node.ToJsonString();
            case "type after id":
                Walk(node, o =>
                {
                    if (o["$type"] is { } type && o["$id"] is { } id)
                    {
                        var rest = o.Where(p => p.Key is not ("$id" or "$type")).Select(p => (p.Key, Value: p.Value?.DeepClone())).ToList();
                        o.Clear();
                        o["$type"] = type.DeepClone();
                        o["$id"] = id.DeepClone();
                        foreach (var (key, value) in rest)
                            o[key] = value;
                    }
                });
                return node.ToJsonString();
            case "string enum":
                return json.Replace("\"Status\":0", "\"Status\":\"Active\"");
            case "null entry":
                Classifications(node).First()!["ClassificationProperties"]!["$values"]!.AsArray().Add(null);
                return node.ToJsonString();
            case "metadata after a property":
                Walk(node, o =>
                {
                    if (o["$type"] is { } type && o.ContainsKey("ID"))
                    {
                        o.Remove("$type");
                        o["$type"] = type;
                    }
                });
                return node.ToJsonString();
            case "other id casing":
                Walk(node, o =>
                {
                    if (o["ID"] is { } id)
                    {
                        o.Remove("ID");
                        o["iD"] = id;
                    }
                });
                return node.ToJsonString();
            case "duplicate property":
                return json.Replace("\"Name\":\"Wall\"", "\"Name\":\"Wall\",\"name\":\"Wall again\"");
            case "legacy mappings":
                node["SchemaVersion"] = "2.0";
                node.AsObject().Add("Mappings", JsonNode.Parse("""{"$id": "m", "$values": [{"Source": "a"}]}"""));
                return node.ToJsonString();
            case "newer schema":
                node["SchemaVersion"] = "4.0";
                return node.ToJsonString();
            case "not json":
                return json[..^10];
            case "no domain":
                node["Domain"] = null;
                return node.ToJsonString();
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, null);
        }
    }

    private static IEnumerable<JsonNode?> Classifications(JsonNode json)
    {
        var all = new List<JsonNode?>();
        Walk(json, o =>
        {
            if (o.ContainsKey("ClassificationProperties") && o["ClassificationProperties"] is JsonObject { } list && list.ContainsKey("$values"))
                all.Add(o);
        });
        return all;
    }

    private static void Walk(JsonNode? node, Action<JsonObject> visit)
    {
        if (node is JsonObject o)
        {
            visit(o);
            foreach (var (_, value) in o.ToList())
                Walk(value, visit);
        }
        else if (node is JsonArray a)
        {
            foreach (var item in a)
                Walk(item, visit);
        }
    }
}
