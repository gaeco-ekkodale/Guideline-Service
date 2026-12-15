# Guidelines

Stores the guidelines, the vocabulary of gaeco: classifications, their properties and property
sets. Every module reads them from the events the service publishes.

- **guideline-server**: the API, reached through Traefik at `GUIDELINE_SERVER_HOSTNAME`.
- **guideline-postgres**: PostgreSQL for the guideline metadata, the publishing state and the Kafka read positions.

The guideline files are kept in the S3 storage at `S3_ADDRESS`. There is no UI of its own: admins
upload guidelines on the data model page of PlatformConfig, apps through their package.

User guide and developer docs: `docs/` in the repository.
