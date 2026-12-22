using Harrbor.Data;
using Harrbor.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Harrbor.Services.ReleaseManagement;

/// <summary>
/// Deletes and moves a release's staged files on request. Refuses anything that isn't clearly this release's own item,
/// since the paths are built from names that come from outside.
/// </summary>
public static class ReleaseFiles
{
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// Returns why the release's staged item must not be touched, or null if it is safe: the item has to be a direct
    /// child of the staging (or holding) directory and not be shared with another release that still needs it.
    /// </summary>
    public static async Task<string?> FindProblemAsync(TrackedRelease release, HarrborDbContext dbContext, CancellationToken cancellationToken)
    {
        if (!Path.IsPathRooted(release.StagingPath))
            return $"the staging path '{release.StagingPath}' is not absolute";

        var name = release.GetItemName();
        if (name is "" or "." or ".." or TrackedRelease.HoldingDirectoryName)
            return $"'{name}' is not a usable item name";

        var staging = Path.GetFullPath(release.StagingPath).TrimEnd('/');
        if (Path.GetDirectoryName(Path.GetFullPath(release.GetFinalItemPath())) != staging)
            return $"'{release.GetFinalItemPath()}' is not directly inside the staging path";

        var others = await dbContext.TrackedReleases.AsNoTracking()
            .Where(r => r.Id != release.Id
                && r.CleanupStatus != CleanupStatus.Completed
                && r.TransferStatus != TransferStatus.Pending)
            .ToListAsync(cancellationToken);
        var sharing = others.FirstOrDefault(r =>
            Path.GetFullPath(r.GetFinalItemPath(), "/") == Path.GetFullPath(release.GetFinalItemPath()));
        return sharing == null ? null : $"release {sharing.Id} uses the same staged item";
    }

    public static void Delete(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    public static void Move(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(source))
            Directory.Move(source, destination);
        else
            File.Move(source, destination, overwrite: false);
    }
}
