using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FakeItEasy;
using Harrbor.Api;
using Harrbor.Data;
using Harrbor.Data.Entities;
using Harrbor.Services.Clients;
using Harrbor.Services.Clients.Models;
using Harrbor.Services.Conversion;
using Harrbor.Services.Processes;
using Harrbor.Services.RemoteStorage;
using Harrbor.Services.Seedbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Harrbor.Tests.Helpers;

/// <summary>
/// Runs the real Harrbor host (Program.cs, worker, SQLite, staging files) with every external service faked.
/// </summary>
/// <remarks>
/// The content root is a temp directory with its own appsettings files. It must never be the project directory:
/// a developer's appsettings.local.json there points at real services. The fakes are the second line of defence.
/// </remarks>
public sealed class HarrborApiFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-api-key";
    public const string JobName = "tv";
    public const string Secret = "s3cr3t-value";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly bool _ownsRoot;

    public IQBittorrentClient QBittorrent { get; } = A.Fake<IQBittorrentClient>();
    public ISonarrClient Sonarr { get; } = A.Fake<ISonarrClient>();
    public IRadarrClient Radarr { get; } = A.Fake<IRadarrClient>();
    public IRemoteStorageService Remote { get; } = A.Fake<IRemoteStorageService>();
    public IConversionService Conversion { get; } = A.Fake<IConversionService>();
    public IProcessRunner Processes { get; } = A.Fake<IProcessRunner>();

    public ISwizzinClient Swizzin { get; } = A.Fake<ISwizzinClient>();

    public string Root { get; }
    public string Staging => Path.Combine(Root, "staging");

    /// <summary>Changes to the generated config: the root object, then the job.</summary>
    public Action<Dictionary<string, object?>, Dictionary<string, object?>>? Configure { get; init; }

    /// <param name="root">Reuse another factory's directory, to simulate a restart. The other one deletes it.</param>
    public HarrborApiFactory(string? root = null)
    {
        _ownsRoot = root == null;
        Root = root ?? Directory.CreateTempSubdirectory("harrbor-api-").FullName;

        A.CallTo(() => QBittorrent.TestConnectionAsync(A<CancellationToken>._)).Returns(new ConnectionTestResult(true, "2.0"));
        A.CallTo(() => QBittorrent.IsConnectedAsync(A<CancellationToken>._)).Returns(true);
        A.CallTo(() => QBittorrent.GetTorrentAsync(A<string>._, A<CancellationToken>._)).Returns((QBittorrent.Client.TorrentInfo?)null);
        A.CallTo(() => Sonarr.IsHealthyAsync(A<CancellationToken>._)).Returns(true);
        A.CallTo(() => Radarr.IsHealthyAsync(A<CancellationToken>._)).Returns(true);
        A.CallTo(() => Sonarr.IsDownloadInQueueAsync(A<string>._, A<CancellationToken>._)).Returns(true);
        SetQueue();
        A.CallTo(() => Radarr.GetQueueAsync(A<CancellationToken>._)).Returns(Array.Empty<QueueItem>());
        A.CallTo(() => Remote.TestConnectionAsync(A<CancellationToken>._)).Returns(new RemoteStorageConnectionResult(true));
        A.CallTo(() => Remote.GetItemKindAsync(A<string>._, A<CancellationToken>._)).Returns(RemoteItemKind.Directory);
        A.CallTo(() => Processes.RunAsync(A<ProcessSpec>._, A<CancellationToken>._))
            .ReturnsLazily((ProcessSpec spec, CancellationToken _) => new ProcessResult(spec.FileName, 0, "", ""));
        A.CallTo(() => Conversion.ProcessAsync(A<string>._, A<IReadOnlyList<IMediaConverter>>._, A<ConversionRunOptions>._, A<CancellationToken>._))
            .Returns(new ConversionResult([], TimeSpan.Zero));
    }

    public void SetQueue(params QueueItem[] items) =>
        A.CallTo(() => Sonarr.GetQueueAsync(A<CancellationToken>._)).Returns(items);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        WriteConfig();
        builder.UseContentRoot(Root);
        builder.UseEnvironment("Production");
        builder.ConfigureTestServices(services =>
        {
            Replace(services, QBittorrent);
            Replace(services, Sonarr);
            Replace(services, Radarr);
            Replace(services, Remote);
            Replace(services, Conversion);
            Replace(services, Processes);
            Replace(services, Swizzin);
        });
    }

    private static void Replace<T>(IServiceCollection services, T fake) where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(fake);
    }

    private void WriteConfig()
    {
        var job = new Dictionary<string, object?>
        {
            ["Name"] = JobName,
            // Long enough that only the first cycle and requested ones run
            ["PollingInterval"] = "01:00:00",
            ["ServiceType"] = "Sonarr",
            ["RemotePath"] = "/downloads/tv",
            ["StagingPath"] = Staging,
            ["QBittorrentCategory"] = "tv-sonarr",
            ["CompletedCategory"] = "tv-archived",
            ["MaxTransferRetries"] = 2,
            ["TransferRetryDelay"] = "00:00:00",
            ["Enabled"] = true
        };
        var config = new Dictionary<string, object?>
        {
            ["Harrbor"] = new { DataPath = Path.Combine(Root, "data") },
            ["Api"] = new { ApiKey },
            ["QBittorrent"] = new { BaseUrl = $"http://user:{Secret}@qbittorrent.invalid", Username = "admin", Password = Secret },
            ["Sonarr"] = new { BaseUrl = "http://sonarr.invalid", ApiKey = Secret, Enabled = true },
            ["Radarr"] = new { BaseUrl = "http://radarr.invalid", ApiKey = Secret, Enabled = true },
            ["RemoteStorage"] = new
            {
                Host = "seedbox.invalid", User = "me", Password = Secret, KeyFilePassphrase = Secret,
                AdditionalFlags = new[] { $"--sftp-pass={Secret}" }
            },
            ["Seedbox"] = new { SwizzinUrl = $"https://me:{Secret}@swizzin.invalid" },
            ["Jobs"] = new { Definitions = new[] { job } }
        };
        Configure?.Invoke(config, job);

        File.WriteAllText(Path.Combine(Root, "appsettings.default.json"), """{"Serilog":{"MinimumLevel":{"Default":"Fatal"}}}""");
        File.WriteAllText(Path.Combine(Root, "appsettings.json"), JsonSerializer.Serialize(config));
    }

    /// <summary>A client that sends the API key.</summary>
    public HttpClient CreateApiClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(ApiKeyMiddleware.HeaderName, ApiKey);
        return client;
    }

    public async Task<T> WithDbAsync<T>(Func<HarrborDbContext, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<HarrborDbContext>());
    }

    /// <summary>Adds a release to the running host's database and returns its Id.</summary>
    public Task<int> SeedAsync(TrackedReleaseBuilder builder, Action<TrackedRelease>? change = null) => WithDbAsync(async db =>
    {
        var release = builder.WithJobName(JobName).WithStagingPath(Staging).Build();
        change?.Invoke(release);
        db.TrackedReleases.Add(release);
        await db.SaveChangesAsync();
        return release.Id;
    });

    /// <summary>Creates a staged directory with one file in it, in the holding dir or at the final path.</summary>
    public string Stage(string name, bool published)
    {
        var dir = published ? Path.Combine(Staging, name) : Path.Combine(Staging, TrackedRelease.HoldingDirectoryName, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "file.mkv"), "x");
        return dir;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;
        SqliteConnection.ClearAllPools();
        if (_ownsRoot && Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}

public static class ApiTestExtensions
{
    public static async Task<JsonElement> GetJsonAsync(this HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GET {url} answered {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    public static Task<HttpResponseMessage> PostAsync(this HttpClient client, string url, object? body = null) =>
        client.PostAsJsonAsync(url, body ?? new { }, HarrborApiFactory.Json);

    /// <summary>Polls until the condition holds. Fails with the last response after 10 seconds.</summary>
    public static async Task<JsonElement> WaitForAsync(this HttpClient client, string url, Func<JsonElement, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var json = await client.GetJsonAsync(url);
            if (condition(json))
                return json;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Condition not met. Last response from {url}: {json}");
            await Task.Delay(20);
        }
    }

    /// <summary>Waits until the job's first cycle is over, so a test can seed data without racing it.</summary>
    public static Task<JsonElement> WaitForIdleJobAsync(this HttpClient client) =>
        client.WaitForAsync($"/api/v1/jobs/{HarrborApiFactory.JobName}", j =>
            j.GetProperty("lastCycleCompletedAtUtc").ValueKind != JsonValueKind.Null
            && j.GetProperty("currentPhase").ValueKind == JsonValueKind.Null);
}
