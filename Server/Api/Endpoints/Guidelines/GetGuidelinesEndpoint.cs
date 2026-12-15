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
using Gaeco.Guideline.Api.DTOs;
using Gaeco.Guideline.Api.Services;

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// Returns the metadata of all uploaded guidelines.
/// </summary>
public class GetGuidelinesEndpoint : EndpointWithoutRequest<IEnumerable<GuidelineDto>>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "GetGuidelines";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="GetGuidelinesEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public GetGuidelinesEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Get("/guidelines");
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.ProducesProblem(StatusCodes.Status400BadRequest));
		Summary(s =>
		{
			s.Summary = "Lists all guidelines";
			s.Description = "Returns metadata for all uploaded guidelines.";
			s.Responses[StatusCodes.Status200OK] = "Success.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(CancellationToken ct)
	{
		var guidelines = await _guidelineService.GetAllAsync(ct);
		await Send.OkAsync(guidelines.Select(GuidelineDto.FromEntity).ToList(), ct);
	}
}
