using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Harrbor.Services.RemoteStorage;

public sealed record TransferProgress(
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    DateTime UpdatedAtUtc)
{
    public double? Percent => TotalBytes > 0 ? Math.Round(100.0 * BytesTransferred / TotalBytes, 1) : null;

    public long? EtaSeconds => BytesPerSecond > 0 && TotalBytes >= BytesTransferred
        ? (long)Math.Ceiling((TotalBytes - BytesTransferred) / BytesPerSecond)
        : null;
}

/// <summary>Latest progress of each running transfer, keyed by its local destination path.</summary>
public sealed class TransferProgressStore
{
    private readonly ConcurrentDictionary<string, TransferProgress> _progress = new(StringComparer.Ordinal);

    public TransferProgress? Get(string destinationPath) => _progress.GetValueOrDefault(destinationPath);

    public void Set(string destinationPath, TransferProgress progress) => _progress[destinationPath] = progress;

    public void Remove(string destinationPath) => _progress.TryRemove(destinationPath, out _);
}

/// <summary>
/// Parses rclone stats lines. With <c>--stats-one-line</c> they look like
/// <c>2026/12/21 23:00:28 NOTICE:    20.996 MiB / 60 MiB, 35%, 19.995 MiB/s, ETA 1s</c>;
/// without it they start with <c>Transferred:</c>.
/// </summary>
public static partial class RcloneStatsParser
{
    public static bool TryParse(string line, out TransferProgress progress)
    {
        progress = null!;
        var match = StatsRegex().Match(line);
        if (!match.Success)
            return false;

        progress = new TransferProgress(
            (long)ToBytes(match.Groups[1].Value, match.Groups[2].Value),
            (long)ToBytes(match.Groups[3].Value, match.Groups[4].Value),
            match.Groups[5].Success ? ToBytes(match.Groups[5].Value, match.Groups[6].Value) : 0,
            DateTime.UtcNow);
        return true;
    }

    private static double ToBytes(string value, string unitPrefix)
    {
        var exponent = unitPrefix.Length == 0 ? 0 : "KMGTP".IndexOf(char.ToUpperInvariant(unitPrefix[0])) + 1;
        return double.Parse(value, CultureInfo.InvariantCulture) * Math.Pow(1024, exponent);
    }

    [GeneratedRegex(@"(?:^|\s)([\d.]+)\s*([KMGTP]?)i?B(?:yte)?s?\s*/\s*([\d.]+)\s*([KMGTP]?)i?B(?:yte)?s?\s*,\s*(?:\d+%|-)(?:\s*,\s*([\d.]+)\s*([KMGTP]?)i?B(?:yte)?s?/s)?", RegexOptions.IgnoreCase)]
    private static partial Regex StatsRegex();
}
