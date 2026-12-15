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
/// Uploads a guideline (JSON). The identifier carried by the guideline itself is used as its id:
/// a guideline that is not yet known is created, an already known one is replaced.
/// </summary>
public class UploadGuidelineEndpoint : Endpoint<UploadGuidelineRequest, GuidelineDto>
{
	/// <summary>
	/// The endpoint (OpenAPI operation) name. The Swashbuckle document had no operation ids (annotations
	/// were not enabled), so generated clients named this operation after verb and path: postGuideline.
	/// </summary>
	public const string Name = "PostGuideline";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="UploadGuidelineEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public UploadGuidelineEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Post("/guideline");
		Policies(AdminPolicy.Name);
		// The form (and with it the file) is buffered by ASP.NET Core: small parts in memory, the
		// guideline itself in a temp file. Size limits come from the Kestrel/FormOptions settings in Program.
		AllowFileUploads();
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.Produces<GuidelineDto>(StatusCodes.Status200OK, "application/json")
			.Produces<GuidelineDto>(StatusCodes.Status201Created, "application/json")
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status409Conflict));
		Summary(s =>
		{
			s.Summary = "Uploads a guideline";
			s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
			s.Description = "Uploads a guideline JSON file, validates and stores it under the identifier contained in the " +
				"guideline. A guideline with an unknown identifier is created (201); a known one is replaced (200). The " +
				"form field owner names the package the guideline belongs to; without it, it belongs to the admin. Only " +
				"its owner replaces a guideline; a package also takes back a guideline archived from it. Unchanged " +
				"content publishes nothing.";
			s.Responses[StatusCodes.Status200OK] = "An existing guideline was replaced.";
			s.Responses[StatusCodes.Status201Created] = "A new guideline was created.";
			s.Responses[StatusCodes.Status400BadRequest] = "The file is missing or invalid, or its Identifier is not a valid GUID; " +
				"the reasons are listed in issues.";
				s.Responses[StatusCodes.Status409Conflict] = "The guideline belongs to another owner, named in owner.";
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

		var result = await _guidelineService.UpsertAsync(req.File, owner, ct);
		if (result.Conflict)
		{
			await Send.ResultAsync(GuidelineResults.OwnedByOther(result.Error, result.Owner, result.Issues));
			return;
		}
		if (!result.Success)
		{
			await Send.ResultAsync(GuidelineResults.Rejected(result.Error, result.Issues));
			return;
		}

		var dto = GuidelineDto.FromEntity(result.Guideline!);
		if (!result.Created)
		{
			await Send.OkAsync(dto, ct);
			return;
		}

		await Send.CreatedAtAsync(GetGuidelineEndpoint.Name, new { id = dto.Id }, dto, generateAbsoluteUrl: true, cancellation: ct);
	}
}
