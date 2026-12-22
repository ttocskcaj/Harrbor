using System.Text.Json;
using System.Text.Json.Serialization;
using Harrbor.Api.Endpoints;
using Harrbor.Configuration;
using Harrbor.Services.Conversion;
using Harrbor.Services.ReleaseManagement;
using Harrbor.Services.Seedbox;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Harrbor.Api;

public static class HarrborApiExtensions
{
    private const string Root = "/api";

    public static IServiceCollection AddHarrborApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ApiOptions>(configuration.GetSection(ApiOptions.SectionName));
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        // Report a malformed request the same way in every environment
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        services.AddProblemDetails();
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddOpenApi("v1");

        services.AddScoped<ReleaseActionService>();
        services.AddScoped<ReleaseReader>();
        services.AddSingleton<ConversionRunService>();

        services.Configure<SeedboxOptions>(configuration.GetSection(SeedboxOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SeedboxQuotaService>();
        services.AddSingleton<ISwizzinClient, SwizzinClient>();
        // A redirect (e.g. to a login page) is a failure, not something to follow
        services.AddHttpClient(SwizzinClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddStandardResilienceHandler();
        return services;
    }

    public static void MapHarrborApi(this WebApplication app)
    {
        if (string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<ApiOptions>>().Value.ApiKey))
            app.Logger.LogWarning("No Api:ApiKey configured: the management API is disabled");

        app.UseWhen(
            context => context.Request.Path.StartsWithSegments(Root),
            branch =>
            {
                branch.UseMiddleware<ApiKeyMiddleware>();
                branch.UseExceptionHandler();
                branch.UseStatusCodePages();
            });

        app.MapOpenApi(Root + "/openapi/{documentName}.json");

        var v1 = app.MapGroup(Root + "/v1");
        v1.MapSystemEndpoints();
        v1.MapJobEndpoints();
        v1.MapReleaseEndpoints();
        v1.MapConversionEndpoints();
        v1.MapTorrentEndpoints();
        v1.MapSeedboxEndpoints();
    }
}
