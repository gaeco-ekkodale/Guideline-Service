// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Gaeco.Guideline.Api.Models;

/// <summary>
/// A guideline as the Gaeco.Guideline.Contracts topic has it: the hash of its <c>GuidelineUpserted</c> body
/// with its version, and the file version whose content is completely published. With
/// <see cref="ClassificationPublication"/> it is what a publication is compared with, so only
/// differences go out.
/// </summary>
/// <remarks>
/// A row without a <see cref="GuidelineMetadata"/> of the same id belongs to a guideline that is on
/// the topic but no longer stored; its tombstones are still to be sent.
/// </remarks>
[Table("guideline_publication")]
public class GuidelinePublication
{
	/// <summary>Gets the id of the guideline (<see cref="GuidelineMetadata.Id"/>).</summary>
	[Key]
	[Column("guideline_id")]
	public Guid GuidelineId
	{
		get; private set;
	}

	/// <summary>
	/// Gets the object key of the file version whose content is completely published, or
	/// <c>null</c> while it has to be published (again).
	/// </summary>
	[MaxLength(300)]
	[Column("published_object_key")]
	public string? PublishedObjectKey
	{
		get; private set;
	}

	/// <summary>Gets the SHA-256 of the <c>GuidelineUpserted</c> body, as hex, or <c>null</c> while the topic has no header.</summary>
	[MaxLength(64)]
	[Column("header_hash")]
	public string? HeaderHash
	{
		get; private set;
	}

	/// <summary>Gets the version of the <c>GuidelineUpserted</c>; 0 while the topic has no header.</summary>
	[Column("version")]
	public long Version
	{
		get; private set;
	}

	/// <summary>Initializes a new instance of the <see cref="GuidelinePublication"/> class.</summary>
	/// <param name="guidelineId">The id of the guideline.</param>
	public GuidelinePublication(Guid guidelineId)
	{
		GuidelineId = guidelineId;
	}

	/// <summary>Records a header the broker acknowledged, or read back from the topic.</summary>
	/// <param name="hash">The hash of the event body.</param>
	/// <param name="version">The version it carries.</param>
	public void HeaderPublished(string hash, long version)
	{
		HeaderHash = hash;
		Version = version;
	}

	/// <summary>Records that the content of a file version is completely published.</summary>
	/// <param name="objectKey">The object key of the file version.</param>
	public void Completed(string objectKey)
	{
		PublishedObjectKey = objectKey;
	}

	/// <remarks>Required by Entity Framework Core for materialization.</remarks>
	private GuidelinePublication()
	{
	}
}
