<div align="center">
  <img src="https://raw.githubusercontent.com/gaeco-ekkodale/.github/main/assets/gaeco_logo_horizontal_color.png" width="200" alt="gaeco logo">

  # core-guideline

  <em>Stores the gaeco guideline and serves the classifications and properties it defines.</em>

  [![License](https://img.shields.io/badge/license-fair--code-blue.svg)](LICENSE.md)
  [![Version](https://img.shields.io/github/v/release/gaeco-ekkodale/Guideline-Service)](../../releases)

  [gaeco-ekkodale Organization](https://github.com/gaeco-ekkodale) · [All Repos](https://github.com/orgs/gaeco-ekkodale/repositories)
</div>

---

gaeco (Graphs for Architecture, Engineering, Construction, Operations) is an event-driven microservice platform for BIM data management. It translates external building-industry standards (IFC, IBPDI, Brick Schema, ASHRAE 223 and others) into a shared, versioned classification and relationship model (Guideline + Ontology) and exposes consistent, graph-based building data (Instance) across use cases and departments — without forcing every consumer onto one rigid schema. Built for organizations managing building/portfolio data across disconnected departmental systems (construction, facilities management, leasing, accounting) that need automatic, reliable data propagation instead of manual, error-prone hand-offs.

> This project is licensed under the [Source Available](LICENSE.md). Source code is viewable and usable; commercial use is restricted.

---

## What it does

core-guideline stores the guidelines of gaeco: `.guideline` JSON files that define the
classifications, their properties and property sets. Where it defines what things are, the
[Ontology service](https://github.com/gaeco-ekkodale/Ontology-Service) defines how they may be
connected. The service publishes the content of every guideline on a Kafka topic, one message per
classification; other services keep it as tables with the package `Gaeco.Guideline.Projection`. It
has no UI: admins upload through [PlatformConfig](https://github.com/gaeco-ekkodale/PlatformConfig),
apps through their package.

## Running it

core-guideline is part of the gaeco platform core and runs with it; see the
[quickstart](https://github.com/gaeco-ekkodale/gaeco).

## Develop locally

Needs Docker, the .NET 10 SDK and the local gaeco stack (Keycloak, Kafka, S3).

```bash
cd _docker
cp .env.example .env
docker compose up -d --build     # docker-compose.yml + docker-compose.override.yml
```

The image restores the `Gaeco.*` and `Guideline.Model` packages with the build secret `nugetconfig`
(`_docker/nuget.config`): copy `_docker/nuget.config.example` to
`_docker/nuget.config` and add a GitHub token with `read:packages`.
`Guideline.Model` is not published on GitHub Packages yet, so the service cannot be built outside
ekkodale until it is. Ports on `127.0.0.1`: API `5008`
(Swagger at `/swagger`), PostgreSQL `5027`.

```bash
dotnet run --project Server/Api      # appsettings.Development.json, http://localhost:5008
dotnet test Gaeco.Guideline.sln      # Docker needed (Testcontainers)
```

| Folder | What |
|---|---|
| `Server/Api`, `Server/Api.Tests` | The service and its tests |
| `Packages/Contracts` | `Gaeco.Guideline.Contracts`: the Kafka contract ([README](Packages/Contracts/README.md)) |
| `Packages/Projection` | `Gaeco.Guideline.Projection`: the topic as tables for consumers ([README](Packages/Projection/README.md)) |
| `_docker` | Compose files, env schemas and the package manifest for the AppOrchestrator |

## Documentation

- [User docs](docs/user/): [what a guideline decides](docs/user/01-guidelines.md),
  [uploading, replacing and deleting](docs/user/02-uploading-and-replacing.md),
  [when something is missing](docs/user/03-troubleshooting.md)
- [Developer docs](docs/developer/): [architecture](docs/developer/01-architecture.md),
  [interfaces](docs/developer/02-interfaces.md), [data model](docs/developer/03-data-model.md),
  [configuration](docs/developer/04-configuration.md), [development](docs/developer/05-development.md),
  [memory](docs/developer/06-memory.md)

## License

[Source Available](LICENSE.md)
