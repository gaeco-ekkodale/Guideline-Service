# Data model

## The guideline file

JSON written by `Guideline.Model` (the Guideline Editor writes it): a `Domain` with
`Classifications`, `Properties` and `PropertySets` (with `$id`/`$ref`/`$values` wrappers) and
`ComplexData`. A file is refused if its major `SchemaVersion` is higher than 3, or if it is below 3
and still embeds `Mappings` (mappings are separate `.mapping` documents this service does not
handle). The file is stored unchanged under `{guidelineId}/{uploadId}.guideline`; every upload gets
a new key, and the previous file is removed after the new metadata is committed.

Elements without an id in the file get one derived from their place (`GuidelineIds`, `gaeco:...`),
so the same file gives the same events on every parse.

## Tables

PostgreSQL, database `GuidelineServiceDB`. The API applies pending migrations on start.

| Table | What |
|---|---|
| `guideline` | Metadata: name, file name, bucket, object key, etag, size, `classification_count`, `property_count`, `property_set_count`, `owner`, `archived_from`, `archived_at`, created/updated |
| `guideline_publication` | Per guideline: `header_hash`, `version`, `published_object_key` (the file version completely published) |
| `classification_publication` | Per classification: `hash` of its event, `property_identifiers` (for the check and the removal preview) |
| `topic_position` | `topic_id`, `next_offset`, `republish_due` |
