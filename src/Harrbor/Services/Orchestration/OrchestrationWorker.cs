using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Harrbor.Configuration;
using Harrbor.Data;
using Harrbor.Services.Orchestration.Phases;

namespace Harrbor.Services.Orchestration;

public class OrchestrationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<JobOptions> _jobOptions;
    private readonly TransferCoordinator _transfers;
    private readonly ConversionCoordinator _conversions;
    private readonly JobControl _jobControl;
    private readonly ILogger<OrchestrationWorker> _logger;

    public OrchestrationWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<JobOptions> jobOptions,
        TransferCoordinator transfers,
        ConversionCoordinator conversions,
        JobControl jobControl,
        ILogger<OrchestrationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _jobOptions = jobOptions;
        _transfers = transfers;
        _conversions = conversions;
        _jobControl = jobControl;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var enabledJobs = _jobOptions.Value.Definitions.Where(j => j.Enabled).ToList();

        if (enabledJobs.Count == 0)
        {
            _logger.LogWarning("No enabled jobs configured. OrchestrationWorker will not process any torrents.");
        }
        else
        {
            _logger.LogInformation(
                "OrchestrationWorker starting with {JobCount} enabled job(s): {JobNames}",
                enabledJobs.Count,
                string.Join(", ", enabledJobs.Select(j => j.Name)));
        }

        try
        {
            var tasks = enabledJobs.Select(job => RunJobLoopAsync(job, stoppingToken));
            await Task.WhenAll(tasks);

            // Without jobs, stay up for the conversions the API can start
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        finally
        {
            // Transfers and conversions run in the background with the same stopping token. Wait for them to
            // notice the cancellation, so they don't outlive the services they use.
            var running = _transfers.RunningCount + _conversions.RunningCount;
            if (running > 0)
                _logger.LogInformation("Waiting for {Count} running transfer(s)/conversion(s) to stop", running);
            await Task.WhenAll(_transfers.WhenIdleAsync(), _conversions.WhenIdleAsync());
        }

        _logger.LogInformation("OrchestrationWorker stopping");
    }

    private async Task RunJobLoopAsync(JobDefinition job, CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Job '{JobName}' starting with polling interval: {Interval}, service: {ServiceType}",
            job.Name,
            job.PollingInterval,
            job.ServiceType);

        // The first cycle runs immediately. A failing cycle, the first one included, is retried on the next one:
        // an unreachable service must not take the host (and the API) down.
        while (true)
        {
            if (_jobControl.IsPaused(job.Name))
                _logger.LogDebug("Job '{JobName}': Paused, skipping cycle", job.Name);
            else
                await RunCycleAsync(job, stoppingToken);

            await _jobControl.WaitForNextCycleAsync(job.Name, job.PollingInterval, stoppingToken);
        }
    }

    /// <summary>Runs one cycle under the job's lock and records its outcome. Throws only when stopping.</summary>
    private async Task RunCycleAsync(JobDefinition job, CancellationToken stoppingToken)
    {
        using var jobLock = await _jobControl.TryLockAsync(job.Name, Timeout.InfiniteTimeSpan, stoppingToken);

        _jobControl.CycleStarted(job.Name);
        string? error = null;
        try
        {
            await ReconcileJobAsync(job, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // Includes an HTTP client timeout, which is an OperationCanceledException too
            error = $"{_jobControl.GetSnapshot(job.Name).CurrentPhase}: {ex.Message}";
            _logger.LogError(ex, "Error during reconciliation for job '{JobName}'", job.Name);
        }
        finally
        {
            _jobControl.CycleEnded(job.Name, error);
        }
    }

    private async Task ReconcileJobAsync(JobDefinition job, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Job '{JobName}': Starting reconciliation cycle", job.Name);

        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var dbContext = services.GetRequiredService<HarrborDbContext>();

        // Get queue from Sonarr/Radarr and track new releases
        await RunPhaseAsync<IDiscoveryPhaseHandler>("discovery");
        // Check qBittorrent for completed downloads
        await RunPhaseAsync<IDownloadPhaseHandler>("download");
        // Start rclone transfers in the background
        await RunPhaseAsync<ITransferPhaseHandler>("transfer");
        // Unpack archives in staging
        await RunPhaseAsync<IExtractionPhaseHandler>("extraction");
        // Rewrite media files clients can't play (e.g. DV P7 -> 8.1), in the background
        await RunPhaseAsync<IConversionPhaseHandler>("conversion");
        // Move finished releases from the holding dir to where Sonarr/Radarr looks
        await RunPhaseAsync<IPublishPhaseHandler>("publish");
        // Check if Sonarr/Radarr has imported
        await RunPhaseAsync<IImportPhaseHandler>("import");
        // Delete files from staging
        await RunPhaseAsync<ICleanupPhaseHandler>("cleanup");
        // Change torrent category
        await RunPhaseAsync<IArchivalPhaseHandler>("archival");

        async Task RunPhaseAsync<THandler>(string phase) where THandler : IPhaseHandler
        {
            _jobControl.PhaseStarted(job.Name, phase);
            await services.GetRequiredService<THandler>().ExecuteAsync(job, dbContext, cancellationToken);
        }

        // Log summary of tracked releases for this job
        var summary = await dbContext.TrackedReleases
            .Where(r => r.JobName == job.Name)
            .GroupBy(r => new { r.DownloadStatus, r.TransferStatus, r.ExtractionStatus, r.ConversionStatus, Published = r.PublishedAtUtc != null, r.ImportStatus })
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        if (summary.Any())
        {
            _logger.LogDebug(
                "Job '{JobName}': Tracked releases summary: {Summary}",
                job.Name,
                string.Join(", ", summary.Select(s =>
                    $"[D:{s.Key.DownloadStatus}/T:{s.Key.TransferStatus}/E:{s.Key.ExtractionStatus}/C:{s.Key.ConversionStatus}/P:{(s.Key.Published ? "Yes" : "No")}/I:{s.Key.ImportStatus}]={s.Count}")));
        }

        _logger.LogDebug("Job '{JobName}': Reconciliation cycle completed", job.Name);
    }
}
