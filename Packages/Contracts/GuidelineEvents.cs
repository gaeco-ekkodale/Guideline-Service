// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Gaeco.Guideline.Contracts;

/// <summary>
/// The Kafka topic of the guideline content. It is part of the contract, so it is fixed here rather
/// than configured. The GuidelineService is its only writer and creates it with
/// <see cref="Partitions"/> partition and <see cref="Configs"/>.
/// </summary>
public static class GuidelineTopics
{
    /// <summary>
    /// <see cref="GuidelineUpserted"/> per guideline and <see cref="ClassificationUpserted"/> per
    /// classification, keyed by <see cref="GuidelineEventKeys"/>; a delete is a tombstone.
    /// </summary>
    public const string Guidelines = "ekkodale.gaeco.core-guideline.public.guidelines";

    /// <summary>The number of partitions.</summary>
    public const int Partitions = 1;

    /// <summary>
    /// The topic settings of the contract: compacted, tombstones kept for 7 days (a reader with unread
    /// messages older than that reads from the start), a replaced value gone within about two hours, so
    /// a rebuild reads little history.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Configs { get; } = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>
    {
        ["cleanup.policy"] = "compact",
        ["delete.retention.ms"] = "604800000",
        ["segment.ms"] = "3600000",
        ["max.compaction.lag.ms"] = "3600000",
    });
}

/// <summary>The Kafka headers: CloudEvents 1.0, Kafka binary content mode. Values are UTF-8 strings.</summary>
public static class GuidelineEventHeaders
{
    /// <summary>The CloudEvents version, <see cref="SpecVersionValue"/>.</summary>
    public const string SpecVersion = "ce_specversion";

    /// <summary>The event type, one of <see cref="GuidelineEventTypes"/>; tells a reader how to read the body.</summary>
    public const string Type = "ce_type";

    /// <summary>A unique id of the message.</summary>
    public const string Id = "ce_id";

    /// <summary>The writer, as its Keycloak client id, e.g. <c>core-guideline</c>. Informational.</summary>
    public const string Source = "ce_source";

    /// <summary>When the event occurred, RFC 3339 in UTC. Informational.</summary>
    public const string Time = "ce_time";

    /// <summary><see cref="JsonContentType"/>; absent on a tombstone.</summary>
    public const string ContentType = "content-type";

    /// <summary>The value of <see cref="SpecVersion"/>.</summary>
    public const string SpecVersionValue = "1.0";

    /// <summary>The value of <see cref="ContentType"/>.</summary>
    public const string JsonContentType = "application/json";

    /// <summary>The headers of one message, with a new <see cref="Id"/> on each call.</summary>
    /// <param name="eventType">One of <see cref="GuidelineEventTypes"/>.</param>
    /// <param name="source">The writer's Keycloak client id.</param>
    /// <param name="time">When the event occurred.</param>
    /// <param name="tombstone">Whether the message is a tombstone, which has no <see cref="ContentType"/>.</param>
    public static IReadOnlyList<KeyValuePair<string, string>> Create(string eventType, string source, DateTimeOffset time, bool tombstone = false)
    {
        var headers = new List<KeyValuePair<string, string>>(6)
        {
            new(SpecVersion, SpecVersionValue),
            new(Type, eventType),
            new(Id, Guid.NewGuid().ToString("D")),
            new(Source, source),
            new(Time, time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
        };
        if (!tombstone)
            headers.Add(new(ContentType, JsonContentType));
        return headers;
    }
}

/// <summary>The values of the <see cref="GuidelineEventHeaders.Type"/> header.</summary>
public static class GuidelineEventTypes
{
    /// <summary>Body: <see cref="Gaeco.Guideline.Contracts.GuidelineUpserted"/>; key <see cref="GuidelineEventKeys.Guideline(Guid)"/>.</summary>
    public const string GuidelineUpserted = "GuidelineUpserted";

    /// <summary>Body: <see cref="Gaeco.Guideline.Contracts.ClassificationUpserted"/>; key <see cref="GuidelineEventKeys.Classification(Guid, string)"/>.</summary>
    public const string ClassificationUpserted = "ClassificationUpserted";

    /// <summary>A tombstone of a <see cref="GuidelineEventKeys.Guideline(Guid)"/> key.</summary>
    public const string GuidelineDeleted = "GuidelineDeleted";

    /// <summary>A tombstone of a <see cref="GuidelineEventKeys.Classification(Guid, string)"/> key.</summary>
    public const string ClassificationDeleted = "ClassificationDeleted";

    /// <summary>
    /// Whether <paramref name="eventType"/> is one of the event types of this contract version.
    /// Readers skip unknown types quietly: they belong to a newer contract version.
    /// </summary>
    /// <param name="eventType">The value of the <see cref="GuidelineEventHeaders.Type"/> header.</param>
    public static bool IsKnown(string? eventType) =>
        eventType is GuidelineUpserted or ClassificationUpserted or GuidelineDeleted or ClassificationDeleted;
}

/// <summary>
/// The message keys: <c>guideline/&lt;guidelineId&gt;</c> and
/// <c>classification/&lt;guidelineId&gt;/&lt;identifier&gt;</c>, each part percent-encoded; the
/// guideline id is a GUID in its "D" form (lower-case, with hyphens).
/// </summary>
public static class GuidelineEventKeys
{
    private const string GuidelinePrefix = "guideline";
    private const string ClassificationPrefix = "classification";

    /// <summary>The key of a guideline header.</summary>
    /// <param name="guidelineId">The GuidelineService id of the guideline.</param>
    public static string Guideline(Guid guidelineId) => $"{GuidelinePrefix}/{guidelineId:D}";

    /// <summary>The key of a classification of a guideline.</summary>
    /// <param name="guidelineId">The GuidelineService id of the guideline.</param>
    /// <param name="identifier">The identifier of the classification.</param>
    public static string Classification(Guid guidelineId, string identifier) =>
        $"{ClassificationPrefix}/{guidelineId:D}/{EncodePart(identifier)}";

    /// <summary>Reads a key of a guideline header; false if it is none. Never throws.</summary>
    /// <param name="key">The message key.</param>
    /// <param name="guidelineId">The guideline.</param>
    public static bool TryParseGuideline(string? key, out Guid guidelineId)
    {
        guidelineId = Guid.Empty;
        return key?.Split('/') is [GuidelinePrefix, var guideline] && Guid.TryParse(DecodePart(guideline), out guidelineId);
    }

    /// <summary>Reads a key of a classification; false if it is none. Never throws.</summary>
    /// <param name="key">The message key.</param>
    /// <param name="guidelineId">The guideline.</param>
    /// <param name="identifier">The classification identifier, decoded.</param>
    public static bool TryParseClassification(string? key, out Guid guidelineId, out string identifier)
    {
        (guidelineId, identifier) = (Guid.Empty, string.Empty);
        if (key?.Split('/') is not [ClassificationPrefix, var guideline, var part] || !Guid.TryParse(DecodePart(guideline), out guidelineId))
            return false;
        identifier = DecodePart(part);
        return identifier.Length > 0;
    }

    /// <summary>
    /// Percent-encodes one key part: every byte of its UTF-8 form except <c>A-Z a-z 0-9 - _ . ~</c>
    /// becomes <c>%XX</c>, upper-case hex.
    /// </summary>
    /// <param name="part">The part.</param>
    public static string EncodePart(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var builder = new StringBuilder(part.Length);
        foreach (var b in Encoding.UTF8.GetBytes(part))
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9'
                or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                builder.Append((char)b);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    /// <summary>Decodes one percent-encoded key part.</summary>
    /// <param name="part">The part.</param>
    public static string DecodePart(string part) => Uri.UnescapeDataString(part);
}

/// <summary>
/// A guideline event: <see cref="GuidelineUpserted"/> or <see cref="ClassificationUpserted"/> with a
/// body, <see cref="GuidelineDeleted"/> or <see cref="ClassificationDeleted"/> for a tombstone.
/// </summary>
public abstract record GuidelineEvent
{
    private protected GuidelineEvent()
    {
    }

    /// <summary>The GuidelineService id of the guideline; the same as in the key.</summary>
    [JsonPropertyOrder(-1)]
    public Guid GuidelineId { get; init; }

    /// <summary>The topic the event belongs to.</summary>
    [JsonIgnore]
    public string Topic => GuidelineTopics.Guidelines;

    /// <summary>The message key of the event (<see cref="GuidelineEventKeys"/>).</summary>
    public abstract string ToKey();
}

/// <summary>
/// The header of a guideline: its version, name, guideline and domain metadata. Key
/// <see cref="GuidelineEventKeys.Guideline(Guid)"/>.
/// </summary>
public sealed record GuidelineUpserted : GuidelineEvent
{
    /// <summary>1 for the first publication, one more for every later publication in which anything of the guideline changed.</summary>
    public long Version { get; init; }

    /// <summary>The display name of the guideline in gaeco.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The schema version of the uploaded guideline file.</summary>
    public string? SchemaVersion { get; init; }

    /// <summary>The guideline's own metadata.</summary>
    public GuidelineElement Guideline { get; init; } = new();

    /// <summary>
    /// The domain. Mapping documents address a guideline by <c>Domain.Identifier</c> and
    /// <c>Domain.Version</c>.
    /// </summary>
    public GuidelineElement Domain { get; init; } = new();

    /// <summary>
    /// The complex data root, if the guideline has one. Its trees are not part of the guideline
    /// file and therefore not part of the events.
    /// </summary>
    public GuidelineElement? ComplexData { get; init; }

    /// <inheritdoc />
    public override string ToKey() => GuidelineEventKeys.Guideline(GuidelineId);
}

/// <summary>
/// A classification with all its classification properties, each with its property and property-set
/// definition, so a reader replaces its copy of the classification with the event. Key
/// <see cref="GuidelineEventKeys.Classification(Guid, string)"/>.
/// </summary>
/// <remarks>
/// A change to a shared property definition is sent as a <see cref="ClassificationUpserted"/> for
/// every classification that uses the property.
/// </remarks>
public sealed record ClassificationUpserted : GuidelineEvent
{
    /// <summary>The complete classification.</summary>
    public ClassificationContent Classification { get; init; } = new();

    /// <inheritdoc />
    public override string ToKey() => GuidelineEventKeys.Classification(GuidelineId, Classification.Identifier ?? string.Empty);
}

/// <summary>
/// The tombstone of a guideline header, read from its key. Deleting a guideline also writes a
/// <see cref="ClassificationDeleted"/> for each of its classifications.
/// </summary>
public sealed record GuidelineDeleted : GuidelineEvent
{
    /// <inheritdoc />
    public override string ToKey() => GuidelineEventKeys.Guideline(GuidelineId);
}

/// <summary>The tombstone of a classification, read from its key.</summary>
public sealed record ClassificationDeleted : GuidelineEvent
{
    /// <summary>The <see cref="GuidelineElement.Identifier"/> of the deleted classification.</summary>
    public string ClassificationIdentifier { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string ToKey() => GuidelineEventKeys.Classification(GuidelineId, ClassificationIdentifier);
}
