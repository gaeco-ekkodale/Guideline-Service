// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using FastEndpoints;
using Gaeco.Guideline.Api.Services;

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// Returns the identifiers of the classifications the guidelines declare, for checking an ontology
/// against them.
/// </summary>
public class GetClassificationIdentifiersEndpoint : EndpointWithoutRequest<List<string>>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "GetClassificationIdentifiers";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="GetClassificationIdentifiersEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public GetClassificationIdentifiersEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Get("/guidelines/classifications");
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.Produces<List<string>>(StatusCodes.Status200OK, "application/json"));
		Summary(s =>
		{
			s.Summary = "Lists the classification identifiers of all guidelines";
			s.Description = "Returns the identifiers of the classifications published of any guideline, distinct and sorted.";
			s.Responses[StatusCodes.Status200OK] = "Success.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(CancellationToken ct) =>
		await Send.OkAsync(await _guidelineService.GetClassificationIdentifiersAsync(ct), ct);
}
