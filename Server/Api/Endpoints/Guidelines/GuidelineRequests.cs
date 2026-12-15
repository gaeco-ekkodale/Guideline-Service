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

namespace Gaeco.Guideline.Api.Endpoints.Guidelines;

/// <summary>
/// The multipart request of <see cref="UploadGuidelineEndpoint"/>.
/// </summary>
public class UploadGuidelineRequest
{
	/// <summary>
	/// The guideline JSON file to upload (form field <c>file</c>).
	/// </summary>
	[BindFrom("file")]
	public IFormFile? File
	{
		get; set;
	}

	/// <summary>
	/// The package the guideline belongs to (form field <c>owner</c>); none for the admin.
	/// </summary>
	[BindFrom("owner")]
	public string? Owner
	{
		get; set;
	}
}

/// <summary>
/// A request addressing a single guideline by its identifier.
/// </summary>
public class GuidelineIdRequest
{
	/// <summary>
	/// The identifier of the guideline.
	/// </summary>
	public Guid Id
	{
		get; set;
	}
}
