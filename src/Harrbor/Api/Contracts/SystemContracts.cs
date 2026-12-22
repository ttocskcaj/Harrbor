using Harrbor.Configuration;
using Harrbor.Services.ReleaseManagement;

namespace Harrbor.Api.Contracts;

public record StatusResponse(
    string Version,
    DateTime StartedAtUtc,
    long UptimeSeconds,
    IReadOnlyList<JobStatusSummary> Jobs,
    int RunningTransfers,
    int RunningConversions,
    ReleaseCounts Releases);

public record JobStatusSummary(string Name, bool Enabled, bool Paused, string? LastCycleError);

public record ReleaseCounts(int Total, int Failed, int Held, IReadOnlyDictionary<ReleaseStage, int> ByStage);

public record HealthResponse(string Status, IReadOnlyList<HealthCheckEntry> Checks);

public record HealthCheckEntry(string Name, string Status, string? Description, double DurationMs, DateTime? CheckedAtUtc = null);

public record ActivityResponse(IReadOnlyList<TransferActivity> Transfers, IReadOnlyList<ConversionActivity> Conversions);

public record TransferActivity(int ReleaseId, string Name, string JobName, DateTime StartedAtUtc, TransferProgressResponse? Progress);

/// <summary>Exactly one of <c>ReleaseId</c> and <c>ConversionId</c> is set.</summary>
public record ConversionActivity(int? ReleaseId, int? ConversionId, string Name, string? JobName, DateTime StartedAtUtc);

// Config: every property here is listed on purpose. Credentials appear only as "is it set".

public record ConfigResponse(
    string DataPath,
    QBittorrentConfig QBittorrent,
    MediaServiceConfig Sonarr,
    MediaServiceConfig Radarr,
    RemoteStorageConfig RemoteStorage,
    SeedboxConfig Seedbox,
    ConversionConfig Conversion,
    IReadOnlyList<JobDefinitionResponse> Jobs);

public record QBittorrentConfig(string BaseUrl, bool HasCredentials);

public record MediaServiceConfig(string BaseUrl, bool Enabled, bool HasApiKey);

public record RemoteStorageConfig(
    string Host, int Port, string User, bool HasPassword, bool HasKeyFile, bool UseAgent, int Transfers, int Checkers,
    // The flags themselves can hold credentials
    int AdditionalFlagCount);

public record SeedboxConfig(string? SwizzinUrl);

public record ConversionConfig(
    bool DryRun, string? ScratchPath, long MinFileSizeBytes, double DurationToleranceSeconds, IReadOnlyDictionary<string, string> Tools);

public record JobDefinitionResponse(
    string Name, bool Enabled, ServiceType ServiceType, TimeSpan PollingInterval, string RemotePath, string StagingPath,
    string QBittorrentCategory, IReadOnlyList<string> QBittorrentTags, string? CompletedCategory,
    int TransferParallelism, int MaxTransferRetries, TimeSpan TransferRetryDelay, TimeSpan ImportTimeout,
    bool ExtractionEnabled, IReadOnlyList<string> Converters)
{
    public static JobDefinitionResponse From(JobDefinition j) => new(
        j.Name, j.Enabled, j.ServiceType, j.PollingInterval, j.RemotePath, j.StagingPath,
        j.QBittorrentCategory, j.QBittorrentTags, j.CompletedCategory,
        j.TransferParallelism, j.MaxTransferRetries, j.TransferRetryDelay, j.ImportTimeout,
        j.ExtractionEnabled, j.Converters);
}
