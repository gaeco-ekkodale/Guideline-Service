// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Guideline.Api.Models;

/// <summary>What a guideline file declares, counted as the check counts it.</summary>
/// <param name="Classifications">The classifications of its domain.</param>
/// <param name="Properties">The properties of its domain.</param>
/// <param name="PropertySets">The property sets of its domain.</param>
public sealed record GuidelineCounts(int Classifications, int Properties, int PropertySets)
{
	/// <summary>The counts of a parsed guideline.</summary>
	public static GuidelineCounts Of(global::Guideline.Model.Model.Guideline guideline) => new(
		guideline.Domain?.Classifications?.Count ?? 0,
		guideline.Domain?.Properties?.Count ?? 0,
		guideline.Domain?.PropertySets?.Count ?? 0);
}
