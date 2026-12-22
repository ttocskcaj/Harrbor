using System.Net;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using Harrbor.Configuration;
using Harrbor.Services.Seedbox;
using Harrbor.Tests.Helpers;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harrbor.Tests.Services.Seedbox;

public class SwizzinClientTests
{
    private readonly MockHttpMessageHandler _handler = new();
    private readonly SwizzinClient _client;

    public SwizzinClientTests()
    {
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(SwizzinClient.HttpClientName)).ReturnsLazily(() => new HttpClient(_handler));
        _client = new SwizzinClient(
            factory,
            Options.Create(new SeedboxOptions { SwizzinUrl = "https://seedbox.example.com/" }),
            Options.Create(new QBittorrentOptions { Username = "me", Password = "pä:ss" }));
    }

    [Fact]
    public async Task ReadsTheAllowance_WithTheQBittorrentLogin()
    {
        _handler.QueueJsonResponse(new { netfree = "6.00 TiB", nettotal = "8.00 TiB", netused = "2.00 TiB", perutil = "25.00" });

        var traffic = await _client.GetTrafficAsync(TestContext.Current.CancellationToken);

        traffic.Should().Be(new QuotaUsage(2_199_023_255_552, 8_796_093_022_208, 6_597_069_766_656, 25));
        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.ToString().Should().Be("https://seedbox.example.com/stats/network");
        request.Headers.Authorization!.Scheme.Should().Be("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)).Should().Be("me:pä:ss");
    }

    [Fact]
    public async Task ReadsTheDiskQuota()
    {
        _handler.QueueJsonResponse(new { quota = new { diskfree = "1.50 TiB", disktotal = "2.00 TiB", diskused = "512.00 GiB", perutil = "25.00" } });

        var quota = await _client.GetDiskQuotaAsync(TestContext.Current.CancellationToken);

        quota.Should().Be(new QuotaUsage(549_755_813_888, 2_199_023_255_552, 1_649_267_441_664, 25));
        _handler.Requests.Should().ContainSingle().Which.RequestUri!.AbsolutePath.Should().Be("/stats/quota");
    }

    [Fact]
    public async Task Failures_SayWhatWasWrong()
    {
        var ct = TestContext.Current.CancellationToken;
        _handler.QueueErrorResponse(HttpStatusCode.Unauthorized, "");
        await _client.Invoking(c => c.GetTrafficAsync(ct)).Should().ThrowAsync<HttpRequestException>().WithMessage("*401*");
        _handler.QueueErrorResponse(HttpStatusCode.OK, "<html>Log in</html>");
        await _client.Invoking(c => c.GetTrafficAsync(ct)).Should().ThrowAsync<FormatException>().WithMessage("*expected JSON*");
        _handler.QueueJsonResponse(new { error = "x" });
        await _client.Invoking(c => c.GetTrafficAsync(ct)).Should().ThrowAsync<FormatException>().WithMessage("*not a size*");
    }

    [Theory]
    [InlineData("0.00 B", 0)]
    [InlineData("512 B", 512)]
    [InlineData("1.50 KiB", 1536)]
    [InlineData("2.00 GiB", 2147483648)]
    public void ParsesSizes(string size, long bytes) => SwizzinClient.ToBytes(size).Should().Be(bytes);
}
