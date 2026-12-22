using System.Security.Cryptography;
using System.Text;
using Harrbor.Configuration;
using Microsoft.Extensions.Options;

namespace Harrbor.Api;

/// <summary>
/// Lets a request through only if its <c>X-Api-Key</c> header holds the configured key. Runs before anything else
/// looks at the request, so it also covers unknown routes and malformed bodies.
/// </summary>
public class ApiKeyMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Api-Key";

    public async Task InvokeAsync(HttpContext context, IOptionsMonitor<ApiOptions> options)
    {
        var expected = options.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(expected))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "The API is disabled because no key is configured. Set Api:ApiKey.").ExecuteAsync(context);
            return;
        }

        if (!Matches(context.Request.Headers[HeaderName].ToString(), expected))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                detail: $"Missing or wrong {HeaderName} header").ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    // Hashing first gives inputs of equal length, so the comparison time says nothing about the key
    private static bool Matches(string actual, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(actual)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
