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

/// <summary>Why a guideline cannot be stored or published, one reason at a time.</summary>
/// <param name="Code">What is wrong, one of <see cref="GuidelineIssueCodes"/>.</param>
/// <param name="Message">The reason as a sentence.</param>
/// <param name="Classification">The identifier of the classification it concerns, if one.</param>
public sealed record GuidelineIssue(string Code, string Message, string? Classification = null);

/// <summary>The codes of <see cref="GuidelineIssue"/>.</summary>
public static class GuidelineIssueCodes
{
	/// <summary>The file is no guideline JSON.</summary>
	public const string Unreadable = "Unreadable";

	/// <summary>The guideline is not complete or not consistent, see <see cref="GuidelineStructureValidator"/>.</summary>
	public const string Structure = "Structure";

	/// <summary>The Identifier of the guideline is not a GUID.</summary>
	public const string IdentifierNotGuid = "IdentifierNotGuid";

	/// <summary>A classification has no Identifier.</summary>
	public const string ClassificationWithoutIdentifier = "ClassificationWithoutIdentifier";

	/// <summary>Two classifications have the same Identifier.</summary>
	public const string DuplicateClassification = "DuplicateClassification";

	/// <summary>A classification is larger than one Kafka message.</summary>
	public const string ClassificationTooLarge = "ClassificationTooLarge";

	/// <summary>The guideline, its domain and complex data are larger than one Kafka message.</summary>
	public const string HeaderTooLarge = "HeaderTooLarge";

	/// <summary>A text of the guideline holds a NUL character, which PostgreSQL text cannot store.</summary>
	public const string NulCharacter = "NulCharacter";

	/// <summary>A classification, classification property, property or property set identifier is longer than <see cref="Services.Publishing.GuidelinePublicationValidator.MaxIdentifierBytes"/>.</summary>
	public const string IdentifierTooLong = "IdentifierTooLong";

	/// <summary>
	/// Copies of a property or property set with the same identifier differ in more than the events
	/// merge (<see cref="Services.Publishing.PropertyDefinitions"/>); the readers keep one definition per identifier.
	/// </summary>
	public const string ConflictingDefinition = "ConflictingDefinition";

	/// <summary>
	/// The guideline of the file belongs to another owner (<see cref="Models.GuidelineOwner"/>); an
	/// upload is answered with 409.
	/// </summary>
	public const string OwnerConflict = "OwnerConflict";

	/// <summary>The guideline was valid but could not be stored.</summary>
	public const string NotStored = "NotStored";
}
