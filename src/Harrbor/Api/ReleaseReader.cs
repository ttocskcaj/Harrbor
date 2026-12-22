using Harrbor.Api.Contracts;
using Harrbor.Configuration;
using Harrbor.Data;
using Harrbor.Data.Entities;
using Harrbor.Services;
using Harrbor.Services.Orchestration;
using Harrbor.Services.ReleaseManagement;
using Harrbor.Services.RemoteStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Harrbor.Api;

public record ReleaseFilter(string? Job, ReleaseStage? Stage, bool? Failed, bool? Held, string? Search);

public enum ReleaseSort
{
    CreatedAt,
    LastErrorAt,
    Name
}

/// <summary>Reads releases and describes them for API clients.</summary>
public class ReleaseReader(
    HarrborDbContext dbContext,
    TransferCoordinator transfers,
    ConversionCoordinator conversions,
    TransferProgressStore progressStore,
    JobControl jobControl,
    IOptions<JobOptions> jobOptions)
{
    public async Task<PagedResponse<ReleaseSummary>> ListAsync(
        ReleaseFilter filter, ReleaseSort sort, bool descending, int page, int pageSize, CancellationToken cancellationToken)
    {
        var query = dbContext.TrackedReleases.AsNoTracking();
        if (filter.Job != null)
            query = query.Where(r => r.JobName == filter.Job);
        if (filter.Stage != null)
            query = query.AtStage(filter.Stage.Value);
        if (filter.Failed == true)
            query = query.Where(ReleaseStages.FailedExpression);
        else if (filter.Failed == false)
            query = query.Except(query.Where(ReleaseStages.FailedExpression));
        if (filter.Held != null)
            query = query.Where(r => (r.HeldAtUtc != null) == filter.Held);
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var search = filter.Search.Trim().ToLower();
            query = query.Where(r => r.Name.ToLower().Contains(search) || r.DownloadId.ToLower().Contains(search));
        }

        var total = await query.CountAsync(cancellationToken);
        var ordered = (sort, descending) switch
        {
            (ReleaseSort.Name, false) => query.OrderBy(r => r.Name),
            (ReleaseSort.Name, true) => query.OrderByDescending(r => r.Name),
            (ReleaseSort.LastErrorAt, false) => query.OrderBy(r => r.LastErrorAtUtc),
            (ReleaseSort.LastErrorAt, true) => query.OrderByDescending(r => r.LastErrorAtUtc),
            (_, false) => query.OrderBy(r => r.CreatedAtUtc),
            (_, true) => query.OrderByDescending(r => r.CreatedAtUtc)
        };
        var releases = await ordered.ThenBy(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(cancellationToken);
        return new PagedResponse<ReleaseSummary>(releases.Select(ToSummary).ToList(), page, pageSize, total);
    }

    public async Task<ReleaseDetail> GetAsync(int id, CancellationToken cancellationToken) =>
        ToDetail(await dbContext.TrackedReleases.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException($"Release {id} not found"));

    /// <summary>Counts per stage, for one job or for all.</summary>
    public async Task<ReleaseCounts> CountAsync(string? jobName, CancellationToken cancellationToken)
    {
        var query = dbContext.TrackedReleases.AsNoTracking().Where(r => jobName == null || r.JobName == jobName);
        var stages = await query.GroupBy(ReleaseStages.StageExpression)
            .Select(g => new { Stage = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Stage, g => g.Count, cancellationToken);
        return new ReleaseCounts(
            stages.Values.Sum(),
            await query.CountAsync(ReleaseStages.FailedExpression, cancellationToken),
            await query.CountAsync(r => r.HeldAtUtc != null, cancellationToken),
            Enum.GetValues<ReleaseStage>().ToDictionary(s => s, s => stages.GetValueOrDefault(s)));
    }

    private bool IsRunning(TrackedRelease r) => transfers.IsRunning(r.Id) || conversions.IsRunning(r.Id);

    private ReleaseSummary ToSummary(TrackedRelease r) => new(
        r.Id, r.DownloadId, r.Name, r.JobName, r.GetStage(), r.IsFailed(), r.HeldAtUtc != null, IsRunning(r),
        r.ErrorCount, Redact(r.LastError), Utc(r.LastErrorAtUtc), Utc(r.CreatedAtUtc));

    public ReleaseDetail ToDetail(TrackedRelease r)
    {
        var running = IsRunning(r);
        // Extraction runs inside the cycle, so it can't be cancelled, and every other change has to wait for it
        var extracting = r.ExtractionStatus == ExtractionStatus.InProgress
            && jobControl.GetSnapshot(r.JobName).CurrentPhase == "extraction";
        var holding = r.GetHoldingItemPath();
        var final = r.GetFinalItemPath();

        return new ReleaseDetail(
            r.Id, r.DownloadId, r.Name, r.JobName, r.GetStage(), r.IsFailed(), running || extracting, Utc(r.HeldAtUtc),
            new ReleaseStatuses(
                r.DownloadStatus, r.TransferStatus, r.ExtractionStatus, r.ConversionStatus, r.PublishedAtUtc != null,
                r.ImportStatus, r.CleanupStatus, r.ArchivalStatus),
            new ReleaseTimestamps(
                Utc(r.CreatedAtUtc), Utc(r.DownloadCompletedAtUtc), Utc(r.TransferStartedAtUtc), Utc(r.TransferCompletedAtUtc),
                Utc(r.ExtractionStartedAtUtc), Utc(r.ExtractionCompletedAtUtc), Utc(r.ConversionStartedAtUtc),
                Utc(r.ConversionCompletedAtUtc), Utc(r.PublishedAtUtc), Utc(r.ImportCompletedAtUtc),
                Utc(r.CleanupCompletedAtUtc), Utc(r.ArchivedAtUtc)),
            r.ErrorCount, Redact(r.LastError), Utc(r.LastErrorAtUtc), GetNextRetry(r), r.FilesConverted, r.ConversionSummary,
            new ReleasePaths(
                r.RemotePath, r.GetRemoteItemPath(),
                new StagedPath(holding, ReleaseFiles.Exists(holding)),
                new StagedPath(final, ReleaseFiles.Exists(final))),
            TransferProgressResponse.From(progressStore.Get(holding)),
            extracting ? [r.HeldAtUtc == null ? "hold" : "unhold"] : ReleaseRules.GetAllowedActions(r, running));
    }

    private DateTime? GetNextRetry(TrackedRelease r)
    {
        var job = jobOptions.Value.Definitions.FirstOrDefault(j => j.Name == r.JobName);
        return job != null && r.HeldAtUtc == null && r.TransferStatus == TransferStatus.Failed && r.ErrorCount < job.MaxTransferRetries
            ? Utc(r.LastErrorAtUtc) + job.TransferRetryDelay
            : null;
    }

    // Errors saved by older versions may quote the rclone remote, credentials included
    private static string? Redact(string? error) => error == null ? null : RcloneRemoteStorageService.RedactSensitiveArgs(error);

    // SQLite doesn't keep the kind, and without it the JSON has no "Z"
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value == null ? null : Utc(value.Value);
}
