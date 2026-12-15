# Interfaces

## API

Swagger UI at `/swagger`, health at `/health`.

| Endpoint | Who | What |
|---|---|---|
| `GET /guidelines` | authenticated | All guidelines with owner, archive state and counts |
| `GET /guideline/{id}` | authenticated | One guideline |
| `GET /guideline/{id}/file` | authenticated | The stored file |
| `GET /guidelines/classifications` | authenticated | Identifiers of all published classifications, sorted |
| `POST /guideline` | admin | Upload (`multipart/form-data`: `file`, optional `owner`) |
| `POST /guideline/check` | admin | Check a file as an upload would; stores and publishes nothing |
| `POST /guideline/{id}/archive` | admin | Hand a package's guideline to the admin |
| `GET /guideline/{id}/removal` | admin | What deleting it takes out of the data model |
| `DELETE /guideline/{id}` | admin | Delete metadata and file |

**Admin** is the policy `Admin`: the token lists the role `Keycloak:AdminRole` (`admin`) in
`resource_access.<Keycloak:AdminClientId>` (`core-platform-config`), the rule the PlatformConfig
client applies as well; otherwise 403. Tokens must name the service's own client
(`KEYCLOAK_CLIENT_ID`, `core-guideline`) in `aud`.

**Replace.** A file with the `Identifier` of a stored guideline replaces it.

**Owner and archive.** Every guideline has an `owner`: the package id that brought it, or `admin`
(no or blank `owner` field; at most 200 characters). Only the owner replaces a guideline; otherwise
409 with the code `OwnerConflict` and the current owner. `archive` sets the owner to `admin` and
fills `archivedFrom` and `archivedAt`; the guideline stays stored and published. The PlatformConfig
Server archives the guidelines of a package when it is uninstalled. Uploading an archived
guideline again makes the uploader the owner and clears the archive fields.

**Check.** `POST /guideline/check` answers `GuidelineCheckDto`: `canPublish`, `issues` (codes in
`GuidelineIssueCodes`: `Unreadable`, `Structure`, `IdentifierNotGuid`,
`ClassificationWithoutIdentifier`, `DuplicateClassification`, `ClassificationTooLarge`,
`HeaderTooLarge`, `NulCharacter`, `IdentifierTooLong`, `ConflictingDefinition`, `OwnerConflict`),
`guidelineId`, `updates` (the guideline it replaces), the counts of the file, `added`, `changed`,
`removed` classifications against the published state (count and the first 50), the properties
changed classifications lose, and `classificationIdentifiers`. A refused upload answers 400 with
the same codes in `issues`.

**Removal preview.** `GET /guideline/{id}/removal` lists the published classifications no other
guideline publishes too (`removed`), the classification properties they hold, and those that stay
because another guideline has them (`kept`).

## Kafka

Topic `ekkodale.gaeco.core-guideline.public.guidelines`, compacted, one partition, tombstones kept
7 days; contract in `Gaeco.Guideline.Contracts` ([README](../../Packages/Contracts/README.md)).

| Key | `ce_type` | Sent when |
|---|---|---|
| `guideline/<id>` | `GuidelineUpserted` | anything of the guideline changed: the header with the next `Version` |
| `classification/<id>/<identifier>` | `ClassificationUpserted` | a classification is new or changed; it carries every classification property with its property and property-set definition |
| `classification/<id>/<identifier>` | `ClassificationDeleted` (tombstone) | the classification is gone from the file, or the guideline was deleted |
| `guideline/<id>` | `GuidelineDeleted` (tombstone) | the guideline was deleted |

Headers are CloudEvents 1.0 (`ce_source` = the client id). The broker lets the client write only
`ekkodale.gaeco.core-guideline.*` and use only consumer groups starting with `core-guideline.`.
How the topic is written: [Architecture](01-architecture.md#publication).

## Progress hub

SignalR hub `/hubs/progress` (anonymous; counts and guideline ids only), message `ProgressChanged`
with one entry for the source `guidelines`, at most every 500 ms and only on change, plus the
current state on connect: `pending`, `applied`, `subjectId`, `retrying`, `batchOpen` with
`batchEvents` while a transaction is open, `rereading` while the topic is read back. Outside
`Development` CORS allows no credentials, so clients connect with `withCredentials: false`.

## Packages

| Package | What |
|---|---|
| `Gaeco.Guideline.Contracts` | Topic, keys, events, JSON ([README](../../Packages/Contracts/README.md)) |
| `Gaeco.Guideline.Projection` | The topic as tables in a consumer's database ([README](../../Packages/Projection/README.md)) |
