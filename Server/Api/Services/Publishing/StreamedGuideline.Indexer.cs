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
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Guideline.Model.Model;

namespace Gaeco.Guideline.Api.Services.Publishing;

public sealed partial class StreamedGuideline
{
	/// <summary>What an element is; for properties and assignments the type its <c>$type</c> names.</summary>
	private enum Kind : byte
	{
		Guideline, Domain, ComplexData, ComplexDataItem, Classification, Relation, ClassificationProperty, PropertySet,
		PropertySimple, PropertyEnum, PropertyTree, PropertySuperEnum,
		Assignment, SimpleAssignment, EnumAssignment, SuperEnumAssignment,
		EnumItem, Dictionary, List,
		Unknown,
	}

	/// <summary>The type Guideline.Model declares for a value: an element, a list of elements, or a value to skip.</summary>
	private enum Expect : byte
	{
		Guideline, Domain, ComplexData, ComplexDataItem, Classification, Relation, ClassificationProperty, PropertySet,
		Property, Assignment, EnumItem, Dictionary,
		ClassificationList, RelationList, ClassificationPropertyList, PropertyList, PropertySetList, ComplexDataItemList, EnumItemList,
		Skip,
	}

	private enum Field : byte
	{
		Id, Name, Description, Identifier, Definition, Status, Version,
		SchemaVersion, Domain, ComplexData, Classifications, Properties, PropertySets, Items, Path,
		Parent, Children, ClassificationProperties, Code, Item,
		IsReadonly, IsRequired, DefaultValue, PropertyAssignment, PropertySet, SortNumber, Reference,
		StorageType, UnitAbbreviation, UnitType, Max, MaxIsInclusive, Min, MinIsInclusive, Enums, Level,
		Property, SelectedEnum, FreeTextEnabled, Values,
	}

	private enum ValueType : byte { String, Bool, Int, Object, List }

	/// <summary>A property of an element: its value type, what an object or list value is, and the link slot it goes to.</summary>
	private readonly record struct FieldSpec(Field Field, ValueType Type, Expect Target = Expect.Skip, int Slot = -1);

	/// <summary>
	/// The properties System.Text.Json binds for each kind, case-insensitive as Guideline.Model reads
	/// them: those of the interface for interface-typed values, of the class for the others.
	/// </summary>
	private static readonly Dictionary<string, FieldSpec>.AlternateLookup<ReadOnlySpan<char>>[] Fields = CreateFields();

	private static Dictionary<string, FieldSpec>.AlternateLookup<ReadOnlySpan<char>>[] CreateFields()
	{
		FieldSpec S(Field f) => new(f, ValueType.String);
		FieldSpec B(Field f) => new(f, ValueType.Bool);
		FieldSpec I(Field f) => new(f, ValueType.Int);
		FieldSpec O(Field f, Expect target, int slot) => new(f, ValueType.Object, target, slot);
		FieldSpec L(Field f, Expect target, int slot) => new(f, ValueType.List, target, slot);

		FieldSpec[] baseClass = [S(Field.Id), S(Field.Name), S(Field.Description), S(Field.Identifier), S(Field.Definition), I(Field.Status), S(Field.Version)];
		FieldSpec[] property = [.. baseClass, I(Field.StorageType), S(Field.UnitAbbreviation), S(Field.UnitType), S(Field.Code)];
		FieldSpec[] range = [S(Field.Max), B(Field.MaxIsInclusive), S(Field.Min), B(Field.MinIsInclusive)];
		FieldSpec[] tree = [.. property, O(Field.Item, Expect.ComplexDataItem, 0)];
		FieldSpec[] assignment = [S(Field.Id), O(Field.Property, Expect.Property, 0)];

		var tables = new FieldSpec[(int)Kind.Unknown + 1][];
		tables[(int)Kind.Guideline] = [.. baseClass, S(Field.SchemaVersion), O(Field.Domain, Expect.Domain, 0), O(Field.ComplexData, Expect.ComplexData, 1)];
		tables[(int)Kind.Domain] = [.. baseClass, L(Field.Classifications, Expect.ClassificationList, 0), L(Field.Properties, Expect.PropertyList, 1),
			L(Field.PropertySets, Expect.PropertySetList, 2)];
		tables[(int)Kind.ComplexData] = [.. baseClass, L(Field.Items, Expect.ComplexDataItemList, 0)];
		tables[(int)Kind.ComplexDataItem] = [.. baseClass, S(Field.Path)];
		tables[(int)Kind.Classification] = [.. baseClass, O(Field.Parent, Expect.Relation, 0), L(Field.Children, Expect.RelationList, 1),
			L(Field.ClassificationProperties, Expect.ClassificationPropertyList, 2), S(Field.Code)];
		tables[(int)Kind.Relation] = [O(Field.Item, Expect.Classification, 0)];
		tables[(int)Kind.ClassificationProperty] = [.. baseClass, B(Field.IsReadonly), B(Field.IsRequired), S(Field.DefaultValue),
			O(Field.PropertyAssignment, Expect.Assignment, 0), O(Field.PropertySet, Expect.PropertySet, 1), I(Field.SortNumber), S(Field.Reference)];
		tables[(int)Kind.PropertySet] = baseClass;
		tables[(int)Kind.PropertySimple] = [.. property, .. range];
		tables[(int)Kind.PropertyEnum] = [.. property, L(Field.Enums, Expect.EnumItemList, 1)];
		tables[(int)Kind.PropertyTree] = tree;
		tables[(int)Kind.PropertySuperEnum] = [.. tree, I(Field.Level)];
		tables[(int)Kind.Assignment] = assignment;
		tables[(int)Kind.SimpleAssignment] = [.. assignment, .. range];
		tables[(int)Kind.EnumAssignment] = [.. assignment, O(Field.SelectedEnum, Expect.EnumItem, 1), B(Field.FreeTextEnabled)];
		tables[(int)Kind.SuperEnumAssignment] = [.. assignment, O(Field.Parent, Expect.ClassificationProperty, 2)];
		tables[(int)Kind.EnumItem] = [S(Field.Id), S(Field.Name), O(Field.Values, Expect.Dictionary, 0)];
		tables[(int)Kind.Dictionary] = [];
		tables[(int)Kind.List] = [];
		tables[(int)Kind.Unknown] = [];

		return [.. tables.Select(table => table
			.ToDictionary(spec => spec.Field == Field.Id ? "ID" : spec.Field.ToString(), StringComparer.OrdinalIgnoreCase)
			.GetAlternateLookup<ReadOnlySpan<char>>())];
	}

	/// <summary>The <c>$type</c> names Guideline.Model writes and reads, by the kind they create.</summary>
	private static readonly Dictionary<string, Kind> PropertyTypes = new(StringComparer.Ordinal)
	{
		[TypeName<PropertySimple>()] = Kind.PropertySimple,
		[TypeName<PropertyEnum>()] = Kind.PropertyEnum,
		[TypeName<PropertyTree>()] = Kind.PropertyTree,
		[TypeName<PropertySuperEnum>()] = Kind.PropertySuperEnum,
	};

	private static readonly Dictionary<string, Kind> AssignmentTypes = new(StringComparer.Ordinal)
	{
		[TypeName<PropertyAssignment>()] = Kind.Assignment,
		[TypeName<PropertySimpleAssignment>()] = Kind.SimpleAssignment,
		[TypeName<PropertyEnumAssignment>()] = Kind.EnumAssignment,
		[TypeName<PropertySuperEnumAssignment>()] = Kind.SuperEnumAssignment,
	};

	private static string TypeName<T>() => typeof(T).FullName + ", " + typeof(T).Assembly.GetName().Name;

	private static Expect ElementOf(Expect list) => list switch
	{
		Expect.ClassificationList => Expect.Classification,
		Expect.RelationList => Expect.Relation,
		Expect.ClassificationPropertyList => Expect.ClassificationProperty,
		Expect.PropertyList => Expect.Property,
		Expect.PropertySetList => Expect.PropertySet,
		Expect.ComplexDataItemList => Expect.ComplexDataItem,
		Expect.EnumItemList => Expect.EnumItem,
		_ => throw new ArgumentOutOfRangeException(nameof(list)),
	};

	private static bool IsList(Expect expect) => expect is >= Expect.ClassificationList and <= Expect.EnumItemList;

	/// <summary>The kind of a non-polymorphic expected type.</summary>
	private static Kind KindOf(Expect expect) => expect switch
	{
		Expect.Guideline => Kind.Guideline,
		Expect.Domain => Kind.Domain,
		Expect.ComplexData => Kind.ComplexData,
		Expect.ComplexDataItem => Kind.ComplexDataItem,
		Expect.Classification => Kind.Classification,
		Expect.Relation => Kind.Relation,
		Expect.ClassificationProperty => Kind.ClassificationProperty,
		Expect.PropertySet => Kind.PropertySet,
		Expect.EnumItem => Kind.EnumItem,
		Expect.Dictionary => Kind.Dictionary,
		_ when IsList(expect) => Kind.List,
		_ => Kind.Unknown,
	};

	/// <summary>Whether an element of <paramref name="kind"/> can be the value of a property declared as <paramref name="expect"/>.</summary>
	private static bool Fits(Kind kind, Expect expect) => expect switch
	{
		Expect.Property => kind is Kind.PropertySimple or Kind.PropertyEnum or Kind.PropertyTree or Kind.PropertySuperEnum,
		Expect.Assignment => kind is Kind.Assignment or Kind.SimpleAssignment or Kind.EnumAssignment or Kind.SuperEnumAssignment,
		_ => kind == KindOf(expect),
	};

	/// <summary>The kinds kept in <see cref="Scalars"/> during the pass rather than read again.</summary>
	private static bool IsStored(Kind kind) => kind is Kind.Guideline or Kind.Domain or Kind.ComplexData or Kind.ComplexDataItem or Kind.Classification;

	private static GuidelineNotStreamableException NotStreamable(string reason) => new(reason);

	/// <summary>
	/// The first pass: reads the file once, token by token, and records every element. Checks every
	/// value as System.Text.Json reads it into Guideline.Model; anything else ends the pass with
	/// <see cref="GuidelineNotStreamableException"/>.
	/// </summary>
	private sealed class Indexer
	{
		private const int MaxDepth = 64;

		private readonly GuidelineTempFile _file;

		// The elements (see StreamedGuideline).
		public Kind[] Kinds;
		public BitArray IdAbsent;
		public BitArray EmptyIdentifier;
		public long[] Starts;
		public int[] Lengths;
		public int[] Links;
		public int[] Pool = [];
		public Dictionary<int, Scalars> Scalars { get; } = [];
		public int Root { get; private set; } = NoLink;
		public bool HasSuperEnumParents { get; private set; }
		private int _count;
		private readonly BitArray _closed;
		private readonly List<int> _poolBuilder = [];

		// $id to element: small numeric ids (as Guideline.Model writes them) in an array, others in a dictionary.
		private int[] _numericIds = [];
		private Dictionary<string, int>? _otherIds;

		// The open JSON containers, and the entries of the open lists.
		private readonly Frame[] _frames = new Frame[MaxDepth + 2];
		private int _depth;
		private readonly List<int> _entries = [];
		private char[] _names = new char[128];

		public Indexer(GuidelineTempFile file)
		{
			_file = file;
			// About one element per 600 bytes of a guideline file.
			var capacity = (int)Math.Clamp(file.Length / 600, 1024, int.MaxValue / 8);
			Kinds = new Kind[capacity];
			IdAbsent = new BitArray(capacity);
			EmptyIdentifier = new BitArray(capacity);
			_closed = new BitArray(capacity);
			Starts = new long[capacity];
			Lengths = new int[capacity];
			Links = new int[capacity * 3];
		}

		private ref Frame Top => ref _frames[_depth - 1];

		public void Run(CancellationToken ct)
		{
			var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
			try
			{
				var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = MaxDepth });
				long fileOffset = 0;
				long bufferOffset = 0;
				var filled = 0;
				var first = true;
				while (true)
				{
					ct.ThrowIfCancellationRequested();
					var read = _file.Read(buffer.AsSpan(filled), fileOffset);
					fileOffset += read;
					filled += read;
					var final = fileOffset >= _file.Length;

					// System.Text.Json skips a UTF-8 byte order mark at the start of a stream.
					var skip = 0;
					if (first)
					{
						first = false;
						if (buffer.AsSpan(0, filled).StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
							skip = 3;
					}

					var reader = new Utf8JsonReader(buffer.AsSpan(skip, filled - skip), final, state);
					var baseOffset = bufferOffset + skip;
					while (reader.Read())
						Handle(ref reader, baseOffset);
					if (final)
						break;

					state = reader.CurrentState;
					var consumed = skip + (int)reader.BytesConsumed;
					Buffer.BlockCopy(buffer, consumed, buffer, 0, filled - consumed);
					bufferOffset += consumed;
					filled -= consumed;
					if (filled == buffer.Length)
					{
						var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
						Buffer.BlockCopy(buffer, 0, larger, 0, filled);
						ArrayPool<byte>.Shared.Return(buffer);
						buffer = larger;
					}
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}

			if (Root < 0 || _depth != 0)
				throw NotStreamable("the file holds no guideline object");
			Pool = [.. _poolBuilder];
			Finish();
		}

		/// <summary>Defaults for a missing domain or complex data, and the checks of Guideline.Model's reader after the pass.</summary>
		private void Finish()
		{
			var scalars = Scalars[Root];
			// Guideline.Model checks the schema version and throws for a null one.
			if (scalars.SchemaVersion is null)
				throw NotStreamable("SchemaVersion is null");
			if (int.TryParse(scalars.SchemaVersion.Split('.')[0], NumberStyles.Integer, CultureInfo.CurrentCulture, out var major) && major > 3)
				throw NotStreamable($"schema version {scalars.SchemaVersion} is newer than Guideline.Model reads");

			// A domain or complex data the file leaves out is a new, empty one, as Guideline.Model's
			// constructor gives it, but with an identifier derived from the guideline's.
			for (var slot = 0; slot < 2; slot++)
			{
				if (Links[Root * 3 + slot] != AbsentLink)
					continue;
				var node = Allocate(slot == 0 ? Kind.Domain : Kind.ComplexData, 0);
				Lengths[node] = 0;
				IdAbsent[node] = true;
				Scalars[node] = new Scalars { Identifier = scalars.Identifier + (slot == 0 ? "/domain" : "/complex-data") };
				Links[Root * 3 + slot] = node;
			}
		}

		private void Handle(ref Utf8JsonReader reader, long baseOffset)
		{
			if (_depth > 0 && Top.Expect == Expect.Skip)
			{
				SkipToken(ref reader);
				return;
			}
			switch (reader.TokenType)
			{
				case JsonTokenType.PropertyName:
					OnName(ref reader);
					break;
				case JsonTokenType.StartObject:
				case JsonTokenType.StartArray:
					OnStart(ref reader, baseOffset + reader.TokenStartIndex);
					break;
				case JsonTokenType.EndObject:
					OnEndObject(baseOffset + reader.BytesConsumed);
					break;
				case JsonTokenType.EndArray:
					OnEndArray();
					break;
				default:
					OnScalar(ref reader);
					break;
			}
		}

		/// <summary>A token inside a value that is not read (an unknown property).</summary>
		private void SkipToken(ref Utf8JsonReader reader)
		{
			ref var frame = ref Top;
			var closing = reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray;
			// Guideline.Model refuses a file with entries in the root's Mappings.$values (unmigrated mappings).
			if (frame.Mappings && frame.SkipDepth >= 2 && !closing)
				throw NotStreamable("the file has legacy mappings");
			if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
				frame.SkipDepth++;
			else if (closing && --frame.SkipDepth == 0)
				_depth--;
		}

		private void OnName(ref Utf8JsonReader reader)
		{
			ref var frame = ref Top;
			var name = NameOf(ref reader, out var escaped);
			var metadata = name.Length > 0 && name[0] == '$';
			if (metadata && escaped)
				throw NotStreamable("an escaped metadata property");
			if (frame.IsRef || frame.ValuesDone)
				throw NotStreamable("a property after $ref or $values");

			if (metadata)
			{
				if (frame.Regular)
					throw NotStreamable($"metadata property {name} after the properties");
				if (name.SequenceEqual("$id") && !frame.HasId)
					frame.Mode = Mode.MetaId;
				else if (name.SequenceEqual("$ref") && !frame.HasId && !frame.HasType)
					frame.Mode = Mode.MetaRef;
				else if (name.SequenceEqual("$type") && !frame.HasType && frame.Expect is Expect.Property or Expect.Assignment)
					frame.Mode = Mode.MetaType;
				else if (name.SequenceEqual("$values") && frame.IsList && frame.HasId)
					frame.Mode = Mode.MetaValues;
				else
					throw NotStreamable($"metadata property {name}");
				return;
			}

			if (frame.IsList)
				throw NotStreamable($"property {name} in a list");
			frame.Regular = true;
			EnsureNode(ref frame);

			if (frame.Expect == Expect.Dictionary)
			{
				frame.Keys ??= new HashSet<string>(StringComparer.Ordinal);
				if (!frame.Keys.Add(name.ToString()))
					throw NotStreamable("a dictionary key twice");
				frame.Mode = Mode.DictionaryValue;
				return;
			}

			if (!Ascii.IsValid(name))
				throw NotStreamable("a non-ASCII property name");
			if (!Fields[(int)frame.Kind].TryGetValue(name, out var spec))
			{
				frame.Mode = _depth == 1 && name.SequenceEqual("Mappings") ? Mode.Mappings : Mode.Unknown;
				return;
			}
			// GuidelineIds keeps an id only if it is the value of a property named exactly so.
			if (spec.Field == Field.Id && !(name.SequenceEqual("ID") || name.SequenceEqual("Id") || name.SequenceEqual("id")))
				throw NotStreamable($"the id property {name}");
			var bit = 1UL << (int)spec.Field;
			if ((frame.Seen & bit) != 0)
				throw NotStreamable($"property {name} twice");
			frame.Seen |= bit;
			frame.Spec = spec;
			frame.Mode = Mode.Field;
		}

		private void OnScalar(ref Utf8JsonReader reader)
		{
			if (_depth == 0)
				throw NotStreamable("the file holds no guideline object");
			ref var frame = ref Top;
			if (frame.InArray)
				throw NotStreamable(reader.TokenType == JsonTokenType.Null ? "a null entry in a list" : "a value in a list of elements");

			var mode = frame.Mode;
			frame.Mode = Mode.None;
			switch (mode)
			{
				case Mode.MetaId:
					RegisterId(ref frame, ReadString(ref reader, "$id"));
					break;
				case Mode.MetaRef:
					frame.IsRef = true;
					frame.RefNode = Resolve(ReadString(ref reader, "$ref"));
					break;
				case Mode.MetaType:
					var types = frame.Expect == Expect.Property ? PropertyTypes : AssignmentTypes;
					if (!types.TryGetValue(ReadString(ref reader, "$type"), out var kind))
						throw NotStreamable("an unknown $type");
					frame.Kind = kind;
					frame.HasType = true;
					if (frame.Node >= 0)
						Kinds[frame.Node] = kind;
					break;
				case Mode.DictionaryValue:
					if (reader.TokenType != JsonTokenType.Null)
						CheckString(ref reader);
					break;
				case Mode.Unknown:
				case Mode.Mappings:
					break;
				case Mode.Field:
					SetScalar(ref frame, ref reader);
					break;
				default:
					throw NotStreamable("a value where none belongs");
			}
		}

		/// <summary>A value of a known property: checked as Guideline.Model reads it, and kept where needed.</summary>
		private void SetScalar(ref Frame frame, ref Utf8JsonReader reader)
		{
			var spec = frame.Spec;
			var token = reader.TokenType;
			switch (spec.Type)
			{
				case ValueType.String:
					string? text = null;
					// The structure check needs only this of a classification property's identifier.
					if (spec.Field == Field.Identifier && (token == JsonTokenType.Null || (token == JsonTokenType.String && reader.ValueSpan.Length == 0)))
						EmptyIdentifier[frame.Node] = true;
					if (token != JsonTokenType.Null)
					{
						if (token != JsonTokenType.String)
							throw NotStreamable($"{spec.Field} is not a string");
						if (frame.Scalars is null)
							CheckString(ref reader);
						else
							text = reader.GetString();
					}
					if (frame.Scalars is { } scalars)
						Store(scalars, spec.Field, text);
					break;
				case ValueType.Bool:
					if (token is not (JsonTokenType.True or JsonTokenType.False))
						throw NotStreamable($"{spec.Field} is not a boolean");
					break;
				case ValueType.Int:
					if (token != JsonTokenType.Number || !reader.TryGetInt32(out var number))
						throw NotStreamable($"{spec.Field} is not an Int32");
					if (spec.Field == Field.Status && frame.Scalars is { } stored)
						stored.Status = number;
					break;
				default:
					if (token != JsonTokenType.Null)
						throw NotStreamable($"{spec.Field} is not an object");
					// Guideline.Model's mapping, check and ids do not take these lists as null.
					if (spec.Field is Field.Classifications or Field.Properties or Field.PropertySets or Field.Enums)
						throw NotStreamable($"{spec.Field} is null");
					Links[frame.Node * 3 + spec.Slot] = NoLink;
					break;
			}
		}

		private static void Store(Scalars scalars, Field field, string? text)
		{
			switch (field)
			{
				case Field.Id: scalars.Id = text; break;
				case Field.Name: scalars.Name = text; break;
				case Field.Description: scalars.Description = text; break;
				case Field.Identifier: scalars.Identifier = text; break;
				case Field.Definition: scalars.Definition = text; break;
				case Field.Version: scalars.Version = text; break;
				case Field.Code: scalars.Code = text; break;
				case Field.Path: scalars.Path = text; break;
				case Field.SchemaVersion: scalars.SchemaVersion = text; break;
			}
		}

		private static string ReadString(ref Utf8JsonReader reader, string what) =>
			reader.TokenType == JsonTokenType.String ? reader.GetString()! : throw NotStreamable($"{what} is not a string");

		/// <summary>Fails for a string Guideline.Model's reader could not decode.</summary>
		private static void CheckString(ref Utf8JsonReader reader)
		{
			if (reader.TokenType != JsonTokenType.String)
				throw NotStreamable("a value is not a string");
			if (reader.ValueIsEscaped)
				_ = reader.GetString();
			else if (!Utf8.IsValid(reader.ValueSpan))
				throw NotStreamable("a string is not valid UTF-8");
		}

		private void OnStart(ref Utf8JsonReader reader, long start)
		{
			var isObject = reader.TokenType == JsonTokenType.StartObject;
			if (_depth == 0)
			{
				if (!isObject || Root >= 0)
					throw NotStreamable("the file holds no guideline object");
				Push(Expect.Guideline, start, inArray: false);
				return;
			}

			ref var frame = ref Top;
			if (frame.InArray)
			{
				if (!isObject)
					throw NotStreamable("a list in a list");
				Push(ElementOf(frame.Expect), start, inArray: false);
				return;
			}

			var mode = frame.Mode;
			frame.Mode = Mode.None;
			switch (mode)
			{
				case Mode.Unknown:
				case Mode.Mappings:
					Push(Expect.Skip, start, inArray: false);
					Top.SkipDepth = 1;
					Top.Mappings = mode == Mode.Mappings;
					break;
				case Mode.MetaValues:
					if (isObject)
						throw NotStreamable("$values is not an array");
					EnsureNode(ref frame);
					frame.InArray = true;
					frame.EntriesStart = _entries.Count;
					break;
				case Mode.Field when frame.Spec.Type == ValueType.Object:
					if (!isObject)
						throw NotStreamable($"{frame.Spec.Field} is not an object");
					frame.Mode = Mode.Field;
					Push(frame.Spec.Target, start, inArray: false);
					break;
				case Mode.Field when frame.Spec.Type == ValueType.List:
					frame.Mode = Mode.Field;
					Push(frame.Spec.Target, start, inArray: !isObject);
					break;
				default:
					throw NotStreamable("an object or array where none belongs");
			}
		}

		private void Push(Expect expect, long start, bool inArray)
		{
			if (_depth == _frames.Length)
				throw NotStreamable("too deep");
			_frames[_depth++] = new Frame
			{
				Expect = expect,
				Kind = expect is Expect.Property or Expect.Assignment ? Kind.Unknown : KindOf(expect),
				Node = NoLink,
				Start = start,
				IsList = IsList(expect),
				InArray = inArray,
				EntriesStart = _entries.Count,
			};
			if (inArray)
				EnsureNode(ref Top);
		}

		private void OnEndArray()
		{
			ref var frame = ref Top;
			if (!frame.InArray)
				throw NotStreamable("an unexpected end of an array");
			var count = _entries.Count - frame.EntriesStart;
			var node = frame.Node;
			Links[node * 3] = _poolBuilder.Count;
			Links[node * 3 + 1] = count;
			Links[node * 3 + 2] = (int)ElementOf(frame.Expect);
			for (var i = frame.EntriesStart; i < _entries.Count; i++)
				_poolBuilder.Add(_entries[i]);
			_entries.RemoveRange(frame.EntriesStart, count);
			_closed[node] = true;

			frame.InArray = false;
			if (frame.Wrapped)
			{
				// A list as {"$id": ..., "$values": [...]}: only its end may follow.
				frame.ValuesDone = true;
				return;
			}
			_depth--;
			Deliver(node);
		}

		private void OnEndObject(long end)
		{
			ref var frame = ref Top;
			int value;
			if (frame.IsRef)
			{
				value = frame.RefNode;
			}
			else if (frame.IsList)
			{
				if (!frame.ValuesDone)
					throw NotStreamable("a list object without $values");
				value = frame.Node;
			}
			else
			{
				EnsureNode(ref frame);
				value = frame.Node;
				var length = end - frame.Start;
				Lengths[value] = (int)Math.Min(length, int.MaxValue);
				if (length > int.MaxValue && !IsStored(frame.Kind))
					throw NotStreamable("an element larger than 2 GB");
				if (frame.Kind is not (Kind.Relation or Kind.Dictionary))
					IdAbsent[value] = (frame.Seen & (1UL << (int)Field.Id)) == 0;
				// An element whose file leaves out its Identifier counts as one with an empty Identifier.
				if ((frame.Seen & (1UL << (int)Field.Identifier)) == 0)
					EmptyIdentifier[value] = true;
				if (frame.Scalars is { } scalars)
					Scalars[value] = scalars;
				if (frame.Kind == Kind.SuperEnumAssignment && Links[value * 3 + 2] >= 0)
					HasSuperEnumParents = true;
				_closed[value] = true;
			}

			_depth--;
			if (_depth == 0)
			{
				if (frame.IsRef)
					throw NotStreamable("the guideline is a $ref");
				Root = value;
				return;
			}
			Deliver(value);
		}

		/// <summary>Hands a finished value to the property or list it belongs to.</summary>
		private void Deliver(int value)
		{
			ref var parent = ref Top;
			if (parent.InArray)
			{
				if (value < 0)
					throw NotStreamable("a null entry in a list");
				if (!Fits(Kinds[value], ElementOf(parent.Expect)))
					throw NotStreamable("a list entry of another type");
				_entries.Add(value);
				return;
			}

			var spec = parent.Spec;
			parent.Mode = Mode.None;
			if (spec.Type == ValueType.List)
			{
				if (Kinds[value] != Kind.List || Links[value * 3 + 2] != (int)ElementOf(spec.Target) || !_closed[value])
					throw NotStreamable($"{spec.Field} is not a list of the declared type");
			}
			else if (!Fits(Kinds[value], spec.Target))
			{
				throw NotStreamable($"{spec.Field} is of another type");
			}
			Links[parent.Node * 3 + spec.Slot] = value;
		}

		/// <summary>
		/// Creates the element of an object once it is known not to be a $ref. A property or an
		/// assignment needs its $type before its first property; its $id may come first.
		/// </summary>
		private void EnsureNode(ref Frame frame, bool requireKind = true)
		{
			if (frame.Node < 0)
			{
				frame.Node = Allocate(frame.Kind, frame.Start);
				if (IsStored(frame.Kind))
					frame.Scalars = new Scalars();
				if (frame.IsList && !frame.InArray)
					frame.Wrapped = true;
			}
			if (requireKind && frame.Kind == Kind.Unknown)
				throw NotStreamable($"{frame.Expect} without $type");
		}

		private int Allocate(Kind kind, long start)
		{
			if (_count == Kinds.Length)
				Grow();
			var node = _count++;
			Kinds[node] = kind;
			Starts[node] = start;
			Links[node * 3] = AbsentLink;
			Links[node * 3 + 1] = AbsentLink;
			Links[node * 3 + 2] = AbsentLink;
			return node;
		}

		private void Grow()
		{
			var capacity = Kinds.Length + Kinds.Length / 2;
			Array.Resize(ref Kinds, capacity);
			Array.Resize(ref Starts, capacity);
			Array.Resize(ref Lengths, capacity);
			Array.Resize(ref Links, capacity * 3);
			IdAbsent.Length = capacity;
			EmptyIdentifier.Length = capacity;
			_closed.Length = capacity;
		}

		private void RegisterId(ref Frame frame, string id)
		{
			EnsureNode(ref frame, requireKind: false);
			frame.HasId = true;
			// Guideline.Model numbers its ids from 1; others, or far larger ones, go to the dictionary.
			if (TryNumeric(id, out var number) && number <= 4 * _count + 65536)
			{
				if (number >= _numericIds.Length)
					Array.Resize(ref _numericIds, Math.Max(number + 1, _numericIds.Length + _numericIds.Length / 2));
				if (_numericIds[number] != 0)
					throw NotStreamable($"$id {id} twice");
				_numericIds[number] = frame.Node + 1;
				return;
			}
			_otherIds ??= new Dictionary<string, int>(StringComparer.Ordinal);
			if ((TryNumeric(id, out number) && number < _numericIds.Length && _numericIds[number] != 0) || !_otherIds.TryAdd(id, frame.Node))
				throw NotStreamable($"$id {id} twice");
		}

		private int Resolve(string id)
		{
			var node = TryNumeric(id, out var number) && number < _numericIds.Length ? _numericIds[number] - 1 : -1;
			if (node < 0)
				node = _otherIds?.GetValueOrDefault(id, -1) ?? -1;
			if (node < 0)
				throw NotStreamable($"$ref {id} before its $id");
			return node;
		}

		/// <summary>A canonical decimal below 100 million: "7", not "07".</summary>
		private static bool TryNumeric(string id, out int number)
		{
			number = 0;
			if (id.Length is 0 or > 8 || (id.Length > 1 && id[0] == '0'))
				return false;
			foreach (var c in id)
			{
				if (c is < '0' or > '9')
					return false;
				number = number * 10 + (c - '0');
			}
			return true;
		}

		/// <summary>The property name the reader is on, unescaped.</summary>
		private ReadOnlySpan<char> NameOf(ref Utf8JsonReader reader, out bool escaped)
		{
			escaped = reader.ValueIsEscaped;
			if (_names.Length < reader.ValueSpan.Length)
				_names = new char[reader.ValueSpan.Length];
			return _names.AsSpan(0, reader.CopyString(_names));
		}
	}

	private enum Mode : byte { None, Field, Unknown, Mappings, MetaId, MetaRef, MetaType, MetaValues, DictionaryValue }

	/// <summary>An open JSON object or array.</summary>
	private struct Frame
	{
		public Expect Expect;
		public Kind Kind;
		public int Node;
		public long Start;
		public Mode Mode;
		public FieldSpec Spec;
		public bool IsList;
		public bool InArray;
		public bool Wrapped;
		public bool ValuesDone;
		public bool Regular;
		public bool HasId;
		public bool HasType;
		public bool IsRef;
		public int RefNode;
		public ulong Seen;
		public int SkipDepth;
		public bool Mappings;
		public int EntriesStart;
		public Scalars? Scalars;
		public HashSet<string>? Keys;
	}
}
