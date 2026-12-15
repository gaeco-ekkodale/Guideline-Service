# Gaeco.Guideline.Contracts

The Kafka contract of core-guideline: every guideline is one header message plus one
self-contained message per classification, so a service can keep its own copy of the guidelines
without Guideline.Model and without a guideline file. The platform rules (headers, keys, JSON,
reading compacted topics, the catch-up rule) are in the gaeco event contract,
[`docs/developer/06-contract.md`](https://github.com/gaeco-ekkodale/core-event-router/blob/main/docs/developer/06-contract.md) in
the core-event-router repository; this page lists what is specific to the guideline topic.
`Gaeco.Guideline.Projection` keeps the guidelines in a PostgreSQL database with EF Core.

## Topics

| Topic | Key | `ce_type` upsert / tombstone |
|---|---|---|
| `ekkodale.gaeco.core-guideline.public.guidelines` (`GuidelineTopics.Guidelines`) | `guideline/<guidelineId>` | `GuidelineUpserted` / `GuidelineDeleted` |
| | `classification/<guidelineId>/<identifier>` | `ClassificationUpserted` / `ClassificationDeleted` |

- **Compacted, one partition** (`GuidelineTopics.Partitions`, `GuidelineTopics.Configs`):
  `cleanup.policy=compact`, `delete.retention.ms=604800000` (tombstones stay 7 days), `segment.ms`
  and `max.compaction.lag.ms` = 1 hour, so a rebuild reads little history.
- **One writer:** core-guideline, with the transactional id `core-guideline.guidelines`. It
  creates the topic and corrects its settings when it starts. One upload, replacement or deletion of
  a guideline is one Kafka transaction; there are no end markers.
- **Deletes.** Deleting a guideline writes a tombstone for its header and one for each of its
  classifications. A classification that leaves a guideline gets its tombstone. An upload with
  identical content sends nothing.
- **Republish.** If the topic is recreated or disagrees with the core-guideline database (e.g.
  after a restore), the service publishes its state again, in one transaction: an upsert per key that
  differs, a tombstone per key it no longer has.

## Keys

`GuidelineEventKeys.Guideline(guidelineId)` = `guideline/<guidelineId>` and
`GuidelineEventKeys.Classification(guidelineId, identifier)` = `classification/<guidelineId>/<identifier>`.
Each part is percent-encoded (`EncodePart`: every byte of its UTF-8 form except `A-Z a-z 0-9 - _ . ~`
becomes `%XX`), so an identifier never adds a `/`; the guideline id is a GUID in the `D` format
(lower-case, with hyphens). `TryParseGuideline(key, out guidelineId)` and
`TryParseClassification(key, out guidelineId, out identifier)` read them back, decoding each part;
they return false for any other key, also one whose guideline id is no GUID, and never throw.

## Headers

CloudEvents 1.0, Kafka binary content mode, UTF-8, on every message including tombstones
(`GuidelineEventHeaders.Create(eventType, source, time, tombstone)`): `ce_specversion=1.0`,
`ce_type`, `ce_id` (a new GUID per message), `ce_source=core-guideline`, `ce_time` (RFC 3339, UTC)
and `content-type: application/json`, which a tombstone does not have.

## Bodies

JSON as `GuidelineEventJson.Options` writes it: PascalCase, null properties left out, `false` and
`0` written, GUIDs as lower-case strings with hyphens, `Version` as a JSON integer. A body is at most
1 MiB (`GuidelineEventJson.MaxMessageBytes`); a guideline with a larger classification is not
published at all. "Required" means core-guideline always writes the field.

String values with a few known values carry the names Guideline.Model uses. A newer contract version
may add values; read an unknown one like an absent value (an unknown `StorageType` as text).

| Field | Known values |
|---|---|
| `Status` of every element and classification property | `ElementStatuses`: `Active`, `Inactive` |
| `PropertyContent.StorageType` | `StorageTypes`: `Boolean`, `Character`, `Integer`, `Real`, `String`, `Time`, `Date` |
| `PropertyContent.Kind` | `PropertyKinds`: `Simple`, `Enum`, `Tree`, `SuperEnum` |
| `PropertyAssignmentContent.Kind` | `AssignmentKinds`: `Simple`, `Enum`, `SuperEnum`, `Plain` |

### `GuidelineUpserted`

The header of a guideline, key `guideline/<guidelineId>`.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `GuidelineId` | string (GUID) | yes | The core-guideline id of the guideline; the same as in the key. |
| `Version` | integer | yes | 1 for the first publication, one more for every later publication in which anything of the guideline changed. |
| `Name` | string | yes | The display name of the guideline in gaeco. |
| `SchemaVersion` | string | no | The schema version of the uploaded guideline file. |
| `Guideline` | `GuidelineElement` | yes | The guideline's own metadata. |
| `Domain` | `GuidelineElement` | yes | The domain. Mapping documents address a guideline by `Domain.Identifier` and `Domain.Version`. |
| `ComplexData` | `GuidelineElement` | no | The complex data root, if the guideline has one. Its trees are not part of the guideline file and therefore not part of the events. |

### `GuidelineElement`

The metadata every guideline element has. `ClassificationContent`, `PropertyContent`,
`PropertySetContent` and `ComplexDataItemContent` have these fields too.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Id` | string | no | The element's id in the guideline file. |
| `Identifier` | string | no | The identifier; unique within its kind in a guideline for classifications, properties and property sets, so references between elements use it. Always written for a classification. |
| `Name` | string | no | The name. |
| `Description` | string | no | The description. |
| `Definition` | string | no | The definition, usually a URI. |
| `Status` | string | no | `Active` or `Inactive`. |
| `Version` | string | no | The element version. |

### `ClassificationUpserted`

One classification with all its classification properties, each with the full definition of its
property and property set, key `classification/<guidelineId>/<identifier>`. A reader replaces its copy
of the classification with it. A changed property or property-set definition is sent as a
`ClassificationUpserted` of every classification that uses it.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `GuidelineId` | string (GUID) | yes | The core-guideline id of the guideline; the same as in the key. |
| `Classification` | `ClassificationContent` | yes | The complete classification; its `Identifier` is the same as in the key. |

### `ClassificationContent`

The fields of `GuidelineElement`, and:

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Code` | string | no | The code, e.g. the IFC class name. |
| `Parent` | string | no | The identifier of the parent classification. |
| `Children` | array of string | no | The identifiers of the child classifications, in guideline order. |
| `ReferencedOnly` | boolean | yes | True when the guideline does not list the classification in its domain; it is only reachable as the parent or a child of a listed one. |
| `Properties` | array of `ClassificationPropertyContent` | no | The classification properties, in guideline order; absent when there are none. |

### `ClassificationPropertyContent`

A property as assigned to the classification.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Id` | string | no | The id in the guideline file, unique within the classification; super-enum parents reference it. |
| `Identifier` | string | no | The identifier; not necessarily unique within the classification. |
| `Definition` | string | no | Absent when it equals the `Definition` of `Property`; empty when the classification property explicitly has none. |
| `Status` | string | no | `Active` or `Inactive`. |
| `Version` | string | no | The version. |
| `IsRequired` | boolean | yes | Whether a value is required. |
| `IsReadonly` | boolean | yes | Whether the value is read-only. |
| `SortNumber` | integer | yes | The sort number. |
| `DefaultValue` | string | no | The default value. |
| `Reference` | string | no | The reference, usually a URI. |
| `PropertySet` | `PropertySetContent` | no | The property set the property is filed under. |
| `Property` | `PropertyContent` | no | The assigned property. Its `Identifier` is the key a value of this classification property is stored under (the key of `Values` in `NodeUpserted`); it can differ from `Identifier` when several classification properties share one property. |
| `Assignment` | `PropertyAssignmentContent` | no | How the property is assigned, with the restrictions of this classification. |

### `PropertyContent`

A property definition: the fields of `GuidelineElement`, and:

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Kind` | string | yes | `Simple`, `Enum`, `Tree` or `SuperEnum`. |
| `StorageType` | string | no | How a value is stored: `Boolean`, `Character`, `Integer`, `Real`, `String`, `Time` or `Date`. Values are strings on the wire whatever the type. |
| `UnitType` | string | no | The unit type. |
| `UnitAbbreviation` | string | no | The unit abbreviation. |
| `Code` | string | no | The code, e.g. the IFC property name. |
| `Min` | string | no | The lower bound of a simple property. |
| `MinIsInclusive` | boolean | yes | Whether `Min` is inclusive. |
| `Max` | string | no | The upper bound of a simple property. |
| `MaxIsInclusive` | boolean | yes | Whether `Max` is inclusive. |
| `Enums` | array of `EnumItemContent` | no | The allowed values of an enum property, in guideline order. |
| `Item` | `ComplexDataItemContent` | no | The complex data item of a tree or super-enum property. |
| `Level` | integer | yes | The level of a super-enum property. |
| `ReferencedOnly` | boolean | yes | True when the guideline does not list the property in its domain. |

### `PropertySetContent`

A property set: the fields of `GuidelineElement`, and `ReferencedOnly` (boolean, required): true when
the guideline does not list the property set in its domain.

### `EnumItemContent`

An allowed value of an enum property.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Id` | string | no | The id, referenced by `PropertyAssignmentContent.SelectedEnumId`. |
| `Name` | string | no | The name. |
| `Values` | object of string | no | The values by key, e.g. by language; a `null` entry is written and means "explicitly empty". |

### `ComplexDataItemContent`

A complex data item referenced by a tree or super-enum property: the fields of `GuidelineElement`,
and `Path` (string, optional): the path of the CSV file the item's tree comes from.

### `PropertyAssignmentContent`

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Id` | string | no | The id in the guideline file. |
| `Kind` | string | yes | `Simple`, `Enum`, `SuperEnum` or `Plain`. |
| `Min` | string | no | The lower bound of a simple assignment. |
| `MinIsInclusive` | boolean | yes | Whether `Min` is inclusive. |
| `Max` | string | no | The upper bound of a simple assignment. |
| `MaxIsInclusive` | boolean | yes | Whether `Max` is inclusive. |
| `SelectedEnumId` | string | no | The `Id` of the item of `Enums` that an enum assignment preselects. |
| `FreeTextEnabled` | boolean | yes | Whether an enum assignment also accepts free text. |
| `Parent` | `ClassificationPropertyReference` | no | The parent of a super-enum assignment. |

### `ClassificationPropertyReference`

A classification property in some classification of the same guideline.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `ClassificationIdentifier` | string | no | The identifier of the classification that holds it. |
| `ClassificationPropertyId` | string | no | The `Id` of the classification property. |

```json
{
  "GuidelineId": "0f8fad5b-d9cb-469f-a165-70867728950e",
  "Classification": {
    "Code": "IfcDoor", "ReferencedOnly": false,
    "Properties": [
      { "Id": "cp0", "Identifier": "Width", "Status": "Active", "IsRequired": false, "IsReadonly": false, "SortNumber": 0,
        "PropertySet": { "ReferencedOnly": false, "Identifier": "Pset_DoorCommon", "Name": "Pset_DoorCommon", "Status": "Active" },
        "Property": { "Kind": "Simple", "StorageType": "Real", "MinIsInclusive": false, "MaxIsInclusive": false, "Level": 0,
                      "ReferencedOnly": false, "Identifier": "Width", "Name": "Width", "Status": "Active" },
        "Assignment": { "Kind": "Simple", "MinIsInclusive": false, "MaxIsInclusive": false, "FreeTextEnabled": false } }
    ],
    "Identifier": "IfcDoor", "Name": "Door", "Status": "Active"
  }
}
```

### `GuidelineDeleted`, `ClassificationDeleted`

Tombstones: no body; the ids are the key.

## Reader rules

- Read with `isolation.level=read_committed`. Once you have caught up (partition EOF), you hold every
  publication you have seen in full.
- The type comes first: skip quietly a message whose value is not null and whose `ce_type` is neither
  `GuidelineUpserted` nor `ClassificationUpserted`, and a tombstone whose key is no key of this
  version. Both belong to a newer contract version.
- A null value is a tombstone, whatever its `ce_type`: delete the header or classification of the key.
- The key is the identity: a body without `GuidelineId` or classification `Identifier` takes them
  from the key; a body that names another key is skipped and logged as an error.
- After compaction there is no order between keys: a classification can come before its guideline's
  header. Store every message by its key and don't use foreign keys that assume an order.
- A `ClassificationUpserted` with `ReferencedOnly: true` is not projected; it removes the
  classification like a tombstone.
- Whether a deleted classification is still defined by another guideline, or a property still used,
  is a question across keys: answer it only once you have caught up.
- Ignore unknown headers and unknown body properties. Skip a message that cannot be decoded, and only
  that message.

## In .NET

| Type | Holds |
|---|---|
| `GuidelineTopics` | `Guidelines`, `Partitions`, `Configs` (read-only) |
| `GuidelineEventTypes` | `GuidelineUpserted`, `ClassificationUpserted`, `GuidelineDeleted`, `ClassificationDeleted`, `IsKnown(type)` |
| `GuidelineEventKeys` | `Guideline(id)`, `Classification(id, identifier)`, `TryParseGuideline`, `TryParseClassification`, `EncodePart`, `DecodePart` |
| `GuidelineEventHeaders` | the header names and values, `Create(type, source, time, tombstone = false)` |
| `GuidelineEventJson` | `Options`, `MaxMessageBytes`, `Serialize`, `SerializeToUtf8Bytes`, `Deserialize<T>`, `Read(key, type, value)` |
| `GuidelineEvent` | `GuidelineUpserted`, `ClassificationUpserted`, `GuidelineDeleted`, `ClassificationDeleted`; each has `Topic` and `ToKey()` |

`GuidelineEventJson.Read` applies the reader rules: it returns null for a message to skip quietly, and
throws `FormatException` (no key; an upsert whose key is no key of its type; a body that names another
key) or `JsonException` (no JSON of the type) for a malformed one.

```csharp
// message: a Confluent.Kafka Message<string, byte[]?>.
var type = message.Headers?.TryGetLastBytes(GuidelineEventHeaders.Type, out var t) == true ? Encoding.UTF8.GetString(t) : null;
switch (GuidelineEventJson.Read(message.Key, type, message.Value))   // throws for a malformed message
{
    case GuidelineUpserted header: /* replace the header */ break;
    case ClassificationUpserted upserted: /* replace the classification */ break;
    case GuidelineDeleted deleted: /* delete the header */ break;
    case ClassificationDeleted deleted: /* delete the classification */ break;
    case null: /* a newer contract version: skip */ break;
}

// Writing, as core-guideline does.
GuidelineEvent upserted = new ClassificationUpserted { GuidelineId = id, Classification = classification };
var headers = new Headers();
foreach (var (name, value) in GuidelineEventHeaders.Create(GuidelineEventTypes.ClassificationUpserted, "core-guideline", DateTimeOffset.UtcNow))
    headers.Add(name, Encoding.UTF8.GetBytes(value));
producer.Produce(upserted.Topic, new Message<string, byte[]?> { Key = upserted.ToKey(), Value = GuidelineEventJson.SerializeToUtf8Bytes(upserted), Headers = headers });
```
