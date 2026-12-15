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
using Guideline.Model.Model;
using Gaeco.Guideline.Api.Validation;

using System.Text;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// The outcome of <see cref="GuidelinePublicationValidator.Validate"/>: why the guideline cannot be
/// published, and the hash of every classification event as it would be sent.
/// </summary>
/// <param name="Errors">The reasons the guideline cannot be published; empty when it can.</param>
/// <param name="ClassificationHashes">
/// The <see cref="EncodedEvent.Hash"/> of each classification event, by classification identifier.
/// Complete only when <paramref name="Errors"/> is empty.
/// </param>
/// <param name="ClassificationProperties">
/// The identifiers of the classification properties of each classification, distinct and sorted,
/// by classification identifier; what a later version is compared with to tell removed properties.
/// </param>
/// <param name="ClassificationNames">The name of each classification, by classification identifier.</param>
public sealed record GuidelinePublicationCheck(
	IReadOnlyList<GuidelineIssue> Errors,
	IReadOnlyDictionary<string, string> ClassificationHashes,
	IReadOnlyDictionary<string, string[]> ClassificationProperties,
	IReadOnlyDictionary<string, string?> ClassificationNames)
{
	/// <summary>The reasons as one sentence each, joined.</summary>
	public string ErrorText => string.Join("; ", Errors.Select(error => error.Message));
}

/// <summary>
/// Checks that a guideline can be published as Gaeco.Guideline.Contracts events: every classification
/// needs a unique identifier, as the events reference classifications by it, every event must fit
/// into one Kafka message, and the readers must be able to store it: no NUL character, which
/// PostgreSQL text does not hold, no identifier over <see cref="MaxIdentifierBytes"/>, and one
/// definition per property and property set identifier: the readers keep one per identifier, so
/// copies that differ in more than the events merge (<see cref="PropertyDefinitions"/>) are refused.
/// A message the readers cannot store would stop every reader of the topic.
/// </summary>
/// <remarks>
/// <para>
/// Runs on upload, so an unpublishable guideline is rejected with a clear message instead of
/// failing in the background. The publisher compares the hashes with the published state; it runs
/// the check itself only for a guideline it parsed on its own (<see cref="GuidelinePublisher"/>).
/// </para>
/// <para>
/// The events are serialized only into a hash (<see cref="GuidelineEventMapper.Measure{T}"/>), so
/// the check holds one event object at a time and no serialized body.
/// </para>
/// </remarks>
public static class GuidelinePublicationValidator
{
	/// <summary>
	/// The longest classification, classification property, property or property set identifier in
	/// UTF-8 bytes; the readers keep them in indexes, and PostgreSQL takes at most about 2.7 KB per
	/// index entry.
	/// </summary>
	public const int MaxIdentifierBytes = 1000;

	/// <summary>
	/// The room left for the key and the headers of a message: the broker limits the whole record
	/// (by default to about 1 MiB), not only the body.
	/// </summary>
	public const int KeyAndHeadersReserveBytes = 16 * 1024;

	/// <summary>The largest event body that is published.</summary>
	public const int MaxEventBytes = GuidelineEventJson.MaxMessageBytes - KeyAndHeadersReserveBytes;

	/// <summary>Checks the header and the classification events of a parsed guideline.</summary>
	/// <param name="guidelineId">The id the events carry; it enters the hashes.</param>
	/// <param name="guideline">The parsed guideline.</param>
	public static GuidelinePublicationCheck Validate(Guid guidelineId, ParsedGuideline guideline)
	{
		var check = Validate(guidelineId, guideline.MapClassifications(guidelineId), guideline.ConflictingDefinitions());
		// The header's name is the service's own and stored in its database first; the rest is the file's.
		var (size, _, hasNul) = GuidelineEventMapper.Measure(guideline.MapHeader(guidelineId, string.Empty, 0));
		var headerErrors = new List<GuidelineIssue>();
		if (hasNul)
			headerErrors.Add(new GuidelineIssue(GuidelineIssueCodes.NulCharacter,
				"The guideline holds a NUL character (\\u0000), which cannot be stored."));
		if (size > MaxEventBytes)
			headerErrors.Add(new GuidelineIssue(GuidelineIssueCodes.HeaderTooLarge,
				$"The guideline, its domain and complex data are too large to publish ({size / 1024} KiB, at most {MaxEventBytes / 1024} KiB)."));
		return headerErrors.Count == 0 ? check : check with { Errors = [.. headerErrors, .. check.Errors] };
	}

	private const int MaxReportedErrors = 10;

	/// <summary>Checks the guideline and hashes its classification events.</summary>
	/// <param name="guidelineId">The id the events carry; it enters the hashes.</param>
	/// <param name="guideline">The parsed guideline.</param>
	public static GuidelinePublicationCheck Validate(Guid guidelineId, IGuideline guideline) =>
		Validate(guidelineId, GuidelineEventMapper.MapClassifications(guidelineId, guideline), GuidelineEventMapper.ConflictingDefinitions(guideline));

	/// <summary>Checks the classification events of a guideline and hashes them, one event at a time.</summary>
	/// <param name="guidelineId">The id the events carry; it enters the hashes.</param>
	/// <param name="classifications">The classification events (<see cref="ParsedGuideline.MapClassifications"/>).</param>
	/// <param name="conflicts">The conflicting definitions (<see cref="ParsedGuideline.ConflictingDefinitions"/>).</param>
	private static GuidelinePublicationCheck Validate(Guid guidelineId, IEnumerable<ClassificationUpserted> classifications,
		IReadOnlyList<GuidelineIssue> conflicts)
	{
		var errors = new List<GuidelineIssue>(conflicts.Take(MaxReportedErrors));
		var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
		var properties = new Dictionary<string, string[]>(StringComparer.Ordinal);
		var names = new Dictionary<string, string?>(StringComparer.Ordinal);
		// Every classification lists the identifiers of the properties it uses; one string each.
		var propertyIdentifiers = new HashSet<string>(StringComparer.Ordinal);
		string Shared(string identifier)
		{
			if (propertyIdentifiers.TryGetValue(identifier, out var shared))
				return shared;
			propertyIdentifiers.Add(identifier);
			return identifier;
		}

		foreach (var upserted in classifications)
		{
			var classification = upserted.Classification;
			var (size, hash, hasNul) = GuidelineEventMapper.Measure(upserted);
			if (string.IsNullOrEmpty(classification.Identifier))
				errors.Add(new GuidelineIssue(GuidelineIssueCodes.ClassificationWithoutIdentifier,
					$"Classification '{classification.Name ?? classification.Code}' has no Identifier."));
			else if (!hashes.TryAdd(classification.Identifier, hash))
				errors.Add(new GuidelineIssue(GuidelineIssueCodes.DuplicateClassification,
					$"Classification Identifier '{classification.Identifier}' is not unique.", classification.Identifier));
			else
			{
				properties[classification.Identifier] = classification.Properties is { } listed
					? [.. listed.Select(p => p.Identifier).OfType<string>().Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Shared)]
					: [];
				names[classification.Identifier] = classification.Name;
			}

			if (hasNul)
				errors.Add(new GuidelineIssue(GuidelineIssueCodes.NulCharacter,
					$"Classification '{classification.Identifier}' holds a NUL character (\\u0000), which cannot be stored.", classification.Identifier));

			if (Identifiers(classification).FirstOrDefault(identifier => Encoding.UTF8.GetByteCount(identifier) > MaxIdentifierBytes) is { } tooLong)
				errors.Add(new GuidelineIssue(GuidelineIssueCodes.IdentifierTooLong,
					$"An identifier of classification '{Shortened(classification.Identifier)}' is longer than {MaxIdentifierBytes} bytes: {Shortened(tooLong)}",
					classification.Identifier));

			if (size > MaxEventBytes)
				errors.Add(new GuidelineIssue(GuidelineIssueCodes.ClassificationTooLarge,
					$"Classification '{classification.Identifier}' is too large to publish " +
					$"({size / 1024} KiB, at most {MaxEventBytes / 1024} KiB).", classification.Identifier));

			if (errors.Count >= MaxReportedErrors)
				break;
		}

		return new GuidelinePublicationCheck(errors, hashes, properties, names);
	}

	/// <summary>The identifiers of a classification the readers index: its own and those of the definitions it carries.</summary>
	private static IEnumerable<string> Identifiers(ClassificationContent classification)
	{
		if (classification.Identifier is { } identifier)
			yield return identifier;
		foreach (var cp in classification.Properties ?? [])
		{
			if (cp?.Identifier is { } own)
				yield return own;
			if (cp?.Property?.Identifier is { } property)
				yield return property;
			if (cp?.PropertySet?.Identifier is { } set)
				yield return set;
		}
	}

	/// <summary>A text cut to 80 characters for a message.</summary>
	internal static string Shortened(string? text) =>
		text is null ? string.Empty : text.Length <= 80 ? text : text[..80] + "…";
}
