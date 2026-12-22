using Harrbor.Api.Contracts;
using Harrbor.Services.Conversion;

namespace Harrbor.Api.Endpoints;

public static class ConversionEndpoints
{
    public static void MapConversionEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/converters", (IEnumerable<IMediaConverter> converters) =>
            converters.Select(c => new ConverterResponse(c.Name, c.Extensions.ToList(), c.RequiredTools.ToList())).ToList())
            .WithTags("Conversions").WithSummary("Available converters");

        var group = api.MapGroup("/conversions").WithTags("Conversions");

        group.MapPost("/", async (StartConversionRequest request, ConversionRunService runs, CancellationToken ct) =>
        {
            var run = await runs.StartAsync(request.Path, request.Converters, request.DryRun, request.MinFileSizeBytes, ct);
            return TypedResults.Accepted($"/api/v1/conversions/{run.Id}", ConversionRunResponse.From(run));
        }).WithSummary("Run converters over a file or directory, e.g. an existing library")
            .WithDescription("Rewrites files in place unless dryRun is set. Runs are forgotten on restart.");

        group.MapGet("/", (ConversionRunService runs) => runs.GetAll().Select(ConversionRunResponse.From).ToList())
            .WithSummary("Recent runs, newest first");

        group.MapGet("/{id:int}", (int id, ConversionRunService runs) => ConversionRunResponse.From(runs.Get(id)))
            .WithSummary("One run and its outcome per file");

        group.MapPost("/{id:int}/cancel", async (int id, ConversionRunService runs, CancellationToken ct) =>
            ConversionRunResponse.From(await runs.CancelAsync(id, ct)))
            .WithSummary("Stop a run");
    }
}
