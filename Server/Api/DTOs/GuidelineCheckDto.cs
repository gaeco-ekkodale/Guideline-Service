// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.DTOs;

/// <summary>
/// What uploading a guideline file would do, worked out without storing or publishing anything.
/// </summary>
public sealed record GuidelineCheckDto
{
	/// <summary>The most classifications or properties listed per kind of change.</summary>
	public const int MaxListed = 50;

	/// <summary>Whether the file can be uploaded: it has no <see cref="Issues"/>.</summary>
	public bool CanPublish => Issues.Count == 0;

	/// <summary>Why the file cannot be uploaded; empty when it can.</summary>
	public required IReadOnlyList<GuidelineIssue> Issues { get; init; }

	/// <summary>The identifier of the guideline in the file, the id it is stored under; <c>null</c> when the file could not be read.</summary>
	public Guid? GuidelineId { get; init; }

	/// <summary>The name of the guideline the file updates; <c>null</c> when it adds one.</summary>
	public string? Updates { get; init; }

	/// <summary>The classifications the guideline lists.</summary>
	public int ClassificationCount { get; init; }

	/// <summary>The properties the guideline declares.</summary>
	public int PropertyCount { get; init; }

	/// <summary>The property sets the guideline declares.</summary>
	public int PropertySetCount { get; init; }

	/// <summary>
	/// The identifier of every classification the file lists, sorted; also for a file that cannot be
	/// published, as far as it could be read. Lets a client hold an ontology against a guideline that
	/// is not published yet.
	/// </summary>
	public IReadOnlyList<string> ClassificationIdentifiers { get; init; } = [];

	/// <summary>Classifications not published yet.</summary>
	public ClassificationChanges Added { get; init; } = ClassificationChanges.None;

	/// <summary>Classifications published before whose content changes.</summary>
	public ClassificationChanges Changed { get; init; } = ClassificationChanges.None;

	/// <summary>Classifications published before that the file no longer has.</summary>
	public ClassificationChanges Removed { get; init; } = ClassificationChanges.None;

	/// <summary>
	/// How many classification properties a changed classification no longer has. Counted for the
	/// classifications whose published properties are known.
	/// </summary>
	public int RemovedPropertyCount { get; init; }

	/// <summary>The first <see cref="MaxListed"/> of them.</summary>
	public IReadOnlyList<RemovedProperty> RemovedProperties { get; init; } = [];
}

/// <summary>How many classifications change one way, and the first <see cref="GuidelineCheckDto.MaxListed"/> of them.</summary>
/// <param name="Count">How many.</param>
/// <param name="Items">The first of them, by identifier.</param>
public sealed record ClassificationChanges(int Count, IReadOnlyList<ClassificationRef> Items)
{
	/// <summary>No classification.</summary>
	public static ClassificationChanges None { get; } = new(0, []);
}

/// <summary>A classification by identifier and name.</summary>
/// <param name="Identifier">The identifier.</param>
/// <param name="Name">The name; <c>null</c> for one only the published state knows.</param>
public sealed record ClassificationRef(string Identifier, string? Name);

/// <summary>A classification property a classification no longer has.</summary>
/// <param name="Classification">The identifier of the classification.</param>
/// <param name="Property">The identifier of the classification property.</param>
public sealed record RemovedProperty(string Classification, string Property);
