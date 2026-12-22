using System.Linq.Expressions;
using Harrbor.Data.Entities;
using Harrbor.Services.Orchestration.Phases;

namespace Harrbor.Services.ReleaseManagement;

/// <summary>The phase a release is at: the first one that isn't done yet.</summary>
public enum ReleaseStage
{
    Download,
    Transfer,
    Extraction,
    Conversion,
    Publish,
    Import,
    Cleanup,
    Archival,
    Completed
}

/// <summary>
/// Works out a release's stage and whether it has failed there. Written as expressions so the same definition
/// runs in the database (filters, counts) and in memory.
/// </summary>
public static class ReleaseStages
{
    /// <remarks>
    /// Checked from the last phase back, because releases imported before a phase existed never went through it.
    /// </remarks>
    public static readonly Expression<Func<TrackedRelease, ReleaseStage>> StageExpression = r =>
        r.ArchivalStatus == ArchivalStatus.Completed ? ReleaseStage.Completed
        : r.CleanupStatus == CleanupStatus.Completed ? ReleaseStage.Archival
        : r.ImportStatus == ImportStatus.Completed ? ReleaseStage.Cleanup
        : r.PublishedAtUtc != null ? ReleaseStage.Import
        : r.DownloadStatus != DownloadStatus.Completed ? ReleaseStage.Download
        : r.TransferStatus != TransferStatus.Completed ? ReleaseStage.Transfer
        : r.ExtractionStatus != ExtractionStatus.Completed ? ReleaseStage.Extraction
        : r.ConversionStatus == ConversionStatus.Pending || r.ConversionStatus == ConversionStatus.InProgress ? ReleaseStage.Conversion
        : ReleaseStage.Publish;

    /// <summary>
    /// The release can't get past its current stage, or (for a transfer) is waiting for an automatic retry.
    /// A failed conversion doesn't count: the release carries on unconverted.
    /// </summary>
    public static readonly Expression<Func<TrackedRelease, bool>> FailedExpression = r =>
        r.TransferStatus == TransferStatus.Failed
        || r.ExtractionStatus == ExtractionStatus.Failed
        || r.ImportStatus == ImportStatus.Failed
        || r.CleanupStatus == CleanupStatus.Failed
        || r.ArchivalStatus == ArchivalStatus.Failed
        || (r.PublishedAtUtc == null && r.LastError != null && r.LastError.StartsWith(PublishPhaseHandler.ErrorPrefix));

    private static readonly Func<TrackedRelease, ReleaseStage> StageFunc = StageExpression.Compile();
    private static readonly Func<TrackedRelease, bool> FailedFunc = FailedExpression.Compile();

    public static ReleaseStage GetStage(this TrackedRelease release) => StageFunc(release);

    public static bool IsFailed(this TrackedRelease release) => FailedFunc(release);

    public static IQueryable<TrackedRelease> AtStage(this IQueryable<TrackedRelease> releases, ReleaseStage stage) =>
        releases.Where(Expression.Lambda<Func<TrackedRelease, bool>>(
            Expression.Equal(StageExpression.Body, Expression.Constant(stage)),
            StageExpression.Parameters));
}
