using Harrbor.Data.Entities;

namespace Harrbor.Services.ReleaseManagement;

/// <summary>Where <c>restart</c> can start again from.</summary>
public enum RestartPhase
{
    Download,
    Transfer,
    Extraction,
    Conversion
}

/// <summary>What <c>complete</c> can mark as done by hand.</summary>
public enum CompletablePhase
{
    Extraction,
    Conversion,
    Import,
    Cleanup,
    Archival
}

/// <summary>
/// Which actions a release's state allows. Each check returns the reason it is not allowed, or null if it is.
/// <c>running</c> means a transfer or conversion is running for the release right now.
/// </summary>
public static class ReleaseRules
{
    private const string Running = "A transfer or conversion is running for this release; cancel it first";

    public static string? CheckRetry(TrackedRelease release, bool running)
    {
        if (running)
            return Running;
        return release.IsFailed() || IsStuck(release) || HasRetryableConversion(release)
            ? null
            : $"Nothing has failed (current stage: {release.GetStage()})";
    }

    /// <summary>InProgress with nothing running: the outcome could not be saved. Only valid when nothing is running.</summary>
    public static bool IsStuck(TrackedRelease release) =>
        release.TransferStatus == TransferStatus.InProgress
        || release.ExtractionStatus == ExtractionStatus.InProgress
        || release.ConversionStatus == ConversionStatus.InProgress;

    public static bool HasRetryableConversion(TrackedRelease release) =>
        release.ConversionStatus == ConversionStatus.Failed
        && CheckRestart(release, RestartPhase.Conversion, running: false) == null;

    public static string? CheckRestart(TrackedRelease release, RestartPhase from, bool running)
    {
        if (running)
            return Running;
        if (release.ImportStatus == ImportStatus.Completed)
            return "The release is already imported. Its import history would make Harrbor delete the new files right away";

        return from switch
        {
            RestartPhase.Download => null,
            RestartPhase.Transfer when release.DownloadStatus != DownloadStatus.Completed => "The download isn't complete",
            RestartPhase.Transfer => null,
            _ when release.TransferStatus != TransferStatus.Completed => "The transfer isn't complete",
            RestartPhase.Conversion when release.ExtractionStatus != ExtractionStatus.Completed => "The extraction isn't complete",
            _ => null
        };
    }

    public static string? CheckComplete(TrackedRelease release, CompletablePhase phase, bool running)
    {
        if (running)
            return Running;
        var stage = release.GetStage();
        return stage.ToString() == phase.ToString()
            ? null
            : $"Only the current stage can be completed by hand, and that is {stage}";
    }

    public static string? CheckTriggerImport(TrackedRelease release, bool running)
    {
        if (running)
            return Running;
        return release.GetStage() == ReleaseStage.Import
            ? null
            : $"The release isn't waiting for import (current stage: {release.GetStage()})";
    }

    /// <summary>Everything the release's state allows, for clients to offer.</summary>
    public static IReadOnlyList<string> GetAllowedActions(TrackedRelease release, bool running)
    {
        var actions = new List<string> { release.HeldAtUtc == null ? "hold" : "unhold" };
        if (running)
            actions.Add("cancel");
        else
            actions.Add("delete");
        if (CheckRetry(release, running) == null)
            actions.Add("retry");
        foreach (var from in Enum.GetValues<RestartPhase>())
        {
            if (CheckRestart(release, from, running) == null)
                actions.Add($"restart:{from.ToString().ToLowerInvariant()}");
        }
        foreach (var phase in Enum.GetValues<CompletablePhase>())
        {
            if (CheckComplete(release, phase, running) == null)
                actions.Add($"complete:{phase.ToString().ToLowerInvariant()}");
        }
        if (CheckTriggerImport(release, running) == null)
            actions.Add("trigger-import");
        return actions;
    }
}
