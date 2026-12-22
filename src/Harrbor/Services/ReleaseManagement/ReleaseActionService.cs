using Harrbor.Configuration;
using Harrbor.Data;
using Harrbor.Data.Entities;
using Harrbor.Services.Orchestration;
using Harrbor.Services.RemoteStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Harrbor.Services.ReleaseManagement;

public sealed record RetryOutcome(int ReleaseId, string Name, bool Retried, string? Error);

/// <summary>
/// Changes a release's state on request: retry, restart, complete, cancel, hold, delete, trigger import.
/// Throws a <see cref="RequestException"/> when the release's state doesn't allow it.
/// </summary>
public class ReleaseActionService
{
    private readonly HarrborDbContext _dbContext;
    private readonly JobControl _jobControl;
    private readonly TransferCoordinator _transfers;
    private readonly ConversionCoordinator _conversions;
    private readonly IMediaServiceResolver _mediaServices;
    private readonly IRemoteStorageService _remoteStorage;
    private readonly IOptions<JobOptions> _jobOptions;
    private readonly ILogger<ReleaseActionService> _logger;

    /// <summary>How long to wait for a running cycle of the release's job before giving up.</summary>
    internal TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for cancelled work to stop before answering anyway.</summary>
    internal TimeSpan CancelTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public ReleaseActionService(
        HarrborDbContext dbContext,
        JobControl jobControl,
        TransferCoordinator transfers,
        ConversionCoordinator conversions,
        IMediaServiceResolver mediaServices,
        IRemoteStorageService remoteStorage,
        IOptions<JobOptions> jobOptions,
        ILogger<ReleaseActionService> logger)
    {
        _dbContext = dbContext;
        _jobControl = jobControl;
        _transfers = transfers;
        _conversions = conversions;
        _mediaServices = mediaServices;
        _remoteStorage = remoteStorage;
        _jobOptions = jobOptions;
        _logger = logger;
    }

    public bool IsRunning(int releaseId) => _transfers.IsRunning(releaseId) || _conversions.IsRunning(releaseId);

    public Task<TrackedRelease> RetryAsync(int id, CancellationToken cancellationToken) =>
        ChangeAsync(id, "retry", release => RetryAsync(release, cancellationToken), cancellationToken);

    public Task<TrackedRelease> RestartAsync(int id, RestartPhase from, CancellationToken cancellationToken) =>
        ChangeAsync(id, $"restart from {from}", async release =>
        {
            Require(ReleaseRules.CheckRestart(release, from, IsRunning(id)));
            await RestartAsync(release, from, cancellationToken);
        }, cancellationToken);

    public Task<TrackedRelease> CompleteAsync(int id, CompletablePhase phase, CancellationToken cancellationToken) =>
        ChangeAsync(id, $"complete {phase}", release =>
        {
            Require(ReleaseRules.CheckComplete(release, phase, IsRunning(id)));
            Complete(release, phase);
            ClearError(release);
            return Task.CompletedTask;
        }, cancellationToken);

    /// <summary>Retries every failed release, optionally only those of one job or at one stage.</summary>
    public async Task<IReadOnlyList<RetryOutcome>> RetryFailedAsync(string? jobName, ReleaseStage? stage, CancellationToken cancellationToken)
    {
        var query = _dbContext.TrackedReleases.AsNoTracking().Where(ReleaseStages.FailedExpression);
        if (jobName != null)
            query = query.Where(r => r.JobName == jobName);
        if (stage != null)
            query = query.AtStage(stage.Value);
        var failed = await query.OrderBy(r => r.Id).Select(r => new { r.Id, r.Name, r.JobName }).ToListAsync(cancellationToken);

        var outcomes = new List<RetryOutcome>();
        foreach (var group in failed.GroupBy(r => r.JobName))
        {
            using var jobLock = await _jobControl.TryLockAsync(group.Key, LockTimeout, cancellationToken);
            foreach (var item in group)
            {
                try
                {
                    if (jobLock == null)
                        throw JobBusy(group.Key);
                    var release = await LoadAsync(item.Id, cancellationToken);
                    await RetryAsync(release, cancellationToken);
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                    outcomes.Add(new RetryOutcome(item.Id, item.Name, true, null));
                    _logger.LogInformation("Job '{JobName}': retry requested for '{ReleaseName}'", group.Key, item.Name);
                }
                catch (RequestException ex)
                {
                    // Don't let a half-changed release be saved along with the next one
                    _dbContext.ChangeTracker.Clear();
                    outcomes.Add(new RetryOutcome(item.Id, item.Name, false, ex.Message));
                }
            }
            _jobControl.Wake(group.Key);
        }
        return outcomes;
    }

    /// <summary>Stops the running transfer or conversion and waits until that is recorded.</summary>
    public async Task<TrackedRelease> CancelAsync(int id, CancellationToken cancellationToken)
    {
        var release = await LoadAsync(id, cancellationToken);
        var stopped = _transfers.TryCancel(id) ?? _conversions.TryCancel(id)
            ?? throw new ConflictException("No transfer or conversion is running for this release");
        _logger.LogInformation("Job '{JobName}': cancel requested for '{ReleaseName}'", release.JobName, release.Name);

        try
        {
            await stopped.WaitAsync(CancelTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new ConflictException("Cancellation was requested, but the work hasn't stopped yet");
        }

        await _dbContext.Entry(release).ReloadAsync(cancellationToken);
        _jobControl.Wake(release.JobName);
        return release;
    }

    /// <summary>
    /// Holds or unholds a release. Needs no job lock: phases never write this column. Running work isn't stopped.
    /// </summary>
    public async Task<TrackedRelease> SetHeldAsync(int id, bool held, CancellationToken cancellationToken)
    {
        var release = await LoadAsync(id, cancellationToken);
        if (held != (release.HeldAtUtc != null))
        {
            if (!held)
                release.ExtendImportTimeout(release.HeldAtUtc!.Value);
            release.HeldAtUtc = held ? DateTime.UtcNow : null;
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Job '{JobName}': '{ReleaseName}' {Action}", release.JobName, release.Name, held ? "put on hold" : "taken off hold");
        }
        if (!held)
            _jobControl.Wake(release.JobName);
        return release;
    }

    /// <summary>Stops tracking a release, optionally deleting its staged files. Never touches the torrent.</summary>
    public async Task DeleteAsync(int id, bool deleteFiles, CancellationToken cancellationToken)
    {
        var (release, jobLock) = await LockAsync(id, cancellationToken);
        using (jobLock)
        {
            if (IsRunning(id))
                throw new ConflictException("A transfer or conversion is running for this release; cancel it first");

            // After cleanup nothing in staging is this release's any more
            if (deleteFiles && release.CleanupStatus != CleanupStatus.Completed)
            {
                await RequireSafeFilesAsync(release, cancellationToken);
                FileOperation(() =>
                {
                    ReleaseFiles.Delete(release.GetHoldingItemPath());
                    if (release.PublishedAtUtc != null)
                        ReleaseFiles.Delete(release.GetFinalItemPath());
                });
            }

            _dbContext.TrackedReleases.Remove(release);
            // The files may be gone already: save that even if the client has gone away
            await _dbContext.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation(
                "Job '{JobName}': '{ReleaseName}' deleted on request (staged files {Files})",
                release.JobName, release.Name, deleteFiles ? "deleted" : "kept");
        }
    }

    /// <summary>Asks Sonarr/Radarr to import the published files now.</summary>
    public async Task<TrackedRelease> TriggerImportAsync(int id, CancellationToken cancellationToken)
    {
        var (release, jobLock) = await LockAsync(id, cancellationToken);
        using (jobLock)
        {
            Require(ReleaseRules.CheckTriggerImport(release, IsRunning(id)));
            var job = _jobOptions.Value.Definitions.FirstOrDefault(j => j.Name == release.JobName)
                ?? throw new ConflictException($"Job '{release.JobName}' is no longer configured");
            var service = _mediaServices.GetServiceForJob(job);
            var serviceName = job.ServiceType.ToString();

            // The *arr may see staging under another path; its queue knows which
            var queue = await UpstreamException.WrapAsync(serviceName, () => service.GetQueueAsync(cancellationToken), cancellationToken);
            var queueItem = queue.FirstOrDefault(q => string.Equals(q.DownloadId, release.DownloadId, StringComparison.OrdinalIgnoreCase));
            var path = string.IsNullOrEmpty(queueItem?.OutputPath) ? release.GetFinalItemPath() : queueItem.OutputPath;

            await UpstreamException.WrapAsync(
                serviceName, () => service.TriggerImportScanAsync(path, release.DownloadId, cancellationToken), cancellationToken);

            // Watch for the import again. If the download has left the queue, the next cycle could run before the scan
            // is done and fail it again, so leave that to a retry.
            if (release.ImportStatus == ImportStatus.Failed && queueItem != null)
            {
                ResetImport(release);
                ClearError(release);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            return release;
        }
    }

    private async Task RetryAsync(TrackedRelease release, CancellationToken cancellationToken)
    {
        Require(ReleaseRules.CheckRetry(release, IsRunning(release.Id)));

        if (release.TransferStatus is TransferStatus.Failed or TransferStatus.InProgress)
        {
            release.TransferStatus = TransferStatus.Pending;
            release.TransferStartedAtUtc = null;
        }
        else if (release.ExtractionStatus is ExtractionStatus.Failed or ExtractionStatus.InProgress)
        {
            release.ExtractionStatus = ExtractionStatus.Pending;
            release.ExtractionStartedAtUtc = null;
        }
        else if (release.ConversionStatus == ConversionStatus.InProgress)
        {
            release.ConversionStatus = ConversionStatus.Pending;
            release.ConversionStartedAtUtc = null;
        }
        else if (release.ImportStatus == ImportStatus.Failed)
            ResetImport(release);
        else if (release.CleanupStatus == CleanupStatus.Failed)
            release.CleanupStatus = CleanupStatus.Pending;
        else if (release.ArchivalStatus == ArchivalStatus.Failed)
            release.ArchivalStatus = ArchivalStatus.Pending;
        else if (!release.IsFailed())
            await RestartAsync(release, RestartPhase.Conversion, cancellationToken);
        // Otherwise publishing failed, which is tried again every cycle anyway: clearing the error is enough

        ClearError(release);
    }

    private async Task RestartAsync(TrackedRelease release, RestartPhase from, CancellationToken cancellationToken)
    {
        var holding = release.GetHoldingItemPath();
        var final = release.GetFinalItemPath();

        if (from is RestartPhase.Download or RestartPhase.Transfer)
        {
            // Delete the staged copies. rclone would skip files that look complete, and so keep damaged ones;
            // to resume a transfer there is retry.
            var isPublished = release.PublishedAtUtc != null && ReleaseFiles.Exists(final);
            if (isPublished || ReleaseFiles.Exists(holding))
            {
                await RequireSafeFilesAsync(release, cancellationToken);
                await RequireRemoteSourceAsync(release, cancellationToken);
                FileOperation(() =>
                {
                    ReleaseFiles.Delete(holding);
                    if (isPublished)
                        ReleaseFiles.Delete(final);
                });
            }
        }
        else
        {
            var isHeld = ReleaseFiles.Exists(holding);
            var isPublished = release.PublishedAtUtc != null && ReleaseFiles.Exists(final);
            if (isHeld && isPublished)
                throw new ConflictException($"Both {holding} and {final} exist; restart from transfer instead");
            if (!isHeld && !isPublished)
                throw new ConflictException("The staged files no longer exist; restart from transfer instead");
            if (isPublished)
            {
                await RequireSafeFilesAsync(release, cancellationToken);
                FileOperation(() => ReleaseFiles.Move(final, holding));
            }
        }

        if (from == RestartPhase.Download)
        {
            release.DownloadStatus = DownloadStatus.Pending;
            release.DownloadCompletedAtUtc = null;
        }
        if (from <= RestartPhase.Transfer)
        {
            release.TransferStatus = TransferStatus.Pending;
            release.TransferStartedAtUtc = null;
            release.TransferCompletedAtUtc = null;
        }
        if (from <= RestartPhase.Extraction)
        {
            release.ExtractionStatus = ExtractionStatus.Pending;
            release.ExtractionStartedAtUtc = null;
            release.ExtractionCompletedAtUtc = null;
        }
        release.ConversionStatus = ConversionStatus.Pending;
        release.ConversionStartedAtUtc = null;
        release.ConversionCompletedAtUtc = null;
        release.ConversionSummary = null;
        release.FilesConverted = 0;
        release.PublishedAtUtc = null;
        release.ImportStatus = ImportStatus.Pending;
        release.ImportCompletedAtUtc = null;
        release.CleanupStatus = CleanupStatus.Pending;
        release.CleanupCompletedAtUtc = null;
        release.ArchivalStatus = ArchivalStatus.Pending;
        release.ArchivedAtUtc = null;
        ClearError(release);
    }

    private static void Complete(TrackedRelease release, CompletablePhase phase)
    {
        var now = DateTime.UtcNow;
        switch (phase)
        {
            case CompletablePhase.Extraction:
                release.ExtractionStatus = ExtractionStatus.Completed;
                release.ExtractionCompletedAtUtc = now;
                break;
            case CompletablePhase.Conversion:
                release.ConversionStatus = ConversionStatus.Skipped;
                release.ConversionCompletedAtUtc = now;
                release.ConversionSummary = "skipped on request";
                break;
            case CompletablePhase.Import:
                release.ImportStatus = ImportStatus.Completed;
                release.ImportCompletedAtUtc = now;
                break;
            case CompletablePhase.Cleanup:
                release.CleanupStatus = CleanupStatus.Completed;
                release.CleanupCompletedAtUtc = now;
                break;
            case CompletablePhase.Archival:
                release.ArchivalStatus = ArchivalStatus.Completed;
                release.ArchivedAtUtc = now;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase), phase, null);
        }
    }

    private static void ResetImport(TrackedRelease release)
    {
        release.ImportStatus = ImportStatus.Pending;
        // The import timeout counts from here, so a timed-out import would otherwise fail again at once
        release.PublishedAtUtc = DateTime.UtcNow;
    }

    private static void ClearError(TrackedRelease release)
    {
        release.ErrorCount = 0;
        release.LastError = null;
        release.LastErrorAtUtc = null;
    }

    private async Task<TrackedRelease> ChangeAsync(
        int id, string action, Func<TrackedRelease, Task> change, CancellationToken cancellationToken)
    {
        var (release, jobLock) = await LockAsync(id, cancellationToken);
        using (jobLock)
        {
            await change(release);
            // Files may have changed already: save that even if the client has gone away
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        _logger.LogInformation("Job '{JobName}': {Action} requested for '{ReleaseName}'", release.JobName, action, release.Name);
        _jobControl.Wake(release.JobName);
        return release;
    }

    /// <summary>Takes the lock of the release's job, then loads the release as it is under that lock.</summary>
    private async Task<(TrackedRelease Release, IDisposable JobLock)> LockAsync(int id, CancellationToken cancellationToken)
    {
        var release = await LoadAsync(id, cancellationToken);
        var jobLock = await _jobControl.TryLockAsync(release.JobName, LockTimeout, cancellationToken)
            ?? throw JobBusy(release.JobName);
        try
        {
            await _dbContext.Entry(release).ReloadAsync(cancellationToken);
            if (_dbContext.Entry(release).State == EntityState.Detached)
                throw NotFound(id);
            return (release, jobLock);
        }
        catch
        {
            jobLock.Dispose();
            throw;
        }
    }

    private async Task<TrackedRelease> LoadAsync(int id, CancellationToken cancellationToken) =>
        await _dbContext.TrackedReleases.FirstOrDefaultAsync(r => r.Id == id, cancellationToken) ?? throw NotFound(id);

    private async Task RequireSafeFilesAsync(TrackedRelease release, CancellationToken cancellationToken)
    {
        if (await ReleaseFiles.FindProblemAsync(release, _dbContext, cancellationToken) is { } problem)
            throw new ConflictException($"Won't touch the staged files: {problem}");
    }

    /// <summary>The staged copy may be the last one, so don't delete it unless it can be transferred again.</summary>
    private async Task RequireRemoteSourceAsync(TrackedRelease release, CancellationToken cancellationToken)
    {
        var path = release.GetRemoteItemPath();
        var kind = await UpstreamException.WrapAsync(
            "Seedbox", () => _remoteStorage.GetItemKindAsync(path, cancellationToken), cancellationToken);
        if (kind == RemoteItemKind.Missing)
            throw new ConflictException($"'{path}' no longer exists on the seedbox, so the staged files are the only copy and were kept");
    }

    private static void FileOperation(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConflictException($"Could not change the staged files: {ex.Message}");
        }
    }

    private static void Require(string? problem)
    {
        if (problem != null)
            throw new ConflictException(problem);
    }

    private static NotFoundException NotFound(int id) => new($"Release {id} not found");

    private static ConflictException JobBusy(string jobName) =>
        new($"Job '{jobName}' is busy (e.g. extracting an archive); try again shortly");
}
