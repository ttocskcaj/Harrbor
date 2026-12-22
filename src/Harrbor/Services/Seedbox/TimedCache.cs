namespace Harrbor.Services.Seedbox;

/// <summary>Keeps one value in memory for a while. A failed read isn't kept.</summary>
public sealed class TimedCache<T>(TimeSpan duration, TimeProvider timeProvider) : IDisposable where T : class
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private (DateTime ReadAtUtc, T Value)? _cached;

    /// <param name="refresh">Read it again even if the kept value is recent enough.</param>
    public async Task<(DateTime ReadAtUtc, T Value)> GetAsync(bool refresh, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        // One read at a time; whoever waited gets the value just read
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (refresh || _cached == null || now - _cached.Value.ReadAtUtc >= duration)
                _cached = (now, await read());
            return _cached.Value;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();
}
