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
/// Returns the metadata of a single guideline.
/// </summary>
public class GetGuidelineEndpoint : Endpoint<GuidelineIdRequest, GuidelineDto>
{
	/// <summary>The endpoint (OpenAPI operation) name, also used to build the Location of a created guideline.</summary>
	public const string Name = "GetGuideline";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="GetGuidelineEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public GetGuidelineEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Get("/guideline/{id:guid}");
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status404NotFound));
		Summary(s =>
		{
			s.Summary = "Gets a single guideline";
			s.Description = "Returns the metadata of the guideline with the given id.";
			s.Responses[StatusCodes.Status200OK] = "Success.";
			s.Responses[StatusCodes.Status404NotFound] = "No guideline exists with the given id.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(GuidelineIdRequest req, CancellationToken ct)
	{
		var guideline = await _guidelineService.GetByIdAsync(req.Id, ct);
		if (guideline is null)
		{
			await Send.ResultAsync(GuidelineResults.NotFound());
			return;
		}

		await Send.OkAsync(GuidelineDto.FromEntity(guideline), ct);
	}
}
