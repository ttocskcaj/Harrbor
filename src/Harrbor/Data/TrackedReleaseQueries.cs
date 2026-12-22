using Harrbor.Data.Entities;

namespace Harrbor.Data;

public static class TrackedReleaseQueries
{
    /// <summary>
    /// The releases of a job that phases may work on: everything except the ones on hold.
    /// </summary>
    public static IQueryable<TrackedRelease> ActiveReleases(this IQueryable<TrackedRelease> releases, string jobName) =>
        releases.Where(r => r.JobName == jobName && r.HeldAtUtc == null);
}
