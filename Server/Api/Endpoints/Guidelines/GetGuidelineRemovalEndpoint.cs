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
using Gaeco.Guideline.Api.Authorization;
using Gaeco.Guideline.Api.DTOs;
using Gaeco.Guideline.Api.Services;

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// Tells what deleting a guideline would take out of the data model, before it is deleted.
/// </summary>
public class GetGuidelineRemovalEndpoint : Endpoint<GuidelineIdRequest, GuidelineRemovalDto>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "GetGuidelineRemoval";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="GetGuidelineRemovalEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public GetGuidelineRemovalEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Get("/guideline/{id:guid}/removal");
		Policies(AdminPolicy.Name);
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.Produces<GuidelineRemovalDto>(StatusCodes.Status200OK, "application/json")
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound));
		Summary(s =>
		{
			s.Summary = "Tells what deleting a guideline takes out of the data model";
			s.Description = "Counts and lists the published classifications of the guideline that no other guideline " +
				"declares, with their properties, and lists those that stay because another guideline declares them as well.";
			s.Responses[StatusCodes.Status200OK] = "Success.";
			s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
			s.Responses[StatusCodes.Status404NotFound] = "No guideline exists with the given id.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(GuidelineIdRequest req, CancellationToken ct)
	{
		var removal = await _guidelineService.GetRemovalAsync(req.Id, ct);
		if (removal is null)
		{
			await Send.ResultAsync(GuidelineResults.NotFound());
			return;
		}

		await Send.OkAsync(removal, ct);
	}
}
