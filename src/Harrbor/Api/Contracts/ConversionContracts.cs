using Harrbor.Services.Conversion;

namespace Harrbor.Api.Contracts;

public record ConverterResponse(string Name, IReadOnlyList<string> Extensions, IReadOnlyList<string> RequiredTools);

public record StartConversionRequest(string? Path, IReadOnlyList<string>? Converters, bool DryRun = false, long? MinFileSizeBytes = null);

public record ConversionRunResponse(
    int Id, string Path, IReadOnlyList<string> Converters, bool DryRun, long MinFileSizeBytes, ConversionRunStatus Status,
    DateTime StartedAtUtc, DateTime? CompletedAtUtc, string? Summary, string? Error, IReadOnlyList<ConversionOutcome> Outcomes)
{
    public static ConversionRunResponse From(ConversionRun r) => new(
        r.Id, r.Path, r.Converters, r.DryRun, r.MinFileSizeBytes, r.Status,
        r.StartedAtUtc, r.CompletedAtUtc, r.Result?.Summary, r.Error, r.Result?.Outcomes ?? []);
}
