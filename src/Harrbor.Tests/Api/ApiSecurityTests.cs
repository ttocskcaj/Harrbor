using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Harrbor.Tests.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harrbor.Tests.Api;

public class ApiSecurityTests : ApiTestBase
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public void Host_UsesTheTempDirectory_NotTheProjectWithItsLocalSettings()
    {
        Factory.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath.TrimEnd('/').Should().Be(Factory.Root);
        File.Exists(Path.Combine(Factory.Root, "appsettings.local.json")).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v1/status")]
    [InlineData("/API/v1/status")]
    [InlineData("/api/v1/does-not-exist")]
    [InlineData("/api")]
    [InlineData("/api/openapi/v1.json")]
    public async Task WithoutTheRightKey_Is401(string url)
    {
        using var client = Factory.CreateClient();
        await ShouldBeProblemAsync(await client.GetAsync(url, _ct), HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Add("X-Api-Key", "wrong");
        await ShouldBeProblemAsync(await client.GetAsync(url, _ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WithoutTheKey_AMalformedBodyIsNotLookedAt()
    {
        using var client = Factory.CreateClient();
        var response = await client.PostAsync("/api/v1/releases/1/restart", new StringContent("{", null, "application/json"), _ct);
        await ShouldBeProblemAsync(response, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/health")]
    public async Task HealthProbes_NeedNoKey(string url)
    {
        using var client = Factory.CreateClient();
        (await client.GetStringAsync(url, _ct)).Should().Be("Healthy");
    }

    [Fact]
    public async Task UnknownRoute_WithTheKey_Is404() =>
        await ShouldBeProblemAsync(await Client.GetAsync("/api/v1/does-not-exist", _ct), HttpStatusCode.NotFound);

    [Fact]
    public async Task OpenApiDocument_ListsTheEndpoints()
    {
        var paths = (await Client.GetJsonAsync("/api/openapi/v1.json")).GetProperty("paths");
        paths.EnumerateObject().Select(p => p.Name).Should().Contain(["/api/v1/status", "/api/v1/releases/{id}/retry"]);
    }

    [Fact]
    public async Task Config_ShowsSettings_ButNoSecret()
    {
        var config = await Client.GetJsonAsync("/api/v1/config");

        config.ToString().Should().NotContain(HarrborApiFactory.Secret).And.NotContain(HarrborApiFactory.ApiKey);
        config.GetProperty("qBittorrent").GetProperty("baseUrl").GetString().Should().StartWith("http://qbittorrent.invalid");
        config.GetProperty("sonarr").GetProperty("hasApiKey").GetBoolean().Should().BeTrue();
        config.GetProperty("remoteStorage").GetProperty("additionalFlagCount").GetInt32().Should().Be(1);
        config.GetProperty("jobs")[0].GetProperty("name").GetString().Should().Be(HarrborApiFactory.JobName);
    }

    [Fact]
    public async Task WithNoKeyConfigured_TheApiIs503_AndTheRestWorks()
    {
        await using var factory = new HarrborApiFactory { Configure = (config, _) => config.Remove("Api") };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "");

        await ShouldBeProblemAsync(await client.GetAsync("/api/v1/status", _ct), HttpStatusCode.ServiceUnavailable, "Api:ApiKey");
        (await client.GetStringAsync("/health/live", _ct)).Should().Be("Healthy");
    }
}
