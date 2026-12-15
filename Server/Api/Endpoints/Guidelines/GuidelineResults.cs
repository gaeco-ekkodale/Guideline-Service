// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Diagnostics.CodeAnalysis;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// Error responses shaped like the ones the former MVC controller (<c>[ApiController]</c>) produced,
/// so clients keep receiving the same bodies.
/// </summary>
internal static class GuidelineResults
{
	/// <summary>
	/// The tag under which all guideline operations are grouped in the OpenAPI document; the former
	/// controller name, which generated clients use as the service name (GuidelineService).
	/// </summary>
	public const string Tag = "Guideline";

	/// <summary>404 with an RFC 9110 problem details body.</summary>
	public static IResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

	/// <summary>
	/// 400 with a problem details body: the reasons as one text in <c>detail</c>, and one by one with
	/// a code and the classification they concern in <c>issues</c>.
	/// </summary>
	public static IResult Rejected(string? error, IReadOnlyList<GuidelineIssue> issues) => TypedResults.Problem(
		statusCode: StatusCodes.Status400BadRequest,
		title: "The guideline cannot be stored.",
		detail: error,
		extensions: new Dictionary<string, object?> { ["issues"] = issues });

	/// <summary>
	/// 409 with a problem details body: the guideline belongs to another owner, named in <c>owner</c>;
	/// the reason in <c>detail</c> and with its code in <c>issues</c>.
	/// </summary>
	public static IResult OwnedByOther(string? error, string? owner, IReadOnlyList<GuidelineIssue> issues) => TypedResults.Problem(
		statusCode: StatusCodes.Status409Conflict,
		title: "The guideline belongs to another owner.",
		detail: error,
		extensions: new Dictionary<string, object?> { ["owner"] = owner, ["issues"] = issues });

	/// <summary>
	/// The owner a request names (<see cref="GuidelineOwner.Of"/>), or a 400 validation problem when it
	/// is longer than <see cref="GuidelineOwner.MaxLength"/>.
	/// </summary>
	public static bool TryGetOwner(string? requested, out string owner, [NotNullWhen(false)] out IResult? invalid)
	{
		owner = GuidelineOwner.Of(requested);
		invalid = owner.Length > GuidelineOwner.MaxLength
			? TypedResults.ValidationProblem(new Dictionary<string, string[]>
				{ ["owner"] = [$"The owner is at most {GuidelineOwner.MaxLength} characters."] })
			: null;
		return invalid is null;
	}

	/// <summary>400 with a validation problem details body for a missing required form field.</summary>
	public static IResult MissingField(string field) => TypedResults.ValidationProblem(
		new Dictionary<string, string[]> { [field] = [$"The {field} field is required."] });
}
