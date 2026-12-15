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
using Gaeco.Guideline.Api.Services;

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// Deletes a guideline, its file, and notifies downstream services.
/// </summary>
public class DeleteGuidelineEndpoint : Endpoint<GuidelineIdRequest>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "DeleteGuideline";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="DeleteGuidelineEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public DeleteGuidelineEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Delete("/guideline/{id:guid}");
		Policies(AdminPolicy.Name);
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.Produces(StatusCodes.Status204NoContent)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status404NotFound));
		Summary(s =>
		{
			s.Summary = "Deletes a guideline";
			s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
			s.Description = "Deletes the guideline metadata and file and notifies downstream services.";
			s.Responses[StatusCodes.Status204NoContent] = "The guideline was deleted.";
			s.Responses[StatusCodes.Status404NotFound] = "No guideline exists with the given id.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(GuidelineIdRequest req, CancellationToken ct)
	{
		var deleted = await _guidelineService.DeleteAsync(req.Id, ct);
		if (!deleted)
		{
			await Send.ResultAsync(GuidelineResults.NotFound());
			return;
		}

		await Send.NoContentAsync(ct);
	}
}
