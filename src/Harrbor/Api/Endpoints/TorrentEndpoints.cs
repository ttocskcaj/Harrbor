using System.Text.RegularExpressions;
using Harrbor.Api.Contracts;
using Harrbor.Data;
using Harrbor.Services;
using Harrbor.Services.Clients;
using Harrbor.Services.Orchestration;
using Microsoft.EntityFrameworkCore;
using QBittorrent.Client;
using IQBittorrentClient = Harrbor.Services.Clients.IQBittorrentClient;

namespace Harrbor.Api.Endpoints;

public enum TorrentSort
{
    AddedAt,
    Name,
    Size,
    Ratio,
    UploadSpeed,
    DownloadSpeed
}

public static partial class TorrentEndpoints
{
    private const string Service = "qBittorrent";

    public static void MapTorrentEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/torrents").WithTags("Torrents");

        group.MapGet("/", async (
            IQBittorrentClient client, HarrborDbContext db, CancellationToken ct,
            string? category, string? state, bool? tracked, string? search,
            string? sort, bool descending = true, int page = 1, int pageSize = 50) =>
        {
            Requests.CheckPaging(page, pageSize);
            var stateFilter = Requests.ParseEnum<TorrentState>("state", state);
            var sortBy = Requests.ParseEnum<TorrentSort>("sort", sort) ?? TorrentSort.AddedAt;

            var torrents = await UpstreamException.WrapAsync(Service, () => client.GetTorrentListAsync(ct), ct);
            var matching = (await DescribeAsync(torrents, db, ct)).Where(t =>
                (category == null || (t.Category ?? "") == category)
                && (stateFilter == null || t.State == stateFilter)
                && (tracked == null || (t.ReleaseId != null) == tracked)
                && (string.IsNullOrWhiteSpace(search) || t.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)));

            Func<TorrentResponse, IComparable?> key = sortBy switch
            {
                TorrentSort.Name => t => t.Name.ToLowerInvariant(),
                TorrentSort.Size => t => t.Size,
                TorrentSort.Ratio => t => t.Ratio,
                TorrentSort.UploadSpeed => t => t.UploadSpeed,
                TorrentSort.DownloadSpeed => t => t.DownloadSpeed,
                _ => t => t.AddedAtUtc
            };
            var ordered = (descending ? matching.OrderByDescending(key) : matching.OrderBy(key)).ThenBy(t => t.Hash).ToList();
            return new PagedResponse<TorrentResponse>(
                ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList(), page, pageSize, ordered.Count);
        }).WithSummary("List every torrent on the seedbox, whether Harrbor tracks it or not");

        group.MapGet("/categories", (IQBittorrentClient client, CancellationToken ct) =>
            UpstreamException.WrapAsync(Service, () => client.GetCategoriesAsync(ct), ct))
            .WithSummary("qBittorrent's categories");

        group.MapGet("/{hash}", async (string hash, IQBittorrentClient client, HarrborDbContext db, CancellationToken ct) =>
            (await DescribeAsync([await FindAsync(client, hash, ct)], db, ct))[0])
            .WithSummary("One torrent");

        group.MapPut("/{hash}/category", async (string hash, SetCategoryRequest request, IQBittorrentClient client, CancellationToken ct) =>
        {
            var category = request.Category?.Trim();
            if (string.IsNullOrEmpty(category))
                throw new InvalidRequestException("'category' is required");
            await FindAsync(client, hash, ct);
            await UpstreamException.WrapAsync(Service, async () =>
            {
                await client.EnsureCategoryExistsAsync(category, ct);
                await client.SetCategoryAsync(hash, category, ct);
            }, ct);
            return TypedResults.NoContent();
        }).WithSummary("Change a torrent's category, creating the category if needed");

        group.MapDelete("/{hash}", async (
            string hash, IQBittorrentClient client, HarrborDbContext db, TransferCoordinator transfers,
            CancellationToken ct, bool deleteFiles = false) =>
        {
            await FindAsync(client, hash, ct);
            if (deleteFiles)
            {
                var normalized = hash.ToUpperInvariant();
                var releaseId = await db.TrackedReleases.Where(r => r.DownloadId == normalized).Select(r => (int?)r.Id).FirstOrDefaultAsync(ct);
                if (releaseId != null && transfers.IsRunning(releaseId.Value))
                    throw new ConflictException($"Release {releaseId} is being transferred from this torrent; cancel that first");
            }
            await UpstreamException.WrapAsync(Service, () => client.DeleteTorrentAsync(hash, deleteFiles, ct), ct);
            return TypedResults.NoContent();
        }).WithSummary("Remove a torrent from qBittorrent, which stops seeding it")
            .WithDescription("With deleteFiles=true its files on the seedbox are deleted too.");
    }

    private static async Task<TorrentInfo> FindAsync(IQBittorrentClient client, string hash, CancellationToken ct)
    {
        if (!HashRegex().IsMatch(hash))
            throw new InvalidRequestException($"'{hash}' is not a torrent hash");
        var torrent = await UpstreamException.WrapAsync(Service, () => client.GetTorrentAsync(hash, ct), ct);
        return torrent ?? throw new NotFoundException($"Torrent {hash} not found");
    }

    /// <summary>Describes torrents, linked to the releases that track them.</summary>
    internal static async Task<IReadOnlyList<TorrentResponse>> DescribeAsync(
        IReadOnlyList<TorrentInfo> torrents, HarrborDbContext db, CancellationToken ct)
    {
        var releases = await db.TrackedReleases.AsNoTracking()
            .Select(r => new { r.DownloadId, r.Id })
            .ToDictionaryAsync(r => r.DownloadId, r => r.Id, StringComparer.OrdinalIgnoreCase, ct);
        return torrents
            .Select(t => TorrentResponse.From(t, releases.TryGetValue(t.Hash, out var id) ? id : null))
            .ToList();
    }

    [GeneratedRegex(@"\A([0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z")]
    private static partial Regex HashRegex();
}
