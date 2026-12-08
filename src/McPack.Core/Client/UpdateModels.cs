namespace McPack.Core.Client;

public enum UpdatePhase
{
    Preparing,
    FetchingManifest,
    CheckingLocalFiles,
    Downloading,
    Applying,
    WritingState,
    Completed,
}

public sealed record UpdateProgress(
    UpdatePhase Phase,
    string Message,
    int Completed = 0,
    int Total = 0,
    long BytesCompleted = 0,
    long BytesTotal = 0);

public enum DownloadPlanKind
{
    Add,
    Update,
}

public sealed record DownloadPlanItem(
    string Path,
    DownloadPlanKind Kind,
    ManifestFileInfo RemoteFile);

public sealed record RemovePlanItem(
    string Path,
    ManifestFileInfo BaselineFile);

public sealed record UpdatePlan(
    IReadOnlyList<DownloadPlanItem> Downloads,
    IReadOnlyList<RemovePlanItem> Removals,
    int SkippedFiles,
    bool Force)
{
    public long TotalDownloadBytes => Downloads.Sum(download => download.RemoteFile.Size);
}

public sealed record UpdateResult(
    bool Success,
    bool DryRun,
    string? PackVersion,
    UpdatePlan? Plan,
    int Added,
    int Updated,
    int Removed,
    int Skipped,
    int Failed,
    long UpdatedBytes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors,
    TimeSpan Elapsed)
{
    public int WarningCount => Warnings.Count;
}
