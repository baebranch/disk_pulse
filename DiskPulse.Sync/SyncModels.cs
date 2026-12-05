using System.Collections.Immutable;

namespace DiskPulse.Sync;

public enum SyncActionKind
{
    CreateDirectory,
    CopyFile,
    UpdateFile,
    ArchiveDeletedFile,
    ArchiveDeletedDirectory,
    ReplaceFileWithDirectory,
    ReplaceDirectoryWithFile
}

public sealed record SyncRequest(
    string SourcePath,
    string DestinationPath,
    int RetentionDays = 30,
    bool VerifyCopiedFiles = true,
    int MaxConcurrentFileWorkers = 2);

public sealed record SyncEntrySnapshot(
    bool IsDirectory,
    long Length,
    DateTime LastWriteTimeUtc,
    FileAttributes Attributes);

public sealed record SyncAction(
    SyncActionKind Kind,
    string RelativePath,
    long BytesToCopy,
    SyncEntrySnapshot? ExpectedSource,
    SyncEntrySnapshot? ExpectedDestination);

public sealed record SyncPlan(
    SyncRequest Request,
    string SourceRoot,
    string DestinationRoot,
    string HistoryRoot,
    DateTimeOffset CreatedAt,
    ImmutableArray<SyncAction> Actions,
    ImmutableArray<string> Blockers)
{
    public long SourceFilesDiscovered { get; init; }
    public long DestinationFilesDiscovered { get; init; }
    public long TotalFilesDiscovered => SourceFilesDiscovered + DestinationFilesDiscovered;
    public long SourceDirectoriesDiscovered { get; init; }
    public long DestinationDirectoriesDiscovered { get; init; }
    public long TotalDirectoriesDiscovered => SourceDirectoriesDiscovered + DestinationDirectoriesDiscovered;
    public bool IsReady => Blockers.IsEmpty;
    public long TotalBytesToCopy => Actions.Sum(action => action.BytesToCopy);
    public int DestructiveActionCount => Actions.Count(action => action.Kind is
        SyncActionKind.UpdateFile or SyncActionKind.ArchiveDeletedFile or
        SyncActionKind.ArchiveDeletedDirectory or SyncActionKind.ReplaceFileWithDirectory or
        SyncActionKind.ReplaceDirectoryWithFile);
}

public enum SyncInventorySide
{
    Source,
    Destination
}

public sealed record SyncDiscovery(
    SyncInventorySide Side,
    string RelativePath,
    long Length,
    long SideFileNumber,
    long TotalFilesDiscovered);

public sealed record SyncProgress(
    string Phase,
    string CurrentPath,
    int CompletedActions,
    int TotalActions,
    long CompletedBytes,
    long TotalBytes)
{
    public long FilesDiscovered { get; init; }
    public long DirectoriesDiscovered { get; init; }
    public long FilesProcessed { get; init; }
    public double? OverallPercent { get; init; }
    public bool IsEstimate { get; init; }
    public long CurrentFileBytes { get; init; }
    public long CurrentFileTotalBytes { get; init; }
    public string CurrentFileStage { get; init; } = string.Empty;
}

public enum SyncActivityState
{
    InProgress,
    Completed,
    Skipped
}

public sealed record SyncActivity(
    SyncAction Action,
    int CompletedActions,
    int TotalActions,
    long CompletedBytes,
    long TotalBytes)
{
    public SyncActivityState State { get; init; } = SyncActivityState.Completed;
    public long CurrentFileBytes { get; init; }
    public long CurrentFileTotalBytes { get; init; }
    public string CurrentFileStage { get; init; } = string.Empty;
}

public sealed record SyncRunResult(
    bool Completed,
    bool Cancelled,
    int CompletedActions,
    string? HistoryRunPath,
    ImmutableArray<string> Warnings)
{
    public long SkippedFiles { get; init; }
}
