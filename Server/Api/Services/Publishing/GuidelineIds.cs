// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Json;
using Guideline.Model.Model;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// Makes the element ids of a parsed guideline the same on every parse of the same file, so its
/// events and their hashes are too.
/// </summary>
/// <remarks>
/// Guideline.Model gives every element a random id when it is created and the file's id, if it has
/// one, when it is read. An element without id in the file therefore gets another id on every
/// parse, and every event that carries it would look changed. Such ids are replaced by one derived
/// from the element's place in the guideline (<c>gaeco:</c> followed by its kind and identifier, or
/// its path). Ids the file has are kept as they are, so files written by Guideline.Model, which
/// always have them, give the same events as without this step.
/// </remarks>
public static class GuidelineIds
{
	/// <summary>The prefix of a derived id.</summary>
	public const string DerivedPrefix = "gaeco:";

	/// <summary>Reads the guideline file from <paramref name="open"/> and makes its ids stable.</summary>
	/// <param name="open">Opens the file; called twice, once for the ids it has and once to parse it.</param>
	/// <param name="parse">Parses the file.</param>
	/// <param name="ct">A cancellation token.</param>
	public static async Task<T?> ReadAsync<T>(Func<Task<Stream>> open, Func<Stream, Task<T?>> parse, CancellationToken ct)
		where T : class, IGuideline
	{
		HashSet<string> fileIds;
		await using (var stream = await open())
			fileIds = await ReadFileIdsAsync(stream, ct);
		T? guideline;
		await using (var stream = await open())
			guideline = await parse(stream);
		if (guideline is not null)
			Stabilize(guideline, fileIds);
		return guideline;
	}

	/// <summary>The values of every <c>ID</c> property in the file, read without parsing it into objects.</summary>
	public static async Task<HashSet<string>> ReadFileIdsAsync(Stream stream, CancellationToken ct)
	{
		var ids = new HashSet<string>(StringComparer.Ordinal);
		var buffer = new byte[64 * 1024];
		var length = 0;
		var state = new JsonReaderState();
		var idNext = false;
		var first = true;
		while (true)
		{
			if (length == buffer.Length)
				Array.Resize(ref buffer, buffer.Length * 2);
			var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
			length += read;
			var final = read == 0;

			var start = 0;
			if (first && length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
				start = 3;
			if (first && (length >= 3 || final))
				first = false;
			else if (first)
				continue;

			var consumed = start + Scan(buffer.AsSpan(start, length - start), final, ref state, ref idNext, ids);
			if (final)
				return ids;
			length -= consumed;
			Array.Copy(buffer, consumed, buffer, 0, length);
		}
	}

	private static int Scan(ReadOnlySpan<byte> data, bool final, ref JsonReaderState state, ref bool idNext, HashSet<string> ids)
	{
		var reader = new Utf8JsonReader(data, final, state);
		while (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.PropertyName)
			{
				idNext = reader.ValueTextEquals("ID"u8) || reader.ValueTextEquals("Id"u8) || reader.ValueTextEquals("id"u8);
				continue;
			}
			if (idNext && reader.TokenType == JsonTokenType.String)
				ids.Add(reader.GetString()!);
			idNext = false;
		}
		state = reader.CurrentState;
		return (int)reader.BytesConsumed;
	}

	/// <summary>
	/// Replaces the ids the file did not have, of every element the events carry, by derived ones.
	/// </summary>
	/// <param name="guideline">The parsed guideline.</param>
	/// <param name="fileIds">The ids the file has (<see cref="ReadFileIdsAsync"/>).</param>
	public static void Stabilize(IGuideline guideline, IReadOnlySet<string> fileIds)
	{
		var done = new HashSet<object>(ReferenceEqualityComparer.Instance);
		void Fix(IIndex? element, string key)
		{
			if (element is not null && done.Add(element) && !string.IsNullOrEmpty(element.ID) && !fileIds.Contains(element.ID))
				element.ID = DerivedPrefix + key;
		}
		static string KeyOf(string kind, IBaseClass element, string path) =>
			string.IsNullOrEmpty(element.Identifier) ? path : $"{kind}:{element.Identifier}";

		Fix(guideline, "guideline");
		Fix(guideline.ComplexData, "complex-data");
		foreach (var item in guideline.ComplexData?.Items ?? [])
			if (item is not null)
				Fix(item, KeyOf("item", item, $"complex-data/item/{item.Name}"));

		var domain = guideline.Domain;
		if (domain is null)
			return;
		Fix(domain, "domain");

		foreach (var classification in GuidelineEventMapper.CollectClassifications(domain))
		{
			var classificationKey = KeyOf("classification", classification, $"classification/{classification.Name}");
			Fix(classification, classificationKey);
			var index = 0;
			foreach (var cp in classification.ClassificationProperties ?? [])
			{
				if (cp is null)
					continue;
				var cpKey = $"{classificationKey}/cp/{index++}";
				Fix(cp, cpKey);
				if (cp.PropertySet is { } set)
					Fix(set, KeyOf("property-set", set, $"{cpKey}/property-set"));
				if (cp.PropertyAssignment is not { } assignment)
					continue;
				Fix(assignment, $"{cpKey}/assignment");
				if (assignment is PropertySuperEnumAssignment { Parent: { } parent })
					Fix(parent, $"{cpKey}/parent");
				if (assignment.Property is { } property)
					FixProperty(property, cpKey);
				// Normally one of the property's enum items, fixed with it.
				if (assignment is PropertyEnumAssignment { SelectedEnum: { } selected })
					Fix(selected, $"{cpKey}/selected-enum");
			}
		}

		void FixProperty(IProperty property, string cpKey)
		{
			var propertyKey = KeyOf("property", property, $"{cpKey}/property");
			Fix(property, propertyKey);
			if (property is PropertyEnum enumeration)
			{
				var item = 0;
				foreach (var value in enumeration.Enums)
					if (value is not null)
						Fix(value, $"{propertyKey}/enum/{item++}");
			}
			if (property is PropertyTree { Item: { } treeItem })
				Fix(treeItem, KeyOf("item", treeItem, $"{propertyKey}/item"));
		}
	}
}
