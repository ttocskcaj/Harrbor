using Harrbor.Services;

namespace Harrbor.Api.Endpoints;

/// <summary>Checks on query parameters that several endpoints share.</summary>
internal static class Requests
{
    private const int MaxPageSize = 200;

    public static void CheckPaging(int page, int pageSize)
    {
        if (page is < 1 or > 1_000_000)
            throw new InvalidRequestException("'page' must be between 1 and 1000000");
        if (pageSize is < 1 or > MaxPageSize)
            throw new InvalidRequestException($"'pageSize' must be between 1 and {MaxPageSize}");
    }

    public static T? ParseEnum<T>(string name, string? value) where T : struct, Enum
    {
        if (string.IsNullOrEmpty(value))
            return null;
        // Enum.TryParse alone would also accept numbers
        return Enum.GetNames<T>().Contains(value, StringComparer.OrdinalIgnoreCase)
            ? Enum.Parse<T>(value, ignoreCase: true)
            : throw new InvalidRequestException($"'{name}' must be one of: {string.Join(", ", Enum.GetNames<T>())}");
    }
}
