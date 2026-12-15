# Development

## Running from the IDE

`dotnet run --project Server/Api` uses `appsettings.Development.json`: API on
`http://localhost:5008` (Swagger at `/swagger`), PostgreSQL on `localhost:5027` (start
`guideline-postgres` from the compose files), Kafka, Keycloak and S3 of the local gaeco stack.

## Tests

```bash
dotnet test Gaeco.Guideline.sln
```

The end-to-end and publication tests start PostgreSQL and Kafka with Testcontainers, so Docker must
be running.

## Database migrations

EF Core with PostgreSQL in `Server/Api/Infrastructure`; the API applies pending migrations on
start. From the repository root, with dotnet-ef 10.0.x:

```bash
dotnet dnx dotnet-ef@10.0.12 --yes -- migrations add AddSomething \
  --project ./Server/Api/Api.csproj --output-dir Infrastructure/Migrations
```
