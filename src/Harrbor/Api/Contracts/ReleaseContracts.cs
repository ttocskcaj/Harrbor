using Harrbor.Data.Entities;
using Harrbor.Services.ReleaseManagement;
using Harrbor.Services.RemoteStorage;

namespace Harrbor.Api.Contracts;

public record PagedResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public record ReleaseSummary(
    int Id,
    string DownloadId,
    string Name,
    string JobName,
    ReleaseStage Stage,
    bool Failed,
    bool Held,
    bool Running,
    int ErrorCount,
    string? LastError,
    DateTime? LastErrorAtUtc,
    DateTime CreatedAtUtc);

public record ReleaseDetail(
    int Id,
    string DownloadId,
    string Name,
    string JobName,
    ReleaseStage Stage,
    bool Failed,
    bool Running,
    DateTime? HeldAtUtc,
    ReleaseStatuses Statuses,
    ReleaseTimestamps Timestamps,
    int ErrorCount,
    string? LastError,
    DateTime? LastErrorAtUtc,
    // When a failed transfer is tried again by itself; null if it won't be
    DateTime? NextRetryAtUtc,
    int FilesConverted,
    string? ConversionSummary,
    ReleasePaths Paths,
    TransferProgressResponse? TransferProgress,
    IReadOnlyList<string> AllowedActions);

public record ReleaseStatuses(
    DownloadStatus Download,
    TransferStatus Transfer,
    ExtractionStatus Extraction,
    ConversionStatus Conversion,
    bool Published,
    ImportStatus Import,
    CleanupStatus Cleanup,
    ArchivalStatus Archival);

public record ReleaseTimestamps(
    DateTime CreatedAtUtc,
    DateTime? DownloadCompletedAtUtc,
    DateTime? TransferStartedAtUtc,
    DateTime? TransferCompletedAtUtc,
    DateTime? ExtractionStartedAtUtc,
    DateTime? ExtractionCompletedAtUtc,
    DateTime? ConversionStartedAtUtc,
    DateTime? ConversionCompletedAtUtc,
    DateTime? PublishedAtUtc,
    DateTime? ImportCompletedAtUtc,
    DateTime? CleanupCompletedAtUtc,
    DateTime? ArchivedAtUtc);

public record ReleasePaths(string Remote, string RemoteItem, StagedPath Holding, StagedPath Final);

public record StagedPath(string Path, bool Exists);

public record TransferProgressResponse(
    long BytesTransferred, long TotalBytes, double? Percent, double BytesPerSecond, long? EtaSeconds, DateTime UpdatedAtUtc)
{
    public static TransferProgressResponse? From(TransferProgress? p) => p == null
        ? null
        : new(p.BytesTransferred, p.TotalBytes, p.Percent, p.BytesPerSecond, p.EtaSeconds, p.UpdatedAtUtc);
}

public record RestartRequest(RestartPhase? From);

public record CompleteRequest(CompletablePhase? Phase);

public record RetryFailedRequest(string? Job, ReleaseStage? Stage);

public record RetryFailedResponse(int Retried, int Skipped, IReadOnlyList<RetryOutcome> Results);
