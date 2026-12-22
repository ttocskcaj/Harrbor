using Harrbor.Services;
using Microsoft.AspNetCore.Diagnostics;

namespace Harrbor.Api;

/// <summary>Turns a <see cref="RequestException"/> into a ProblemDetails response. Anything else becomes a plain 500.</summary>
public class ApiExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        int? status = exception switch
        {
            InvalidRequestException => StatusCodes.Status400BadRequest,
            NotFoundException => StatusCodes.Status404NotFound,
            ConflictException => StatusCodes.Status409Conflict,
            UpstreamException => StatusCodes.Status502BadGateway,
            _ => null
        };
        if (status == null)
            return false;

        await Results.Problem(statusCode: status, detail: exception.Message).ExecuteAsync(context);
        return true;
    }
}
