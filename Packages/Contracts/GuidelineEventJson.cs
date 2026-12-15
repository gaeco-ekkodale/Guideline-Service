// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Gaeco.Guideline.Contracts;

/// <summary>
/// The JSON form of the message bodies: PascalCase names, null properties left out, <c>false</c> and
/// <c>0</c> written, ids as strings. Reading is case-insensitive.
/// </summary>
public static class GuidelineEventJson
{
    /// <summary>The upper bound for one message body, well below the broker limit.</summary>
    /// <remarks>A guideline with a classification above the bound is not published at all, never in part.</remarks>
    public const int MaxMessageBytes = 1024 * 1024;

    /// <summary>The options the producer writes with; also usable to read. Read-only.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Serializes a body, or a part of one, to UTF-8.</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Serializes an event to UTF-8 as its concrete type, also when typed as <see cref="GuidelineEvent"/>.</summary>
    public static byte[] SerializeToUtf8Bytes(GuidelineEvent guidelineEvent) =>
        JsonSerializer.SerializeToUtf8Bytes(guidelineEvent, guidelineEvent.GetType(), Options);

    /// <summary>Serializes a body, or a part of one.</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Serializes an event as its concrete type, also when typed as <see cref="GuidelineEvent"/>.</summary>
    public static string Serialize(GuidelineEvent guidelineEvent) =>
        JsonSerializer.Serialize(guidelineEvent, guidelineEvent.GetType(), Options);

    /// <summary>Reads a body without the rules of <see cref="Read(string?, string?, byte[])"/>.</summary>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>Reads a UTF-8 body without the rules of <see cref="Read(string?, string?, byte[])"/>.</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) => JsonSerializer.Deserialize<T>(utf8Json, Options);

    /// <summary>
    /// Reads a message of the topic. Returns null for a message of a newer contract version, which
    /// readers skip quietly: a value with an event type that is no upsert of this version, or a
    /// tombstone whose key is none of this version. A tombstone (null value) is a
    /// <see cref="GuidelineDeleted"/> or <see cref="ClassificationDeleted"/> with the ids of its key,
    /// whatever its event type.
    /// </summary>
    /// <remarks>
    /// The key is the identity: an id missing in the body is taken from the key, an id that differs from
    /// the key fails.
    /// </remarks>
    /// <param name="key">The message key.</param>
    /// <param name="eventType">The value of the <see cref="GuidelineEventHeaders.Type"/> header, or null.</param>
    /// <param name="value">The message value.</param>
    /// <param name="tombstone">True if the message value is null.</param>
    /// <exception cref="FormatException">
    /// The message has no key, an upsert has a key that is no key of its type, or a body names another
    /// key than its own.
    /// </exception>
    /// <exception cref="JsonException">The body is not JSON of the event type.</exception>
    public static GuidelineEvent? Read(string? key, string? eventType, ReadOnlySpan<byte> value, bool tombstone)
    {
        if (!tombstone && eventType is not (GuidelineEventTypes.GuidelineUpserted or GuidelineEventTypes.ClassificationUpserted))
            return null;
        if (string.IsNullOrEmpty(key))
            throw new FormatException("The message has no key.");
        if (tombstone)
        {
            if (GuidelineEventKeys.TryParseClassification(key, out var classificationGuideline, out var identifier))
                return new ClassificationDeleted { GuidelineId = classificationGuideline, ClassificationIdentifier = identifier };
            return GuidelineEventKeys.TryParseGuideline(key, out var guidelineId) ? new GuidelineDeleted { GuidelineId = guidelineId } : null;
        }

        if (eventType == GuidelineEventTypes.GuidelineUpserted)
        {
            if (!GuidelineEventKeys.TryParseGuideline(key, out var guidelineId))
                throw new FormatException($"The key {key} is no guideline key.");
            var upserted = Deserialize<GuidelineUpserted>(value) ?? throw new JsonException("The body is null.");
            if (upserted.GuidelineId == Guid.Empty)
                return upserted with { GuidelineId = guidelineId };
            if (upserted.GuidelineId != guidelineId)
                throw new FormatException($"The body names guideline {upserted.GuidelineId}, the key {key}.");
            return upserted;
        }

        {
            if (!GuidelineEventKeys.TryParseClassification(key, out var guidelineId, out var identifier))
                throw new FormatException($"The key {key} is no classification key.");
            var upserted = Deserialize<ClassificationUpserted>(value) ?? throw new JsonException("The body is null.");
            if (upserted.Classification is null)
                throw new FormatException($"{nameof(ClassificationUpserted)} without a {nameof(ClassificationUpserted.Classification)}.");
            if (upserted.GuidelineId == Guid.Empty)
                upserted = upserted with { GuidelineId = guidelineId };
            if (string.IsNullOrEmpty(upserted.Classification.Identifier))
                upserted = upserted with { Classification = upserted.Classification with { Identifier = identifier } };
            if (upserted.GuidelineId != guidelineId || upserted.Classification.Identifier != identifier)
                throw new FormatException($"The body names classification {upserted.Classification.Identifier} of guideline {upserted.GuidelineId}, the key {key}.");
            return upserted;
        }
    }

    /// <inheritdoc cref="Read(string?, string?, ReadOnlySpan{byte}, bool)"/>
    public static GuidelineEvent? Read(string? key, string? eventType, byte[]? value) =>
        Read(key, eventType, value, value is null);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            // Guideline texts are full of umlauts, quotes and angle brackets; escaping them would
            // inflate the messages without making them safer, as they never end up in HTML as is.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        // Shared by every producer and consumer; a change would alter the wire format.
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
