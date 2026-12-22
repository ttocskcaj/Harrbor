using QBittorrent.Client;

namespace Harrbor.Api.Contracts;

/// <summary>Speeds are in bytes per second. A limit of null means unlimited.</summary>
public record SeedboxStatsResponse(
    string? ConnectionStatus,
    long? DownloadSpeed, long? UploadSpeed,
    long? DownloadSpeedLimit, long? UploadSpeedLimit,
    long? SessionDownloaded, long? SessionUploaded,
    long? AllTimeDownloaded, long? AllTimeUploaded,
    double? GlobalRatio,
    long? PeerConnections,
    long? FreeSpaceOnDisk,
    TorrentTotals Torrents);

public record TorrentTotals(
    int Count, long Size, IReadOnlyDictionary<TorrentState, int> ByState, IReadOnlyList<CategoryTotals> ByCategory);

/// <summary><c>Category</c> is empty for torrents without one.</summary>
public record CategoryTotals(string Category, int Count, long Size);

/// <summary>Usage of the whole filesystem a job's remote path is on, shared with everyone else who uses it.</summary>
public record DiskResponse(string Path, long? TotalBytes, long? UsedBytes, long? FreeBytes);
