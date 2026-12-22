using System.Collections.Concurrent;
using Harrbor.Data;
using Harrbor.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Harrbor.Services.Orchestration;

/// <summary>A point-in-time copy of a job's runtime state.</summary>
public sealed record JobRuntimeSnapshot(
    DateTime? PausedAtUtc,
    string? CurrentPhase,
    DateTime? LastCycleStartedAtUtc,
    DateTime? LastCycleCompletedAtUtc,
    string? LastCycleError,
    DateTime? LastCycleErrorAtUtc);

/// <summary>
/// Runtime control over job loops: wake a job early, pause it, lock it, and see what its last cycle did.
/// </summary>
/// <remarks>
/// A reconciliation cycle holds the job's lock while it runs, because it keeps release rows loaded across slow calls.
/// Anything else that changes a release's status must take the same lock (<see cref="TryLockAsync"/>).
/// Background transfers and conversions don't hold it; check their coordinator instead.
/// </remarks>
public sealed class JobControl
{
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    private sealed class Job
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public readonly SemaphoreSlim Wake = new(0, 1);
        public JobRuntimeSnapshot State = new(null, null, null, null, null, null);

        public void Update(Func<JobRuntimeSnapshot, JobRuntimeSnapshot> change)
        {
            lock (Lock)
                State = change(State);
        }
    }

    private Job For(string jobName) => _jobs.GetOrAdd(jobName, _ => new Job());

    public JobRuntimeSnapshot GetSnapshot(string jobName) => For(jobName).State;

    public bool IsPaused(string jobName) => For(jobName).State.PausedAtUtc != null;

    /// <summary>Loads the saved paused flags. Call once at startup, before the job loops run.</summary>
    public async Task LoadAsync(HarrborDbContext dbContext, CancellationToken cancellationToken = default)
    {
        foreach (var state in await dbContext.JobStates.AsNoTracking().ToListAsync(cancellationToken))
            For(state.JobName).Update(s => s with { PausedAtUtc = state.PausedAtUtc });
    }

    /// <summary>
    /// Pauses or resumes a job and saves it. A cycle that is already running finishes, as do running transfers
    /// and conversions; no new cycle starts while paused.
    /// </summary>
    public async Task SetPausedAsync(HarrborDbContext dbContext, string jobName, bool paused, CancellationToken cancellationToken = default)
    {
        var state = await dbContext.JobStates.FirstOrDefaultAsync(s => s.JobName == jobName, cancellationToken);
        if (state == null)
        {
            state = new JobState { JobName = jobName };
            dbContext.JobStates.Add(state);
        }

        if (!paused && state.PausedAtUtc is { } pausedAt)
        {
            var waiting = await dbContext.TrackedReleases.ActiveReleases(jobName)
                .Where(r => r.PublishedAtUtc != null && r.ImportStatus == ImportStatus.Pending)
                .ToListAsync(cancellationToken);
            foreach (var release in waiting)
                release.ExtendImportTimeout(pausedAt);
        }

        state.PausedAtUtc = paused ? state.PausedAtUtc ?? DateTime.UtcNow : null;
        await dbContext.SaveChangesAsync(cancellationToken);

        For(jobName).Update(s => s with { PausedAtUtc = state.PausedAtUtc });
        if (!paused)
            Wake(jobName);
    }

    /// <summary>
    /// Makes the job run a cycle now instead of at the end of its polling interval. If a cycle is running,
    /// another one follows it. Repeated calls before the job wakes count as one.
    /// </summary>
    public void Wake(string jobName)
    {
        try
        {
            For(jobName).Wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled
        }
    }

    /// <summary>Waits for <see cref="Wake"/> or the end of <paramref name="interval"/>, whichever is first.</summary>
    public Task WaitForNextCycleAsync(string jobName, TimeSpan interval, CancellationToken cancellationToken) =>
        For(jobName).Wake.WaitAsync(interval, cancellationToken);

    /// <summary>
    /// Takes the job's lock, waiting for a running cycle to finish. Returns null if it isn't free within
    /// <paramref name="timeout"/>. Dispose the result to release the lock.
    /// </summary>
    public async Task<IDisposable?> TryLockAsync(string jobName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var job = For(jobName);
        return await job.Lock.WaitAsync(timeout, cancellationToken) ? new Releaser(job.Lock) : null;
    }

    public void CycleStarted(string jobName) =>
        For(jobName).Update(s => s with { LastCycleStartedAtUtc = DateTime.UtcNow });

    public void PhaseStarted(string jobName, string phase) =>
        For(jobName).Update(s => s with { CurrentPhase = phase });

    /// <summary>Records the end of a cycle. <paramref name="error"/> is null if every phase ran.</summary>
    public void CycleEnded(string jobName, string? error)
    {
        var now = DateTime.UtcNow;
        For(jobName).Update(s => s with
        {
            CurrentPhase = null,
            LastCycleCompletedAtUtc = now,
            LastCycleError = error,
            LastCycleErrorAtUtc = error == null ? null : now
        });
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
