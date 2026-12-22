namespace Harrbor.Configuration;

/// <summary>Settings for reading the seedbox account's quotas.</summary>
public class SeedboxOptions
{
    public const string SectionName = "Seedbox";

    /// <summary>
    /// Base URL of the seedbox's Swizzin panel, which knows the account's disk quota and traffic allowance. Empty if
    /// there is none. The login is the one from <see cref="QBittorrentOptions"/>: Swizzin uses one account for all its apps.
    /// </summary>
    public string SwizzinUrl { get; set; } = string.Empty;
}
