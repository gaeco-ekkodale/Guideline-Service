# Gaeco.Guideline.Projection

Keeps a projection of the gaeco guidelines (package `Gaeco.Guideline.Contracts`, topic
`ekkodale.gaeco.core-guideline.public.guidelines`) in the consuming service's own PostgreSQL database:
guideline headers, classifications, classification properties, properties and property sets. It
follows the reading rules of the gaeco event contract
([`docs/developer/06-contract.md`](https://github.com/gaeco-ekkodale/core-event-router/blob/main/docs/developer/06-contract.md)
in the core-event-router repository); nothing in it is needed to read the topic with any other Kafka client
(see the `Gaeco.Guideline.Contracts` README).

## Installation

The package is published to GitHub Packages (gaeco-ekkodale,
`https://nuget.pkg.github.com/gaeco-ekkodale/index.json`, source mapping `Gaeco.*`); restoring needs a
GitHub token with `read:packages`. Credentials never go into a committed `nuget.config`. It targets .NET 10, EF Core 10
and PostgreSQL (`Npgsql.EntityFrameworkCore.PostgreSQL`) and brings `Gaeco.Guideline.Contracts` along.

```xml
<PackageReference Include="Gaeco.Guideline.Projection" Version="..." />
```

## Setup

```csharp
builder.Services.AddDbContext<MyDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddGuidelineProjection<MyDbContext>(o =>
{
    o.ConsumerGroup = "app-my-service.guideline";            // also the Kafka client id
    o.BootstrapServers = builder.Configuration["KAFKA_ADDRESS"];
    o.ConfigureKafka = config => { /* SASL/OAUTHBEARER login, see the contract */ };
});
builder.Services.AddGuidelineProjectionHandler<MyHandler>();   // optional, any number

// MyDbContext.OnModelCreating
modelBuilder.ApplyGuidelineProjection(tablePrefix: "guideline_", schema: null);
```

Then add a migration. `ConsumerGroup` and `BootstrapServers` are required. One projection per
service, and **one running reader per database**: a second reader on the same database fails each
batch it tries to save and restarts (see the checkpoint below), so it never applies anything twice.

## Tables

Names are snake_case; the prefix is lowercase letters, digits and `_`, ending with `_`. Constraints
and indexes have EF's default names. There are no foreign keys: after compaction a classification
can arrive before its guideline's header. Guideline ids are `uuid`; identifiers use the collation
`"C"` (compared byte by byte, like their indexes); lists and nested objects are `jsonb`.

| Table | Key | Columns |
|---|---|---|
| `{prefix}guideline` | `guideline_id` (`uuid`) | the header (`ProjectedGuideline`): `name`, `schema_version`, `guideline_*` and `domain_*` (the two elements of the event, flattened), `complex_data` (`jsonb`), `publication_version`, `updated_at` (when the content last changed), `content_hash` and `generation` (no properties) |
| `{prefix}classification` | `guideline_id`, `identifier` | `ProjectedClassification`: the element columns, `parent`, `children` (`jsonb`), `property_count` (distinct properties), `updated_at`, `content_hash` and `generation` (no properties) |
| `{prefix}classification_property` | `guideline_id`, `classification_identifier`, `position` | `ProjectedClassificationProperty`: one row per entry of the classification, in its order; `property_identifier` and `property_set_identifier` reference the definitions; `unkeyed_property(_set)` (`jsonb`) only for a property or set without identifier; the assignment flattened into `assignment_*` |
| `{prefix}property` | `guideline_id`, `identifier` | `ProjectedProperty`: once per guideline, the last copy written; `enums` and `item` are `jsonb` |
| `{prefix}property_set` | `guideline_id`, `identifier` | `ProjectedPropertySet`: once per guideline, the last copy written |
| `{prefix}checkpoint` | `topic` (`COLLATE "C"`), `partition` | `next_offset`, `topic_id`, `generation`, `rebuilding`, `consumer_group` (information), `updated_at` |
| `{prefix}property_references`, `{prefix}property_set_references` | as their tables | `count`: the classification properties of the guideline that reference the definition |
| `{prefix}guideline_rebuild`, `{prefix}classification_rebuild` | as their tables | the state before a running rebuild, empty otherwise |

The only index besides the keys is `{prefix}classification (identifier)`; a service that looks up
classification properties by property identifier adds its own. A property or property set exists as
long as a classification property of its guideline references it; the `*_references` tables count
these references.

The events embed a property and a property set in every classification property that uses it; the
projection stores each definition once per guideline, and the last copy written wins. That is correct
because core-guideline sends every classification that uses a changed definition again, in the
same transaction: once caught up, all copies agree. A migration that rewrites a table should end with
`ANALYZE` of it.

## How it reads

- `isolation.level=read_committed`, `auto.offset.reset=error`, `enable.partition.eof=true`,
  `enable.auto.offset.store=false`, `fetch.queue.backoff.ms=0`, `fetch.wait.max.ms=5000`,
  `client.id` = the consumer group.
  These settings are applied after `ConfigureKafka`, so the service cannot change them; it adds the
  login and, if it must, other settings such as the fetch sizes.
  The reader assigns partition 0 itself; there is no group rebalance. librdkafka's log and errors go
  to `ILogger`, as the state of the connection rather than each event: one warning when the reader's
  clients lose every broker (`Local_AllBrokersDown`) and one information when the broker answers
  again (a message, the end of a partition or an admin request). librdkafka reconnects by itself; its
  failed attempts (`Local_Transport`, `Local_Resolve`, `Local_TimedOut`, log facilities `FAIL`,
  `ERROR`, `OIDC`) are logged at `Debug`. Fatal errors are always logged, login and ACL errors at
  `Error` and other errors at `Warning`, each once until its message changes or the broker is reached
  again.
- **Position.** The next offset, the Kafka topic id and the rebuild generation are stored in
  `{prefix}checkpoint`, in the same transaction as the data. Each save is conditional on the
  checkpoint as the reader last saw it (position, generation, rebuild mark); if another reader changed
  it, the transaction rolls back and the reader starts over. After saving, the reader stores the
  offset in the client, which commits it to the consumer group for monitoring only.
- **Batches.** Up to 2000 messages or 16 MB of what is fetched already, one transaction per batch.
  Per key the last message of the batch counts. Writes are set-based (`unnest`, `INSERT … ON
  CONFLICT … DO UPDATE … WHERE content_hash IS DISTINCT FROM`, `RETURNING`) through the DbContext, so
  its logging, command timeout and interceptors apply; a statement writes at most 5000 classification
  properties.

| Message | Projection |
|---|---|
| `GuidelineUpserted` | Upsert the header. Unchanged content only takes the current generation and is no change. |
| `ClassificationUpserted` | Replace the classification and its classification properties; upsert the property and property-set definitions it embeds. Unchanged content only takes the current generation and is no change. |
| `ClassificationUpserted` with `ReferencedOnly` | **Not projected**: removes the classification like a tombstone (reason `ReferencedOnly`). The projection holds only the classifications a guideline lists in its domain. |
| Tombstone of `classification/…` | Delete the classification. |
| Tombstone of `guideline/…` | Delete the header; the classifications have tombstones of their own. |

  The classification properties a batch deletes and inserts change the reference counts of their
  definitions; a definition that no classification property of the guideline references any more is
  deleted.
- **Unchanged content.** The header and classification rows store `content_hash`, the SHA-256 of
  their projected content as JSON: the header as the projection returns it, the classification with
  its classification properties and the property and property-set definitions it embeds, as
  `IGuidelineCatalog.FindClassificationAsync` returns it. An upsert with the stored hash is no change,
  however its body is written: the order of its properties and properties the reader does not project
  make no difference. The end of a rebuild compares the same hashes.
- **Decoding.** `GuidelineEventJson.Read(key, ce_type, value)` of the contract package. The key is
  the identity: a body without a guideline id or classification identifier takes it from the key, a
  body of another key is skipped. A message that cannot be decoded (no key, an upsert whose key is no
  key of its type, no JSON, no classification) is logged as an error and skipped. The type comes
  before the key: a message of a newer contract version (an unknown `ce_type`, or a tombstone whose key
  is no key of this version) is skipped with a debug log, whatever its key. Both log
  `Skipping {TopicPartitionOffset} ({EventType}, key {Key}): {Reason}`.
- **Batch log.** Every applied batch is logged at `Information`: its messages and milliseconds,
  split into decoding, writing, handlers and commit, and per topic the messages, tombstones and
  write time.
- **Rebuild.** A topic without a stored position, with another topic id, with a position outside the
  partition, or with unread messages older than its `delete.retention.ms` (`offsetsForTimes`; compaction
  may have removed tombstones among them) is read again from its start under a new generation. The guidelines stay readable
  meanwhile and no handler runs. At the end of the committed data, the classifications and headers
  the rebuild did not write are deleted, 1000 per transaction (keyset paging), and the handlers get
  the net change of every header and classification against the state before the rebuild. An
  interrupted rebuild resumes at its stored position, unless its unread messages are older than
  `delete.retention.ms`; then it starts over. The state before it is kept in the rebuild tables and
  survives a crash.
- **Empty topic.** A rebuild that reaches the end without having read a message (aborted
  transactions read nothing; tombstones, unknown and malformed messages count) never deletes
  guidelines: it keeps them while there are any, with `Rebuilding` true and `CaughtUp` false, and
  waits for messages, e.g. after Kafka lost its data, until core-guideline republishes. A topic
  that does not exist counts the same way; the reader looks for it again after 1, 2, 4 … up to 60 s.
- **Broker requests.** The reader asks the broker only when it assigns a topic: on start, on restart
  and when a missing topic appears. The watermarks and `offsetsForTimes` come from the consumer; the
  topic id (`DescribeTopics`) and `delete.retention.ms` (`DescribeConfigs`) from an admin client on
  the consumer's connection and login (`DependentAdminClientBuilder`), with no settings of its own.
  On that connection a request waits behind a fetch the broker holds, up to `fetch.wait.max.ms`. An
  idle reader keeps one fetch open, which the broker answers as soon as data arrives, or empty after
  `fetch.wait.max.ms`. A topic is at its end once the reader has consumed up to the high watermark of
  the last fetch answer (with an open transaction, at the end event).
- **Topic id.** The reader compares the topic id with the stored one when it assigns the topic, and
  only then; never on a timer. A topic recreated empty or shorter than the read position fails the
  next fetch (offset out of range); a deleted topic reaches the client's error handler after
  `topic.metadata.propagation.max.ms` (30 s, `UnknownTopicOrPart` or `Local_UnknownPartition`). Both
  restart the reader, which compares the topic id again.
- **Restart.** A read position outside the partition, or a topic deleted or recreated, restarts the
  reader, which then decides as on start. Any other failure, i.e. a database error or a handler that
  throws, restarts it after 1, 2, 4 … up to 60 s; `LastError` shows it.

## Hooks

`IGuidelineProjectionHandler` (scoped) has `OnBatchAppliedAsync(GuidelineChanges, CancellationToken)`:

| List | Holds |
|---|---|
| `UpsertedGuidelines` | `GuidelineUpsertedChange`: a header created or changed, with `IsNew`, `PreviousName`, `Version` and the header as an event. |
| `DeletedGuidelines` | `GuidelineDeletedChange`: deleted by a tombstone, or not found by a rebuild. |
| `UpsertedClassifications` | `ClassificationUpsertedChange`: created or replaced, with `IsNew`, the content, and the property identifiers it no longer uses (`RemovedPropertyIdentifiers`). |
| `DeletedClassifications` | `ClassificationDeletedChange`: deleted by a tombstone, upserted as referenced-only, or not found by a rebuild (`Reason`), with the property identifiers it used (`RemovedPropertyIdentifiers`). |

- One call per applied batch, with each list in message order; a batch that changes nothing raises
  no call. The end of a rebuild reports net changes in id order, up to 1000 per call (fewer when the
  classifications are large).
- The changes are kept per kind, so the order between the lists is not kept: a batch that deletes a
  header and upserts a classification reports both, but not which came first. Each key appears in one
  list at most, with its last message of the batch.
- **A batch may hold part of a publication.** A poll can cut a Kafka transaction, e.g. the republish
  of a restored core-guideline that deletes a classification in one guideline and adds it in
  another. The changes are facts about their own keys. A question across keys (does another
  guideline still define the classification identifier, does any classification still use a
  property) is answered only in `OnCaughtUpAsync`, against the projection, and so is anything
  destructive that follows from it, e.g. deleting access rights or instances.
- The call runs after the batch is saved, in its scope and transaction: queries through the injected
  DbContext see the projection as the batch leaves it, and what the handler changes through it is
  saved after the last handler and commits with the batch and its position, or not at all.
- A handler that throws rolls the batch back and the reader restarts; side effects outside the
  database must be idempotent.
- `OnCaughtUpAsync(topic, CancellationToken)` (optional) is called each time the reader reaches the end
  of the topic, also after a start and at the end of a rebuild. A publication is one Kafka transaction
  and becomes readable as a whole, but is applied in several batches; at the end the projection holds
  every publication in full. The call runs before `CaughtUp` turns true, in a transaction of its own;
  what the handler changes through the DbContext is saved after the last handler. It comes more than
  once for the same state, and a handler that throws restarts the reader, which calls again.
- An exception thrown by a hook rolls back the batch; Npgsql classes some exceptions (for example a
  `TimeoutException`) as transient, so it reaches the caller wrapped in an `InvalidOperationException`
  — use `GetBaseException()` to see it. With `EnableRetryOnFailure` the whole batch, hooks included,
  is retried.

```csharp
builder.Services.AddGuidelineProjectionHandler<OrphanedRightsCleanup>();

public sealed class OrphanedRightsCleanup(MyDbContext db, IGuidelineQueries guidelines) : IGuidelineProjectionHandler
{
    public Task OnBatchAppliedAsync(GuidelineChanges changes, CancellationToken cancellationToken) => Task.CompletedTask;

    // Across keys, so only once caught up: a batch may hold half of a publication.
    public async Task OnCaughtUpAsync(string topic, CancellationToken cancellationToken) =>
        await db.Rights
            .Where(r => !guidelines.Classifications.Any(c => c.Identifier == r.ClassificationIdentifier))
            .ExecuteDeleteAsync(cancellationToken);
}
```

## Queries

- `IGuidelineCatalog` (scoped) returns records and contract types: `GetGuidelinesAsync`,
  `FindGuidelineAsync`, `GetClassificationsAsync` (a classification without its header has an empty
  guideline name), `FindClassificationAsync` (rebuilt as the event carried it),
  `GetPropertiesAsync`, `IsClassificationDefinedAsync`. Lists are ordered in SQL, ordinally. The
  identifier-only overloads read from the guideline with the smallest id.
- `IGuidelineQueries` (scoped): `Guidelines`, `Classifications`, `ClassificationProperties`,
  `Properties` and `PropertySets` as untracked `IQueryable`s of the same DbContext, so they join with
  the service's own tables in one SQL query. Only the package writes the tables.

```csharp
// The service's rights with the name of their classification and guideline; Right.GuidelineId is a Guid (uuid).
var rights = await (
    from right in db.Rights
    join c in guidelines.Classifications on new { right.GuidelineId, Identifier = right.ClassificationIdentifier }
        equals new { c.GuidelineId, c.Identifier }
    join g in guidelines.Guidelines on c.GuidelineId equals g.GuidelineId
    select new { right.Id, Classification = c.Name, Guideline = g.Name }).ToListAsync(cancellationToken);

// Rights on a property the classification no longer has.
var stale = await db.Rights
    .Where(r => !guidelines.ClassificationProperties.Any(p =>
        p.GuidelineId == r.GuidelineId && p.ClassificationIdentifier == r.ClassificationIdentifier && p.PropertyIdentifier == r.PropertyIdentifier))
    .ToListAsync(cancellationToken);
```

A service that looks up rows by other columns adds its own index after `ApplyGuidelineProjection`.
EF's default index names on these tables can exceed PostgreSQL's 63 characters (EF then truncates
them), so give such an index a short name:

```csharp
// MyDbContext.OnModelCreating, after modelBuilder.ApplyGuidelineProjection(tablePrefix: "guideline_")
modelBuilder.Entity<ProjectedClassificationProperty>()
    .HasIndex(x => new { x.GuidelineId, x.PropertyIdentifier })
    .HasDatabaseName("IX_guideline_cp_guideline_property");
```

The `jsonb` columns map to strings in EF; query their content in SQL:

```sql
-- Enum properties with an allowed value named "Red".
SELECT guideline_id, identifier FROM guideline_property WHERE enums @> '[{"Name": "Red"}]';
-- Classifications with a given child.
SELECT guideline_id, identifier FROM guideline_classification WHERE children ? 'IfcWallStandardCase';
```

For tests, `Gaeco.Guideline.Projection.Testing.IGuidelineProjector` (scoped) applies an event without
Kafka, handlers included: `ApplyAsync(new ClassificationUpserted { GuidelineId = guidelineId, … })`,
`ApplyAsync(new ClassificationDeleted { … })`, with `guidelineId` a `Guid`; an event without a guideline id
(`Guid.Empty`) throws a `FormatException`.
The tests register it with `services.AddGuidelineProjector<TDbContext>()` after
`AddGuidelineProjection`; a service does not. For tests only; not while the reader runs.

## Progress

`IGuidelineProjectionProgress.Current` (singleton): `Topics` (per topic `Position`, `Pending`,
`Rebuilding`, `CaughtUp`) and over all topics `CaughtUp`, `Rebuilding`, `Pending` and `LastError`.

- `Position` is the read position saved with the data; `Pending` the client's cached high watermark
  minus it, 0 when caught up.
- `CaughtUp` is true only while the saved position is the end of the committed data (partition EOF
  under `read_committed`): at the end the reader saves the end offset, past the commit marker. It is
  false from the moment the reader has read past that end until it saved the batch. The
  core-guideline writes one upload or deletion per transaction, so every publication seen is then
  complete. Check it before acting on the absence of a guideline or classification.
- `LastError` is the error that last restarted the reader, null again once it saves.

`Changed` is raised after `Current` changed, on the reader's thread; a handler returns at once. One
that throws is logged; the other handlers and the reader go on. A service that sends the progress to
its clients wakes its sender there and sends at most every 500 ms, rather than comparing `Current` on
a timer:

```csharp
progress.Changed += (_, _) => signal.Writer.TryWrite(true); // a Channel<bool> of capacity 1, DropWrite
```

## Memory

The reader holds one batch (at most 2000 messages or 16 MB) and the client's fetch queue (16 MB).
Writes go in statements of at most 5000 classification properties. The end of a rebuild works in
blocks of 1000 rows in the database and loads the content of changed classifications for about 20,000
classification properties per handler call; nothing grows with the size of the guidelines in memory.

## Limitations

- PostgreSQL only.
- One running reader per database; more readers on one database only take turns.
- Partition 0 only; the topic has one partition by contract.
- A rebuild reads every message the topic still holds, compacted or not, so it takes longer than the
  number of classifications suggests.
- ComplexData trees are not part of the events and therefore not projected.
- `jsonb` keeps arrays in order but not the order of keys within an object, e.g. of an enum item's
  `Values`.
