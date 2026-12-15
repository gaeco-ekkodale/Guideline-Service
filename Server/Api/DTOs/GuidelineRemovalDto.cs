// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Guideline.Api.DTOs;

/// <summary>
/// What deleting a guideline takes out of the data model, from what was published of it.
/// </summary>
public sealed record GuidelineRemovalDto
{
	/// <summary>The most classifications listed that stay.</summary>
	public const int MaxListed = 50;

	/// <summary>The classifications that leave the data model: no other guideline declares them.</summary>
	public int ClassificationCount { get; init; }

	/// <summary>The identifiers of all of them, sorted; to be held against the classes an ontology names.</summary>
	public IReadOnlyList<string> Removed { get; init; } = [];

	/// <summary>
	/// The classification properties that leave with them; <c>null</c> when they are not known for
	/// all of them (published before the service recorded them).
	/// </summary>
	public int? PropertyCount { get; init; }

	/// <summary>The classifications that stay because another guideline declares them as well.</summary>
	public int KeptCount { get; init; }

	/// <summary>The identifiers of the first <see cref="MaxListed"/> of them.</summary>
	public IReadOnlyList<string> Kept { get; init; } = [];
}
