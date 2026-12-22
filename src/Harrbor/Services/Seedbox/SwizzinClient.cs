using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Harrbor.Configuration;
using Microsoft.Extensions.Options;

namespace Harrbor.Services.Seedbox;

/// <summary>Usage of an allowance. Accurate to the panel's rounding, e.g. 0.01 TiB.</summary>
public sealed record QuotaUsage(long UsedBytes, long TotalBytes, long FreeBytes, double? UsedPercent);

/// <summary>Reads the account's stats from the seedbox's Swizzin panel. Every method throws if they can't be read.</summary>
public interface ISwizzinClient
{
    Task<QuotaUsage> GetDiskQuotaAsync(CancellationToken cancellationToken = default);

    Task<QuotaUsage> GetTrafficAsync(CancellationToken cancellationToken = default);
}

public partial class SwizzinClient(
    IHttpClientFactory httpClientFactory, IOptions<SeedboxOptions> options, IOptions<QBittorrentOptions> account) : ISwizzinClient
{
    public const string HttpClientName = "swizzin";

    public async Task<QuotaUsage> GetDiskQuotaAsync(CancellationToken cancellationToken = default)
    {
        var quota = (await GetAsync<DiskStats>("/stats/quota", cancellationToken)).Quota;
        return ToUsage(quota?.Used, quota?.Total, quota?.Free);
    }

    public async Task<QuotaUsage> GetTrafficAsync(CancellationToken cancellationToken = default)
    {
        var stats = await GetAsync<NetworkStats>("/stats/network", cancellationToken);
        return ToUsage(stats.Used, stats.Total, stats.Free);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, options.Value.SwizzinUrl.TrimEnd('/') + path);
        var login = Encoding.UTF8.GetBytes($"{account.Value.Username}:{account.Value.Password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(login));

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{path} answered {(int)response.StatusCode} {response.ReasonPhrase}");

        try
        {
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(cancellationToken)) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new FormatException($"{path} didn't answer with the expected JSON");
        }
    }

    private static QuotaUsage ToUsage(string? usedSize, string? totalSize, string? freeSize)
    {
        var (used, total) = (ToBytes(usedSize), ToBytes(totalSize));
        return new QuotaUsage(used, total, ToBytes(freeSize), total > 0 ? Math.Round(100.0 * used / total, 1) : null);
    }

    internal static long ToBytes(string? size)
    {
        var match = SizeRegex().Match(size ?? "");
        if (!match.Success)
            throw new FormatException($"'{size}' is not a size");
        var unit = match.Groups[2].Value;
        var exponent = unit.Length == 0 ? 0 : "KMGTP".IndexOf(unit[0]) + 1;
        return (long)Math.Round(double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, exponent));
    }

    private sealed record DiskStats([property: JsonPropertyName("quota")] DiskQuota? Quota);

    private sealed record DiskQuota(
        [property: JsonPropertyName("diskused")] string? Used,
        [property: JsonPropertyName("disktotal")] string? Total,
        [property: JsonPropertyName("diskfree")] string? Free);

    private sealed record NetworkStats(
        [property: JsonPropertyName("netused")] string? Used,
        [property: JsonPropertyName("nettotal")] string? Total,
        [property: JsonPropertyName("netfree")] string? Free);

    [GeneratedRegex(@"\A\s*(\d+(?:\.\d+)?)\s*(?:([KMGTP])i)?B\s*\z")]
    private static partial Regex SizeRegex();
}
