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

/// <summary>
/// Who a guideline belongs to: the ID of the package that brought it, or <see cref="Admin"/>. Only its
/// owner changes it by an upload.
/// </summary>
public static class GuidelineOwner
{
	/// <summary>The owner of a guideline uploaded without an owner, and of an archived one.</summary>
	public const string Admin = "admin";

	/// <summary>The longest owner stored.</summary>
	public const int MaxLength = 200;

	/// <summary>The owner a request names: <see cref="Admin"/> when it names none.</summary>
	public static string Of(string? requested) =>
		string.IsNullOrWhiteSpace(requested) ? Admin : requested.Trim();

	/// <summary>
	/// Whether <paramref name="owner"/> may change the guideline: it owns it, or the guideline was
	/// archived from it (a package installed again takes its guideline back).
	/// </summary>
	public static bool MayChange(GuidelineMetadata guideline, string owner) =>
		guideline.Owner == owner || (guideline.Owner == Admin && guideline.ArchivedFrom == owner);

	/// <summary>The owner in a sentence: <c>the admin</c> or <c>package 'x'</c>.</summary>
	public static string Describe(string owner) => owner == Admin ? "the admin" : $"package '{owner}'";
}
