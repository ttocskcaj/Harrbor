using System.Net;
using System.Text.Json;
using FluentAssertions;
using Harrbor.Data.Entities;
using Harrbor.Tests.Helpers;
using Xunit;

namespace Harrbor.Tests.Api;

/// <summary>Program.cs sets Serilog's static logger, so hosts must not start in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class ApiCollection
{
    public const string Name = "API";
}

[Collection(ApiCollection.Name)]
public abstract class ApiTestBase : IAsyncLifetime
{
    protected const string Hash = "0123456789ABCDEF0123456789ABCDEF01234567";
    protected const string JobUrl = $"/api/v1/jobs/{HarrborApiFactory.JobName}";

    protected HarrborApiFactory Factory { get; init; } = new();
    protected HttpClient Client { get; private set; } = null!;

    public virtual async ValueTask InitializeAsync()
    {
        Client = Factory.CreateApiClient();
        await Client.WaitForIdleJobAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
    }

    protected static string Url(int id, string action = "") => $"/api/v1/releases/{id}{(action == "" ? "" : "/" + action)}";

    /// <summary>A release that has completed every phase before <paramref name="stage"/>.</summary>
    protected static TrackedReleaseBuilder At(string stage, string name = "Show.S01")
    {
        var order = new[] { "download", "transfer", "extraction", "conversion", "publish", "import", "cleanup", "archival", "completed" };
        var n = Array.IndexOf(order, stage);
        var builder = new TrackedReleaseBuilder()
            .WithDownloadId(Hash).WithName(name).WithRemotePath($"/downloads/tv/{name}")
            .WithDownloadStatus(n > 0 ? DownloadStatus.Completed : DownloadStatus.Pending)
            .WithTransferStatus(n > 1 ? TransferStatus.Completed : TransferStatus.Pending)
            .WithExtractionStatus(n > 2 ? ExtractionStatus.Completed : ExtractionStatus.Pending)
            .WithConversionStatus(n > 3 ? ConversionStatus.Skipped : ConversionStatus.Pending)
            .WithImportStatus(n > 5 ? ImportStatus.Completed : ImportStatus.Pending)
            .WithCleanupStatus(n > 6 ? CleanupStatus.Completed : CleanupStatus.Pending)
            .WithArchivalStatus(n > 7 ? ArchivalStatus.Completed : ArchivalStatus.Pending);
        return n > 4 ? builder.WithPublishedAtUtc(DateTime.UtcNow) : builder;
    }

    /// <summary>Pauses the job, so that a request's effect can be checked before a cycle acts on it.</summary>
    protected async Task PauseAsync() => (await Client.PostAsync($"{JobUrl}/pause")).EnsureSuccessStatusCode();

    protected static async Task<JsonElement> ShouldBeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, "the body was: {0}", body);
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    protected static async Task ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string? detail = null)
    {
        var json = await ShouldBeAsync(response, status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        json.GetProperty("status").GetInt32().Should().Be((int)status);
        if (detail != null)
            json.GetProperty("detail").GetString().Should().Contain(detail);
    }
}
