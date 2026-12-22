using System.Net;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Harrbor.Services.RemoteStorage;
using Harrbor.Services.Seedbox;
using Harrbor.Tests.Helpers;
using QBittorrent.Client;
using Xunit;

namespace Harrbor.Tests.Api;

public class SeedboxEndpointTests : ApiTestBase
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private void SetTorrents(params TorrentInfo[] torrents) =>
        A.CallTo(() => Factory.QBittorrent.GetTorrentListAsync(A<CancellationToken>._)).Returns(torrents);

    private static TorrentInfo[] SomeTorrents() =>
    [
        new() { Hash = Hash, Name = "Alpha", Size = 100, Category = "tv", State = TorrentState.Uploading, UploadSpeed = 5, AddedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        new() { Hash = "B", Name = "Beta", Size = 300, Category = "", State = TorrentState.Downloading, AddedOn = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) },
        new() { Hash = "C", Name = "Gamma", Size = 200, Category = "tv", State = TorrentState.Uploading, AddedOn = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) }
    ];

    [Fact]
    public async Task Stats_CombineTheServerStateWithTorrentTotals()
    {
        SetTorrents(SomeTorrents());
        A.CallTo(() => Factory.QBittorrent.GetServerStateAsync(A<CancellationToken>._)).Returns(new GlobalTransferExtendedInfo
        {
            UploadSpeed = 42, UploadSpeedLimit = 0, DownloadSpeedLimit = 1000, AllTimeUploaded = 9999, FreeSpaceOnDisk = 777
        });

        var stats = await Client.GetJsonAsync("/api/v1/seedbox/stats");

        stats.GetProperty("uploadSpeed").GetInt64().Should().Be(42);
        stats.GetProperty("uploadSpeedLimit").ValueKind.Should().Be(JsonValueKind.Null, "0 means unlimited");
        stats.GetProperty("downloadSpeedLimit").GetInt64().Should().Be(1000);
        stats.GetProperty("allTimeUploaded").GetInt64().Should().Be(9999);
        stats.GetProperty("freeSpaceOnDisk").GetInt64().Should().Be(777);
        var torrents = stats.GetProperty("torrents");
        torrents.GetProperty("count").GetInt32().Should().Be(3);
        torrents.GetProperty("size").GetInt64().Should().Be(600);
        torrents.GetProperty("byState").GetProperty("uploading").GetInt32().Should().Be(2);
        torrents.GetProperty("byCategory").GetArrayLength().Should().Be(2);

        A.CallTo(() => Factory.QBittorrent.GetServerStateAsync(A<CancellationToken>._)).Throws(new HttpRequestException("refused"));
        await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/seedbox/stats", _ct), HttpStatusCode.BadGateway, "qBittorrent");
    }

    [Fact]
    public async Task Disk_ReportsTheFilesystemOfEachRemotePath()
    {
        A.CallTo(() => Factory.Remote.GetDiskUsageAsync("/downloads/tv", A<CancellationToken>._)).Returns(new RemoteDiskUsage(100, 60, 40));

        var disk = (await Client.GetJsonAsync("/api/v1/seedbox/disk"))[0];
        disk.GetProperty("path").GetString().Should().Be("/downloads/tv");
        disk.GetProperty("usedBytes").GetInt64().Should().Be(60);

        A.CallTo(() => Factory.Remote.GetDiskUsageAsync(A<string>._, A<CancellationToken>._)).Throws(new RemoteStorageUnavailableException("no df"));
        await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/seedbox/disk", _ct), HttpStatusCode.BadGateway, "no df");
    }

    [Theory]
    [InlineData("quota")]
    [InlineData("traffic")]
    public async Task Quotas_AreReadOnce_UntilRefreshed_AndFailuresAreNotKept(string endpoint)
    {
        var url = $"/api/v1/seedbox/{endpoint}";
        var read = () => endpoint == "quota"
            ? A.CallTo(() => Factory.Swizzin.GetDiskQuotaAsync(A<CancellationToken>._))
            : A.CallTo(() => Factory.Swizzin.GetTrafficAsync(A<CancellationToken>._));

        read().Throws(new HttpRequestException("answered 401"));
        await ShouldBeProblemAsync(await Client.GetAsync(url, _ct), HttpStatusCode.BadGateway, "answered 401");

        read().Returns(new QuotaUsage(1, 8, 7, 12.5));
        var quota = await Client.GetJsonAsync(url);
        quota.GetProperty("usedPercent").GetDouble().Should().Be(12.5);
        quota.GetProperty("readAtUtc").GetString().Should().EndWith("Z");

        read().Returns(new QuotaUsage(2, 8, 6, 25));
        (await Client.GetJsonAsync(url)).GetProperty("usedBytes").GetInt64().Should().Be(1);
        (await Client.GetJsonAsync(url + "?refresh=true")).GetProperty("usedBytes").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task Quotas_WithoutAPanel_Are409()
    {
        await using var factory = new HarrborApiFactory { Configure = (config, _) => config.Remove("Seedbox") };
        using var client = factory.CreateApiClient();
        foreach (var endpoint in new[] { "quota", "traffic" })
            await ShouldBeProblemAsync(await client.GetAsync($"/api/v1/seedbox/{endpoint}", _ct), HttpStatusCode.Conflict, "SwizzinUrl");
    }

    [Fact]
    public async Task Torrents_AreFilteredSortedPagedAndLinked()
    {
        await PauseAsync();
        var release = await Factory.SeedAsync(At("import"));
        SetTorrents(SomeTorrents());

        async Task<string?[]> Names(string query) => (await Client.GetJsonAsync("/api/v1/torrents?" + query))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToArray();

        (await Names("")).Should().Equal("Beta", "Gamma", "Alpha");
        (await Names("sort=size&descending=false&pageSize=1&page=2")).Should().Equal("Gamma");
        (await Names("category=tv&sort=name&descending=false")).Should().Equal("Alpha", "Gamma");
        (await Names("state=downloading")).Should().Equal("Beta");
        (await Names("search=amm")).Should().Equal("Gamma");
        (await Names("tracked=true")).Should().Equal("Alpha");
        var alpha = (await Client.GetJsonAsync("/api/v1/torrents?search=alpha")).GetProperty("items")[0];
        alpha.GetProperty("releaseId").GetInt32().Should().Be(release);
        alpha.GetProperty("addedAtUtc").GetString().Should().Be("2026-01-01T00:00:00Z");
        foreach (var bad in new[] { "state=nope", "sort=nope", "pageSize=0" })
            await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/torrents?" + bad, _ct), HttpStatusCode.BadRequest);
    }
}
