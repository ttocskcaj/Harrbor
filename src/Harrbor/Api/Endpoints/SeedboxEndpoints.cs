using Harrbor.Api.Contracts;
using Harrbor.Configuration;
using Harrbor.Services;
using Harrbor.Services.Clients;
using Harrbor.Services.RemoteStorage;
using Harrbor.Services.Seedbox;
using Microsoft.Extensions.Options;

namespace Harrbor.Api.Endpoints;

/// <summary>
/// Read-only seedbox stats. One endpoint per source (qBittorrent, rclone, Swizzin), so that one failing doesn't hide the rest.
/// </summary>
public static class SeedboxEndpoints
{
    public static void MapSeedboxEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/seedbox").WithTags("Seedbox");

        group.MapGet("/stats", async (IQBittorrentClient client, CancellationToken ct) =>
        {
            var state = await UpstreamException.WrapAsync("qBittorrent", () => client.GetServerStateAsync(ct), ct);
            var torrents = await UpstreamException.WrapAsync("qBittorrent", () => client.GetTorrentListAsync(ct), ct);
            return new SeedboxStatsResponse(
                state.ConnectionStatus?.ToString().ToLowerInvariant(),
                state.DownloadSpeed, state.UploadSpeed,
                NullIfZero(state.DownloadSpeedLimit), NullIfZero(state.UploadSpeedLimit),
                state.DownloadedData, state.UploadedData,
                state.AllTimeDownloaded, state.AllTimeUploaded,
                state.GlobalRatio, state.TotalPeerConnections, state.FreeSpaceOnDisk,
                new TorrentTotals(
                    torrents.Count,
                    torrents.Sum(t => t.Size),
                    torrents.GroupBy(t => t.State).ToDictionary(g => g.Key, g => g.Count()),
                    torrents.GroupBy(t => t.Category ?? "")
                        .Select(g => new CategoryTotals(g.Key, g.Count(), g.Sum(t => t.Size)))
                        .OrderByDescending(c => c.Size).ToList()));
        }).WithSummary("Speeds, traffic totals and torrent totals from qBittorrent");

        group.MapGet("/disk", async (IRemoteStorageService remote, IOptions<JobOptions> jobs, CancellationToken ct) =>
        {
            var disks = new List<DiskResponse>();
            foreach (var path in jobs.Value.Definitions.Select(j => j.RemotePath).Where(p => p != "").Distinct())
            {
                var usage = await UpstreamException.WrapAsync("Seedbox", () => remote.GetDiskUsageAsync(path, ct), ct);
                disks.Add(new DiskResponse(path, usage.Total, usage.Used, usage.Free));
            }
            return disks;
        }).WithSummary("Usage of the filesystem behind each job's remote path")
            .WithDescription("This is the whole filesystem. On a shared seedbox, see /seedbox/quota for your own allowance.");

        group.MapGet("/quota", (SeedboxQuotaService quota, CancellationToken ct, bool refresh = false) => quota.GetDiskAsync(refresh, ct))
            .WithSummary("The account's disk quota, read from the Swizzin panel")
            .WithDescription("Kept for 24 hours, usage included; readAtUtc is its age. refresh=true reads it again.");

        group.MapGet("/traffic", (SeedboxQuotaService quota, CancellationToken ct, bool refresh = false) => quota.GetTrafficAsync(refresh, ct))
            .WithSummary("The account's traffic allowance, read from the Swizzin panel")
            .WithDescription("Kept for 24 hours, usage included; readAtUtc is its age. refresh=true reads it again.");
    }

    private static long? NullIfZero(long? value) => value is null or 0 ? null : value;
}
