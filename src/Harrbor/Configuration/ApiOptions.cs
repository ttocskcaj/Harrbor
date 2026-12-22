namespace Harrbor.Configuration;

public class ApiOptions
{
    public const string SectionName = "Api";

    /// <summary>
    /// The key clients send in the <c>X-Api-Key</c> header. It allows every operation.
    /// While it is empty the API answers 503 to everything.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}
