namespace Harrbor.Data.Entities;

/// <summary>
/// Runtime state of a configured job that must survive restarts. A job without a row is in its default state.
/// </summary>
public class JobState
{
    /// <summary>The job's configured name (primary key).</summary>
    public string JobName { get; set; } = string.Empty;

    /// <summary>When the job was paused through the API; null while it isn't paused.</summary>
    public DateTime? PausedAtUtc { get; set; }
}
