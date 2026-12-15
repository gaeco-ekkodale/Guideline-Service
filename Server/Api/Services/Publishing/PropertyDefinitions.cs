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
using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>A definition merged from its copies (<see cref="PropertyDefinitions"/>).</summary>
/// <param name="Content">The definition every event carries.</param>
/// <param name="Base">The copy the definition starts from.</param>
/// <param name="Conflict">The first copy that differs in more than can be merged, or -1.</param>
internal readonly record struct MergedDefinition<T>(T Content, int Base, int Conflict);

/// <summary>
/// One definition per property and per property set identifier in all events of a guideline: the
/// readers keep one of each per identifier, the one the last event carries. A file can hold several
/// copies of one property or property set (separate objects with the same identifier, e.g. from a
/// tool that merged guidelines); every event carries them merged.
/// </summary>
/// <remarks>
/// <para>
/// The copies are those the classification properties use, in event order (classifications as
/// <see cref="GuidelineEventMapper.CollectClassifications"/> orders them, each with its classification
/// properties in order). A definition is listed in the domain if the domain lists a definition with
/// its identifier. The enum items are those of all copies, each once by Id, Name and Values: those
/// of the copy with the most items (the first one of them), followed by the missing ones of the
/// others in order.
/// </para>
/// <para>
/// Any other difference between copies is a conflict (<see cref="GuidelineIssueCodes.ConflictingDefinition"/>):
/// the readers could keep only one of the definitions.
/// </para>
/// </remarks>
internal static class PropertyDefinitions
{
	/// <summary>Merges the copies of a property.</summary>
	/// <param name="copies">The copies as mapped, in event order; at least one.</param>
	/// <param name="listed">Whether the domain lists a property with the identifier.</param>
	public static MergedDefinition<PropertyContent> Merge(IReadOnlyList<PropertyContent> copies, bool listed)
	{
		var baseCopy = 0;
		for (var i = 1; i < copies.Count; i++)
			if ((copies[i].Enums?.Count ?? 0) > (copies[baseCopy].Enums?.Count ?? 0))
				baseCopy = i;

		var enums = copies[baseCopy].Enums;
		if (enums is not null && copies.Count > 1)
		{
			var seen = new HashSet<EnumItemContent>(enums, EnumItemComparer.Instance);
			List<EnumItemContent>? union = null;
			for (var i = 0; i < copies.Count; i++)
			{
				if (i == baseCopy || copies[i].Enums is not { } other)
					continue;
				foreach (var item in other)
					if (seen.Add(item))
						(union ??= [.. enums]).Add(item);
			}
			enums = union ?? enums;
		}

		var merged = copies[baseCopy] with { ReferencedOnly = !listed, Enums = enums };
		var conflict = FirstConflict(copies, baseCopy, merged, copy => copy with
		{
			ReferencedOnly = merged.ReferencedOnly,
			Enums = copy.Enums is null ? null : merged.Enums,
		});
		return new MergedDefinition<PropertyContent>(merged, baseCopy, conflict);
	}

	/// <summary>Merges the copies of a property set.</summary>
	/// <param name="copies">The copies as mapped, in event order; at least one.</param>
	/// <param name="listed">Whether the domain lists a property set with the identifier.</param>
	public static MergedDefinition<PropertySetContent> Merge(IReadOnlyList<PropertySetContent> copies, bool listed)
	{
		var merged = copies[0] with { ReferencedOnly = !listed };
		var conflict = FirstConflict(copies, 0, merged, copy => copy with { ReferencedOnly = merged.ReferencedOnly });
		return new MergedDefinition<PropertySetContent>(merged, 0, conflict);
	}

	/// <summary>The issue for a conflict.</summary>
	/// <param name="kind">"Property" or "PropertySet".</param>
	/// <param name="identifier">The identifier of the copies.</param>
	/// <param name="first">The first classification that uses the copy merged into.</param>
	/// <param name="other">The first classification that uses the differing copy.</param>
	public static GuidelineIssue Issue(string kind, string identifier, string? first, string? other) =>
		new(GuidelineIssueCodes.ConflictingDefinition,
			$"{kind} '{GuidelinePublicationValidator.Shortened(identifier)}' is defined differently in classification " +
			$"'{GuidelinePublicationValidator.Shortened(first)}' and in classification '{GuidelinePublicationValidator.Shortened(other)}'.",
			other);

	/// <summary>The first copy that differs from the merged definition once the merged values are taken over, or -1.</summary>
	private static int FirstConflict<T>(IReadOnlyList<T> copies, int baseCopy, T merged, Func<T, T> takeOverMerged)
	{
		if (copies.Count == 1)
			return -1;
		// As the events carry them.
		var expected = GuidelineEventJson.SerializeToUtf8Bytes(merged);
		for (var i = 0; i < copies.Count; i++)
		{
			if (i != baseCopy && !GuidelineEventJson.SerializeToUtf8Bytes(takeOverMerged(copies[i])).AsSpan().SequenceEqual(expected))
				return i;
		}
		return -1;
	}

	/// <summary>Enum items equal as the events carry them: Id, Name and the values in order.</summary>
	private sealed class EnumItemComparer : IEqualityComparer<EnumItemContent>
	{
		public static readonly EnumItemComparer Instance = new();

		public bool Equals(EnumItemContent? x, EnumItemContent? y)
		{
			if (ReferenceEquals(x, y))
				return true;
			if (x is null || y is null || x.Id != y.Id || x.Name != y.Name)
				return false;
			if (x.Values is null || y.Values is null)
				return x.Values is null && y.Values is null;
			return x.Values.Count == y.Values.Count && x.Values.SequenceEqual(y.Values);
		}

		public int GetHashCode(EnumItemContent item) =>
			HashCode.Combine(item.Id, item.Name, item.Values?.Count ?? -1);
	}
}
