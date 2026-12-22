using System.Net;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Harrbor.Services.Conversion;
using Harrbor.Services.Processes;
using Harrbor.Tests.Helpers;
using QBittorrent.Client;
using Xunit;

namespace Harrbor.Tests.Api;

public class ConversionAndTorrentEndpointTests : ApiTestBase
{
    private const string Runs = "/api/v1/conversions";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // Outside staging: a path that contains a holding directory is refused
    private string Library => Directory.CreateDirectory(Path.Combine(Factory.Root, "library")).FullName;

    private object Request(bool dryRun = false) => new { path = Library, converters = new[] { "DoviP7ToP81" }, dryRun, minFileSizeBytes = 5 };

    [Fact]
    public async Task Converters_AreListed()
    {
        var converters = await Client.GetJsonAsync("/api/v1/converters");
        converters[0].GetProperty("name").GetString().Should().Be("DoviP7ToP81");
        converters[0].GetProperty("requiredTools").GetArrayLength().Should().BePositive();
    }

    [Fact]
    public async Task ARun_ReportsItsOutcome()
    {
        A.CallTo(() => Factory.Conversion.ProcessAsync(A<string>.That.EndsWith("/library"), A<IReadOnlyList<IMediaConverter>>._, new ConversionRunOptions(true, 5), A<CancellationToken>._))
            .Returns(new ConversionResult([new ConversionOutcome("/x.mkv", "DoviP7ToP81", ConversionOutcomeKind.WouldConvert)], TimeSpan.Zero));

        var started = await Client.PostAsync(Runs, Request(dryRun: true));
        await ShouldBeAsync(started, HttpStatusCode.Accepted);

        var run = await Client.WaitForAsync(started.Headers.Location!.ToString(), r => r.GetProperty("status").GetString() == "completed");
        run.GetProperty("outcomes")[0].GetProperty("kind").GetString().Should().Be("wouldConvert");
        (await Client.GetJsonAsync(Runs)).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task OnlyOneRunAtATime_AndItCanBeCancelled()
    {
        A.CallTo(() => Factory.Conversion.ProcessAsync(A<string>._, A<IReadOnlyList<IMediaConverter>>._, A<ConversionRunOptions>._, A<CancellationToken>._))
            .ReturnsLazily(async (string _, IReadOnlyList<IMediaConverter> _, ConversionRunOptions _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ConversionResult([], TimeSpan.Zero);
            });
        var id = (await ShouldBeAsync(await Client.PostAsync(Runs, Request()), HttpStatusCode.Accepted)).GetProperty("id").GetInt32();

        await ShouldBeProblemAsync(await Client.PostAsync(Runs, Request()), HttpStatusCode.Conflict, "one runs at a time");
        (await Client.GetJsonAsync("/api/v1/activity")).GetProperty("conversions")[0].GetProperty("conversionId").GetInt32().Should().Be(id);

        var cancelled = await ShouldBeAsync(await Client.PostAsync($"{Runs}/{id}/cancel"), HttpStatusCode.OK);
        cancelled.GetProperty("status").GetString().Should().Be("cancelled");
        await ShouldBeProblemAsync(await Client.PostAsync($"{Runs}/{id}/cancel"), HttpStatusCode.Conflict, "finished");
        await ShouldBeAsync(await Client.PostAsync(Runs, Request()), HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ARunThatCannotStart_SaysWhy()
    {
        async Task Refused(object body, string detail) =>
            await ShouldBeProblemAsync(await Client.PostAsync(Runs, body), HttpStatusCode.BadRequest, detail);

        await Refused(new { path = "relative", converters = new[] { "DoviP7ToP81" } }, "absolute");
        await Refused(new { path = "/does/not/exist", converters = new[] { "DoviP7ToP81" } }, "doesn't exist");
        await Refused(new { path = Library }, "'converters'");
        await Refused(new { path = Library, converters = new[] { "Nope" } }, "Unknown media converter");
        await Refused(new { path = Factory.Stage("X", published: false), converters = new[] { "DoviP7ToP81" } }, "holding directory");
        foreach (var parent in new[] { Factory.Staging, Factory.Staging + "/", Factory.Root, "/" })
            await Refused(new { path = parent, converters = new[] { "DoviP7ToP81" } }, "holding directory");
        await ShouldBeProblemAsync(await Client.GetAsync($"{Runs}/99", _ct), HttpStatusCode.NotFound);

        A.CallTo(() => Factory.Processes.RunAsync(A<ProcessSpec>._, A<CancellationToken>._)).Throws(new IOException("not installed"));
        await ShouldBeProblemAsync(await Client.PostAsync(Runs, Request()), HttpStatusCode.Conflict, "Missing tools");
    }

    [Fact]
    public async Task Torrents_CanBeReadRecategorisedAndDeleted()
    {
        var torrent = new TorrentInfo { Hash = Hash, Name = "Show", Progress = 0.5, State = TorrentState.Downloading };
        A.CallTo(() => Factory.QBittorrent.GetTorrentAsync(Hash, A<CancellationToken>._)).Returns(torrent);
        A.CallTo(() => Factory.QBittorrent.GetTorrentListAsync("tv-sonarr", A<IReadOnlyList<string>>._, A<CancellationToken>._)).Returns([torrent]);
        A.CallTo(() => Factory.QBittorrent.GetCategoriesAsync(A<CancellationToken>._)).Returns(["a", "b"]);

        (await Client.GetJsonAsync($"{JobUrl}/torrents"))[0].GetProperty("hash").GetString().Should().Be(Hash);
        (await Client.GetJsonAsync("/api/v1/torrents/categories")).GetArrayLength().Should().Be(2);
        (await Client.GetJsonAsync($"/api/v1/torrents/{Hash}")).GetProperty("state").GetString().Should().Be("downloading");

        var put = new StringContent("""{"category":"new"}""", null, "application/json");
        await ShouldBeAsync(await Client.PutAsync($"/api/v1/torrents/{Hash}/category", put, _ct), HttpStatusCode.NoContent);
        A.CallTo(() => Factory.QBittorrent.EnsureCategoryExistsAsync("new", A<CancellationToken>._)).MustHaveHappened()
            .Then(A.CallTo(() => Factory.QBittorrent.SetCategoryAsync(Hash, "new", A<CancellationToken>._)).MustHaveHappened());

        await ShouldBeAsync(await Client.DeleteAsync($"/api/v1/torrents/{Hash}", _ct), HttpStatusCode.NoContent);
        A.CallTo(() => Factory.QBittorrent.DeleteTorrentAsync(Hash, false, A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task TorrentErrors()
    {
        await ShouldBeProblemAsync(await Client.DeleteAsync("/api/v1/torrents/all", _ct), HttpStatusCode.BadRequest, "hash");
        await ShouldBeProblemAsync(await Client.GetAsync($"/api/v1/torrents/{Hash}", _ct), HttpStatusCode.NotFound);

        A.CallTo(() => Factory.QBittorrent.GetTorrentAsync(Hash, A<CancellationToken>._)).Throws(new HttpRequestException("refused"));
        await ShouldBeProblemAsync(await Client.GetAsync($"/api/v1/torrents/{Hash}", _ct), HttpStatusCode.BadGateway, "qBittorrent");
    }
}
