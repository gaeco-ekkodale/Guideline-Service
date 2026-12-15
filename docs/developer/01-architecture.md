# Architecture

core-guideline stores the guidelines of gaeco (`.guideline` JSON files) and publishes their content
on a compacted Kafka topic, one message per classification, so consumers never load a guideline
file. The file lives in the S3 object storage, metadata and publication state in PostgreSQL. The
service has no UI; PlatformConfig and the packages of apps upload through its API.

Where it defines what things are, the
[Ontology service](https://github.com/gaeco-ekkodale/Ontology-Service) defines how they may be
connected.

## Parts

| Path | What |
|---|---|
| `Server/Api/Endpoints/Guidelines/` | The REST endpoints (FastEndpoints) |
| `Server/Api/Services/GuidelineAppService.cs` | Upload, check, archive, delete, removal preview |
| `Server/Api/Services/Publishing/` | Streamed reading (`StreamedGuideline`, `GuidelineFileReader`), event building, the publication (`GuidelinePublicationHostedService`, `GuidelinePublisher`, `GuidelineTopicReconciler`) |
| `Server/Api/Messaging/` | Transactional producer, topic admin, topic reader |
| `Server/Api/Infrastructure/` | EF Core `GuidelineDbContext` and migrations |
| `Packages/Contracts` | `Gaeco.Guideline.Contracts`: topic, keys, events, JSON ([README](../../Packages/Contracts/README.md)) |
| `Packages/Projection` | `Gaeco.Guideline.Projection`: the topic as tables in a consumer's database ([README](../../Packages/Projection/README.md)) |

## Publication

The topic and its events are in [Interfaces](02-interfaces.md#kafka).

**Only changes go out.** The publication state is the hash of every key's body on the topic
(`guideline_publication`, `classification_publication`). A new upload sends the next header
version, the new or changed classifications and a tombstone for every classification that is
gone; identical content sends nothing. A changed property definition changes every classification
that uses it.

**Transactions.** One upload or deletion is one Kafka transaction of the transactional producer
(`transactional.id` `core-guideline.guidelines`, `acks=all`, zstd). Readers with `read_committed`
see it whole or not at all; there are no end markers. An IFC 4.3 guideline (about 2,000 messages)
commits in a few seconds.

**Publication.** The upload request reads and validates the file, stores it, commits the metadata
and hands the read guideline to `GuidelinePublicationHostedService`. That publishes in the
background right after an upload or delete and every 30 s for anything behind (broker outage,
restart), one guideline at a time under a PostgreSQL advisory lock. Without a hand-over it reads the
file from S3 and runs the same check first. Hashes are recorded once the transaction is committed;
a failed guideline is retried after 30 s, doubling up to 10 min. Retriable commit errors are
retried; a fatal error disposes the producer and the next cycle checks the topic.

**Topic check and restores.** `topic_position` records the topic id and its end after the last
commit. It is compared with the topic at start, after a failed cycle and while nothing is recorded;
during a send every acknowledged offset must be the next one. When they disagree (topic recreated,
lost messages, restored database), `GuidelineTopicReconciler` reads the committed messages back
(keys and hashes only) and every guideline is published again from its file in one transaction
(`GuidelinePublisher.RepublishAsync`, `topic_position.republish_due` until committed): upserts for
what the topic lacks or has differently, tombstones for what is gone. So:

- **This service's database** restored: the topic gets the older state again and tombstones for
  guidelines created after the backup. Restore the S3 bucket of the same moment; a guideline whose
  file is missing is left out and fails with backoff.
- **Kafka or the topic** restored: the republish fills it.
- **A consumer's database** restored: `Gaeco.Guideline.Projection` reads on from its older
  checkpoint, or rebuilds by mark and sweep when the topic id changed or its position is outside
  the partition.
