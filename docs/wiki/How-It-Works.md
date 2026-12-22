# How It Works

Harrbor runs as a background service that processes releases through a nine-phase pipeline. Each configured job runs its own reconciliation loop at a configurable polling interval.

## The Pipeline

```
┌───────────┐   ┌───────────┐   ┌───────────┐   ┌────────────┐   ┌────────────┐
│ Discover  │──>│ Download  │──>│ Transfer  │──>│ Extraction │──>│ Conversion │
│ (Sonarr/  │   │ (qBit     │   │ (rclone → │   │ (unpack    │   │ (rewrite   │
│  Radarr)  │   │  complete)│   │  holding) │   │  archives) │   │  media)    │
└───────────┘   └───────────┘   └───────────┘   └────────────┘   └────────────┘
                                                                        │
                                                                        ▼
                ┌───────────┐   ┌───────────┐   ┌────────────┐   ┌────────────┐
                │ Archival  │<──│  Cleanup  │<──│   Import   │<──│  Publish   │
                │ (category │   │ (delete   │   │ (Sonarr/   │   │ (holding → │
                │  change)  │   │  staging) │   │  Radarr)   │   │  staging)  │
                └───────────┘   └───────────┘   └────────────┘   └────────────┘
```

## Phases

### 1. Discover

Finds new downloads in the Sonarr/Radarr queue and starts tracking them.

### 2. Download

Waits for torrents to finish downloading in qBittorrent.

### 3. Transfer

Copies the torrent's top-level item from the seedbox into the holding directory via SFTP. Up to `TransferParallelism` transfers run at once, in the background: the cycle starts them and moves on, so a long transfer doesn't hold up conversion, publishing or import checks for other releases. Failed transfers are automatically retried; a source that has disappeared from the seedbox fails the release permanently. A transfer stopped by a shutdown is started again from scratch on the next run, without using up a retry.

### 4. Extraction

Unpacks any zip, rar, or 7z archives in the staged release so Sonarr/Radarr can import the media files. Both old-style RAR volume sets (`.rar` + `.r00`, `.r01`, ...) and new-style sets (`.part1.rar`, `.part2.rar`, ...) are detected, along with split zip and 7z volumes. Files are extracted in place next to the archives; the original archives are removed later by the Cleanup phase along with the rest of the staging item. Releases without archives pass straight through. Password-protected archives and volume sets with missing parts fail the release with a clear error. Extraction can be disabled per job with `ExtractionEnabled: false`.

### 5. Conversion

Runs the job's configured [converters](Converters.md), in order, over each media file in the release. A converter checks a file and can rewrite it losslessly, for example turning Dolby Vision profile 7 into profile 8.1 so that LG/webOS clients can play it. Each converter:

1. inspects the file with `ffprobe` and decides whether to convert, skip, or leave it alone as unsupported;
2. writes its output to a hidden temp file next to the original (`.<name>.harrbor-tmp.<ext>`). Intermediates, such as the extracted video stream, go to a scratch directory next to the file, or under `Conversion:ScratchPath` if set;
3. probes the output and verifies it against the source (stream counts, duration, and so on);
4. replaces the original with an atomic rename, but only if verification passed.

If anything fails, the temp files are deleted and the original is left untouched. Conversion failures do **not** block the release: they are logged as errors, and the unconverted file is still published and imported. Files smaller than `Conversion:MinFileSizeBytes` (1 GiB by default), such as samples, are ignored. Conversions run in the background, one at a time across all jobs, to bound CPU and disk use; the other phases keep running meanwhile. Jobs with no converters skip this phase.

### 6. Publish

Moves the release from `{StagingPath}/.harrbor/{name}` to `{StagingPath}/{name}`. If the destination already exists, Harrbor refuses to overwrite it, logs an error, and retries on later cycles.

### 7. Import

Waits for Sonarr/Radarr to import files from staging into your media library. The import timeout is measured from the moment the release was published.

### 8. Cleanup

Deletes files from staging after import is confirmed, including any leftover copy in the holding directory.

### 9. Archival

Moves the torrent to a "completed" category in qBittorrent. This prevents re-processing while preserving seeding.

## When Something Fails

A transfer is retried up to `MaxTransferRetries` times. A cycle that fails, for example because Sonarr is unreachable, is tried again after the polling interval. A failed extraction, import, cleanup or archival, or a transfer that is out of retries, stays as it is until you act: use the [management API](API.md) to see the error and retry it, restart from an earlier phase, or put the release on hold.
