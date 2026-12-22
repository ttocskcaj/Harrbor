# Management API

Harrbor has a REST API for monitoring releases, recovering from failures, and running its features by hand.

## Setup

Set a key in `appsettings.json`, or as the environment variable `Api__ApiKey`:

```json
{ "Api": { "ApiKey": "<your key>" } }
```

Send it with every request in the `X-Api-Key` header. `openssl rand -hex 32` makes a good key.

- Without a configured key, the API answers `503` and the rest of Harrbor works normally.
- **The key allows everything**, including deleting torrents and rewriting media files. The API speaks plain HTTP, so put it behind a reverse proxy with TLS if it leaves a network you trust.
- The `/health`, `/health/ready` and `/health/live` probes need no key.

The examples below assume:

```bash
harrbor() { curl -s -H "X-Api-Key: $HARRBOR_KEY" -H "Content-Type: application/json" "http://localhost:8080/api/v1$1" "${@:2}"; }
```

## Recipes

**What's wrong right now?**

```bash
harrbor /status
harrbor "/releases?failed=true"
harrbor /health              # checks every dependency
```

**One release is stuck.** Look at `lastError` and `allowedActions`, then retry:

```bash
harrbor /releases/42
harrbor /releases/42/retry -X POST
```

**An outage failed many releases.** Retry all of them, or only some:

```bash
harrbor /releases/retry-failed -X POST -d '{}'
harrbor /releases/retry-failed -X POST -d '{"job": "tv-shows", "stage": "transfer"}'
```

**The staged files are bad.** Delete them and transfer everything again. This is refused if the source is gone from the seedbox:

```bash
harrbor /releases/42/restart -X POST -d '{"from": "transfer"}'
```

**Sonarr/Radarr doesn't import.** Ask it to import again. If the release had already failed because the download left the queue, retry it once the import is done:

```bash
harrbor /releases/42/trigger-import -X POST
harrbor /releases/42/retry -X POST
```

**You imported it by hand.** Tell Harrbor, which then **deletes the staged files** and archives the torrent:

```bash
harrbor /releases/42/complete -X POST -d '{"phase": "import"}'
```

**Harrbor should leave a release alone.** Put it on hold. Deleting it isn't enough while it is in the Sonarr/Radarr queue: it would be discovered again and start over.

```bash
harrbor /releases/42/hold -X POST
```

**Maintenance.** A paused job stays paused across restarts:

```bash
harrbor /jobs/tv-shows/pause -X POST
harrbor /jobs/tv-shows/resume -X POST
```

**"destination already exists".** Something is already at the release's path in staging. Harrbor won't delete what it didn't publish: remove it yourself and the release is published on the next cycle.

## Endpoints

All paths start with `/api/v1`. The OpenAPI document is at `/api/openapi/v1.json` and needs the key too.

### System

| Endpoint | Description |
|---|---|
| `GET /status` | Version, uptime, jobs, running work, releases per stage |
| `GET /health` | Checks the database, qBittorrent, Sonarr, Radarr, rclone and converter tools. Always `200`; read `status` |
| `GET /config` | The configuration in use, without credentials |
| `GET /activity` | Running transfers, with progress, speed and ETA, and running conversions |

### Jobs

| Endpoint | Description |
|---|---|
| `GET /jobs`, `GET /jobs/{name}` | Definition, paused state, current phase, last cycle and its error |
| `POST /jobs/{name}/run` | Run a cycle now |
| `POST /jobs/{name}/pause`, `/resume` | Stop and restart cycles. Running work finishes |
| `GET /jobs/{name}/queue` | The Sonarr/Radarr queue, with the `releaseId` of tracked downloads |
| `GET /jobs/{name}/torrents` | Torrents in the job's category |

### Releases

| Endpoint | Description |
|---|---|
| `GET /releases` | Filters: `job`, `stage`, `failed`, `held`, `search`. Order: `sort` (`createdAt`, `lastErrorAt`, `name`), `descending` (default `true`). Pages: `page`, `pageSize` (up to 200) |
| `GET /releases/{id}` | Everything about a release |
| `DELETE /releases/{id}?deleteFiles=false` | Stop tracking it, optionally deleting its staged files. Never touches the torrent |
| `POST /releases/{id}/retry` | Retry whatever failed, with a fresh set of attempts |
| `POST /releases/{id}/restart` | `{"from": "download" \| "transfer" \| "extraction" \| "conversion"}` |
| `POST /releases/{id}/complete` | `{"phase": "extraction" \| "conversion" \| "import" \| "cleanup" \| "archival"}`. Only the current stage |
| `POST /releases/{id}/cancel` | Stop its running transfer or conversion |
| `POST /releases/{id}/hold`, `/unhold` | Make every phase skip it. Running work finishes |
| `POST /releases/{id}/trigger-import` | Ask Sonarr/Radarr to import it now |
| `POST /releases/retry-failed` | Optional `{"job", "stage"}`. Reports the result per release |

Stages: `download`, `transfer`, `extraction`, `conversion`, `publish`, `import`, `cleanup`, `archival`, `completed`.

- Restarting from `download` or `transfer` deletes the staged files first. `retry` keeps them and resumes a failed transfer.
- Time spent on hold or paused doesn't count towards the import timeout.
- A cancelled transfer stays failed until you retry it. A cancelled conversion lets the release continue unconverted.
- Retrying a failed conversion moves the published files back out of Sonarr/Radarr's sight and converts them again.
- An imported release can't be restarted. Its import history would make Harrbor delete the new files right away.
- `nextRetryAtUtc` shows when a failed transfer is tried again by itself.

### Conversions

| Endpoint | Description |
|---|---|
| `GET /converters` | Available [converters](Converters.md) |
| `POST /conversions` | `{"path", "converters", "dryRun", "minFileSizeBytes"}`. Runs converters over any path Harrbor can see, like the `convert` command. **Rewrites files in place** unless `dryRun` is `true`. The path must not contain a job's staging root |
| `GET /conversions`, `GET /conversions/{id}` | Recent runs, until the next restart |
| `POST /conversions/{id}/cancel` | Stop a run |

Only one conversion runs at a time, including the pipeline's own.

### Seedbox

Read-only. `quota` and `traffic` need a Swizzin panel, set in [`Seedbox:SwizzinUrl`](Configuration.md#seedbox).

| Endpoint | Description |
|---|---|
| `GET /seedbox/stats` | From qBittorrent: speeds and limits, session and all-time traffic, free disk space, torrent totals per state and category |
| `GET /seedbox/disk` | From rclone: size, usage and free space of the filesystem behind each job's `RemotePath` |
| `GET /seedbox/quota?refresh=false` | Your account's disk quota: used, total and free |
| `GET /seedbox/traffic?refresh=false` | Your account's traffic allowance: used, total and free |

- On a shared seedbox, `disk` and `freeSpaceOnDisk` describe the whole server. `quota` is your own allowance.
- `quota` and `traffic` are kept in memory for 24 hours, **including the used amounts**. `readAtUtc` tells when, and `refresh=true` reads it again.
- `quota` and `traffic` are as exact as the panel shows them, e.g. to 0.01 TiB. `allTimeUploaded` and `allTimeDownloaded` are what qBittorrent has transferred since it was installed.

### Torrents

| Endpoint | Description |
|---|---|
| `GET /torrents` | Every torrent. Filters: `category` (empty for none), `state`, `tracked`, `search`. Order: `sort` (`addedAt`, `name`, `size`, `ratio`, `uploadSpeed`, `downloadSpeed`), `descending`. Pages: `page`, `pageSize` |
| `GET /torrents/{hash}` | One torrent |
| `GET /torrents/categories` | All categories |
| `PUT /torrents/{hash}/category` | `{"category": "..."}`. Created if missing |
| `DELETE /torrents/{hash}?deleteFiles=false` | Remove it from qBittorrent, which **stops seeding** |

## Errors

Errors are [problem details](https://www.rfc-editor.org/rfc/rfc9457) with the reason in `detail`.

| Status | Meaning |
|---|---|
| `400` | The request is wrong |
| `401` | Missing or wrong key |
| `404` | No such release, job, torrent or run |
| `409` | Not allowed in the current state, a needed setting is missing, or the job is busy, e.g. extracting. For the latter, try again shortly |
| `502` | qBittorrent, Sonarr, Radarr, Swizzin or the seedbox connection failed |
| `503` | No key is configured |
