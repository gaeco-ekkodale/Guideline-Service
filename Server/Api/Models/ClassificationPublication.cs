// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Gaeco.Guideline.Api.Models;

/// <summary>
/// A classification as last published, reduced to the hash of its <c>ClassificationUpserted</c>
/// event. The same hash means unchanged; a classification missing from a new upload is sent as
/// deleted.
/// </summary>
[Table("classification_publication")]
public class ClassificationPublication
{
	/// <summary>Gets the id of the guideline.</summary>
	[Column("guideline_id")]
	public Guid GuidelineId
	{
		get; private set;
	}

	/// <summary>Gets the identifier of the classification.</summary>
	[Column("classification_identifier")]
	public string ClassificationIdentifier { get; private set; } = string.Empty;

	/// <summary>Gets the SHA-256 of the published event body, as hex.</summary>
	[Required]
	[MaxLength(64)]
	[Column("hash")]
	public string Hash { get; private set; } = string.Empty;

	/// <summary>
	/// Gets the identifiers of the classification properties as published, distinct, sorted and joined
	/// by a line break; <c>null</c> when not known. A check of a new version tells removed properties by it.
	/// </summary>
	[Column("property_identifiers")]
	public string? PropertyIdentifiers
	{
		get; private set;
	}

	/// <summary>Gets the identifiers of <see cref="PropertyIdentifiers"/>, or <c>null</c> when not known.</summary>
	[NotMapped]
	public IReadOnlyList<string>? PropertyIdentifierList =>
		PropertyIdentifiers is null ? null : PropertyIdentifiers.Length == 0 ? [] : PropertyIdentifiers.Split('\n');

	/// <summary>
	/// Initializes a new instance of the <see cref="ClassificationPublication"/> class.
	/// </summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	/// <param name="classificationIdentifier">The identifier of the classification.</param>
	/// <param name="hash">The hash of the published event body.</param>
	/// <param name="propertyIdentifiers">The identifiers of its classification properties, if known.</param>
	public ClassificationPublication(Guid guidelineId, string classificationIdentifier, string hash, IEnumerable<string>? propertyIdentifiers = null)
	{
		GuidelineId = guidelineId;
		ClassificationIdentifier = classificationIdentifier;
		Hash = hash;
		PropertyIdentifiers = Join(propertyIdentifiers);
	}

	/// <summary>Records a newly published event of the classification.</summary>
	/// <param name="hash">The hash of the published event body.</param>
	/// <param name="propertyIdentifiers">The identifiers of its classification properties, if known.</param>
	public void Published(string hash, IEnumerable<string>? propertyIdentifiers = null)
	{
		Hash = hash;
		PropertyIdentifiers = Join(propertyIdentifiers);
	}

	private static string? Join(IEnumerable<string>? identifiers) => identifiers is null ? null : string.Join('\n', identifiers);

	/// <summary>
	/// Initializes a new instance of the <see cref="ClassificationPublication"/> class.
	/// </summary>
	/// <remarks>
	/// This constructor is required by Entity Framework Core for materialization.
	/// </remarks>
	private ClassificationPublication()
	{
	}
}
