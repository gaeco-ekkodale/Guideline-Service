// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Buffers;
using System.Collections;
using System.Text.Json;
using Gaeco.Guideline.Contracts;
using Guideline.Model.Model;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Validation;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// The file is outside what <see cref="StreamedGuideline"/> reads exactly as Guideline.Model does;
/// it has to be read with Guideline.Model.
/// </summary>
/// <param name="reason">What the streamed reading does not cover.</param>
public sealed class GuidelineNotStreamableException(string reason) : Exception(reason);

/// <summary>
/// A guideline read from its file without building the object graph: one pass over the JSON records
/// every element (where it starts and ends in the file, its kind, what it references); the events
/// are then built one classification at a time, reading each element again from the file.
/// </summary>
/// <remarks>
/// <para>
/// The file is the JSON Guideline.Model writes with System.Text.Json (<c>$id</c>/<c>$ref</c>/<c>$values</c>,
/// <c>$type</c> on properties and assignments). The pass checks every value as Guideline.Model's
/// reader would and throws <see cref="GuidelineNotStreamableException"/> for anything it does not
/// read exactly the same way (e.g. the legacy Newtonsoft format, string enums, null entries in lists,
/// a newer schema version, unmigrated mappings); the caller then reads the file with Guideline.Model
/// (<see cref="GuidelineFileReader"/>). The events are the same as from the parsed guideline,
/// including the ids <see cref="GuidelineIds"/> derives for elements without one, except where the
/// file leaves out an Identifier (see <see cref="ModelGuideline"/>).
/// </para>
/// <para>
/// Memory: about 25 bytes per element and 4 per list entry (IFC 4.3: 500,000 elements, about
/// 20 MB), the header, domain and classification values, the copies of property and property set
/// identifiers with several (<see cref="PropertyDefinitions"/>), and a bounded cache of property contents.
/// The file is held by <see cref="GuidelineTempFile"/>, which is deleted with this instance.
/// </para>
/// </remarks>
public sealed partial class StreamedGuideline : ParsedGuideline
{
	private const int NoLink = -1;
	private const int AbsentLink = -2;
	private const int WindowSize = 256 * 1024;
	private const int MaxCachedContents = 4096;

	private readonly GuidelineTempFile _file;

	// The elements: kind, whether the file gives no ID, byte range, and three links per element
	// (NoLink for null, AbsentLink for a property the file leaves out). A list keeps its entries in
	// _pool: start, count, element kind.
	private readonly Kind[] _kind;
	private readonly BitArray _idAbsent;
	private readonly BitArray _emptyIdentifier;
	private readonly long[] _start;
	private readonly int[] _length;
	private readonly int[] _links;
	private readonly int[] _pool;

	// What is kept of the header, domain, complex data items and classifications.
	private readonly Dictionary<int, Scalars> _scalars;
	private readonly int _root;
	private readonly int _domain;
	private readonly int _complexData;
	private readonly bool _hasSuperEnumParents;
	private readonly Guid _seed = Guid.NewGuid();

	// Derived from the above once.
	private readonly int[] _order;
	private readonly BitArray _listed;
	private readonly Dictionary<int, string> _derivedIds = [];
	private int[]? _owners;

	// The part of the file read last, and contents read before.
	private byte[] _window = [];
	private long _windowStart;
	private int _windowLength;
	private readonly Dictionary<int, PropertyContent> _properties = [];
	private readonly Dictionary<int, PropertySetContent> _propertySets = [];

	// The properties and property sets the classification properties use (PropertyDefinitions), found
	// on first use: whether the domain lists one with the same identifier, and the identifiers with
	// several copies, properties first, each in the order first used.
	private BitArray? _definitionListed;
	private readonly Dictionary<int, CopyGroup> _copies = [];
	private readonly List<CopyGroup> _copyGroups = [];

	private StreamedGuideline(GuidelineTempFile file, Indexer index)
	{
		_file = file;
		_kind = index.Kinds;
		_idAbsent = index.IdAbsent;
		_emptyIdentifier = index.EmptyIdentifier;
		_start = index.Starts;
		_length = index.Lengths;
		_links = index.Links;
		_pool = index.Pool;
		_scalars = index.Scalars;
		_root = index.Root;
		_domain = Link(_root, 0);
		_complexData = Link(_root, 1);
		_hasSuperEnumParents = index.HasSuperEnumParents;

		_listed = new BitArray(_kind.Length);
		if (_domain >= 0)
		{
			for (var slot = 0; slot < 3; slot++)
				foreach (var listed in Entries(Link(_domain, slot)))
					_listed[listed] = true;
		}
		_order = CollectClassifications();
		DeriveIds();
	}

	/// <summary>
	/// Reads <paramref name="file"/>; the result owns it. Throws <see cref="GuidelineNotStreamableException"/>
	/// or a <see cref="JsonException"/> for a file to be read with Guideline.Model, leaving the file to the caller.
	/// </summary>
	internal static StreamedGuideline Read(GuidelineTempFile file, CancellationToken ct)
	{
		var index = new Indexer(file);
		index.Run(ct);
		return new StreamedGuideline(file, index);
	}

	/// <inheritdoc />
	public override string? Identifier => _scalars[_root].Identifier;

	/// <inheritdoc />
	public override GuidelineCounts Counts => _domain < 0
		? new GuidelineCounts(0, 0, 0)
		: new GuidelineCounts(Entries(Link(_domain, 0)).Length, Entries(Link(_domain, 1)).Length, Entries(Link(_domain, 2)).Length);

	/// <inheritdoc />
	public override GuidelineValidationResult ValidateStructure()
	{
		if (_domain < 0)
			return GuidelineStructureValidator.Validate(Identifier, false, null, null, null);

		var classifications = new List<StructureClassification>();
		foreach (var classification in Entries(Link(_domain, 0)))
		{
			var scalars = _scalars[classification];
			var properties = Link(classification, 2);
			classifications.Add(new StructureClassification(scalars.Identifier, scalars.Name,
				properties == NoLink ? null : PropertyIdentifiers(properties)));
		}
		return GuidelineStructureValidator.Validate(Identifier, true, classifications,
			Elements(Link(_domain, 1)), Elements(Link(_domain, 2)));

		// Only whether each is null or empty counts, which the first pass noted.
		IEnumerable<string?> PropertyIdentifiers(int list)
		{
			for (var i = 0; i < Entries(list).Length; i++)
				yield return _emptyIdentifier[Entries(list)[i]] ? null : "set";
		}

		IEnumerable<StructureElement> Elements(int list)
		{
			for (var i = 0; i < Entries(list).Length; i++)
			{
				var element = ReadElement(Entries(list)[i]);
				yield return new StructureElement(element.Identifier, element.Name);
			}
		}
	}

	/// <inheritdoc />
	public override IEnumerable<string> ListedIdentifiers()
	{
		if (_domain < 0)
			return [];
		var identifiers = new List<string>();
		foreach (var classification in Entries(Link(_domain, 0)))
			if (_scalars[classification].Identifier is { Length: > 0 } identifier)
				identifiers.Add(identifier);
		return identifiers.Distinct(StringComparer.Ordinal);
	}

	/// <inheritdoc />
	public override GuidelineUpserted MapHeader(Guid guidelineId, string name, long version) => new()
	{
		GuidelineId = guidelineId,
		Version = version,
		Name = name,
		SchemaVersion = NullIfEmpty(_scalars[_root].SchemaVersion),
		Guideline = Stored(new GuidelineElement(), _root),
		Domain = _domain < 0 ? new GuidelineElement() : Stored(new GuidelineElement(), _domain),
		ComplexData = _complexData < 0 ? null : Stored(new GuidelineElement(), _complexData),
	};

	/// <inheritdoc />
	public override IEnumerable<ClassificationUpserted> MapClassifications(Guid guidelineId)
	{
		foreach (var classification in _order)
			yield return MapClassification(guidelineId, classification);
	}

	private ClassificationUpserted MapClassification(Guid guidelineId, int classification)
	{
		var children = Entries(Link(classification, 1));
		var properties = Entries(Link(classification, 2));
		return new ClassificationUpserted
		{
			GuidelineId = guidelineId,
			Classification = Stored(new ClassificationContent
			{
				Code = NullIfEmpty(_scalars[classification].Code),
				Parent = NullIfEmpty(RelatedIdentifier(Link(classification, 0))),
				Children = children.Length > 0 ? ChildIdentifiers(children) : null,
				ReferencedOnly = !_listed[classification],
				Properties = properties.Length > 0 ? MapClassificationProperties(properties) : null,
			}, classification),
		};
	}

	/// <inheritdoc />
	protected override void Dispose(bool disposing)
	{
		if (!disposing)
			return;
		_file.Dispose();
		if (_window.Length > 0)
			ArrayPool<byte>.Shared.Return(_window);
		_window = [];
	}

	// The links of an element, and the entries of a list (empty for a null or absent list).

	private int Link(int node, int slot) => _links[node * 3 + slot];

	private ReadOnlySpan<int> Entries(int list) =>
		list < 0 ? [] : _pool.AsSpan(_links[list * 3], _links[list * 3 + 1]);

	/// <summary>The identifier of the classification a relation points at.</summary>
	private string? RelatedIdentifier(int relation)
	{
		if (relation < 0)
			return null;
		var item = Link(relation, 0);
		return item < 0 ? null : _scalars[item].Identifier;
	}

	private List<string?> ChildIdentifiers(ReadOnlySpan<int> relations)
	{
		var identifiers = new List<string?>(relations.Length);
		foreach (var relation in relations)
			identifiers.Add(NullIfEmpty(RelatedIdentifier(relation)));
		return identifiers;
	}

	/// <summary>
	/// The classifications in event order: the listed ones, then the ones only reachable through
	/// parent and child relations, in the order they are first reached
	/// (<see cref="GuidelineEventMapper.CollectClassifications"/>).
	/// </summary>
	private int[] CollectClassifications()
	{
		var result = new List<int>();
		var seen = new HashSet<int>();
		void Add(int classification)
		{
			if (classification >= 0 && seen.Add(classification))
				result.Add(classification);
		}

		if (_domain < 0)
			return [];
		foreach (var classification in Entries(Link(_domain, 0)))
			Add(classification);
		for (var i = 0; i < result.Count; i++)
		{
			if (Link(result[i], 0) is >= 0 and var parent)
				Add(Link(parent, 0));
			foreach (var child in Entries(Link(result[i], 1)))
				Add(Link(child, 0));
		}
		return [.. result];
	}

	/// <summary>
	/// The ids <see cref="GuidelineIds.Stabilize"/> gives the elements without ID in the file, in
	/// its order: the first place an element is reached names it.
	/// </summary>
	private void DeriveIds()
	{
		var any = false;
		for (var node = 0; node < _kind.Length && !any; node++)
			any = _idAbsent[node] && _kind[node] is not (Kind.Relation or Kind.Dictionary or Kind.List);
		if (!any)
			return;

		void Fix(int node, Func<string> key)
		{
			if (node >= 0 && _idAbsent[node] && !_derivedIds.ContainsKey(node))
				_derivedIds[node] = GuidelineIds.DerivedPrefix + key();
		}
		string KeyOf(string kind, string? identifier, string path) => string.IsNullOrEmpty(identifier) ? path : $"{kind}:{identifier}";

		Fix(_root, () => "guideline");
		Fix(_complexData, () => "complex-data");
		if (_complexData >= 0)
		{
			foreach (var item in Entries(Link(_complexData, 0)))
			{
				var scalars = _scalars[item];
				Fix(item, () => KeyOf("item", scalars.Identifier, $"complex-data/item/{scalars.Name}"));
			}
		}
		if (_domain < 0)
			return;
		Fix(_domain, () => "domain");

		foreach (var classification in _order)
		{
			var scalars = _scalars[classification];
			var classificationKey = KeyOf("classification", scalars.Identifier, $"classification/{scalars.Name}");
			Fix(classification, () => classificationKey);
			var index = 0;
			foreach (var cp in Entries(Link(classification, 2)))
			{
				var cpKey = $"{classificationKey}/cp/{index++}";
				Fix(cp, () => cpKey);
				var set = Link(cp, 1);
				Fix(set, () => KeyOf("property-set", ReadElement(set).Identifier, $"{cpKey}/property-set"));
				var assignment = Link(cp, 0);
				if (assignment < 0)
					continue;
				Fix(assignment, () => $"{cpKey}/assignment");
				if (_kind[assignment] == Kind.SuperEnumAssignment)
					Fix(Link(assignment, 2), () => $"{cpKey}/parent");
				if (Link(assignment, 0) is >= 0 and var property)
					FixProperty(property, cpKey);
				if (_kind[assignment] == Kind.EnumAssignment)
					Fix(Link(assignment, 1), () => $"{cpKey}/selected-enum");
			}
		}

		void FixProperty(int property, string cpKey)
		{
			var propertyKey = KeyOf("property", ReadElement(property).Identifier, $"{cpKey}/property");
			Fix(property, () => propertyKey);
			if (_kind[property] == Kind.PropertyEnum)
			{
				var item = 0;
				foreach (var value in Entries(Link(property, 1)))
				{
					var key = $"{propertyKey}/enum/{item++}";
					Fix(value, () => key);
				}
			}
			if (_kind[property] is Kind.PropertyTree or Kind.PropertySuperEnum && Link(property, 0) is >= 0 and var treeItem)
			{
				var scalars = _scalars[treeItem];
				Fix(treeItem, () => KeyOf("item", scalars.Identifier, $"{propertyKey}/item"));
			}
		}
	}

	/// <summary>The ID of an element: from the file, or the one derived for it.</summary>
	private string? IdOf(int node, string? fileId)
	{
		if (!_idAbsent[node])
			return fileId;
		// An element GuidelineIds does not reach keeps the random ID Guideline.Model gives it.
		return _derivedIds.TryGetValue(node, out var derived) ? derived : RandomId(node);
	}

	/// <summary>
	/// What Guideline.Model gives an element whose file leaves out its ID: a random one, here the
	/// same for the element as long as this instance lives.
	/// </summary>
	private string RandomId(int node)
	{
		Span<byte> bytes = stackalloc byte[16];
		_seed.TryWriteBytes(bytes);
		BitConverter.TryWriteBytes(bytes, BitConverter.ToInt32(bytes) ^ node);
		return new Guid(bytes).ToString();
	}

	// The classification properties, as GuidelineEventMapper maps them.

	private List<ClassificationPropertyContent> MapClassificationProperties(ReadOnlySpan<int> properties)
	{
		var result = new List<ClassificationPropertyContent>(properties.Length);
		foreach (var cp in properties)
			result.Add(MapClassificationProperty(cp));
		return result;
	}

	private ClassificationPropertyContent MapClassificationProperty(int cp)
	{
		var element = ReadElement(cp);
		var assignmentNode = Link(cp, 0);
		var setNode = Link(cp, 1);
		var propertyNode = assignmentNode < 0 ? NoLink : Link(assignmentNode, 0);
		var property = propertyNode < 0 ? null : MapProperty(propertyNode);
		var assignment = assignmentNode < 0 ? null : MapAssignment(assignmentNode);
		var propertyDefinition = property?.Definition;
		var ownDefinition = NullIfEmpty(element.Definition);

		return new ClassificationPropertyContent
		{
			Id = NullIfEmpty(IdOf(cp, element.Id)),
			Identifier = NullIfEmpty(element.Identifier),
			// See GuidelineEventMapper: a definition that repeats the property's is left out.
			Definition = ownDefinition == propertyDefinition ? null : ownDefinition ?? string.Empty,
			Status = ((global::Guideline.Model.Enums.Status)element.Status).ToString(),
			Version = NullIfEmpty(element.Version),
			IsRequired = element.IsRequired,
			IsReadonly = element.IsReadonly,
			SortNumber = element.SortNumber,
			DefaultValue = NullIfEmpty(element.DefaultValue),
			Reference = NullIfEmpty(element.Reference),
			PropertySet = setNode < 0 ? null : MapPropertySet(setNode),
			Property = property,
			Assignment = assignment,
		};
	}

	/// <inheritdoc />
	public override IReadOnlyList<GuidelineIssue> ConflictingDefinitions()
	{
		FindCopies();
		var conflicts = new List<GuidelineIssue>();
		foreach (var group in _copyGroups)
		{
			string kind;
			int baseCopy, conflict;
			if (_kind[group.Nodes[0]] == Kind.PropertySet)
			{
				var merged = MergePropertySet(group);
				Cache(_propertySets, group.Nodes[0], merged.Content);
				(kind, baseCopy, conflict) = ("PropertySet", merged.Base, merged.Conflict);
			}
			else
			{
				var merged = MergeProperty(group);
				Cache(_properties, group.Nodes[0], merged.Content);
				(kind, baseCopy, conflict) = ("Property", merged.Base, merged.Conflict);
			}
			if (conflict >= 0)
				conflicts.Add(PropertyDefinitions.Issue(kind, group.Identifier,
					_scalars[group.Users[baseCopy]].Identifier, _scalars[group.Users[conflict]].Identifier));
		}
		return conflicts;
	}

	private PropertySetContent MapPropertySet(int set)
	{
		var group = CopiesOf(set);
		var key = group?.Nodes[0] ?? set;
		if (_propertySets.TryGetValue(key, out var cached))
			return cached;
		var content = group is null ? MapPropertySetCopy(set) : MergePropertySet(group).Content;
		Cache(_propertySets, key, content);
		return content;
	}

	private MergedDefinition<PropertySetContent> MergePropertySet(CopyGroup group)
	{
		var copies = new PropertySetContent[group.Nodes.Length];
		for (var i = 0; i < copies.Length; i++)
			copies[i] = MapPropertySetCopy(group.Nodes[i]);
		return PropertyDefinitions.Merge(copies, _definitionListed![group.Nodes[0]]);
	}

	private PropertySetContent MapPropertySetCopy(int set) =>
		Read(new PropertySetContent { ReferencedOnly = !_definitionListed![set] }, set, ReadElement(set));

	private PropertyContent MapProperty(int property)
	{
		var group = CopiesOf(property);
		var key = group?.Nodes[0] ?? property;
		if (_properties.TryGetValue(key, out var cached))
			return cached;
		var content = group is null ? MapPropertyCopy(property) : MergeProperty(group).Content;
		Cache(_properties, key, content);
		return content;
	}

	private MergedDefinition<PropertyContent> MergeProperty(CopyGroup group)
	{
		var copies = new PropertyContent[group.Nodes.Length];
		for (var i = 0; i < copies.Length; i++)
			copies[i] = MapPropertyCopy(group.Nodes[i]);
		return PropertyDefinitions.Merge(copies, _definitionListed![group.Nodes[0]]);
	}

	private PropertyContent MapPropertyCopy(int property)
	{
		var element = ReadElement(property);
		var content = Read(new PropertyContent
		{
			StorageType = ((global::Guideline.Model.Enums.StorageType)element.StorageType).ToString(),
			UnitType = NullIfEmpty(element.UnitType),
			UnitAbbreviation = NullIfEmpty(element.UnitAbbreviation),
			Code = NullIfEmpty(element.Code),
			ReferencedOnly = !_definitionListed![property],
		}, property, element);

		return _kind[property] switch
		{
			Kind.PropertySuperEnum => content with
			{
				Kind = PropertyKinds.SuperEnum,
				Item = MapItem(Link(property, 0)),
				Level = element.Level,
			},
			Kind.PropertyTree => content with { Kind = PropertyKinds.Tree, Item = MapItem(Link(property, 0)) },
			Kind.PropertyEnum => content with { Kind = PropertyKinds.Enum, Enums = MapEnumItems(Entries(Link(property, 1))) },
			_ => content with
			{
				Min = element.Min,
				MinIsInclusive = element.MinIsInclusive,
				Max = element.Max,
				MaxIsInclusive = element.MaxIsInclusive,
			},
		};
	}

	/// <summary>The copies of a property's or property set's identifier, if it has several.</summary>
	private CopyGroup? CopiesOf(int node)
	{
		FindCopies();
		return _copies.GetValueOrDefault(node);
	}

	/// <summary>
	/// Finds the properties and property sets the classification properties use, in event order,
	/// whether the domain lists each identifier, and the identifiers with several copies; reads each
	/// of them and each listed one once.
	/// </summary>
	private void FindCopies()
	{
		if (_definitionListed is not null)
			return;
		var listed = new BitArray(_kind.Length);
		var listedProperties = ListedIdentifiers(1);
		var listedSets = ListedIdentifiers(2);

		var seen = new HashSet<int>();
		var properties = new Dictionary<string, (List<int> Nodes, List<int> Users)>(StringComparer.Ordinal);
		var sets = new Dictionary<string, (List<int> Nodes, List<int> Users)>(StringComparer.Ordinal);
		var propertyOrder = new List<string>();
		var setOrder = new List<string>();
		foreach (var classification in _order)
		{
			foreach (var cp in Entries(Link(classification, 2)))
			{
				if (Link(cp, 1) is >= 0 and var set)
					Add(set, classification, listedSets, sets, setOrder);
				if (Link(cp, 0) is >= 0 and var assignment && Link(assignment, 0) is >= 0 and var property)
					Add(property, classification, listedProperties, properties, propertyOrder);
			}
		}
		Group(properties, propertyOrder);
		Group(sets, setOrder);
		_definitionListed = listed;

		void Add(int node, int user, HashSet<string> listedIdentifiers, Dictionary<string, (List<int> Nodes, List<int> Users)> groups, List<string> order)
		{
			if (!seen.Add(node))
				return;
			// An element without identifier counts as listed only itself.
			if (ReadElement(node).Identifier is not { Length: > 0 } identifier)
			{
				listed[node] = _listed[node];
				return;
			}
			listed[node] = listedIdentifiers.Contains(identifier);
			if (!groups.TryGetValue(identifier, out var group))
			{
				groups[identifier] = group = ([], []);
				order.Add(identifier);
			}
			group.Nodes.Add(node);
			group.Users.Add(user);
		}

		void Group(Dictionary<string, (List<int> Nodes, List<int> Users)> groups, List<string> order)
		{
			foreach (var identifier in order)
			{
				var (nodes, users) = groups[identifier];
				if (nodes.Count < 2)
					continue;
				var group = new CopyGroup(identifier, [.. nodes], [.. users]);
				_copyGroups.Add(group);
				foreach (var node in nodes)
					_copies[node] = group;
			}
		}
	}

	/// <summary>The identifiers of the properties (slot 1) or property sets (slot 2) the domain lists.</summary>
	private HashSet<string> ListedIdentifiers(int slot)
	{
		var identifiers = new HashSet<string>(StringComparer.Ordinal);
		if (_domain >= 0)
		{
			foreach (var node in Entries(Link(_domain, slot)))
				if (ReadElement(node).Identifier is { Length: > 0 } identifier)
					identifiers.Add(identifier);
		}
		return identifiers;
	}

	/// <summary>The copies of an identifier in event order, with the first classification that uses each.</summary>
	private sealed record CopyGroup(string Identifier, int[] Nodes, int[] Users);

	private List<EnumItemContent> MapEnumItems(ReadOnlySpan<int> items)
	{
		var result = new List<EnumItemContent>(items.Length);
		foreach (var item in items)
		{
			var element = ReadElement(item);
			var values = Link(item, 0) is >= 0 and var dictionary ? ReadDictionary(dictionary) : null;
			result.Add(new EnumItemContent
			{
				Id = NullIfEmpty(IdOf(item, element.Id)),
				Name = NullIfEmpty(element.Name),
				Values = values is { Count: > 0 } ? values : null,
			});
		}
		return result;
	}

	private ComplexDataItemContent? MapItem(int item) =>
		item < 0 ? null : Stored(new ComplexDataItemContent { Path = NullIfEmpty(_scalars[item].Path) }, item);

	private PropertyAssignmentContent MapAssignment(int assignment)
	{
		var element = ReadElement(assignment);
		var id = NullIfEmpty(IdOf(assignment, element.Id));
		switch (_kind[assignment])
		{
			case Kind.SimpleAssignment:
				return new PropertyAssignmentContent
				{
					Id = id,
					Kind = AssignmentKinds.Simple,
					Min = element.Min,
					MinIsInclusive = element.MinIsInclusive,
					Max = element.Max,
					MaxIsInclusive = element.MaxIsInclusive,
				};
			case Kind.EnumAssignment:
				var selected = Link(assignment, 1);
				return new PropertyAssignmentContent
				{
					Id = id,
					Kind = AssignmentKinds.Enum,
					SelectedEnumId = selected < 0 ? null : NullIfEmpty(IdOf(selected, ReadElement(selected).Id)),
					FreeTextEnabled = element.FreeTextEnabled,
				};
			case Kind.SuperEnumAssignment:
				var parent = Link(assignment, 2);
				return new PropertyAssignmentContent
				{
					Id = id,
					Kind = AssignmentKinds.SuperEnum,
					Parent = parent < 0 ? null : new ClassificationPropertyReference
					{
						ClassificationIdentifier = Owner(parent) is >= 0 and var owner ? NullIfEmpty(_scalars[owner].Identifier) : null,
						ClassificationPropertyId = NullIfEmpty(IdOf(parent, ReadElement(parent).Id)),
					},
				};
			default:
				return new PropertyAssignmentContent { Id = id, Kind = AssignmentKinds.Plain };
		}
	}

	/// <summary>The first classification in event order that holds the classification property, or -1.</summary>
	private int Owner(int cp)
	{
		if (_owners is null)
		{
			_owners = new int[_kind.Length];
			Array.Fill(_owners, -1);
			if (_hasSuperEnumParents)
			{
				foreach (var classification in _order)
					foreach (var property in Entries(Link(classification, 2)))
						if (_owners[property] < 0)
							_owners[property] = classification;
			}
		}
		return _owners[cp];
	}

	private static void Cache<T>(Dictionary<int, T> cache, int node, T content)
	{
		if (cache.Count >= MaxCachedContents)
			cache.Clear();
		cache[node] = content;
	}

	// The common values of an element (GuidelineEventMapper.Element), from what was kept or read again.

	private T Stored<T>(T element, int node) where T : GuidelineElement
	{
		var scalars = _scalars[node];
		return (T)((GuidelineElement)element with
		{
			Id = NullIfEmpty(IdOf(node, scalars.Id)),
			Identifier = NullIfEmpty(scalars.Identifier),
			Name = NullIfEmpty(scalars.Name),
			Description = NullIfEmpty(scalars.Description),
			Definition = NullIfEmpty(scalars.Definition),
			Status = ((global::Guideline.Model.Enums.Status)scalars.Status).ToString(),
			Version = NullIfEmpty(scalars.Version),
		});
	}

	private T Read<T>(T element, int node, Element read) where T : GuidelineElement => (T)((GuidelineElement)element with
	{
		Id = NullIfEmpty(IdOf(node, read.Id)),
		Identifier = NullIfEmpty(read.Identifier),
		Name = NullIfEmpty(read.Name),
		Description = NullIfEmpty(read.Description),
		Definition = NullIfEmpty(read.Definition),
		Status = ((global::Guideline.Model.Enums.Status)read.Status).ToString(),
		Version = NullIfEmpty(read.Version),
	});

	private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

	// Reading an element again from the file.

	/// <summary>The bytes of an element's JSON object.</summary>
	private ReadOnlySpan<byte> Bytes(int node)
	{
		var start = _start[node];
		var length = _length[node];
		if (start >= _windowStart && start + length <= _windowStart + _windowLength)
			return _window.AsSpan((int)(start - _windowStart), length);

		var size = Math.Max(length, WindowSize);
		if (_window.Length < size)
		{
			if (_window.Length > 0)
				ArrayPool<byte>.Shared.Return(_window);
			_window = [];
			_window = ArrayPool<byte>.Shared.Rent(size);
		}
		_windowStart = start;
		_windowLength = _file.Read(_window.AsSpan(0, size), start);
		if (_windowLength < length)
			throw new IOException($"The guideline file ends inside element {node}.");
		return _window.AsSpan(0, length);
	}

	/// <summary>The values of an element, as Guideline.Model reads them (defaults for what the file leaves out).</summary>
	private Element ReadElement(int node)
	{
		var kind = _kind[node];
		var element = new Element();
		if (kind is not (Kind.Assignment or Kind.SimpleAssignment or Kind.EnumAssignment or Kind.SuperEnumAssignment or Kind.EnumItem))
		{
			// BaseClass: Name and Version are empty, Code too for a property.
			element.Name = string.Empty;
			element.Version = string.Empty;
			element.Code = string.Empty;
		}

		var reader = new Utf8JsonReader(Bytes(node), isFinalBlock: true, state: default);
		reader.Read();
		var fields = Fields[(int)kind];
		while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
		{
			var found = fields.TryGetValue(NameOf(ref reader), out var spec);
			reader.Read();
			if (!found || spec.Type is ValueType.Object or ValueType.List)
			{
				reader.Skip();
				continue;
			}
			element.Set(spec.Field, ref reader);
		}
		return element;
	}

	/// <summary>The entries of a string dictionary, in file order.</summary>
	private Dictionary<string, string> ReadDictionary(int node)
	{
		var values = new Dictionary<string, string>();
		var reader = new Utf8JsonReader(Bytes(node), isFinalBlock: true, state: default);
		reader.Read();
		while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
		{
			var key = reader.GetString()!;
			reader.Read();
			if (key == "$id")
				continue;
			values[key] = reader.GetString()!;
		}
		return values;
	}

	private char[] _names = new char[128];

	/// <summary>The property name the reader is on.</summary>
	private ReadOnlySpan<char> NameOf(ref Utf8JsonReader reader)
	{
		if (_names.Length < reader.ValueSpan.Length)
			_names = new char[reader.ValueSpan.Length];
		return _names.AsSpan(0, reader.CopyString(_names));
	}

	/// <summary>The values of an element read again from the file.</summary>
	private sealed class Element
	{
		public string? Id;
		public string? Name;
		public string? Description;
		public string? Identifier;
		public string? Definition;
		public int Status;
		public string? Version;
		public string? Code;
		public bool IsReadonly;
		public bool IsRequired;
		public string? DefaultValue;
		public int SortNumber;
		public string? Reference;
		public int StorageType = (int)global::Guideline.Model.Enums.StorageType.String;
		public string? UnitAbbreviation;
		public string? UnitType;
		public string? Max;
		public bool MaxIsInclusive;
		public string? Min;
		public bool MinIsInclusive;
		public int Level;
		public bool FreeTextEnabled;

		/// <summary>Sets a value the first pass checked already.</summary>
		public void Set(Field field, ref Utf8JsonReader reader)
		{
			switch (field)
			{
				case Field.Id: Id = reader.GetString(); break;
				case Field.Name: Name = reader.GetString(); break;
				case Field.Description: Description = reader.GetString(); break;
				case Field.Identifier: Identifier = reader.GetString(); break;
				case Field.Definition: Definition = reader.GetString(); break;
				case Field.Status: Status = reader.GetInt32(); break;
				case Field.Version: Version = reader.GetString(); break;
				case Field.Code: Code = reader.GetString(); break;
				case Field.IsReadonly: IsReadonly = reader.GetBoolean(); break;
				case Field.IsRequired: IsRequired = reader.GetBoolean(); break;
				case Field.DefaultValue: DefaultValue = reader.GetString(); break;
				case Field.SortNumber: SortNumber = reader.GetInt32(); break;
				case Field.Reference: Reference = reader.GetString(); break;
				case Field.StorageType: StorageType = reader.GetInt32(); break;
				case Field.UnitAbbreviation: UnitAbbreviation = reader.GetString(); break;
				case Field.UnitType: UnitType = reader.GetString(); break;
				case Field.Max: Max = reader.GetString(); break;
				case Field.MaxIsInclusive: MaxIsInclusive = reader.GetBoolean(); break;
				case Field.Min: Min = reader.GetString(); break;
				case Field.MinIsInclusive: MinIsInclusive = reader.GetBoolean(); break;
				case Field.Level: Level = reader.GetInt32(); break;
				case Field.FreeTextEnabled: FreeTextEnabled = reader.GetBoolean(); break;
			}
		}
	}

	/// <summary>What is kept of the header, domain, complex data (items) and classifications.</summary>
	private sealed class Scalars
	{
		public string? Id;
		public string? Name = string.Empty;
		public string? Description;
		public string? Identifier;
		public string? Definition;
		public int Status;
		public string? Version = string.Empty;
		public string? Code = string.Empty;
		public string? Path;
		public string? SchemaVersion = string.Empty;
	}
}
