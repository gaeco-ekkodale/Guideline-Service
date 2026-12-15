# core-guideline for developers

core-guideline stores the guidelines of gaeco (`.guideline` JSON files) and publishes their content
on a compacted Kafka topic, one message per classification, so consumers never load a guideline
file; they keep it as tables with `Gaeco.Guideline.Projection`. It has no UI; PlatformConfig and the
packages of apps upload through its API.

## Pages

1. [Architecture](01-architecture.md): parts, the publication, topic check and restores
2. [Interfaces](02-interfaces.md): REST API, the Kafka topic, progress hub, packages
3. [Data model](03-data-model.md): the guideline file, S3 and the tables
4. [Configuration](04-configuration.md): settings and `.env` variables
5. [Development](05-development.md): running from the IDE, tests, database migrations
6. [Memory](06-memory.md): streamed reading and runtime settings
