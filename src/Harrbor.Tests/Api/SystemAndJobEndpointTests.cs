using System.Net;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Harrbor.Data.Entities;
using Harrbor.Services.Clients.Models;
using Harrbor.Services.RemoteStorage;
using Harrbor.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harrbor.Tests.Api;

public class SystemAndJobEndpointTests : ApiTestBase
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Status_CountsReleasesPerStage()
    {
        await PauseAsync();
        await Factory.SeedAsync(At("import"), r => r.HeldAtUtc = DateTime.UtcNow);
        await Factory.SeedAsync(At("transfer", "Other").WithDownloadId("B"), r => r.TransferStatus = TransferStatus.Failed);

        var status = await Client.GetJsonAsync("/api/v1/status");

        status.GetProperty("jobs")[0].GetProperty("paused").GetBoolean().Should().BeTrue();
        var releases = status.GetProperty("releases");
        releases.GetProperty("total").GetInt32().Should().Be(2);
        releases.GetProperty("failed").GetInt32().Should().Be(1);
        releases.GetProperty("held").GetInt32().Should().Be(1);
        releases.GetProperty("byStage").GetProperty("import").GetInt32().Should().Be(1);
        releases.GetProperty("byStage").GetProperty("transfer").GetInt32().Should().Be(1);
        releases.GetProperty("byStage").GetProperty("download").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Health_ReportsEachDependency()
    {
        A.CallTo(() => Factory.Remote.TestConnectionAsync(A<CancellationToken>._))
            .Returns(new RemoteStorageConnectionResult(false, "connection refused"));
        await Factory.Services.GetRequiredService<RemoteStorageMonitor>().CheckAsync(_ct);

        var health = await Client.GetJsonAsync("/api/v1/health");

        health.GetProperty("status").GetString().Should().Be("Unhealthy");
        var checks = health.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        checks.Keys.Should().BeEquivalentTo("database", "qbittorrent", "sonarr", "radarr", "remote-storage", "converter-tools");
        checks["database"].GetProperty("status").GetString().Should().Be("Healthy");
        checks["remote-storage"].GetProperty("description").GetString().Should().Be("connection refused");
        checks["remote-storage"].GetProperty("checkedAtUtc").GetString().Should().EndWith("Z");
        checks["database"].GetProperty("checkedAtUtc").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Jobs_AreListed_AndUnknownOnesAre404()
    {
        var job = (await Client.GetJsonAsync("/api/v1/jobs"))[0];
        job.GetProperty("definition").GetProperty("name").GetString().Should().Be("tv");
        job.GetProperty("lastCycleError").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/jobs/nope", _ct), HttpStatusCode.NotFound, "nope");
        await ShouldBeProblemAsync(await Client.PostAsync("/api/v1/jobs/nope/pause"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Run_StartsACycleNow()
    {
        Factory.SetQueue(new QueueItem(Hash, "Show.S01", "downloading", null, "/downloads/tv/Show.S01"));

        await ShouldBeAsync(await Client.PostAsync($"{JobUrl}/run"), HttpStatusCode.Accepted);

        var list = await Client.WaitForAsync("/api/v1/releases", j => j.GetProperty("total").GetInt32() == 1);
        list.GetProperty("items")[0].GetProperty("stage").GetString().Should().Be("download");
    }

    [Fact]
    public async Task Pause_StopsCycles_AcrossARestart_UntilResumed()
    {
        await PauseAsync();
        await ShouldBeProblemAsync(await Client.PostAsync($"{JobUrl}/run"), HttpStatusCode.Conflict, "paused");

        await using var restarted = new HarrborApiFactory(Factory.Root);
        using var client = restarted.CreateApiClient();
        (await client.GetJsonAsync(JobUrl)).GetProperty("pausedAtUtc").GetString().Should().EndWith("Z");
        A.CallTo(() => restarted.Sonarr.GetQueueAsync(A<CancellationToken>._)).MustNotHaveHappened();

        await ShouldBeAsync(await client.PostAsync($"{JobUrl}/resume"), HttpStatusCode.OK);
        await client.WaitForIdleJobAsync();
        A.CallTo(() => restarted.Sonarr.GetQueueAsync(A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task Run_OfADisabledJob_Is409()
    {
        await using var factory = new HarrborApiFactory { Configure = (_, job) => job["Enabled"] = false };
        using var client = factory.CreateApiClient();
        await ShouldBeProblemAsync(await client.PostAsync($"{JobUrl}/run"), HttpStatusCode.Conflict, "disabled");
    }

    [Fact]
    public async Task FirstCycleFailing_LeavesTheApiUp_AndIsReported()
    {
        await using var factory = new HarrborApiFactory();
        A.CallTo(() => factory.Sonarr.GetQueueAsync(A<CancellationToken>._)).Throws(new HttpRequestException("Sonarr is down"));
        using var client = factory.CreateApiClient();

        var job = await client.WaitForIdleJobAsync();
        job.GetProperty("lastCycleError").GetString().Should().Be("discovery: Sonarr is down");

        factory.SetQueue();
        await client.PostAsync($"{JobUrl}/run");
        await client.WaitForAsync(JobUrl, j => j.GetProperty("lastCycleError").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Queue_LinksTrackedReleases_AndReportsAnUnreachableService()
    {
        await PauseAsync();
        var id = await Factory.SeedAsync(At("import"));
        Factory.SetQueue(
            new QueueItem(Hash, "Show.S01", "completed", "importPending", "/tv/Show.S01"),
            new QueueItem("OTHER", "Other", "downloading", null, null));

        var queue = await Client.GetJsonAsync($"{JobUrl}/queue");
        queue[0].GetProperty("releaseId").GetInt32().Should().Be(id);
        queue[1].GetProperty("releaseId").ValueKind.Should().Be(JsonValueKind.Null);

        A.CallTo(() => Factory.Sonarr.GetQueueAsync(A<CancellationToken>._)).Throws(new TaskCanceledException("timed out"));
        await ShouldBeProblemAsync(await Client.GetAsync($"{JobUrl}/queue", _ct), HttpStatusCode.BadGateway, "Sonarr");
    }
}
