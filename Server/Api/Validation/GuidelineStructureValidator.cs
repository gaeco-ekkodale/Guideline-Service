// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Guideline.Api.Validation;

/// <summary>An element as the structure check sees it.</summary>
/// <param name="Identifier">Its identifier.</param>
/// <param name="Name">Its name.</param>
public readonly record struct StructureElement(string? Identifier, string? Name);

/// <summary>A classification as the structure check sees it.</summary>
/// <param name="Identifier">Its identifier.</param>
/// <param name="Name">Its name.</param>
/// <param name="PropertyIdentifiers">The identifiers of its classification properties, or null if it has no list.</param>
public readonly record struct StructureClassification(string? Identifier, string? Name, IEnumerable<string?>? PropertyIdentifiers);

/// <summary>
/// Performs fast structural validation on a deserialized guideline
/// to reject invalid data before storage and event publishing.
/// </summary>
public static class GuidelineStructureValidator
{
	/// <summary>
	/// Validates the structural integrity of a guideline, collecting all errors
	/// rather than failing on the first one.
	/// </summary>
	/// <param name="guideline">The deserialized guideline to validate.</param>
	/// <returns>A result containing all validation errors, if any.</returns>
	public static GuidelineValidationResult Validate(global::Guideline.Model.Model.Guideline? guideline)
	{
		if (guideline == null)
		{
			var result = new GuidelineValidationResult();
			result.Errors.Add("Guideline is null.");
			return result;
		}

		var domain = guideline.Domain;
		return Validate(
			guideline.Identifier,
			domain is not null,
			domain?.Classifications?.Select(c => new StructureClassification(c.Identifier, c.Name, c.ClassificationProperties?.Select(cp => cp.Identifier))).ToList(),
			domain?.Properties?.Select(p => new StructureElement(p.Identifier, p.Name)),
			domain?.PropertySets?.Select(s => new StructureElement(s.Identifier, s.Name)));
	}

	/// <summary>
	/// Validates the structure of a guideline given as its parts, as a reader that holds no object
	/// graph sees them; the same checks and messages as for a Guideline.Model guideline.
	/// </summary>
	/// <param name="identifier">The identifier of the guideline.</param>
	/// <param name="hasDomain">Whether the guideline has a domain; nothing else is checked without one.</param>
	/// <param name="classifications">The classifications of the domain, or null if it has no list.</param>
	/// <param name="properties">The properties of the domain, or null if it has no list.</param>
	/// <param name="propertySets">The property sets of the domain, or null if it has no list.</param>
	public static GuidelineValidationResult Validate(
		string? identifier,
		bool hasDomain,
		IReadOnlyCollection<StructureClassification>? classifications,
		IEnumerable<StructureElement>? properties,
		IEnumerable<StructureElement>? propertySets)
	{
		var result = new GuidelineValidationResult();

		if (string.IsNullOrEmpty(identifier))
		{
			result.Errors.Add("Guideline Identifier is null or empty.");
		}

		if (!hasDomain)
		{
			result.Errors.Add("Guideline Domain is null.");
			return result;
		}

		ValidateClassifications(classifications, result);
		ValidateElements(properties, "Property", result);
		ValidateElements(propertySets, "PropertySet", result);

		return result;
	}

	private static void ValidateClassifications(IReadOnlyCollection<StructureClassification>? classifications, GuidelineValidationResult result)
	{
		if (classifications == null || classifications.Count == 0)
		{
			result.Errors.Add("Guideline Domain has no classifications.");
			return;
		}

		var seenIds = new HashSet<string>(StringComparer.Ordinal);

		foreach (var classification in classifications)
		{
			if (string.IsNullOrEmpty(classification.Identifier))
			{
				result.Errors.Add($"Classification has a null or empty Identifier (Name: '{classification.Name ?? "unknown"}').");
			}
			else if (!seenIds.Add(classification.Identifier))
			{
				result.Errors.Add($"Duplicate Classification Identifier '{classification.Identifier}'.");
			}

			ValidateClassificationProperties(classification, result);
		}
	}

	private static void ValidateClassificationProperties(StructureClassification classification, GuidelineValidationResult result)
	{
		if (classification.PropertyIdentifiers == null)
		{
			return;
		}

		foreach (var identifier in classification.PropertyIdentifiers)
		{
			if (string.IsNullOrEmpty(identifier))
			{
				result.Errors.Add($"ClassificationProperty has a null or empty Identifier in Classification '{classification.Identifier ?? classification.Name ?? "unknown"}'.");
			}
		}
	}

	/// <summary>Properties and property sets: every one needs an identifier, unique among its kind.</summary>
	private static void ValidateElements(IEnumerable<StructureElement>? elements, string kind, GuidelineValidationResult result)
	{
		if (elements == null)
		{
			return;
		}

		var seenIds = new HashSet<string>(StringComparer.Ordinal);

		foreach (var element in elements)
		{
			if (string.IsNullOrEmpty(element.Identifier))
			{
				result.Errors.Add($"{kind} has a null or empty Identifier (Name: '{element.Name ?? "unknown"}').");
			}
			else if (!seenIds.Add(element.Identifier))
			{
				result.Errors.Add($"Duplicate {kind} Identifier '{element.Identifier}'.");
			}
		}
	}
}

/// <summary>
/// Contains the result of guideline structural validation.
/// </summary>
public class GuidelineValidationResult
{
	/// <summary>
	/// Gets a value indicating whether the guideline passed all validation checks.
	/// </summary>
	public bool IsValid => Errors.Count == 0;

	/// <summary>
	/// Gets the list of validation error messages.
	/// </summary>
	public List<string> Errors { get; } = new();
}
