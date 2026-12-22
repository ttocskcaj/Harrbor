namespace Harrbor.Api.Contracts;

public record JobResponse(
    JobDefinitionResponse Definition,
    DateTime? PausedAtUtc,
    // The phase of the cycle running right now; null between cycles
    string? CurrentPhase,
    DateTime? LastCycleStartedAtUtc,
    DateTime? LastCycleCompletedAtUtc,
    string? LastCycleError,
    DateTime? LastCycleErrorAtUtc,
    ReleaseCounts Releases);

/// <summary><c>ReleaseId</c> is null if Harrbor doesn't track the download (yet).</summary>
public record QueueItemResponse(
    string DownloadId, string Title, string Status, string? TrackedDownloadState, string? OutputPath, int? ReleaseId);
