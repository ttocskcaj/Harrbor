using Harrbor.Configuration;
using Microsoft.Extensions.Options;

namespace Harrbor.Services.Seedbox;

public sealed record SeedboxQuota(DateTime ReadAtUtc, long UsedBytes, long TotalBytes, long FreeBytes, double? UsedPercent);

/// <summary>
/// The account's disk quota and traffic allowance from the Swizzin panel. Both are kept in memory for a day, usage
/// included, since the panel reports usage and limit together.
/// </summary>
public sealed class SeedboxQuotaService(ISwizzinClient swizzin, IOptions<SeedboxOptions> options, TimeProvider timeProvider) : IDisposable
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    private readonly TimedCache<QuotaUsage> _disk = new(CacheDuration, timeProvider);
    private readonly TimedCache<QuotaUsage> _traffic = new(CacheDuration, timeProvider);

    /// <param name="refresh">Read it again even if the kept value is recent enough.</param>
    public Task<SeedboxQuota> GetDiskAsync(bool refresh, CancellationToken cancellationToken) =>
        GetAsync(_disk, swizzin.GetDiskQuotaAsync, refresh, cancellationToken);

    /// <inheritdoc cref="GetDiskAsync"/>
    public Task<SeedboxQuota> GetTrafficAsync(bool refresh, CancellationToken cancellationToken) =>
        GetAsync(_traffic, swizzin.GetTrafficAsync, refresh, cancellationToken);

    private async Task<SeedboxQuota> GetAsync(
        TimedCache<QuotaUsage> cache, Func<CancellationToken, Task<QuotaUsage>> read, bool refresh, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.SwizzinUrl))
            throw new ConflictException("Seedbox:SwizzinUrl is not configured");
        var (readAt, usage) = await cache.GetAsync(
            refresh, () => UpstreamException.WrapAsync("Swizzin", () => read(cancellationToken), cancellationToken), cancellationToken);
        return new SeedboxQuota(readAt, usage.UsedBytes, usage.TotalBytes, usage.FreeBytes, usage.UsedPercent);
    }

    public void Dispose()
    {
        _disk.Dispose();
        _traffic.Dispose();
    }
}
