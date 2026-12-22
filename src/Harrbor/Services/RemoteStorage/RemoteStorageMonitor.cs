using System.Diagnostics;

namespace Harrbor.Services.RemoteStorage;

/// <param name="Problem">Null if the connection works.</param>
public sealed record RemoteStorageCheck(DateTime CheckedAtUtc, string? Problem, TimeSpan Duration);

/// <summary>
/// Tests the seedbox connection in the background and keeps the last result. A test can take 10 seconds or more,
/// which is too long for whoever asks for Harrbor's health.
/// </summary>
public sealed class RemoteStorageMonitor(
    IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<RemoteStorageMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(1);

    private readonly TaskCompletionSource _firstCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile RemoteStorageCheck? _last;

    /// <summary>The last result. Only waits when there is none yet, just after a start.</summary>
    public async Task<RemoteStorageCheck> GetLastAsync(CancellationToken cancellationToken)
    {
        await _firstCheck.Task.WaitAsync(cancellationToken);
        return _last!;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await CheckAsync(stoppingToken);
                await Task.Delay(Interval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>Tests the connection now and keeps the result.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(CheckTimeout, timeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var stopwatch = Stopwatch.StartNew();
        string? problem;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IRemoteStorageService>().TestConnectionAsync(either.Token);
            problem = result.Success ? null : result.Error ?? "Connection failed";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            problem = limit.IsCancellationRequested ? $"No answer within {CheckTimeout.TotalSeconds:0} s" : ex.Message;
        }

        if (problem != null && _last?.Problem == null)
            logger.LogWarning("The seedbox connection test failed: {Problem}", problem);
        _last = new RemoteStorageCheck(timeProvider.GetUtcNow().UtcDateTime, problem, stopwatch.Elapsed);
        _firstCheck.TrySetResult();
    }
}
