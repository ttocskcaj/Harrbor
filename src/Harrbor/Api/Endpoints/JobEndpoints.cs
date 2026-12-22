using Harrbor.Api.Contracts;
using Harrbor.Configuration;
using Harrbor.Data;
using Harrbor.Services;
using Harrbor.Services.Clients;
using Harrbor.Services.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Harrbor.Api.Endpoints;

public static class JobEndpoints
{
    public static void MapJobEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/jobs").WithTags("Jobs");

        group.MapGet("/", async (IOptions<JobOptions> options, JobControl control, ReleaseReader reader, CancellationToken ct) =>
        {
            var jobs = new List<JobResponse>();
            foreach (var job in options.Value.Definitions)
                jobs.Add(await DescribeAsync(job, control, reader, ct));
            return jobs;
        }).WithSummary("List configured jobs and what they are doing");

        group.MapGet("/{name}", (string name, IOptions<JobOptions> options, JobControl control, ReleaseReader reader, CancellationToken ct) =>
            DescribeAsync(Find(options, name), control, reader, ct))
            .WithSummary("One job");

        group.MapPost("/{name}/run", async (string name, IOptions<JobOptions> options, JobControl control, ReleaseReader reader, CancellationToken ct) =>
        {
            var job = Find(options, name);
            if (!job.Enabled)
                throw new ConflictException($"Job '{name}' is disabled in the configuration");
            if (control.IsPaused(name))
                throw new ConflictException($"Job '{name}' is paused; resume it instead");
            control.Wake(name);
            return TypedResults.Accepted((string?)null, await DescribeAsync(job, control, reader, ct));
        }).WithSummary("Run a cycle now instead of waiting for the polling interval");

        group.MapPost("/{name}/pause", (string name, IOptions<JobOptions> options, JobControl control, ReleaseReader reader, HarrborDbContext db, CancellationToken ct) =>
            SetPausedAsync(name, true, options, control, reader, db, ct))
            .WithSummary("Stop starting new cycles, until resumed")
            .WithDescription("Survives restarts. A running cycle, transfer or conversion finishes.");

        group.MapPost("/{name}/resume", (string name, IOptions<JobOptions> options, JobControl control, ReleaseReader reader, HarrborDbContext db, CancellationToken ct) =>
            SetPausedAsync(name, false, options, control, reader, db, ct))
            .WithSummary("Undo pause and run a cycle now");

        group.MapGet("/{name}/queue", async (string name, IOptions<JobOptions> options, IMediaServiceResolver resolver, HarrborDbContext db, CancellationToken ct) =>
        {
            var job = Find(options, name);
            var service = resolver.GetServiceForJob(job);
            var queue = await UpstreamException.WrapAsync(job.ServiceType.ToString(), () => service.GetQueueAsync(ct), ct);
            var ids = queue.Select(q => q.DownloadId).Distinct().ToList();
            var tracked = await db.TrackedReleases.AsNoTracking()
                .Where(r => ids.Contains(r.DownloadId))
                .ToDictionaryAsync(r => r.DownloadId, r => r.Id, ct);
            return queue.Select(q => new QueueItemResponse(
                q.DownloadId, q.Title, q.Status, q.TrackedDownloadState, q.OutputPath,
                tracked.TryGetValue(q.DownloadId, out var id) ? id : null)).ToList();
        }).WithSummary("The Sonarr/Radarr queue this job works from");

        group.MapGet("/{name}/torrents", async (string name, IOptions<JobOptions> options, IQBittorrentClient client, HarrborDbContext db, CancellationToken ct) =>
        {
            var job = Find(options, name);
            var torrents = await UpstreamException.WrapAsync(
                "qBittorrent", () => client.GetTorrentListAsync(job.QBittorrentCategory, job.QBittorrentTags, ct), ct);
            return await TorrentEndpoints.DescribeAsync(torrents, db, ct);
        }).WithSummary("Torrents in the job's qBittorrent category");
    }

    private static JobDefinition Find(IOptions<JobOptions> options, string name) =>
        options.Value.Definitions.FirstOrDefault(j => j.Name == name) ?? throw new NotFoundException($"Job '{name}' not found");

    private static async Task<JobResponse> SetPausedAsync(
        string name, bool paused, IOptions<JobOptions> options, JobControl control, ReleaseReader reader, HarrborDbContext db, CancellationToken ct)
    {
        var job = Find(options, name);
        await control.SetPausedAsync(db, name, paused, ct);
        return await DescribeAsync(job, control, reader, ct);
    }

    private static async Task<JobResponse> DescribeAsync(JobDefinition job, JobControl control, ReleaseReader reader, CancellationToken ct)
    {
        var counts = await reader.CountAsync(job.Name, ct);
        var state = control.GetSnapshot(job.Name);
        return new JobResponse(
            JobDefinitionResponse.From(job),
            state.PausedAtUtc is { } paused ? DateTime.SpecifyKind(paused, DateTimeKind.Utc) : null,
            state.CurrentPhase, state.LastCycleStartedAtUtc, state.LastCycleCompletedAtUtc,
            state.LastCycleError, state.LastCycleErrorAtUtc, counts);
    }
}
