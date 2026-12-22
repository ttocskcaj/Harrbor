using System.Collections.Concurrent;

namespace Harrbor.Services.Orchestration;

/// <param name="Id">The release Id, or a negative number for work that doesn't belong to a release.</param>
public sealed record RunningWork(int Id, string JobName, DateTime StartedAtUtc);

/// <summary>
/// Runs long phase work (a transfer, a conversion) in the background so the job loop doesn't wait for it.
/// Each piece of work gets its own DI scope, and therefore its own <c>HarrborDbContext</c>: a DbContext must
/// never be shared between concurrent tasks. Work is keyed by release Id, and a release runs at most once at a time.
/// </summary>
public abstract class BackgroundWorkTracker
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<int, Running> _running = new();

    private readonly Lock _startLock = new();

    private sealed record Running(string JobName, DateTime StartedAtUtc, Task Completion, CancellationTokenSource Cancellation);

    protected BackgroundWorkTracker(IServiceScopeFactory scopeFactory, ILogger logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>What the work is, for log messages (e.g. "transfer").</summary>
    protected abstract string WorkName { get; }

    /// <summary>How many pieces of work may run at once, across all jobs.</summary>
    protected virtual int MaxConcurrency => int.MaxValue;

    /// <summary>What is running now.</summary>
    public IReadOnlyList<RunningWork> GetRunning() =>
        _running.Select(r => new RunningWork(r.Key, r.Value.JobName, r.Value.StartedAtUtc)).ToList();

    public bool IsRunning(int releaseId) => _running.ContainsKey(releaseId);

    public int RunningCount => _running.Count;

    public int RunningCountForJob(string jobName) => _running.Values.Count(r => r.JobName == jobName);

    /// <summary>
    /// Starts <paramref name="work"/> in the background with a new DI scope. Returns false, without starting
    /// anything, if work for <paramref name="releaseId"/> is already running or the concurrency limit is reached.
    /// </summary>
    /// <remarks>
    /// Cancelling <paramref name="cancellationToken"/> (the host's stopping token) stops the work; it is then
    /// expected to leave the release InProgress for the startup reset. <paramref name="onCancelled"/> runs only
    /// when the work was stopped by <see cref="TryCancel"/>, in a new DI scope, to record that.
    /// </remarks>
    public bool TryStart(
        int releaseId,
        string jobName,
        Func<IServiceProvider, CancellationToken, Task> work,
        CancellationToken cancellationToken,
        Func<IServiceProvider, Task>? onCancelled = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_startLock)
        {
            if (_running.Count >= MaxConcurrency
                || !_running.TryAdd(releaseId, new Running(jobName, DateTime.UtcNow, completion.Task, cancellation)))
            {
                cancellation.Dispose();
                return false;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await work(scope.ServiceProvider, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Job '{JobName}': {Work} for release {ReleaseId} cancelled", jobName, WorkName, releaseId);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                _logger.LogInformation("Job '{JobName}': {Work} for release {ReleaseId} cancelled on request", jobName, WorkName, releaseId);
                if (onCancelled != null)
                    await RecordCancellationAsync(releaseId, jobName, onCancelled);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job '{JobName}': Background {Work} for release {ReleaseId} failed", jobName, WorkName, releaseId);
            }
            finally
            {
                _running.TryRemove(releaseId, out _);
                cancellation.Dispose();
                completion.TrySetResult();
            }
        }, CancellationToken.None);

        return true;
    }

    /// <summary>
    /// Stops the work for a release. Returns null if none is running, otherwise a task that completes when it has
    /// stopped and its outcome is recorded. The work may still finish normally if it was about to.
    /// </summary>
    public Task? TryCancel(int releaseId)
    {
        if (!_running.TryGetValue(releaseId, out var running))
            return null;

        try
        {
            running.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished in the meantime
        }
        return running.Completion;
    }

    private async Task RecordCancellationAsync(int releaseId, string jobName, Func<IServiceProvider, Task> onCancelled)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await onCancelled(scope.ServiceProvider);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job '{JobName}': Could not record the cancelled {Work} for release {ReleaseId}", jobName, WorkName, releaseId);
        }
    }

    /// <summary>Completes when all work running now has finished. Never throws.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_running.Values.Select(r => r.Completion));
}

/// <summary>Background rclone transfers, limited per job by <c>TransferParallelism</c>.</summary>
public sealed class TransferCoordinator(IServiceScopeFactory scopeFactory, ILogger<TransferCoordinator> logger)
    : BackgroundWorkTracker(scopeFactory, logger)
{
    protected override string WorkName => "transfer";
}

/// <summary>Background conversions: one at a time across all jobs, since conversion is I/O-heavy.</summary>
public sealed class ConversionCoordinator(IServiceScopeFactory scopeFactory, ILogger<ConversionCoordinator> logger)
    : BackgroundWorkTracker(scopeFactory, logger)
{
    protected override string WorkName => "conversion";

    protected override int MaxConcurrency => 1;
}
