namespace Harrbor.Services;

/// <summary>A request that can't be carried out, with a message for the person who made it.</summary>
public abstract class RequestException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The request itself is wrong.</summary>
public class InvalidRequestException(string message) : RequestException(message);

/// <summary>What the request refers to doesn't exist.</summary>
public class NotFoundException(string message) : RequestException(message);

/// <summary>The request isn't allowed in the current state.</summary>
public class ConflictException(string message) : RequestException(message);

/// <summary>An external service (qBittorrent, Sonarr, Radarr) failed.</summary>
public class UpstreamException(string message, Exception? inner = null) : RequestException(message, inner)
{
    /// <summary>Runs a call to an external service and reports any failure of it as an <see cref="UpstreamException"/>.</summary>
    public static async Task<T> WrapAsync<T>(string service, Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpstreamException($"{service} request failed: {ex.Message}", ex);
        }
    }

    public static Task WrapAsync(string service, Func<Task> call, CancellationToken cancellationToken) =>
        WrapAsync(service, async () =>
        {
            await call();
            return true;
        }, cancellationToken);
}
