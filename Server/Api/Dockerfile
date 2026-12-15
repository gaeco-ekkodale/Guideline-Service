# Build context: the repository root, so that Directory.Packages.props (central package
# management) and global.json are available, e.g. `docker build -f Server/Api/Dockerfile .`
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:80
# Memory: in the image, so they apply however it is started (see
# docs/developer/06-memory.md). Workstation GC without the background GC thread, compacting more eagerly,
# event bodies up to 1.1 MB outside the large object heap, at most 1 GiB
# of heap (a guideline only Guideline.Model reads takes about 700 MB for IFC), no tiered PGO
# instrumentation, and two glibc malloc arenas for the native threads (librdkafka, runtime).
ENV DOTNET_gcServer=0 \
    DOTNET_gcConcurrent=0 \
    DOTNET_GCConserveMemory=5 \
    DOTNET_GCLOHThreshold=0x120000 \
    DOTNET_GCHeapHardLimit=0x40000000 \
    DOTNET_TieredPGO=0 \
    MALLOC_ARENA_MAX=2
EXPOSE 80

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["global.json", "Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["Server/Api/Api.csproj", "Server/Api/"]
COPY ["Packages/Contracts/Contracts.csproj", "Packages/Contracts/"]

RUN --mount=type=secret,id=nugetconfig \
    dotnet restore "Server/Api/Api.csproj" --configfile /run/secrets/nugetconfig

COPY Server/ Server/
COPY Packages/ Packages/

WORKDIR "/src/Server/Api"
RUN dotnet build "Api.csproj" -c Release --no-restore -o /app/build

FROM build AS publish
RUN dotnet publish "Api.csproj" -c Release --no-restore -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Gaeco.Guideline.Api.dll"]
