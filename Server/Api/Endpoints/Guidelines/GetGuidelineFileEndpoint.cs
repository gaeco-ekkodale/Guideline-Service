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
/// Downloads the raw guideline file.
/// </summary>
public class GetGuidelineFileEndpoint : Endpoint<GuidelineIdRequest>
{
	/// <summary>The endpoint (OpenAPI operation) name.</summary>
	public const string Name = "GetGuidelineFile";

	private readonly GuidelineAppService _guidelineService;

	/// <summary>
	/// Initializes a new instance of the <see cref="GetGuidelineFileEndpoint"/> class.
	/// </summary>
	/// <param name="guidelineService">The application service orchestrating guideline operations.</param>
	public GetGuidelineFileEndpoint(GuidelineAppService guidelineService)
	{
		_guidelineService = guidelineService;
	}

	/// <inheritdoc />
	public override void Configure()
	{
		Get("/guideline/{id:guid}/file");
		Description(b => b
			.WithName(Name)
			.WithTags(GuidelineResults.Tag)
			// Documented as a binary file, like the former FileResult.
			.Produces<IFormFile>(StatusCodes.Status200OK, "application/json")
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status404NotFound));
		Summary(s =>
		{
			s.Summary = "Downloads the guideline file";
			s.Description = "Returns the raw stored guideline JSON file.";
			s.Responses[StatusCodes.Status200OK] = "Success.";
			s.Responses[StatusCodes.Status404NotFound] = "No guideline exists with the given id.";
		});
	}

	/// <inheritdoc />
	public override async Task HandleAsync(GuidelineIdRequest req, CancellationToken ct)
	{
		var file = await _guidelineService.GetFileAsync(req.Id, ct);
		if (file is null)
		{
			await Send.ResultAsync(GuidelineResults.NotFound());
			return;
		}

		// Streamed from the object storage to the client; the stream is disposed once it is sent.
		await using var content = file.Content;
		await Send.StreamAsync(content, file.FileName, file.Length, file.ContentType, cancellation: ct);
	}
}
