// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gaeco.Guideline.Contracts;
using Guideline.Model.Enums;
using Guideline.Model.Model;
using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>An event body, with the hash it is compared by.</summary>
/// <param name="Body">The UTF-8 JSON body.</param>
/// <param name="Hash">The SHA-256 of <paramref name="Body"/>, as hex (<see cref="GuidelineEventMapper.Hash"/>).</param>
public readonly record struct EncodedEvent(byte[] Body, string Hash);

/// <summary>
/// Translates a guideline read with Guideline.Model into the events of the Gaeco.Guideline.Contracts
/// contract: one header and one self-contained event per classification. Also serializes the
/// events as sent and hashes them.
/// </summary>
/// <remarks>
/// <para>
/// The classification events are built one at a time while enumerating, so only the parsed
/// guideline, the current event and the merged definitions of properties and property sets with
/// several copies (<see cref="PropertyDefinitions"/>) are in memory, never all events of a guideline.
/// </para>
/// <para>
/// The hash of the exact body decides whether a classification changed, so everything that reaches
/// a consumer counts, including the embedded property definitions.
/// </para>
/// </remarks>
public static class GuidelineEventMapper
{
	/// <summary>Serializes an event body and hashes it.</summary>
	public static EncodedEvent Encode<T>(T body)
	{
		var bytes = GuidelineEventJson.SerializeToUtf8Bytes(body);
		return new EncodedEvent(bytes, Hash(bytes));
	}

	/// <summary>The SHA-256 of a message body as upper-case hex, as <see cref="Encode{T}"/> and <see cref="Measure{T}"/> hash it.</summary>
	/// <param name="body">The message body as sent.</param>
	public static string Hash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body));

	/// <summary>
	/// The size and the hash of an event body as <see cref="Encode{T}"/> produces it, without
	/// holding the body: the serializer writes in small chunks straight into the hash. Also tells
	/// whether a string of the body holds a NUL character, which PostgreSQL text cannot store.
	/// </summary>
	public static (long Size, string Hash, bool HasNul) Measure<T>(T body)
	{
		using var stream = new HashingStream();
		NulNotingStringConverter.Seen = false;
		JsonSerializer.Serialize(stream, body, MeasureOptions);
		return (stream.Length, stream.GetHash(), NulNotingStringConverter.Seen);
	}

	/// <summary><see cref="GuidelineEventJson.Options"/> with strings written by <see cref="NulNotingStringConverter"/>: the same bytes.</summary>
	private static readonly JsonSerializerOptions MeasureOptions =
		new(GuidelineEventJson.Options) { Converters = { new NulNotingStringConverter() } };

	/// <summary>Writes strings as the serializer does and notes, per thread, whether one held a NUL character.</summary>
	private sealed class NulNotingStringConverter : JsonConverter<string>
	{
		[ThreadStatic]
		public static bool Seen;

		public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
			reader.GetString();

		public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
		{
			Note(value);
			writer.WriteStringValue(value);
		}

		public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
			reader.GetString()!;

		public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
		{
			Note(value);
			writer.WritePropertyName(value);
		}

		private static void Note(string value)
		{
			if (value.Contains('\0', StringComparison.Ordinal))
				Seen = true;
		}
	}

	/// <summary>Builds the header event of a guideline.</summary>
	/// <param name="guidelineId">The GuidelineService id of the guideline.</param>
	/// <param name="name">The display name of the guideline in gaeco.</param>
	/// <param name="guideline">The parsed guideline.</param>
	/// <param name="version">The version of the publication the header opens.</param>
	public static GuidelineUpserted MapHeader(Guid guidelineId, string name, IGuideline guideline, long version) => new()
	{
		GuidelineId = guidelineId,
		Version = version,
		Name = name,
		SchemaVersion = NullIfEmpty(guideline.SchemaVersion),
		Guideline = Element(new GuidelineElement(), guideline),
		Domain = guideline.Domain is null ? new GuidelineElement() : Element(new GuidelineElement(), guideline.Domain),
		ComplexData = guideline.ComplexData is null ? null : Element(new GuidelineElement(), guideline.ComplexData),
	};

	/// <summary>
	/// Builds the classification events: every classification the domain lists, followed by
	/// those that are only reachable as the parent or a child of a listed one, each once.
	/// </summary>
	/// <param name="guidelineId">The GuidelineService id of the guideline.</param>
	/// <param name="guideline">The parsed guideline.</param>
	public static IEnumerable<ClassificationUpserted> MapClassifications(Guid guidelineId, IGuideline guideline)
	{
		var domain = guideline.Domain;
		if (domain is null)
			yield break;

		var classifications = CollectClassifications(domain);
		// Instances, not values: two equal-looking elements are still two elements.
		var listedClassifications = new HashSet<IClassification>(domain.Classifications.Where(c => c is not null), ReferenceEqualityComparer.Instance);
		var definitions = new Definitions(domain, classifications);

		// Super-enum assignments point at a classification property instance; the event names it by
		// the classification that holds it and its id.
		var owners = new Dictionary<IClassificationProperty, IClassification>(ReferenceEqualityComparer.Instance);
		foreach (var classification in classifications)
			foreach (var cp in classification.ClassificationProperties ?? [])
				if (cp is not null)
					owners.TryAdd(cp, classification);

		foreach (var classification in classifications)
		{
			yield return new ClassificationUpserted
			{
				GuidelineId = guidelineId,
				Classification = Element(new ClassificationContent
				{
					Code = NullIfEmpty(classification.Code),
					Parent = NullIfEmpty(classification.Parent?.Item?.Identifier),
					Children = classification.Children is { Count: > 0 } children
						? children.Select(c => NullIfEmpty(c?.Item?.Identifier)).ToList()
						: null,
					ReferencedOnly = !listedClassifications.Contains(classification),
					Properties = classification.ClassificationProperties is { Count: > 0 } cps
						? cps.Where(cp => cp is not null)
							.Select(cp => MapClassificationProperty(cp, definitions, owners))
							.ToList()
						: null,
				}, classification),
			};
		}
	}

	/// <summary>
	/// The classifications in event order: the listed ones, then the ones only reachable through
	/// parent and child relations, in the order they are first reached.
	/// </summary>
	internal static List<IClassification> CollectClassifications(IDomain domain)
	{
		var result = new List<IClassification>();
		var seen = new HashSet<IClassification>(ReferenceEqualityComparer.Instance);
		void Add(IClassification? c)
		{
			if (c is not null && seen.Add(c))
				result.Add(c);
		}

		foreach (var c in domain.Classifications)
			Add(c);
		for (var i = 0; i < result.Count; i++)
		{
			Add(result[i].Parent?.Item);
			foreach (var child in result[i].Children ?? [])
				Add(child?.Item);
		}
		return result;
	}

	/// <summary>
	/// The property and property set identifiers whose copies differ in more than can be merged
	/// (<see cref="PropertyDefinitions"/>), one issue each.
	/// </summary>
	/// <param name="guideline">The parsed guideline.</param>
	public static IReadOnlyList<GuidelineIssue> ConflictingDefinitions(IGuideline guideline) =>
		guideline.Domain is { } domain ? new Definitions(domain, CollectClassifications(domain)).Conflicts : [];

	private static ClassificationPropertyContent MapClassificationProperty(
		IClassificationProperty cp,
		Definitions definitions,
		Dictionary<IClassificationProperty, IClassification> owners)
	{
		// Name and Description of a classification property are derived from its property and throw
		// without an assignment, so only the values it holds itself are read here.
		var assignment = cp.PropertyAssignment;
		var property = assignment?.Property is { } assigned ? definitions.Property(assigned) : null;
		var propertyDefinition = property?.Definition;
		var ownDefinition = NullIfEmpty(cp.Definition);

		return new ClassificationPropertyContent
		{
			Id = NullIfEmpty(cp.ID),
			Identifier = NullIfEmpty(cp.Identifier),
			// The definition of almost every classification property repeats the one of its property
			// (all 246,000 in IFC); leaving it out then halves the size of the event.
			Definition = ownDefinition == propertyDefinition ? null : ownDefinition ?? string.Empty,
			Status = cp.Status.ToString(),
			Version = NullIfEmpty(cp.Version),
			IsRequired = cp.IsRequired,
			IsReadonly = cp.IsReadonly,
			SortNumber = cp.SortNumber,
			DefaultValue = NullIfEmpty(cp.DefaultValue),
			Reference = NullIfEmpty(cp.Reference),
			PropertySet = cp.PropertySet is null ? null : definitions.PropertySet(cp.PropertySet),
			Property = property,
			Assignment = assignment is null ? null : MapAssignment(assignment, owners),
		};
	}

	/// <summary>
	/// The property and property set definitions the events carry, merged per identifier from the
	/// copies the classification properties use (<see cref="PropertyDefinitions"/>).
	/// </summary>
	private sealed class Definitions
	{
		// Merged contents of the identifiers with several copies, by copy.
		private readonly Dictionary<IProperty, PropertyContent> _properties = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<IPropertySet, PropertySetContent> _sets = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<string> _listedPropertyIdentifiers = new(StringComparer.Ordinal);
		private readonly HashSet<string> _listedSetIdentifiers = new(StringComparer.Ordinal);
		// An element without identifier counts as listed only itself.
		private readonly HashSet<IProperty> _listedProperties = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<IPropertySet> _listedSets = new(ReferenceEqualityComparer.Instance);

		public Definitions(IDomain domain, List<IClassification> classifications)
		{
			foreach (var property in domain.Properties.Where(p => p is not null))
			{
				_listedProperties.Add(property);
				if (property.Identifier is { Length: > 0 } identifier)
					_listedPropertyIdentifiers.Add(identifier);
			}
			foreach (var set in domain.PropertySets.Where(s => s is not null))
			{
				_listedSets.Add(set);
				if (set.Identifier is { Length: > 0 } identifier)
					_listedSetIdentifiers.Add(identifier);
			}

			// The copies of each identifier in event order, and the first classification that uses each.
			var properties = new Copies<IProperty>();
			var sets = new Copies<IPropertySet>();
			foreach (var classification in classifications)
			{
				foreach (var cp in classification.ClassificationProperties ?? [])
				{
					if (cp is null)
						continue;
					if (cp.PropertySet is { } set)
						sets.Add(set, set.Identifier, classification);
					if (cp.PropertyAssignment?.Property is { } property)
						properties.Add(property, property.Identifier, classification);
				}
			}

			foreach (var (identifier, copies) in properties.Several())
			{
				var merged = PropertyDefinitions.Merge([.. copies.Select(c => MapProperty(c.Element, Listed(c.Element)))], Listed(copies[0].Element));
				foreach (var copy in copies)
					_properties[copy.Element] = merged.Content;
				if (merged.Conflict >= 0)
					Conflicts.Add(PropertyDefinitions.Issue("Property", identifier, copies[merged.Base].User.Identifier, copies[merged.Conflict].User.Identifier));
			}
			foreach (var (identifier, copies) in sets.Several())
			{
				var merged = PropertyDefinitions.Merge([.. copies.Select(c => MapPropertySet(c.Element, Listed(c.Element)))], Listed(copies[0].Element));
				foreach (var copy in copies)
					_sets[copy.Element] = merged.Content;
				if (merged.Conflict >= 0)
					Conflicts.Add(PropertyDefinitions.Issue("PropertySet", identifier, copies[merged.Base].User.Identifier, copies[merged.Conflict].User.Identifier));
			}
		}

		/// <summary>The identifiers whose copies differ in more than can be merged, properties first.</summary>
		public List<GuidelineIssue> Conflicts { get; } = [];

		public PropertyContent Property(IProperty property) =>
			_properties.TryGetValue(property, out var merged) ? merged : MapProperty(property, Listed(property));

		public PropertySetContent PropertySet(IPropertySet set) =>
			_sets.TryGetValue(set, out var merged) ? merged : MapPropertySet(set, Listed(set));

		private bool Listed(IProperty property) => property.Identifier is { Length: > 0 } identifier
			? _listedPropertyIdentifiers.Contains(identifier)
			: _listedProperties.Contains(property);

		private bool Listed(IPropertySet set) => set.Identifier is { Length: > 0 } identifier
			? _listedSetIdentifiers.Contains(identifier)
			: _listedSets.Contains(set);

		/// <summary>The distinct elements by identifier, in the order they are first used.</summary>
		private sealed class Copies<T> where T : class
		{
			private readonly HashSet<T> _seen = new(ReferenceEqualityComparer.Instance);
			private readonly Dictionary<string, List<(T Element, IClassification User)>> _byIdentifier = new(StringComparer.Ordinal);
			private readonly List<string> _order = [];

			public void Add(T element, string? identifier, IClassification user)
			{
				if (string.IsNullOrEmpty(identifier) || !_seen.Add(element))
					return;
				if (!_byIdentifier.TryGetValue(identifier, out var copies))
				{
					_byIdentifier[identifier] = copies = [];
					_order.Add(identifier);
				}
				copies.Add((element, user));
			}

			/// <summary>The identifiers with more than one copy.</summary>
			public IEnumerable<(string Identifier, List<(T Element, IClassification User)> Copies)> Several() =>
				_order.Where(identifier => _byIdentifier[identifier].Count > 1).Select(identifier => (identifier, _byIdentifier[identifier]));
		}
	}

	private static PropertySetContent MapPropertySet(IPropertySet set, bool listed) =>
		Element(new PropertySetContent { ReferencedOnly = !listed }, set);

	private static PropertyContent MapProperty(IProperty property, bool listed)
	{
		var content = Element(new PropertyContent
		{
			StorageType = property.StorageType.ToString(),
			UnitType = NullIfEmpty(property.UnitType),
			UnitAbbreviation = NullIfEmpty(property.UnitAbbreviation),
			Code = NullIfEmpty(property.Code),
			ReferencedOnly = !listed,
		}, property);

		// PropertySuperEnum derives from PropertyTree, so it has to be matched first.
		return property switch
		{
			PropertySuperEnum superEnum => content with
			{
				Kind = PropertyKinds.SuperEnum,
				Item = Item(superEnum.Item),
				Level = superEnum.Level,
			},
			PropertyTree tree => content with { Kind = PropertyKinds.Tree, Item = Item(tree.Item) },
			PropertyEnum enumeration => content with
			{
				Kind = PropertyKinds.Enum,
				Enums = enumeration.Enums
					.Where(e => e is not null)
					.Select(e => new EnumItemContent
					{
						Id = NullIfEmpty(e.ID),
						Name = NullIfEmpty(e.Name),
						Values = e.Values is { Count: > 0 } values ? new Dictionary<string, string>(values) : null,
					})
					.ToList(),
			},
			PropertySimple simple => content with
			{
				Min = simple.Min,
				MinIsInclusive = simple.MinIsInclusive,
				Max = simple.Max,
				MaxIsInclusive = simple.MaxIsInclusive,
			},
			_ => content,
		};
	}

	private static PropertyAssignmentContent MapAssignment(
		IPropertyAssignment assignment,
		Dictionary<IClassificationProperty, IClassification> owners) => assignment switch
	{
		PropertySimpleAssignment simple => new PropertyAssignmentContent
		{
			Id = NullIfEmpty(simple.ID),
			Kind = AssignmentKinds.Simple,
			Min = simple.Min,
			MinIsInclusive = simple.MinIsInclusive,
			Max = simple.Max,
			MaxIsInclusive = simple.MaxIsInclusive,
		},
		PropertyEnumAssignment enumeration => new PropertyAssignmentContent
		{
			Id = NullIfEmpty(enumeration.ID),
			Kind = AssignmentKinds.Enum,
			SelectedEnumId = NullIfEmpty(enumeration.SelectedEnum?.ID),
			FreeTextEnabled = enumeration.FreeTextEnabled,
		},
		PropertySuperEnumAssignment superEnum => new PropertyAssignmentContent
		{
			Id = NullIfEmpty(superEnum.ID),
			Kind = AssignmentKinds.SuperEnum,
			Parent = superEnum.Parent is null ? null : new ClassificationPropertyReference
			{
				ClassificationIdentifier = owners.TryGetValue(superEnum.Parent, out var owner)
					? NullIfEmpty(owner.Identifier)
					: null,
				ClassificationPropertyId = NullIfEmpty(superEnum.Parent.ID),
			},
		},
		_ => new PropertyAssignmentContent { Id = NullIfEmpty(assignment.ID), Kind = AssignmentKinds.Plain },
	};

	private static ComplexDataItemContent? Item(IComplexDataItem? item) =>
		item is null ? null : Element(new ComplexDataItemContent { Path = NullIfEmpty(item.Path) }, item);

	// `with` on the base record type clones the runtime type, so the derived values survive.
	private static T Element<T>(T element, IBaseClass source) where T : GuidelineElement => (T)((GuidelineElement)element with
	{
		Id = NullIfEmpty(source.ID),
		Identifier = NullIfEmpty(source.Identifier),
		Name = NullIfEmpty(source.Name),
		Description = NullIfEmpty(source.Description),
		Definition = NullIfEmpty(source.Definition),
		Status = source.Status.ToString(),
		Version = NullIfEmpty(source.Version),
	});

	// Guideline.Model does not distinguish null from empty, so neither do the events.
	private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

	/// <summary>A write-only stream that counts and hashes what is written and keeps none of it.</summary>
	private sealed class HashingStream : Stream
	{
		private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		private long _length;

		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => _length;

		public override long Position
		{
			get => _length;
			set => throw new NotSupportedException();
		}

		public string GetHash() => Convert.ToHexString(_hash.GetHashAndReset());

		public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

		public override void Write(ReadOnlySpan<byte> buffer)
		{
			_hash.AppendData(buffer);
			_length += buffer.Length;
		}

		public override void Flush()
		{
		}

		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				_hash.Dispose();
			base.Dispose(disposing);
		}
	}
}
