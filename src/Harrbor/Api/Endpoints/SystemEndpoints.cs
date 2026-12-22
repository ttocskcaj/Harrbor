using System.Diagnostics;
using System.Reflection;
using Harrbor.Api.Contracts;
using Harrbor.Configuration;
using Harrbor.Data;
using Harrbor.Services.Conversion;
using Harrbor.Services.Orchestration;
using Harrbor.Services.RemoteStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Harrbor.Api.Endpoints;

public static class SystemEndpoints
{
    private static readonly DateTime StartedAtUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();

    // Set by the Docker image; a local build has no meaningful version
    private static readonly string Version =
        Environment.GetEnvironmentVariable("HARRBOR_VERSION") is { Length: > 0 } version
            ? version
            : typeof(SystemEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static void MapSystemEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("").WithTags("System");

        group.MapGet("/status", async (
            IOptions<JobOptions> jobs, JobControl control, ReleaseReader reader,
            TransferCoordinator transfers, ConversionCoordinator conversions, CancellationToken ct) =>
            new StatusResponse(
                Version, StartedAtUtc, (long)(DateTime.UtcNow - StartedAtUtc).TotalSeconds,
                jobs.Value.Definitions
                    .Select(j => new JobStatusSummary(j.Name, j.Enabled, control.IsPaused(j.Name), control.GetSnapshot(j.Name).LastCycleError))
                    .ToList(),
                transfers.RunningCount, conversions.RunningCount,
                await reader.CountAsync(null, ct)))
            .WithSummary("Overview: jobs, running work, releases per stage");

        group.MapGet("/health", GetHealthAsync)
            .WithSummary("Check every dependency now")
            .WithDescription("Always answers 200; read 'status'. The unauthenticated /health endpoints are for container probes.");

        group.MapGet("/config", GetConfig).WithSummary("The configuration in use, without credentials");

        group.MapGet("/activity", GetActivityAsync).WithSummary("Transfers and conversions running now");
    }

    private static async Task<HealthResponse> GetHealthAsync(
        HealthCheckService healthChecks, RemoteStorageMonitor remoteStorage, IOptions<JobOptions> jobs,
        ConverterRegistry registry, ToolChecker toolChecker, CancellationToken ct)
    {
        var reportTask = healthChecks.CheckHealthAsync(ct);
        var remoteTask = remoteStorage.GetLastAsync(ct);
        var toolsTask = MeasureAsync("converter-tools", async () =>
        {
            var tools = jobs.Value.Definitions.Where(j => j.Enabled).SelectMany(j => j.Converters)
                .SelectMany(name => registry.TryGet(name, out var converter) ? converter.RequiredTools : []);
            var problems = await toolChecker.FindProblemsAsync(tools, ct);
            return problems.Count == 0 ? null : string.Join("; ", problems);
        });

        var report = await reportTask;
        var remote = await remoteTask;
        var checks = report.Entries
            .Select(e => new HealthCheckEntry(
                e.Key, e.Value.Status.ToString(), e.Value.Description ?? e.Value.Exception?.Message, e.Value.Duration.TotalMilliseconds))
            .Append(Entry("remote-storage", remote.Problem, remote.Duration) with { CheckedAtUtc = remote.CheckedAtUtc })
            .Append(await toolsTask)
            .ToList();
        var healthy = nameof(HealthStatus.Healthy);
        return new HealthResponse(checks.All(c => c.Status == healthy) ? healthy : nameof(HealthStatus.Unhealthy), checks);
    }

    /// <param name="check">Returns the problem, or null if there is none.</param>
    private static async Task<HealthCheckEntry> MeasureAsync(string name, Func<Task<string?>> check)
    {
        var stopwatch = Stopwatch.StartNew();
        string? problem;
        try
        {
            problem = await check();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problem = ex.Message;
        }
        return Entry(name, problem, stopwatch.Elapsed);
    }

    private static HealthCheckEntry Entry(string name, string? problem, TimeSpan duration) => new(
        name, problem == null ? nameof(HealthStatus.Healthy) : nameof(HealthStatus.Unhealthy), problem, duration.TotalMilliseconds);

    private static ConfigResponse GetConfig(
        IOptions<HarrborOptions> harrbor, IOptions<QBittorrentOptions> qBittorrent, IOptions<SonarrOptions> sonarr,
        IOptions<RadarrOptions> radarr, IOptions<RemoteStorageOptions> remote, IOptions<SeedboxOptions> seedbox, IOptions<ConversionOptions> conversion,
        IOptions<JobOptions> jobs)
    {
        var (q, s, r, rs, c) = (qBittorrent.Value, sonarr.Value, radarr.Value, remote.Value, conversion.Value);
        return new ConfigResponse(
            harrbor.Value.DataPath,
            new QBittorrentConfig(WithoutUserInfo(q.BaseUrl), !string.IsNullOrEmpty(q.Password)),
            new MediaServiceConfig(WithoutUserInfo(s.BaseUrl), s.Enabled, !string.IsNullOrEmpty(s.ApiKey)),
            new MediaServiceConfig(WithoutUserInfo(r.BaseUrl), r.Enabled, !string.IsNullOrEmpty(r.ApiKey)),
            new RemoteStorageConfig(
                rs.Host, rs.Port, rs.User, !string.IsNullOrEmpty(rs.Password), !string.IsNullOrEmpty(rs.KeyFile),
                rs.UseAgent, rs.Transfers, rs.Checkers, rs.AdditionalFlags.Count),
            new SeedboxConfig(
                string.IsNullOrWhiteSpace(seedbox.Value.SwizzinUrl) ? null : WithoutUserInfo(seedbox.Value.SwizzinUrl)),
            new ConversionConfig(c.DryRun, c.ScratchPath, c.MinFileSizeBytes, c.DurationToleranceSeconds, c.Tools),
            jobs.Value.Definitions.Select(JobDefinitionResponse.From).ToList());
    }

    /// <summary>A URL may carry a username and password; those must not be shown.</summary>
    private static string WithoutUserInfo(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped) : "(invalid URL)";

    private static async Task<ActivityResponse> GetActivityAsync(
        HarrborDbContext db, TransferCoordinator transfers, ConversionCoordinator conversions,
        ConversionRunService runs, TransferProgressStore progress, CancellationToken ct)
    {
        var runningTransfers = transfers.GetRunning();
        var runningConversions = conversions.GetRunning();
        var ids = runningTransfers.Concat(runningConversions).Select(w => w.Id).Where(id => id > 0).ToList();
        var releases = await db.TrackedReleases.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var adHoc = runs.GetAll().ToDictionary(r => r.Id);

        return new ActivityResponse(
            runningTransfers.Where(w => releases.ContainsKey(w.Id))
                .Select(w => new TransferActivity(
                    w.Id, releases[w.Id].Name, w.JobName, w.StartedAtUtc,
                    TransferProgressResponse.From(progress.Get(releases[w.Id].GetHoldingItemPath()))))
                .ToList(),
            runningConversions
                .Where(w => w.Id > 0 ? releases.ContainsKey(w.Id) : adHoc.ContainsKey(-w.Id))
                .Select(w => w.Id > 0
                    ? new ConversionActivity(w.Id, null, releases[w.Id].Name, w.JobName, w.StartedAtUtc)
                    : new ConversionActivity(null, -w.Id, adHoc[-w.Id].Path, null, w.StartedAtUtc))
                .ToList());
    }
}
