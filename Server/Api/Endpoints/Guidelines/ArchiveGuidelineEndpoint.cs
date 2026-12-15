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
/// Archives a guideline: it passes to the admin and stays published.
/// </summary>
public class ArchiveGuidelineEndpoint : Endpoint<GuidelineIdRequest, GuidelineDto>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "ArchiveGuideline";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="ArchiveGuidelineEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public ArchiveGuidelineEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Post("/guideline/{id:guid}/archive");
		Policies(AdminPolicy.Name);
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.Produces<GuidelineDto>(StatusCodes.Status200OK, "application/json")
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound));
		Summary(s =>
		{
			s.Summary = "Archives a guideline";
			s.Description = "Hands the guideline of a package to the admin: owner becomes admin, archivedFrom the package " +
				"and archivedAt the time. The guideline stays published and nothing is sent. A guideline the admin owns " +
				"already stays as it is.";
			s.Responses[StatusCodes.Status200OK] = "The guideline as it is now.";
			s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
			s.Responses[StatusCodes.Status404NotFound] = "No guideline exists with the given id.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(GuidelineIdRequest req, CancellationToken ct)
	{
		var guideline = await _guidelineService.ArchiveAsync(req.Id, ct);
		if (guideline is null)
		{
			await Send.ResultAsync(GuidelineResults.NotFound());
			return;
		}

		await Send.OkAsync(GuidelineDto.FromEntity(guideline), ct);
	}
}
