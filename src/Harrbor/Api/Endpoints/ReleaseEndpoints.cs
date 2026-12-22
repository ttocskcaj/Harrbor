using Harrbor.Api.Contracts;
using Harrbor.Services;
using Harrbor.Services.ReleaseManagement;

namespace Harrbor.Api.Endpoints;

public static class ReleaseEndpoints
{
    public static void MapReleaseEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/releases").WithTags("Releases");

        group.MapGet("/", async (
            ReleaseReader reader, CancellationToken ct,
            string? job, string? stage, bool? failed, bool? held, string? search,
            string? sort, bool descending = true, int page = 1, int pageSize = 50) =>
        {
            Requests.CheckPaging(page, pageSize);
            return await reader.ListAsync(
                new ReleaseFilter(job, Requests.ParseEnum<ReleaseStage>("stage", stage), failed, held, search),
                Requests.ParseEnum<ReleaseSort>("sort", sort) ?? ReleaseSort.CreatedAt, descending, page, pageSize, ct);
        }).WithSummary("List releases");

        group.MapGet("/{id:int}", (int id, ReleaseReader reader, CancellationToken ct) => reader.GetAsync(id, ct))
            .WithSummary("Everything about one release, including which actions its state allows");

        group.MapDelete("/{id:int}", async (int id, ReleaseActionService actions, CancellationToken ct, bool deleteFiles = false) =>
        {
            await actions.DeleteAsync(id, deleteFiles, ct);
            return TypedResults.NoContent();
        }).WithSummary("Stop tracking a release")
            .WithDescription("If the download is still in the Sonarr/Radarr queue it is discovered again and starts over. Use hold to make Harrbor leave it alone.");

        group.MapPost("/{id:int}/retry", async (int id, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.RetryAsync(id, ct)))
            .WithSummary("Retry whatever failed");

        group.MapPost("/{id:int}/restart", async (int id, RestartRequest request, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.RestartAsync(id, request.From ?? throw Missing("from"), ct)))
            .WithSummary("Start again from an earlier phase");

        group.MapPost("/{id:int}/complete", async (int id, CompleteRequest request, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.CompleteAsync(id, request.Phase ?? throw Missing("phase"), ct)))
            .WithSummary("Mark the current phase as done by hand")
            .WithDescription("Completing the import phase makes Harrbor delete the staged files.");

        group.MapPost("/{id:int}/cancel", async (int id, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.CancelAsync(id, ct)))
            .WithSummary("Stop the running transfer or conversion");

        group.MapPost("/{id:int}/hold", async (int id, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.SetHeldAsync(id, held: true, ct)))
            .WithSummary("Make every phase skip the release");

        group.MapPost("/{id:int}/unhold", async (int id, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            reader.ToDetail(await actions.SetHeldAsync(id, held: false, ct)))
            .WithSummary("Let the release continue");

        group.MapPost("/{id:int}/trigger-import", async (int id, ReleaseActionService actions, ReleaseReader reader, CancellationToken ct) =>
            TypedResults.Accepted((string?)null, reader.ToDetail(await actions.TriggerImportAsync(id, ct))))
            .WithSummary("Ask Sonarr/Radarr to import the published files now");

        group.MapPost("/retry-failed", async (RetryFailedRequest? request, ReleaseActionService actions, CancellationToken ct) =>
        {
            var results = await actions.RetryFailedAsync(request?.Job, request?.Stage, ct);
            return new RetryFailedResponse(results.Count(r => r.Retried), results.Count(r => !r.Retried), results);
        }).WithSummary("Retry every failed release, optionally of one job or at one stage");
    }

    private static InvalidRequestException Missing(string field) => new($"'{field}' is required");
}
