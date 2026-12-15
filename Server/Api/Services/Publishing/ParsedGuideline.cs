// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Contracts;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// A guideline file as read for checking and publishing: its identifier, what it declares, its
/// structure check and its events.
/// </summary>
/// <remarks>
/// <see cref="StreamedGuideline"/> builds the events from the file one classification at a time;
/// <see cref="ModelGuideline"/> holds the whole Guideline.Model object graph, for the files the
/// streamed reading does not cover. Both give the same events for the same file, except where the
/// file leaves out an Identifier (see <see cref="ModelGuideline"/>). Not thread-safe: one
/// enumeration at a time.
/// </remarks>
public abstract class ParsedGuideline : IDisposable
{
	/// <summary>The <c>Identifier</c> the guideline carries; its id in the GuidelineService.</summary>
	public abstract string? Identifier { get; }

	/// <summary>What the guideline's domain declares.</summary>
	public abstract GuidelineCounts Counts { get; }

	/// <summary>Checks the structure as <see cref="GuidelineStructureValidator"/> does.</summary>
	public abstract GuidelineValidationResult ValidateStructure();

	/// <summary>The distinct classification identifiers the domain lists, also when it is not valid.</summary>
	public abstract IEnumerable<string> ListedIdentifiers();

	/// <summary>Builds the header event (<see cref="GuidelineEventMapper.MapHeader"/>).</summary>
	/// <param name="guidelineId">The GuidelineService id of the guideline.</param>
	/// <param name="name">The display name of the guideline in gaeco.</param>
	/// <param name="version">The version of the publication the header opens.</param>
	public abstract GuidelineUpserted MapHeader(Guid guidelineId, string name, long version);

	/// <summary>
	/// Builds the classification events one at a time, in the order of
	/// <see cref="GuidelineEventMapper.MapClassifications"/>.
	/// </summary>
	/// <param name="guidelineId">The GuidelineService id of the guideline.</param>
	public abstract IEnumerable<ClassificationUpserted> MapClassifications(Guid guidelineId);

	/// <summary>
	/// The property and property set identifiers whose copies differ in more than the events can
	/// merge (<see cref="PropertyDefinitions"/>), one <see cref="GuidelineIssueCodes.ConflictingDefinition"/> each.
	/// </summary>
	public abstract IReadOnlyList<GuidelineIssue> ConflictingDefinitions();

	/// <inheritdoc />
	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	/// <summary>Releases what the guideline holds.</summary>
	protected virtual void Dispose(bool disposing)
	{
	}
}

/// <summary>A guideline held as a Guideline.Model object graph.</summary>
/// <remarks>
/// An element whose file leaves out its Identifier, and a domain or complex data the file leaves
/// out, keep the random identifier Guideline.Model gives them; <see cref="StreamedGuideline"/>
/// treats the element like one with an empty Identifier and derives the other two from the guideline's.
/// </remarks>
/// <param name="model">The parsed guideline, with stable ids (<see cref="GuidelineIds"/>).</param>
public sealed class ModelGuideline(global::Guideline.Model.Model.Guideline model) : ParsedGuideline
{
	/// <summary>The parsed guideline.</summary>
	public global::Guideline.Model.Model.Guideline Model { get; } = model;

	/// <inheritdoc />
	public override string? Identifier => Model.Identifier;

	/// <inheritdoc />
	public override GuidelineCounts Counts => GuidelineCounts.Of(Model);

	/// <inheritdoc />
	public override GuidelineValidationResult ValidateStructure() => GuidelineStructureValidator.Validate(Model);

	/// <inheritdoc />
	public override IEnumerable<string> ListedIdentifiers() =>
		(Model.Domain?.Classifications ?? [])
			.Select(classification => classification.Identifier)
			.OfType<string>()
			.Where(identifier => identifier.Length > 0)
			.Distinct(StringComparer.Ordinal);

	/// <inheritdoc />
	public override GuidelineUpserted MapHeader(Guid guidelineId, string name, long version) =>
		GuidelineEventMapper.MapHeader(guidelineId, name, Model, version);

	/// <inheritdoc />
	public override IEnumerable<ClassificationUpserted> MapClassifications(Guid guidelineId) =>
		GuidelineEventMapper.MapClassifications(guidelineId, Model);

	/// <inheritdoc />
	public override IReadOnlyList<GuidelineIssue> ConflictingDefinitions() =>
		GuidelineEventMapper.ConflictingDefinitions(Model);
}
