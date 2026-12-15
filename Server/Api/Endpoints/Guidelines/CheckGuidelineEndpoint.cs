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
/// Checks a guideline file as an upload would, without storing or publishing anything.
/// </summary>
public class CheckGuidelineEndpoint : Endpoint<UploadGuidelineRequest, GuidelineCheckDto>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "CheckGuideline";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="CheckGuidelineEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public CheckGuidelineEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Post("/guideline/check");
		Policies(AdminPolicy.Name);
		AllowFileUploads();
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.Produces<GuidelineCheckDto>(StatusCodes.Status200OK, "application/json")
			.ProducesProblem(StatusCodes.Status400BadRequest));
		Summary(s =>
		{
			s.Summary = "Checks a guideline before it is uploaded";
			s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
			s.Description = "Reads and validates a guideline JSON file as the upload does, and tells which guideline it " +
				"updates, which classifications it adds, changes and removes against what is published, and the " +
				"identifiers of all classifications it lists. Nothing is stored or published. A file that cannot be " +
				"uploaded is answered with 200 and its issues; a guideline of another owner than the form field owner " +
				"(none: the admin) is the issue OwnerConflict.";
			s.Responses[StatusCodes.Status200OK] = "The outcome of the check.";
			s.Responses[StatusCodes.Status400BadRequest] = "The file is missing, or the owner is too long.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(UploadGuidelineRequest req, CancellationToken ct)
	{
		if (req.File is null)
		{
			await Send.ResultAsync(GuidelineResults.MissingField("file"));
			return;
		}

		if (!GuidelineResults.TryGetOwner(req.Owner, out var owner, out var invalid))
		{
			await Send.ResultAsync(invalid);
			return;
		}

		await Send.OkAsync(await _guidelineService.CheckAsync(req.File, owner, ct), ct);
	}
}
