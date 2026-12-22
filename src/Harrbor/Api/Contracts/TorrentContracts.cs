using QBittorrent.Client;

namespace Harrbor.Api.Contracts;

/// <summary>
/// Sizes are in bytes, speeds in bytes per second. <c>ReleaseId</c> is null if Harrbor doesn't track the torrent.
/// </summary>
public record TorrentResponse(
    string Hash, string Name, TorrentState State, double Progress, string? Category, IReadOnlyCollection<string> Tags,
    long Size, double Ratio, long? Downloaded, long? Uploaded, long DownloadSpeed, long UploadSpeed,
    int ConnectedSeeds, int ConnectedLeechers, DateTime? AddedAtUtc, DateTime? CompletedAtUtc, long? SeedingTimeSeconds,
    string? SavePath, string? ContentPath, int? ReleaseId)
{
    public static TorrentResponse From(TorrentInfo t, int? releaseId) => new(
        t.Hash, t.Name, t.State, t.Progress, t.Category, t.Tags ?? [], t.Size, t.Ratio, t.Downloaded, t.Uploaded,
        t.DownloadSpeed, t.UploadSpeed, t.ConnectedSeeds, t.ConnectedLeechers,
        t.AddedOn?.ToUniversalTime(), t.CompletionOn?.ToUniversalTime(), (long?)t.SeedingTime?.TotalSeconds,
        t.SavePath, t.ContentPath, releaseId);
}

public record SetCategoryRequest(string? Category);
