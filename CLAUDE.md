# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Harrbor is a .NET 10 media orchestration service that coordinates transfers between a remote seedbox (running qBittorrent) and a local homelab (running Sonarr/Radarr). It solves the distributed state coordination problem of syncing torrents while maintaining seeding on the remote and avoiding re-download loops.

## Build and Run Commands

```bash
# Build
dotnet build src/Harrbor/Harrbor.csproj

# Run
dotnet run --project src/Harrbor/Harrbor.csproj

# Run tests
dotnet test src/Harrbor.Tests/Harrbor.Tests.csproj

# Run a single test
dotnet test src/Harrbor.Tests/Harrbor.Tests.csproj --filter "FullyQualifiedName~TestMethodName"

# Docker build
docker build -t harrbor .

# EF Core migrations (from src/Harrbor directory)
dotnet ef migrations add MigrationName
dotnet ef database update
```

## Architecture

### Core Workflow (OrchestrationWorker)

The service runs as a `BackgroundService` with a reconciliation loop for each configured job. Each cycle processes releases through nine sequential phases:

1. **Discover** - Query Sonarr/Radarr queue for new downloads, create `TrackedRelease` records
2. **Process Downloads** - Check qBittorrent for completed torrents, update status when progress=100%
3. **Process Transfers** - Start rclone transfers from seedbox into the hidden holding dir `{StagingPath}/.harrbor/{name}` (with parallelism limits and retry logic); they run in the background and the cycle doesn't wait
4. **Process Extractions** - Unpack zip/rar/7z archives in the holding dir (SharpCompress; detects old-style `.r00` and new-style `.partN.rar` volume sets)
5. **Process Conversions** - Start the job's `Converters` (e.g. `DoviP7ToP81`) over media files, in the background, one release at a time globally; failures don't block the release
6. **Publish** - Atomically move the release from the holding dir to `{StagingPath}/{name}`, so the *arr only sees finished files
7. **Process Imports** - Verify Sonarr/Radarr has imported from staging to final library
8. **Process Cleanup** - Delete files from staging after confirmed import
9. **Process Archival** - Change torrent category in qBittorrent to prevent re-processing

Transfers and conversions run through `TransferCoordinator` / `ConversionCoordinator` (`BackgroundWorkTracker`): the phase marks the release InProgress in its own context, detaches it, and the background task reloads it in a **new DI scope with its own `HarrborDbContext`**. Never share a DbContext between concurrent tasks. On shutdown the worker cancels and waits for them; InProgress rows are reset to Pending at startup.

The staged item is the torrent's top-level item (`TrackedRelease.RemoteItemPath`: root folder, or the file for a torrent without one), not qBittorrent's `content_path` (`RemotePath`), which is the file itself for a single-file torrent inside a root folder. Files are transferred with `rclone copyto`, directories with `rclone copy`. Use `TrackedRelease.GetWorkingItemPath()` / `GetFinalItemPath()` / `GetHoldingItemPath()` rather than building staging paths by hand.

### Key Abstractions

- **IMediaService** (`ISonarrClient`, `IRadarrClient`) - Abstraction over Sonarr/Radarr APIs for queue queries and import confirmation
- **IRemoteStorageService** - rclone-based SFTP transfers from seedbox
- **IArchiveExtractionService** - SharpCompress-based archive extraction in staging
- **IMediaConverter** - Pluggable lossless file rewrite (`Evaluate` / `ConvertAsync` / `Verify`); registered in `ConversionServiceCollectionExtensions`, resolved by name via `ConverterRegistry`. See `docs/wiki/Converters.md`
- **IConversionService** - Runs converters over a release: probe, convert to a hidden temp file, verify, atomic replace, re-probe between chained converters
- **IMediaProbeService** / `MediaProbeParser` - `ffprobe` JSON → typed `MediaProbe`
- **IProcessRunner** - Runs external processes and stdout→stdin pipelines without a shell; kills process trees on cancellation
- **IQBittorrentClient** - Wrapper around qBittorrent API for torrent state queries and category management
- **MediaServiceResolver** - Resolves the correct media service based on job's `ServiceType`

### Management API

REST API under `/api/v1` (`Api/`, one file per area in `Api/Endpoints/`), guarded by `ApiKeyMiddleware` (`X-Api-Key` = `Api:ApiKey`; no key configured means 503). User docs: `docs/wiki/API.md`.

- **JobControl** - Per-job lock, wake signal, persisted pause (`JobState`), last-cycle info. A cycle holds the job's lock; anything else that changes a release's status must take it too
- **ReleaseActionService** / `ReleaseRules` / `ReleaseStages` (`Services/ReleaseManagement/`) - What can be done to a release and when. `ReleaseStages` are EF-translatable expressions
- `BackgroundWorkTracker.TryCancel` stops one transfer/conversion; its `onCancelled` callback records it. A host shutdown is not a cancel
- Throw a `RequestException` subclass for 400/404/409/502; wrap external calls in `UpstreamException.WrapAsync`
- Seedbox stats come from qBittorrent (`GetServerStateAsync`), rclone (`GetDiskUsageAsync`) and the Swizzin panel (`ISwizzinClient`). `SeedboxQuotaService` caches the disk and traffic quotas for 24h
- Return DTOs, never entities or options. `/config` is an allow-list without secrets
- Phases must query through `ActiveReleases(jobName)`, which leaves out held releases
- Integration tests (`Harrbor.Tests/Api`) use `HarrborApiFactory`: the real host in a temp content root with FakeItEasy fakes for external services. Never point it at the project directory, whose `appsettings.local.json` has real services

### Data Model

`TrackedRelease` tracks each download through the pipeline with status enums for each phase:
- `DownloadStatus`, `TransferStatus`, `ExtractionStatus`, `ConversionStatus`, `ImportStatus`, `CleanupStatus`, `ArchivalStatus`
- `PublishedAtUtc` gates Import: a release is importable only once it has been published from the holding dir
- `RemoteItemPath` is null until the download completes; rows from before 0.0.9 are filled in at startup by `RemoteItemPathBackfill`
- `HeldAtUtc` takes a release out of every phase until it is cleared
- Error tracking: `ErrorCount`, `LastError`, `LastErrorAtUtc`
- Timestamps for each phase completion

### Configuration

Jobs are configured in `appsettings.json` under the `Jobs.Definitions` array. Each job specifies:
- `ServiceType` (Sonarr/Radarr)
- `RemotePath` / `StagingPath`
- `QBittorrentCategory` for filtering
- `TransferParallelism`, `MaxTransferRetries`, `TransferRetryDelay`
- `ExtractionEnabled` to unpack archives after transfer (default true)
- `Converters` list of converter names to run in order (default empty); shared settings, tool paths and `ScratchPath` (intermediates dir, e.g. on SSD) in the `Conversion` section
- `CompletedCategory` for archival

Use `appsettings.local.json` for local development overrides (not committed).

### CLI

`dotnet Harrbor.dll convert <path> --converter <Name> [--dry-run]` runs converters over a path without DB or jobs (library backfill). Handled at the top of `Program.cs` by `ConversionCli`.

## Key Packages

- `QBittorrent.Client` - qBittorrent WebUI API client
- `SharpCompress` - zip/rar/7z extraction (MIT licensed, pure .NET)
- `Microsoft.EntityFrameworkCore.Sqlite` - Persistent state storage
- `Microsoft.Extensions.Http.Resilience` - HTTP client retry/circuit breaker policies
- `Serilog` - Structured logging

## Health Checks

- `/health` - All checks
- `/health/ready` - Database + external services
- `/health/live` - Basic liveness (app running)
