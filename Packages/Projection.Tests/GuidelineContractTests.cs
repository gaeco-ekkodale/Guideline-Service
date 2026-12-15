// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Globalization;
using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Gaeco.Guideline.Projection.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Gaeco.Guideline.Contracts;
using static Gaeco.Guideline.Projection.Tests.TestEvents;

namespace Gaeco.Guideline.Projection.Tests;

/// <summary>The wire format of Gaeco.Guideline.Contracts, on which consumers and stored hashes depend, and the setup of the projection.</summary>
public sealed class GuidelineContractTests
{
    [Fact]
    public void Serialize_Events_WritesTheWireFormat()
    {
        Assert.Equal(
            """{"GuidelineId":"11111111-1111-1111-1111-111111111111","Version":0,"Name":"IFC","SchemaVersion":"3.0","Guideline":{"Id":"g-id","Identifier":"G","Name":"Guideline element","Description":"A long description","Definition":"https://example.org/g","Status":"Active","Version":"1.2"},"Domain":{"Id":"d-id","Identifier":"IFC","Name":"Domain","Status":"Active","Version":"4.3"},"ComplexData":{"Id":"cd-id","Name":"Complex data"}}""",
            Json(Header(G1, "IFC")));
        Assert.Equal(
            """{"GuidelineId":"11111111-1111-1111-1111-111111111111","Classification":{"Code":"IfcDoor","ReferencedOnly":false,"Properties":[{"Id":"cp0","Identifier":"Width","Status":"Active","IsRequired":false,"IsReadonly":false,"SortNumber":0,"PropertySet":{"ReferencedOnly":false,"Id":"ps-Pset_D","Identifier":"Pset_D","Name":"Pset_D name","Status":"Active"},"Property":{"Kind":"Simple","StorageType":"String","Code":"Width","MinIsInclusive":false,"MaxIsInclusive":false,"Level":0,"ReferencedOnly":false,"Id":"p-Width","Identifier":"Width","Name":"Width name","Definition":"https://example.org/Width","Status":"Active"},"Assignment":{"Id":"a-cp0","Kind":"Simple","MinIsInclusive":false,"MaxIsInclusive":false,"FreeTextEnabled":false}}],"Id":"c-IfcDoor","Identifier":"IfcDoor","Name":"IfcDoor name","Status":"Active"}}""",
            Json(Upsert(G1, Classification("IfcDoor", ("Width", "Pset_D")))));
        Assert.Equal("""{"GuidelineId":"11111111-1111-1111-1111-111111111111","Version":3,"Name":"IFC","Guideline":{},"Domain":{}}""",
            Json(new GuidelineUpserted { GuidelineId = G1, Version = 3, Name = "IFC" }));
    }

    [Fact]
    public void Serialize_FalseAndZero_AreWrittenNullIsLeftOutAndMapEntriesKeepNull()
    {
        var json = Json(new EnumItemContent { Id = "e1", Values = new Dictionary<string, string> { ["de"] = null!, ["en"] = "Red" } });

        Assert.Equal("""{"Id":"e1","Values":{"de":null,"en":"Red"}}""", json);
        Assert.Contains("\"IsRequired\":false", Json(Upsert(G1, Rich())), StringComparison.Ordinal);
        Assert.Contains("\"SortNumber\":0", Json(Upsert(G1, Rich())), StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_EventTypedAsTheBase_WritesTheConcreteEvent()
    {
        GuidelineEvent header = Header(G1, "IFC");

        Assert.Equal(Json(Header(G1, "IFC")), GuidelineEventJson.Serialize(header));
        Assert.Equal(GuidelineEventJson.SerializeToUtf8Bytes(Header(G1, "IFC")), GuidelineEventJson.SerializeToUtf8Bytes(header));
    }

    [Fact]
    public void Names_TopicHeadersAndEventTypes_AreTheWireValues()
    {
        Assert.Equal("ekkodale.gaeco.core-guideline.public.guidelines", GuidelineTopics.Guidelines);
        Assert.Equal(1, GuidelineTopics.Partitions);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["cleanup.policy"] = "compact",
                ["delete.retention.ms"] = "604800000",
                ["segment.ms"] = "3600000",
                ["max.compaction.lag.ms"] = "3600000",
            },
            GuidelineTopics.Configs);
        Assert.IsType<System.Collections.ObjectModel.ReadOnlyDictionary<string, string>>(GuidelineTopics.Configs);
        Assert.Equal(GuidelineTopics.Guidelines, Header(G1).Topic);
        Assert.Equal(GuidelineTopics.Guidelines, Delete(G1, "IfcDoor").Topic);
        Assert.Equal(
            ["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"],
            [GuidelineEventHeaders.SpecVersion, GuidelineEventHeaders.Type, GuidelineEventHeaders.Id, GuidelineEventHeaders.Source,
                GuidelineEventHeaders.Time, GuidelineEventHeaders.ContentType]);
        string[] types = ["GuidelineUpserted", "ClassificationUpserted", "GuidelineDeleted", "ClassificationDeleted"];
        Assert.Equal(types, new[] { GuidelineEventTypes.GuidelineUpserted, GuidelineEventTypes.ClassificationUpserted,
            GuidelineEventTypes.GuidelineDeleted, GuidelineEventTypes.ClassificationDeleted });
        Assert.All(types, type => Assert.True(GuidelineEventTypes.IsKnown(type)));
        Assert.False(GuidelineEventTypes.IsKnown("GuidelinePublished"));
        Assert.False(GuidelineEventTypes.IsKnown(null));
    }

    [Fact]
    public void Headers_AreCloudEventsInBinaryMode()
    {
        var time = new DateTimeOffset(2026, 11, 10, 10, 30, 0, TimeSpan.FromHours(1));

        var upsert = GuidelineEventHeaders.Create(GuidelineEventTypes.ClassificationUpserted, "core-guideline", time);
        var tombstone = GuidelineEventHeaders.Create(GuidelineEventTypes.ClassificationDeleted, "core-guideline", time, tombstone: true);

        Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"], upsert.Select(h => h.Key));
        Assert.Equal(["1.0", "ClassificationUpserted", "core-guideline", "2026-11-10T09:30:00.000Z", "application/json"],
            upsert.Where(h => h.Key != "ce_id").Select(h => h.Value));
        Assert.True(Guid.TryParse(upsert.Single(h => h.Key == "ce_id").Value, out _));
        Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time"], tombstone.Select(h => h.Key));
        Assert.NotEqual(upsert.Single(h => h.Key == "ce_id").Value, tombstone.Single(h => h.Key == "ce_id").Value);
        Assert.True(DateTimeOffset.TryParse(upsert.Single(h => h.Key == "ce_time").Value, CultureInfo.InvariantCulture, out _));
    }

    [Fact]
    public void Keys_ArePercentEncodedPerPart()
    {
        var guidelineId = Guid.Parse("0F8FAD5B-D9CB-469F-A165-70867728950E");

        Assert.Equal("guideline/0f8fad5b-d9cb-469f-a165-70867728950e", GuidelineEventKeys.Guideline(guidelineId));
        Assert.Equal("classification/0f8fad5b-d9cb-469f-a165-70867728950e/https%3A%2F%2Fexample.org%2Fclass%2FT%C3%BCr%20A~1.x_y",
            GuidelineEventKeys.Classification(guidelineId, "https://example.org/class/Tür A~1.x_y"));
        Assert.True(GuidelineEventKeys.TryParseClassification(GuidelineEventKeys.Classification(guidelineId, "a b/c"), out var parsedId, out var identifier));
        Assert.Equal((guidelineId, "a b/c"), (parsedId, identifier));
        Assert.True(GuidelineEventKeys.TryParseGuideline("guideline/0F8FAD5B-D9CB-469F-A165-70867728950E", out parsedId));
        Assert.Equal(guidelineId, parsedId);
        // Each part is decoded, the guideline id too.
        Assert.True(GuidelineEventKeys.TryParseGuideline("guideline/0f8fad5b%2Dd9cb-469f-a165-70867728950e", out parsedId));
        Assert.Equal(guidelineId, parsedId);
        Assert.False(GuidelineEventKeys.TryParseGuideline(GuidelineEventKeys.Classification(guidelineId, "a"), out _));
        Assert.False(GuidelineEventKeys.TryParseClassification(GuidelineEventKeys.Guideline(guidelineId), out _, out _));
        Assert.False(GuidelineEventKeys.TryParseGuideline(guidelineId.ToString(), out _));
        Assert.False(GuidelineEventKeys.TryParseGuideline("guideline/", out _));
        Assert.False(GuidelineEventKeys.TryParseClassification("classification/g", out _, out _));
        Assert.False(GuidelineEventKeys.TryParseClassification($"classification/{guidelineId}/", out _, out _));
        Assert.False(GuidelineEventKeys.TryParseClassification("node/g/x", out _, out _));
        Assert.False(GuidelineEventKeys.TryParseGuideline(null, out _));
        Assert.False(GuidelineEventKeys.TryParseClassification(null, out _, out _));
        Assert.Equal("a%2Fb%C3%BC-_.~", GuidelineEventKeys.EncodePart("a/bü-_.~"));
        Assert.Equal("a/bü-_.~", GuidelineEventKeys.DecodePart("a%2Fb%C3%BC-_.~"));
        Assert.Equal(GuidelineEventKeys.Classification(G1, "IfcDoor"), Upsert(G1, Classification("IfcDoor")).ToKey());
        Assert.Equal(GuidelineEventKeys.Guideline(G1), Header(G1).ToKey());
    }

    [Theory]
    [InlineData("guideline/g")]
    [InlineData("guideline/g%2F1")]
    [InlineData("classification/g/IfcDoor")]
    public void Keys_OfThisShapeWithAGuidelineIdThatIsNoGuid_AreNone(string key)
    {
        Assert.False(GuidelineEventKeys.TryParseGuideline(key, out _));
        Assert.False(GuidelineEventKeys.TryParseClassification(key, out _, out _));
    }

    [Fact]
    public void Read_TombstoneTakesTheIdsFromTheKeyWhateverItsHeadersSay()
    {
        Assert.Equal(Delete(G1, "a/b"), GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "a/b"), null, null));
        Assert.Equal(DeleteGuideline(G1), GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted, null));
        Assert.Null(GuidelineEventJson.Read("something/else", GuidelineEventTypes.GuidelineDeleted, null));
    }

    [Fact]
    public void Read_Body_CaseInsensitive_IdsFromTheKeyWhenAbsent()
    {
        var header = GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted, "{\"guidelineid\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"IFC\"}"u8.ToArray());
        var keyed = GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted, "{\"Name\":\"IFC\"}"u8.ToArray());
        var classification = GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "a/b"), GuidelineEventTypes.ClassificationUpserted,
            "{\"Classification\":{\"Name\":\"Door\"}}"u8.ToArray());

        Assert.Equal((G1, "IFC"), (header!.GuidelineId, ((GuidelineUpserted)header).Name));
        Assert.Equal((G1, "IFC"), (keyed!.GuidelineId, ((GuidelineUpserted)keyed).Name));
        var upserted = Assert.IsType<ClassificationUpserted>(classification);
        Assert.Equal((G1, "a/b", "Door"), (upserted.GuidelineId, upserted.Classification.Identifier, upserted.Classification.Name));
    }

    [Theory]
    [InlineData("GuidelinePublished")]
    [InlineData(GuidelineEventTypes.GuidelineDeleted)]
    [InlineData(null)]
    public void Read_BodyOfAnUnknownOrBodylessType_IsNull(string? eventType) =>
        Assert.Null(GuidelineEventJson.Read("guideline/x", eventType, "{\"GuidelineId\":\"x\"}"u8.ToArray()));

    [Fact]
    public void Read_KeyMissingOrNotTheBodys_Throws()
    {
        var header = GuidelineEventJson.SerializeToUtf8Bytes(Header(G1));
        var door = GuidelineEventJson.SerializeToUtf8Bytes(Upsert(G1, Classification("IfcDoor")));

        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(null, GuidelineEventTypes.GuidelineUpserted, header));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read("", null, null));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G2), GuidelineEventTypes.GuidelineUpserted, header));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "IfcDoor"), GuidelineEventTypes.GuidelineUpserted, header));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "IfcWall"), GuidelineEventTypes.ClassificationUpserted, door));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Classification(G2, "IfcDoor"), GuidelineEventTypes.ClassificationUpserted, door));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.ClassificationUpserted, door));
        Assert.Throws<FormatException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Classification(G1, "IfcDoor"), GuidelineEventTypes.ClassificationUpserted,
            "{\"Classification\":null}"u8.ToArray()));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted, "not json"u8.ToArray()));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted, "null"u8.ToArray()));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => GuidelineEventJson.Read(GuidelineEventKeys.Guideline(G1), GuidelineEventTypes.GuidelineUpserted,
            "{\"GuidelineId\":\"guideline-1\"}"u8.ToArray()));
    }

    [Fact]
    public void Read_UpsertWithAKeyWhoseGuidelineIdIsNoGuid_Throws_ATombstoneOfIt_IsNull()
    {
        var header = GuidelineEventJson.SerializeToUtf8Bytes(Header(G1) with { GuidelineId = Guid.Empty });
        var door = GuidelineEventJson.SerializeToUtf8Bytes(Upsert(Guid.Empty, Classification("IfcDoor")));

        Assert.Contains("no guideline key", Assert.Throws<FormatException>(() => GuidelineEventJson.Read("guideline/g", GuidelineEventTypes.GuidelineUpserted, header)).Message);
        Assert.Contains("no classification key", Assert.Throws<FormatException>(() => GuidelineEventJson.Read("classification/g/IfcDoor", GuidelineEventTypes.ClassificationUpserted, door)).Message);
        Assert.Null(GuidelineEventJson.Read("guideline/g", null, null));
        Assert.Null(GuidelineEventJson.Read("classification/g/IfcDoor", null, null));
    }

    [Theory]
    [InlineData("GuidelineRenamed", "{}")]
    [InlineData(GuidelineEventTypes.ClassificationDeleted, null)]
    [InlineData(null, null)]
    public void Read_TheTypeComesBeforeTheKey_UnknownTypeOrTombstoneKeyOfANewerVersionIsNull(string? eventType, string? body)
    {
        // A newer contract version may bring a new type with a key of a new shape: skipped, not an error.
        var value = body is null ? null : System.Text.Encoding.UTF8.GetBytes(body);
        Assert.Null(GuidelineEventJson.Read("mapping/x/y/z", eventType, value));
        Assert.Null(GuidelineEventJson.Read(null, "GuidelineRenamed", "{}"u8.ToArray()));
    }

    [Fact]
    public void ContentHash_IsOfTheProjectedContent_NotOfTheBytes()
    {
        var key = GuidelineEventKeys.Classification(G1, "IfcWall");
        var body = GuidelineEventJson.SerializeToUtf8Bytes(Upsert(G1, Rich()));
        var node = System.Text.Json.Nodes.JsonNode.Parse(body)!.AsObject();
        var reordered = new System.Text.Json.Nodes.JsonObject { ["Unknown"] = 1, ["Classification"] = node["Classification"]!.DeepClone(), ["GuidelineId"] = node["GuidelineId"]!.DeepClone() };
        string? Hash(byte[] value) => GuidelineMessage.From(GuidelineEventJson.Read(key, GuidelineEventTypes.ClassificationUpserted, value)!).ContentHash;

        Assert.NotNull(Hash(body));
        Assert.Equal(Hash(body), Hash(System.Text.Encoding.UTF8.GetBytes(reordered.ToJsonString())));
        var changed = Upsert(G1, Rich()) with
        {
            Classification = Rich() with { Properties = [Rich().Properties![0] with { Property = Rich().Properties![0].Property! with { Name = "Other" } }, .. Rich().Properties!.Skip(1)] },
        };
        Assert.NotEqual(Hash(body), Hash(GuidelineEventJson.SerializeToUtf8Bytes(changed)));
        Assert.Null(GuidelineMessage.From(Upsert(G1, Rich() with { ReferencedOnly = true })).ContentHash);
        Assert.NotEqual(GuidelineMessage.From(Header(G1, "IFC")).ContentHash, GuidelineMessage.From(Header(G1, "IFC 4.3")).ContentHash);
        Assert.Equal(GuidelineMessage.From(Header(G1, "IFC")).ContentHash, GuidelineMessage.From(Header(G1, "IFC")).ContentHash);
    }

    [Fact]
    public void Options_AreReadOnly() =>
        Assert.Throws<InvalidOperationException>(() => GuidelineEventJson.Options.WriteIndented = true);

    [Fact]
    public void ApplyGuidelineProjection_MapsSnakeCaseTables_TextKeysInCollationC_JsonAsJsonb_NoForeignKeys()
    {
        using var db = new SchemaDbContext(new DbContextOptionsBuilder<SchemaDbContext>().UseNpgsql("Host=unused").Options);
        var model = db.GetService<IDesignTimeModel>().Model;

        var tables = model.GetEntityTypes().ToDictionary(e => e.ClrType, e => (e.GetSchema(), e.GetTableName()));
        Assert.Equal(
            new Dictionary<Type, (string?, string?)>
            {
                [typeof(ProjectedGuideline)] = ("projection", "x_guideline"),
                [typeof(ProjectedClassification)] = ("projection", "x_classification"),
                [typeof(ProjectedClassificationProperty)] = ("projection", "x_classification_property"),
                [typeof(ProjectedProperty)] = ("projection", "x_property"),
                [typeof(ProjectedPropertySet)] = ("projection", "x_property_set"),
                [typeof(GuidelineRebuildEntry)] = ("projection", "x_guideline_rebuild"),
                [typeof(ClassificationRebuildEntry)] = ("projection", "x_classification_rebuild"),
                [typeof(PropertyReferences)] = ("projection", "x_property_references"),
                [typeof(PropertySetReferences)] = ("projection", "x_property_set_references"),
                [typeof(GuidelineCheckpoint)] = ("projection", "x_checkpoint"),
            },
            tables);
        Assert.All(model.GetEntityTypes(), e => Assert.Empty(e.GetForeignKeys()));
        Assert.All(model.GetEntityTypes(), e => Assert.Equal("PK_" + e.GetTableName(), e.FindPrimaryKey()!.GetName()));

        var collated = model.GetEntityTypes()
            .SelectMany(e => e.GetProperties().Where(p => p.GetCollation() is not null).Select(p => $"{e.GetTableName()}.{p.GetColumnName()}:{p.GetCollation()}"))
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            [
                "x_checkpoint.topic:C",
                "x_classification.identifier:C",
                "x_classification_property.classification_identifier:C",
                "x_classification_property.property_identifier:C",
                "x_classification_property.property_set_identifier:C",
                "x_classification_rebuild.identifier:C",
                "x_property.identifier:C",
                "x_property_references.identifier:C",
                "x_property_set.identifier:C",
                "x_property_set_references.identifier:C",
            ],
            collated);
        var jsonb = model.GetEntityTypes()
            .SelectMany(e => e.GetProperties().Where(p => p.GetColumnType() == "jsonb").Select(p => $"{e.GetTableName()}.{p.GetColumnName()}"))
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            ["x_classification.children", "x_classification_property.unkeyed_property", "x_classification_property.unkeyed_property_set",
                "x_guideline.complex_data", "x_property.enums", "x_property.item"],
            jsonb);

        // Guideline ids are uuid.
        Assert.All(model.GetEntityTypes().Select(e => e.FindProperty("GuidelineId")).OfType<IProperty>(), p => Assert.Equal("uuid", p.GetColumnType()));
        var cp = model.FindEntityType(typeof(ProjectedClassificationProperty))!;
        Assert.Equal(["guideline_id", "classification_identifier", "position"], cp.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName()));
        Assert.Empty(cp.GetIndexes());
        Assert.Equal(["identifier"], model.FindEntityType(typeof(ProjectedClassification))!.GetIndexes().SelectMany(i => i.Properties.Select(p => p.GetColumnName())));
        Assert.Equal("assignment_min_is_inclusive", cp.FindProperty(nameof(ProjectedClassificationProperty.AssignmentMinIsInclusive))!.GetColumnName());

        // The guidelines and classifications carry the rebuild generation and the content hash, without a property of the entity.
        Assert.Equal(
            ["x_classification", "x_guideline"],
            model.GetEntityTypes().Where(e => e.FindProperty("Generation")?.IsShadowProperty() == true).Select(e => e.GetTableName()!).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["x_classification.content_hash", "x_guideline.content_hash"],
            model.GetEntityTypes().Select(e => e.FindProperty("ContentHash")).OfType<IProperty>().Where(p => p.IsShadowProperty() && !p.IsNullable)
                .Select(p => $"{p.DeclaringType.GetTableName()}.{p.GetColumnName()}").Order(StringComparer.Ordinal));
        var checkpoint = model.FindEntityType(typeof(GuidelineCheckpoint))!;
        Assert.Equal(["topic", "partition"], checkpoint.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName()));
        Assert.Equal(
            ["consumer_group", "generation", "next_offset", "partition", "rebuilding", "topic", "topic_id", "updated_at"],
            checkpoint.GetProperties().Select(p => p.GetColumnName()).Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("_")]
    [InlineData("guideline")]
    [InlineData("Guideline_")]
    [InlineData("guide-line_")]
    [InlineData("guideline _")]
    public void ApplyGuidelineProjection_InvalidTablePrefix_Throws(string? tablePrefix)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() => new ModelBuilder().ApplyGuidelineProjection(tablePrefix!));

        Assert.Equal("tablePrefix", error.ParamName);
    }

    [Theory]
    [InlineData("GuidelineId", "guideline_id")]
    [InlineData("AssignmentParentClassificationPropertyId", "assignment_parent_classification_property_id")]
    [InlineData("IsReadonly", "is_readonly")]
    [InlineData("URLValue", "url_value")]
    [InlineData("Level2Name", "level2_name")]
    public void ToSnakeCase_PascalCase_ReturnsSnakeCase(string name, string expected) =>
        Assert.Equal(expected, GuidelineProjectionModelBuilderExtensions.ToSnakeCase(name));

    [Fact]
    public void TestProjector_OnlyWhereTheTestsAddIt()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddGuidelineProjector<SampleDbContext>());

        services.AddGuidelineProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; });
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IGuidelineProjector));

        services.AddGuidelineProjector<SampleDbContext>();
        Assert.Contains(services, d => d.ServiceType == typeof(IGuidelineProjector));
    }

    [Fact]
    public void AddGuidelineProjection_MissingOptionOrCalledTwice_Throws()
    {
        var services = new ServiceCollection();

        Assert.Contains(nameof(GuidelineProjectionOptions.ConsumerGroup), Assert.Throws<ArgumentException>(
            () => services.AddGuidelineProjection<SampleDbContext>(o => o.BootstrapServers = "broker:9092")).Message);
        Assert.Contains(nameof(GuidelineProjectionOptions.BootstrapServers), Assert.Throws<ArgumentException>(
            () => services.AddGuidelineProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = " "; })).Message);

        services.AddGuidelineProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; });
        Assert.Throws<InvalidOperationException>(() =>
            services.AddGuidelineProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; }));
    }

    [Fact]
    public void ConsumerConfig_FollowsTheRuleSet_WhateverTheServiceConfigures()
    {
        var config = GuidelineProjectionConsumer<SampleDbContext>.CreateConsumerConfig(new GuidelineProjectionOptions
        {
            ConsumerGroup = "app-test.guideline",
            BootstrapServers = "broker:9092",
            ConfigureKafka = c =>
            {
                c.Set("sasl.mechanism", "OAUTHBEARER");
                c.Set("queued.max.messages.kbytes", "1");
                // The reading rules, which the service cannot change.
                c.Set("bootstrap.servers", "other:9092");
                c.Set("group.id", "other");
                c.Set("client.id", "other");
                c.Set("isolation.level", "read_uncommitted");
                c.Set("auto.offset.reset", "earliest");
                c.Set("enable.auto.offset.store", "true");
                c.Set("enable.auto.commit", "false");
                c.Set("enable.partition.eof", "false");
                c.Set("fetch.queue.backoff.ms", "1000");
                c.Set("fetch.wait.max.ms", "30000");
            },
        });

        Assert.Equal("broker:9092", config.BootstrapServers);
        Assert.Equal(("app-test.guideline", "app-test.guideline"), (config.GroupId, config.ClientId));
        Assert.Equal(Confluent.Kafka.IsolationLevel.ReadCommitted, config.IsolationLevel);
        Assert.Equal(Confluent.Kafka.AutoOffsetReset.Error, config.AutoOffsetReset);
        Assert.False(config.EnableAutoOffsetStore);
        Assert.True(config.EnableAutoCommit);
        Assert.True(config.EnablePartitionEof);
        Assert.Equal(0, config.FetchQueueBackoffMs);
        Assert.Equal(5000, config.FetchWaitMaxMs);
        // The login and the fetch sizes are the service's.
        Assert.Equal("OAUTHBEARER", config.Get("sasl.mechanism"));
        Assert.Equal(1, config.QueuedMaxMessagesKbytes);
    }

    private sealed class SchemaDbContext(DbContextOptions<SchemaDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyGuidelineProjection("x_", "projection");
    }
}
