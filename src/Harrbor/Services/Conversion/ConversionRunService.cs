using System.Collections.Concurrent;
using Harrbor.Configuration;
using Harrbor.Data.Entities;
using Harrbor.Services.Orchestration;
using Microsoft.Extensions.Options;

namespace Harrbor.Services.Conversion;

public enum ConversionRunStatus
{
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed record ConversionRun(
    int Id,
    string Path,
    IReadOnlyList<string> Converters,
    bool DryRun,
    long MinFileSizeBytes,
    ConversionRunStatus Status,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc = null,
    ConversionResult? Result = null,
    string? Error = null);

/// <summary>
/// Runs converters over any path on request, like the <c>convert</c> CLI verb. Shares the single conversion slot with
/// the pipeline. Runs are kept in memory only: the most recent ones, until the next restart.
/// </summary>
public sealed class ConversionRunService
{
    private const string JobName = "(ad-hoc)";
    private const int MaxFinishedRuns = 100;

    private readonly ConversionCoordinator _coordinator;
    private readonly IConversionService _conversionService;
    private readonly ConverterRegistry _registry;
    private readonly ToolChecker _toolChecker;
    private readonly ConversionOptions _options;
    private readonly JobOptions _jobOptions;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ConversionRunService> _logger;
    private readonly ConcurrentDictionary<int, ConversionRun> _runs = new();
    private int _lastId;

    public ConversionRunService(
        ConversionCoordinator coordinator,
        IConversionService conversionService,
        ConverterRegistry registry,
        ToolChecker toolChecker,
        IOptions<ConversionOptions> options,
        IOptions<JobOptions> jobOptions,
        IHostApplicationLifetime lifetime,
        ILogger<ConversionRunService> logger)
    {
        _coordinator = coordinator;
        _conversionService = conversionService;
        _registry = registry;
        _toolChecker = toolChecker;
        _options = options.Value;
        _jobOptions = jobOptions.Value;
        _lifetime = lifetime;
        _logger = logger;
    }

    public IReadOnlyList<ConversionRun> GetAll() => _runs.Values.OrderByDescending(r => r.Id).ToList();

    public ConversionRun Get(int id) =>
        _runs.GetValueOrDefault(id) ?? throw new NotFoundException($"Conversion run {id} not found");

    /// <summary>Starts a run in the background. Throws a <see cref="RequestException"/> if it can't be started.</summary>
    public async Task<ConversionRun> StartAsync(
        string? path, IReadOnlyList<string>? converterNames, bool dryRun, long? minFileSizeBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new InvalidRequestException("'path' must be an absolute path");
        if (converterNames is not { Count: > 0 })
            throw new InvalidRequestException("'converters' must name at least one converter");
        if (minFileSizeBytes < 0)
            throw new InvalidRequestException("'minFileSizeBytes' must not be negative");

        path = Path.GetFullPath(path);
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new InvalidRequestException($"'{path}' doesn't exist");
        if (_jobOptions.Definitions.Any(j => OverlapsHoldingDirectory(path, j.StagingPath)))
            throw new InvalidRequestException("The path is in, or contains, a job's holding directory, which belongs to the pipeline. Give a more specific path, or restart the release from conversion");

        IReadOnlyList<IMediaConverter> converters;
        try
        {
            converters = _registry.Resolve(converterNames);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidRequestException(ex.Message);
        }

        dryRun |= _options.DryRun;
        if (!dryRun)
        {
            var problems = await _toolChecker.FindProblemsAsync(converters.SelectMany(c => c.RequiredTools), cancellationToken);
            if (problems.Count > 0)
                throw new ConflictException($"Missing tools: {string.Join("; ", problems)}");
        }

        var id = Interlocked.Increment(ref _lastId);
        var run = new ConversionRun(
            id, path, converters.Select(c => c.Name).ToList(), dryRun,
            minFileSizeBytes ?? _options.MinFileSizeBytes, ConversionRunStatus.Running, DateTime.UtcNow);
        _runs[id] = run;

        // Negative Ids keep these apart from releases
        var started = _coordinator.TryStart(
            -id,
            JobName,
            (_, ct) => ExecuteAsync(run, converters, ct),
            _lifetime.ApplicationStopping,
            _ =>
            {
                Finish(run with { Status = ConversionRunStatus.Cancelled });
                return Task.CompletedTask;
            });
        if (!started)
        {
            _runs.TryRemove(id, out _);
            throw new ConflictException("Another conversion is running; only one runs at a time");
        }

        _logger.LogInformation("Ad-hoc conversion {Id} started on {Path} (dry run: {DryRun})", id, path, dryRun);
        return run;
    }

    /// <summary>Stops a run. The file being converted is left as it was.</summary>
    public async Task<ConversionRun> CancelAsync(int id, CancellationToken cancellationToken)
    {
        Get(id);
        var stopped = _coordinator.TryCancel(-id) ?? throw new ConflictException($"Conversion run {id} has already finished");
        try
        {
            await stopped.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new ConflictException("Cancellation was requested, but the conversion hasn't stopped yet");
        }
        return Get(id);
    }

    private async Task ExecuteAsync(ConversionRun run, IReadOnlyList<IMediaConverter> converters, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _conversionService.ProcessAsync(
                run.Path, converters, new ConversionRunOptions(run.DryRun, run.MinFileSizeBytes), cancellationToken);
            Finish(run with
            {
                Status = result.Success ? ConversionRunStatus.Completed : ConversionRunStatus.Failed,
                Result = result,
                Error = result.FirstError
            });
            _logger.LogInformation("Ad-hoc conversion {Id} finished: {Summary}", run.Id, result.Summary);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Finish(run with { Status = ConversionRunStatus.Failed, Error = ex.Message });
            _logger.LogError(ex, "Ad-hoc conversion {Id} failed", run.Id);
        }
    }

    private void Finish(ConversionRun run)
    {
        _runs[run.Id] = run with { CompletedAtUtc = DateTime.UtcNow };
        foreach (var old in _runs.Values.Where(r => r.Status != ConversionRunStatus.Running).OrderByDescending(r => r.Id).Skip(MaxFinishedRuns))
            _runs.TryRemove(old.Id, out _);
    }

    private static bool OverlapsHoldingDirectory(string path, string stagingPath)
    {
        if (string.IsNullOrEmpty(stagingPath))
            return false;
        var holding = Path.GetFullPath(Path.Combine(stagingPath, TrackedRelease.HoldingDirectoryName));
        path = path.TrimEnd('/') + "/";
        holding += "/";
        return path.StartsWith(holding, StringComparison.Ordinal) || holding.StartsWith(path, StringComparison.Ordinal);
    }
}
