using System.Net;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Harrbor.Data.Entities;
using Harrbor.Services.Clients.Models;
using Harrbor.Services.Orchestration.Phases;
using Harrbor.Services.RemoteStorage;
using Harrbor.Tests.Helpers;
using QBittorrent.Client;
using Xunit;

namespace Harrbor.Tests.Api;

public class ReleaseEndpointTests : ApiTestBase
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static string? Stage(JsonElement release) => release.GetProperty("stage").GetString();

    private static string? Status(JsonElement release, string phase) => release.GetProperty("statuses").GetProperty(phase).GetString();

    private static IEnumerable<string?> Actions(JsonElement release) =>
        release.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString());

    /// <summary>Runs cycles until the release satisfies the condition.</summary>
    private async Task<JsonElement> RunUntilAsync(int id, Func<JsonElement, bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            var release = await Client.GetJsonAsync(Url(id));
            if (condition(release))
                return release;
            await Client.PostAsync($"{JobUrl}/run");
            await Task.Delay(20, _ct);
        }
        throw new TimeoutException($"Condition not met: {await Client.GetJsonAsync(Url(id))}");
    }

    private void TransfersWriteAFile() =>
        A.CallTo(() => Factory.Remote.TransferAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .ReturnsLazily((string _, string destination, CancellationToken _) =>
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "file.mkv"), "x");
                return new TransferResult(true, 1);
            });

    private void TransfersBlock() =>
        A.CallTo(() => Factory.Remote.TransferAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .ReturnsLazily(async (string _, string _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new TransferResult(true);
            });

    [Fact]
    public async Task AQueuedRelease_GoesFromDiscoveryToArchival()
    {
        TransfersWriteAFile();
        Factory.SetQueue(new QueueItem(Hash, "Show.S01", "completed", null, "/downloads/tv/Show.S01"));
        A.CallTo(() => Factory.QBittorrent.GetTorrentAsync(Hash, A<CancellationToken>._)).Returns(new TorrentInfo
        {
            Hash = Hash, Name = "Show.S01", Progress = 1, SavePath = "/downloads/tv", ContentPath = "/downloads/tv/Show.S01"
        });
        await Client.PostAsync($"{JobUrl}/run");
        var list = await Client.WaitForAsync("/api/v1/releases", j => j.GetProperty("total").GetInt32() == 1);
        var id = list.GetProperty("items")[0].GetProperty("id").GetInt32();

        var release = await RunUntilAsync(id, r => Stage(r) == "import");
        var final = release.GetProperty("paths").GetProperty("final");
        final.GetProperty("path").GetString().Should().Be(Path.Combine(Factory.Staging, "Show.S01"));
        final.GetProperty("exists").GetBoolean().Should().BeTrue();
        release.GetProperty("timestamps").GetProperty("publishedAtUtc").GetString().Should().EndWith("Z");

        A.CallTo(() => Factory.Sonarr.HasImportedAsync(Hash, A<CancellationToken>._)).Returns(true);
        A.CallTo(() => Factory.Sonarr.IsDownloadInQueueAsync(Hash, A<CancellationToken>._)).Returns(false);
        await RunUntilAsync(id, r => Stage(r) == "completed");
        Directory.Exists(Path.Combine(Factory.Staging, "Show.S01")).Should().BeFalse();
        A.CallTo(() => Factory.QBittorrent.SetCategoryAsync(Hash, "tv-archived", A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task ATransferOutOfRetries_StaysFailed_UntilRetried()
    {
        A.CallTo(() => Factory.Remote.TransferAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(new TransferResult(false, Error: "no space left"));
        var id = await Factory.SeedAsync(At("transfer"));

        var failed = await RunUntilAsync(id, r => r.GetProperty("errorCount").GetInt32() == 2 && !r.GetProperty("running").GetBoolean());
        failed.GetProperty("failed").GetBoolean().Should().BeTrue();
        failed.GetProperty("lastError").GetString().Should().Be("no space left");
        failed.GetProperty("nextRetryAtUtc").ValueKind.Should().Be(JsonValueKind.Null);
        Actions(failed).Should().Contain("retry");

        TransfersWriteAFile();
        var retried = await ShouldBeAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.OK);
        retried.GetProperty("errorCount").GetInt32().Should().Be(0);
        retried.GetProperty("lastError").ValueKind.Should().Be(JsonValueKind.Null);
        await RunUntilAsync(id, r => Stage(r) == "import");
    }

    [Fact]
    public async Task Cancel_StopsTheTransfer_AndItStaysStopped()
    {
        TransfersBlock();
        var id = await Factory.SeedAsync(At("transfer"));
        var running = await RunUntilAsync(id, r => r.GetProperty("running").GetBoolean());
        Actions(running).Should().BeEquivalentTo("hold", "cancel");
        (await Client.GetJsonAsync("/api/v1/activity")).GetProperty("transfers")[0].GetProperty("releaseId").GetInt32().Should().Be(id);
        foreach (var action in new[] { "retry", "trigger-import" })
            await ShouldBeProblemAsync(await Client.PostAsync(Url(id, action)), HttpStatusCode.Conflict, "running");
        await ShouldBeProblemAsync(await Client.DeleteAsync(Url(id), _ct), HttpStatusCode.Conflict, "running");

        var cancelled = await ShouldBeAsync(await Client.PostAsync(Url(id, "cancel")), HttpStatusCode.OK);
        Status(cancelled, "transfer").Should().Be("failed");
        cancelled.GetProperty("lastError").GetString().Should().Be("Transfer cancelled");
        cancelled.GetProperty("running").GetBoolean().Should().BeFalse();
        cancelled.GetProperty("nextRetryAtUtc").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "cancel")), HttpStatusCode.Conflict, "No transfer");
    }

    [Fact]
    public async Task ShuttingDownDuringATransfer_IsNotACancel()
    {
        TransfersBlock();
        var id = await Factory.SeedAsync(At("transfer"));
        await RunUntilAsync(id, r => r.GetProperty("running").GetBoolean());

        await using var restarted = new HarrborApiFactory(Factory.Root);
        A.CallTo(() => restarted.Remote.TransferAsync(A<string>._, A<string>._, A<CancellationToken>._)).Returns(new TransferResult(true));
        await Factory.Services.GetRequiredHost().StopAsync(_ct);
        using var client = restarted.CreateApiClient();

        await client.WaitForAsync(Url(id), r => Status(r, "transfer") == "completed" && r.GetProperty("errorCount").GetInt32() == 0);
    }

    [Fact]
    public async Task Hold_MakesPhasesSkipTheRelease_UntilUnheld()
    {
        TransfersWriteAFile();
        await PauseAsync();
        var id = await Factory.SeedAsync(At("transfer"));
        var held = await ShouldBeAsync(await Client.PostAsync(Url(id, "hold")), HttpStatusCode.OK);
        Actions(held).Should().Contain("unhold").And.NotContain("hold");

        var before = (await Client.GetJsonAsync(JobUrl)).GetProperty("lastCycleCompletedAtUtc").GetString();
        await Client.PostAsync($"{JobUrl}/resume");
        await Client.WaitForAsync(JobUrl, j => j.GetProperty("lastCycleCompletedAtUtc").GetString() != before
            && j.GetProperty("currentPhase").ValueKind == JsonValueKind.Null);
        A.CallTo(() => Factory.Remote.TransferAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();

        await ShouldBeAsync(await Client.PostAsync(Url(id, "unhold")), HttpStatusCode.OK);
        await RunUntilAsync(id, r => Stage(r) == "import");
    }

    [Fact]
    public async Task HeldReleases_AreSkippedByEveryPhase()
    {
        A.CallTo(() => Factory.Sonarr.IsDownloadInQueueAsync(A<string>._, A<CancellationToken>._)).Returns(false);
        A.CallTo(() => Factory.Sonarr.HasImportedAsync(A<string>._, A<CancellationToken>._)).Returns(true);
        A.CallTo(() => Factory.QBittorrent.GetTorrentAsync(A<string>._, A<CancellationToken>._)).Returns(new TorrentInfo { Name = "x", Progress = 1 });
        TransfersWriteAFile();
        await PauseAsync();
        var stages = new[] { "download", "transfer", "extraction", "conversion", "publish", "import", "cleanup", "archival" };
        var ids = new Dictionary<int, string>();
        foreach (var stage in stages)
        {
            Factory.Stage(stage, published: false);
            ids[await Factory.SeedAsync(At(stage, stage).WithDownloadId(stage), r => r.HeldAtUtc = DateTime.UtcNow)] = stage;
        }

        var before = (await Client.GetJsonAsync(JobUrl)).GetProperty("lastCycleCompletedAtUtc").GetString();
        await Client.PostAsync($"{JobUrl}/resume");
        await Client.WaitForAsync(JobUrl, j => j.GetProperty("lastCycleCompletedAtUtc").GetString() != before);

        foreach (var (id, stage) in ids)
            Stage(await Client.GetJsonAsync(Url(id))).Should().Be(stage);
        // The same releases do move once they aren't held
        foreach (var (id, stage) in ids)
        {
            await Client.PostAsync(Url(id, "unhold"));
            await RunUntilAsync(id, r => Stage(r) != stage);
        }
    }

    [Fact]
    public async Task RetryOfATimedOutImport_StartsTheTimeoutAgain()
    {
        A.CallTo(() => Factory.Sonarr.IsDownloadInQueueAsync(Hash, A<CancellationToken>._)).Returns(true);
        var id = await Factory.SeedAsync(At("import"), r => r.PublishedAtUtc = DateTime.UtcNow.AddDays(-30));
        await RunUntilAsync(id, r => Status(r, "import") == "failed");

        await ShouldBeAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.OK);
        var before = (await Client.GetJsonAsync(JobUrl)).GetProperty("lastCycleCompletedAtUtc").GetString();
        await Client.PostAsync($"{JobUrl}/run");
        await Client.WaitForAsync(JobUrl, j => j.GetProperty("lastCycleCompletedAtUtc").GetString() != before);

        Status(await Client.GetJsonAsync(Url(id)), "import").Should().Be("pending");
    }

    [Fact]
    public async Task RetryOfAFailedConversion_MovesThePublishedFilesBack()
    {
        await PauseAsync();
        var final = Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("import").WithConversionStatus(ConversionStatus.Failed).WithLastError("ffmpeg"));

        var release = await ShouldBeAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.OK);

        Stage(release).Should().Be("conversion");
        Directory.Exists(final).Should().BeFalse();
        File.Exists(Path.Combine(Factory.Staging, ".harrbor", "Show.S01", "file.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("extraction", "extraction")]
    [InlineData("cleanup", "cleanup")]
    [InlineData("archival", "archival")]
    public async Task Retry_ResetsTheFailedPhase(string stage, string phase)
    {
        await PauseAsync();
        var id = await Factory.SeedAsync(At(stage), r =>
        {
            if (stage == "extraction") r.ExtractionStatus = ExtractionStatus.Failed;
            if (stage == "cleanup") r.CleanupStatus = CleanupStatus.Failed;
            if (stage == "archival") r.ArchivalStatus = ArchivalStatus.Failed;
        });

        var release = await ShouldBeAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.OK);

        Status(release, phase).Should().Be("pending");
        release.GetProperty("failed").GetBoolean().Should().BeFalse();
        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.Conflict, "Nothing has failed");
    }

    [Fact]
    public async Task AStuckPublish_IsReportedAsFailed()
    {
        Factory.Stage("Show.S01", published: false);
        Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("publish"));

        var stuck = await RunUntilAsync(id, r => r.GetProperty("failed").GetBoolean());
        Stage(stuck).Should().Be("publish");
        stuck.GetProperty("lastError").GetString().Should().StartWith(PublishPhaseHandler.ErrorPrefix).And.Contain("already exists");
        (await Client.GetJsonAsync("/api/v1/releases?failed=true&stage=publish")).GetProperty("total").GetInt32().Should().Be(1);

        Directory.Delete(Path.Combine(Factory.Staging, "Show.S01"), recursive: true);
        var published = await RunUntilAsync(id, r => Stage(r) == "import");
        published.GetProperty("lastError").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task RestartFromTransfer_DeletesThePublishedCopy()
    {
        await PauseAsync();
        var final = Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("import"));

        var release = await ShouldBeAsync(await Client.PostAsync(Url(id, "restart"), new { from = "transfer" }), HttpStatusCode.OK);

        Stage(release).Should().Be("transfer");
        Status(release, "extraction").Should().Be("pending");
        Directory.Exists(final).Should().BeFalse();
    }

    [Fact]
    public async Task RestartFromTransfer_DeletesDamagedUnpublishedFiles_ButRetryKeepsThem()
    {
        await PauseAsync();
        var holding = Factory.Stage("Show.S01", published: false);
        var id = await Factory.SeedAsync(At("transfer").WithTransferStatus(TransferStatus.Failed));

        await ShouldBeAsync(await Client.PostAsync(Url(id, "retry")), HttpStatusCode.OK);
        Directory.Exists(holding).Should().BeTrue();
        await ShouldBeAsync(await Client.PostAsync(Url(id, "restart"), new { from = "transfer" }), HttpStatusCode.OK);
        Directory.Exists(holding).Should().BeFalse();
    }

    [Theory]
    [InlineData("transfer")]
    [InlineData("download")]
    public async Task Restart_KeepsTheStagedFiles_UnlessTheyCanBeTransferredAgain(string from)
    {
        await PauseAsync();
        var final = Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("import"));

        A.CallTo(() => Factory.Remote.GetItemKindAsync(A<string>._, A<CancellationToken>._)).Returns(RemoteItemKind.Missing);
        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "restart"), new { from }), HttpStatusCode.Conflict, "only copy");
        A.CallTo(() => Factory.Remote.GetItemKindAsync(A<string>._, A<CancellationToken>._)).Throws(new RemoteStorageUnavailableException("refused"));
        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "restart"), new { from }), HttpStatusCode.BadGateway, "refused");

        Directory.Exists(final).Should().BeTrue();
        Stage(await Client.GetJsonAsync(Url(id))).Should().Be("import");
    }

    [Fact]
    public async Task TimeOnHoldOrPaused_DoesNotCountTowardsTheImportTimeout()
    {
        await PauseAsync();
        var now = DateTime.UtcNow;
        var held = await Factory.SeedAsync(At("import", "Held").WithPublishedAtUtc(now.AddDays(-5).AddHours(-1)), r => r.HeldAtUtc = now.AddDays(-5));
        var paused = await Factory.SeedAsync(At("import", "Paused").WithDownloadId("B").WithPublishedAtUtc(now.AddDays(-5).AddHours(-1)));
        var late = await Factory.SeedAsync(At("import", "Late").WithDownloadId("C").WithPublishedAtUtc(now.AddDays(-9)));
        await Factory.WithDbAsync(async db =>
        {
            (await db.JobStates.FindAsync(HarrborApiFactory.JobName))!.PausedAtUtc = now.AddDays(-5);
            return await db.SaveChangesAsync();
        });

        await Client.PostAsync(Url(held, "unhold"));
        await Client.PostAsync($"{JobUrl}/resume");

        // Timed out before the pause, so it still fails; that also shows the import phase has run
        await Client.WaitForAsync(Url(late), r => Status(r, "import") == "failed");
        await Client.WaitForAsync(JobUrl, j => j.GetProperty("currentPhase").ValueKind == JsonValueKind.Null);
        Status(await Client.GetJsonAsync(Url(held)), "import").Should().Be("pending");
        Status(await Client.GetJsonAsync(Url(paused)), "import").Should().Be("pending");
    }

    [Fact]
    public async Task Restart_Refusals()
    {
        await PauseAsync();
        var imported = await Factory.SeedAsync(At("cleanup"));
        await ShouldBeProblemAsync(await Client.PostAsync(Url(imported, "restart"), new { from = "download" }), HttpStatusCode.Conflict, "already imported");

        var filesGone = await Factory.SeedAsync(At("import", "Gone").WithDownloadId("B"));
        await ShouldBeProblemAsync(await Client.PostAsync(Url(filesGone, "restart"), new { from = "extraction" }), HttpStatusCode.Conflict, "no longer exist");

        await ShouldBeProblemAsync(await Client.PostAsync(Url(filesGone, "restart")), HttpStatusCode.BadRequest, "'from' is required");
        await ShouldBeProblemAsync(await Client.PostAsync(Url(filesGone, "restart"), new { from = "nonsense" }), HttpStatusCode.BadRequest);
        await ShouldBeProblemAsync(await Client.PostAsync(Url(9999, "restart"), new { from = "download" }), HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/downloads/..")]
    [InlineData("/downloads/.harrbor")]
    public async Task AnUnusableItemName_NeverTouchesStaging(string remotePath)
    {
        await PauseAsync();
        var bystander = Factory.Stage("Bystander", published: true);
        var id = await Factory.SeedAsync(At("import").WithRemotePath(remotePath));

        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "restart"), new { from = "transfer" }), HttpStatusCode.Conflict, "Won't touch");
        await ShouldBeProblemAsync(await Client.DeleteAsync(Url(id) + "?deleteFiles=true", _ct), HttpStatusCode.Conflict, "Won't touch");

        Directory.Exists(bystander).Should().BeTrue();
        Directory.Exists(Path.Combine(Factory.Staging, ".harrbor")).Should().BeTrue();
    }

    [Fact]
    public async Task FilesSharedWithAnotherRelease_AreNotDeleted()
    {
        await PauseAsync();
        var final = Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("import"));
        var other = await Factory.SeedAsync(At("import").WithDownloadId("B"));

        await ShouldBeProblemAsync(await Client.DeleteAsync(Url(id) + "?deleteFiles=true", _ct), HttpStatusCode.Conflict, $"release {other}");
        Directory.Exists(final).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_RemovesTheRecord_AndTheFilesOnlyIfAsked(bool deleteFiles)
    {
        await PauseAsync();
        var final = Factory.Stage("Show.S01", published: true);
        var id = await Factory.SeedAsync(At("import"));

        await ShouldBeAsync(await Client.DeleteAsync($"{Url(id)}?deleteFiles={deleteFiles}", _ct), HttpStatusCode.NoContent);

        Directory.Exists(final).Should().Be(!deleteFiles);
        await ShouldBeProblemAsync(await Client.GetAsync(Url(id), _ct), HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("extraction", "conversion")]
    [InlineData("conversion", "publish")]
    [InlineData("import", "cleanup")]
    [InlineData("cleanup", "archival")]
    [InlineData("archival", "completed")]
    public async Task Complete_AdvancesOnlyTheCurrentStage(string phase, string next)
    {
        await PauseAsync();
        var id = await Factory.SeedAsync(At(phase).WithErrorCount(3).WithLastError("x"));

        var release = await ShouldBeAsync(await Client.PostAsync(Url(id, "complete"), new { phase }), HttpStatusCode.OK);
        Stage(release).Should().Be(next);
        release.GetProperty("errorCount").GetInt32().Should().Be(0);

        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "complete"), new { phase }), HttpStatusCode.Conflict, "current stage");
    }

    [Fact]
    public async Task TriggerImport_UsesThePathTheServiceSees()
    {
        await PauseAsync();
        Factory.SetQueue(new QueueItem(Hash, "Show.S01", "completed", "importPending", "/tv/Show.S01"));
        var id = await Factory.SeedAsync(At("import").WithImportStatus(ImportStatus.Failed));

        var release = await ShouldBeAsync(await Client.PostAsync(Url(id, "trigger-import")), HttpStatusCode.Accepted);

        Status(release, "import").Should().Be("pending");
        A.CallTo(() => Factory.Sonarr.TriggerImportScanAsync("/tv/Show.S01", Hash, A<CancellationToken>._)).MustHaveHappenedOnceExactly();

        A.CallTo(() => Factory.Sonarr.TriggerImportScanAsync(A<string>._, A<string>._, A<CancellationToken>._)).Throws(new HttpRequestException("500"));
        await ShouldBeProblemAsync(await Client.PostAsync(Url(id, "trigger-import")), HttpStatusCode.BadGateway, "Sonarr");
    }

    [Fact]
    public async Task RetryFailed_ReportsEachRelease_AndHonoursFilters()
    {
        await PauseAsync();
        var transfer = await Factory.SeedAsync(At("transfer").WithTransferStatus(TransferStatus.Failed));
        await Factory.SeedAsync(At("import", "B").WithDownloadId("B").WithImportStatus(ImportStatus.Failed));
        await Factory.SeedAsync(At("import", "C").WithDownloadId("C"));

        var first = await ShouldBeAsync(await Client.PostAsync("/api/v1/releases/retry-failed", new { stage = "transfer" }), HttpStatusCode.OK);
        first.GetProperty("retried").GetInt32().Should().Be(1);
        first.GetProperty("results")[0].GetProperty("releaseId").GetInt32().Should().Be(transfer);

        var rest = await ShouldBeAsync(await Client.PostAsync("/api/v1/releases/retry-failed"), HttpStatusCode.OK);
        rest.GetProperty("retried").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task List_FiltersSortsAndPages()
    {
        await PauseAsync();
        await Factory.SeedAsync(At("import", "Beta").WithDownloadId("B"));
        await Factory.SeedAsync(At("transfer", "Alpha").WithDownloadId("A").WithTransferStatus(TransferStatus.Failed));
        await Factory.SeedAsync(At("completed", "Gamma").WithDownloadId("C"), r => r.HeldAtUtc = DateTime.UtcNow);

        async Task<string?[]> Names(string query) => (await Client.GetJsonAsync("/api/v1/releases?" + query))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToArray();

        (await Names("sort=name&descending=false")).Should().Equal("Alpha", "Beta", "Gamma");
        (await Names("sort=name&descending=false&pageSize=1&page=2")).Should().Equal("Beta");
        (await Names("stage=import")).Should().Equal("Beta");
        (await Names("failed=true")).Should().Equal("Alpha");
        (await Names("failed=false&sort=name")).Should().Equal("Gamma", "Beta");
        (await Names("held=true")).Should().Equal("Gamma");
        (await Names("search=ALP")).Should().Equal("Alpha");
        (await Names("job=nope")).Should().BeEmpty();

        foreach (var bad in new[] { "stage=nope", "stage=1", "page=0", "pageSize=201", "sort=nope", "failed=maybe" })
            await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/releases?" + bad, _ct), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LastError_NeverShowsRcloneCredentials()
    {
        await PauseAsync();
        var id = await Factory.SeedAsync(At("transfer").WithTransferStatus(TransferStatus.Failed)
            .WithLastError("failed: \":sftp,host=h,pass=OBSCURED,key_file_pass=ALSO:/x\""));
        var body = (await Client.GetJsonAsync(Url(id))).ToString();
        body.Should().Contain("REDACTED").And.NotContain("OBSCURED").And.NotContain("ALSO");
    }
}

internal static class HostExtensions
{
    public static Microsoft.Extensions.Hosting.IHost GetRequiredHost(this IServiceProvider services) =>
        Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.Hosting.IHost>(services);
}
