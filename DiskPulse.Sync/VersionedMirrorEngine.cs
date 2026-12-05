using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DiskPulse.Sync;

public sealed class VersionedMirrorEngine
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly AsyncLocal<SyncPauseController?> CurrentPauseController = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly SemaphoreSlim _executionLock = new(1, 1);

    public Task<SyncPlan> PlanAsync(
        SyncRequest request,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        PlanAsync(request, progress, discovery: null, cancellationToken);

    public Task<SyncPlan> PlanAsync(
        SyncRequest request,
        IProgress<SyncProgress>? progress,
        IProgress<SyncDiscovery>? discovery,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => BuildPlan(request, progress, discovery, cancellationToken), cancellationToken);

    public Task<SyncRunResult> ExecuteAsync(
        SyncPlan plan,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(plan, progress, discovery: null, activity: null, cancellationToken);

    public async Task<SyncRunResult> ExecuteAsync(
        SyncPlan plan,
        IProgress<SyncProgress>? progress,
        IProgress<SyncDiscovery>? discovery,
        IProgress<SyncActivity>? activity,
        CancellationToken cancellationToken = default)
    {
        await _executionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!plan.IsReady) throw new InvalidOperationException("The sync plan is blocked and cannot be executed.");
            progress?.Report(new SyncProgress("Validating preview", string.Empty, 0,
                plan.Actions.Length, 0, plan.TotalBytesToCopy)
            {
                OverallPercent = 0
            });
            IProgress<SyncProgress>? validationProgress = progress is null
                ? null
                : new DirectProgress<SyncProgress>(update => progress.Report(update with
                {
                    Phase = $"Validating — {update.Phase}",
                    OverallPercent = update.OverallPercent is double percent ? percent * 0.1 : null
                }));
            var currentPlan = await PlanAsync(plan.Request, validationProgress, discovery, cancellationToken)
                .ConfigureAwait(false);
            if (!currentPlan.IsReady || !PlansMatch(plan, currentPlan))
                throw new InvalidOperationException("The source or destination changed after preview. Create a new preview before syncing.");
            EnsureAvailableSpace(plan.DestinationRoot, currentPlan.TotalBytesToCopy);

            var runId = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            var runRoot = Path.Combine(plan.HistoryRoot, "runs", runId);
            var manifest = new RunManifest
            {
                RunId = runId,
                State = "InProgress",
                StartedAt = DateTimeOffset.UtcNow,
                SourceRoot = plan.SourceRoot,
                DestinationRoot = plan.DestinationRoot,
                PlannedActions = plan.Actions.Length
            };
            PrepareHistory(plan.HistoryRoot, runRoot);
            WriteManifest(runRoot, manifest);

            var completed = 0;
            long completedBytes = 0;
            try
            {
                foreach (var action in plan.Actions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var percent = plan.Actions.Length == 0
                        ? 100
                        : 10 + completed * 90d / plan.Actions.Length;
                    progress?.Report(new SyncProgress("Synchronizing", action.RelativePath,
                        completed, plan.Actions.Length, completedBytes, plan.TotalBytesToCopy)
                    {
                        FilesDiscovered = currentPlan.TotalFilesDiscovered,
                        OverallPercent = percent
                    });
                    await ExecuteActionAsync(plan, runRoot, action, cancellationToken).ConfigureAwait(false);
                    completed++;
                    completedBytes += action.BytesToCopy;
                    manifest.CompletedActions.Add(action.RelativePath);
                    WriteManifest(runRoot, manifest);
                    activity?.Report(new SyncActivity(action, completed, plan.Actions.Length,
                        completedBytes, plan.TotalBytesToCopy));
                }

                manifest.State = "Completed";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                WriteManifest(runRoot, manifest);
                var warnings = await CleanupRetentionAsync(plan.HistoryRoot, runRoot,
                    plan.Request.RetentionDays, CancellationToken.None).ConfigureAwait(false);
                progress?.Report(new SyncProgress("Complete", string.Empty, completed,
                    plan.Actions.Length, completedBytes, plan.TotalBytesToCopy)
                {
                    FilesDiscovered = currentPlan.TotalFilesDiscovered,
                    OverallPercent = 100
                });
                return new SyncRunResult(true, false, completed, runRoot, warnings);
            }
            catch (OperationCanceledException)
            {
                manifest.State = "Cancelled";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                manifest.Error = "Cancelled by the user.";
                WriteManifest(runRoot, manifest);
                return new SyncRunResult(false, true, completed, runRoot, []);
            }
            catch (Exception ex)
            {
                manifest.State = "Failed";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                manifest.Error = ex.Message;
                WriteManifest(runRoot, manifest);
                throw;
            }
        }
        finally
        {
            _executionLock.Release();
        }
    }

    public async Task<SyncRunResult> ExecuteStreamingAsync(
        SyncRequest request,
        IProgress<SyncProgress>? progress = null,
        IProgress<SyncDiscovery>? discovery = null,
        IProgress<SyncActivity>? activity = null,
        CancellationToken cancellationToken = default,
        SyncPauseController? pauseController = null)
    {
        await _executionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var previousPauseController = CurrentPauseController.Value;
        CurrentPauseController.Value = pauseController;
        try
        {
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RetentionDays is < 1 or > 3650)
                throw new ArgumentOutOfRangeException(nameof(request), "Retention must be between 1 and 3650 days.");
            if (request.MaxConcurrentFileWorkers is < 1 or > 8)
                throw new ArgumentOutOfRangeException(nameof(request), "Concurrent file workers must be between 1 and 8.");

            var sourceRoot = NormalizeDirectory(request.SourcePath);
            var destinationRoot = NormalizeDirectory(request.DestinationPath);
            if (!Directory.Exists(sourceRoot))
                throw new DirectoryNotFoundException($"Source directory does not exist: {sourceRoot}");
            if (File.Exists(destinationRoot))
                throw new IOException("The destination path points to a file.");
            if (PathsOverlap(sourceRoot, destinationRoot))
                throw new InvalidOperationException("Source and destination must not be identical or nested inside one another.");
            if (Directory.GetParent(destinationRoot) is null)
                throw new InvalidOperationException("A volume root cannot be used as the destination. Choose a folder on the volume instead.");
            if (File.GetAttributes(sourceRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Reparse-point roots are not supported: {sourceRoot}");
            if (Directory.Exists(destinationRoot) &&
                File.GetAttributes(destinationRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Reparse-point roots are not supported: {destinationRoot}");

            var historyRoot = CreateHistoryRoot(sourceRoot, destinationRoot);
            if (PathsOverlap(sourceRoot, historyRoot) || PathsOverlap(destinationRoot, historyRoot))
                throw new InvalidOperationException("The managed history location overlaps the source or destination.");

            var executionPlan = new SyncPlan(request, sourceRoot, destinationRoot, historyRoot,
                DateTimeOffset.UtcNow, [], []);
            var runId = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            var runRoot = Path.Combine(historyRoot, "runs", runId);
            var manifest = new RunManifest
            {
                RunId = runId,
                State = "InProgress",
                StartedAt = DateTimeOffset.UtcNow,
                SourceRoot = sourceRoot,
                DestinationRoot = destinationRoot
            };
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            PrepareHistory(historyRoot, runRoot);
            cancellationToken.ThrowIfCancellationRequested();
            WriteManifest(runRoot, manifest);

            var completed = 0;
            long completedBytes = 0;
            long sourceFiles = 0;
            long destinationFiles = 0;
            long sourceDirectories = 0;
            long destinationDirectories = 0;
            long processedFiles = 0;
            long skippedFiles = 0;
            long reservedCopyBytes = 0;
            var lastManifestWriteAt = Environment.TickCount64;
            var lastGeneralProgressAt = 0L;
            var manifestLock = new object();
            var spaceReservationLock = new object();
            var traversalLock = new object();
            var traversalWarnings = ImmutableArray.CreateBuilder<string>();
            var protectedSourcePaths = new HashSet<string>(PathComparer);
            var activeWorkers = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
            var currentPhase = "Starting";
            var currentDiscoveryPath = string.Empty;
            using var heartbeatCancellation = new CancellationTokenSource();

            SyncDiagnosticLog.Write(runId,
                $"START workers={request.MaxConcurrentFileWorkers}; source={sourceRoot}; destination={destinationRoot}; history={runRoot}");
            var heartbeatTask = Task.Run(async () =>
            {
                while (!heartbeatCancellation.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), heartbeatCancellation.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var workers = activeWorkers.IsEmpty
                        ? "idle"
                        : string.Join(" | ", activeWorkers.OrderBy(item => item.Key)
                            .Select(item => $"worker-{item.Key}={item.Value}"));
                    SyncDiagnosticLog.Write(runId,
                        $"HEARTBEAT phase={currentPhase}; discovery={currentDiscoveryPath}; " +
                        $"sourceFiles={Interlocked.Read(ref sourceFiles)}; " +
                        $"destinationFiles={Interlocked.Read(ref destinationFiles)}; " +
                        $"sourceDirectories={Interlocked.Read(ref sourceDirectories)}; " +
                        $"destinationDirectories={Interlocked.Read(ref destinationDirectories)}; " +
                        $"processedFiles={Interlocked.Read(ref processedFiles)}; " +
                        $"completedActions={Volatile.Read(ref completed)}; workers={workers}");
                }
            }, CancellationToken.None);

            double GetOverallPercent(bool isComplete = false)
            {
                if (isComplete) return 100;
                var discovered = Interlocked.Read(ref sourceFiles) +
                                 Interlocked.Read(ref destinationFiles);
                if (discovered <= 0) return 0;
                return Math.Clamp(Interlocked.Read(ref processedFiles) * 100d / discovered, 0, 99);
            }

            void ReportProgress(string phase, string path, bool force = false)
            {
                currentPhase = phase;
                currentDiscoveryPath = path;
                var now = Environment.TickCount64;
                if (!force && now - lastGeneralProgressAt < 500) return;
                lastGeneralProgressAt = now;
                progress?.Report(new SyncProgress(phase, path,
                    Volatile.Read(ref completed), 0, Interlocked.Read(ref completedBytes), 0)
                {
                    FilesDiscovered = Interlocked.Read(ref sourceFiles) +
                                      Interlocked.Read(ref destinationFiles),
                    DirectoriesDiscovered = Interlocked.Read(ref sourceDirectories) +
                                            Interlocked.Read(ref destinationDirectories),
                    FilesProcessed = Interlocked.Read(ref processedFiles),
                    OverallPercent = GetOverallPercent()
                });
            }

            void ProtectSourcePath(string relativePath, string warning)
            {
                lock (traversalLock)
                {
                    if (!string.IsNullOrEmpty(relativePath)) protectedSourcePaths.Add(relativePath);
                    traversalWarnings.Add(warning);
                }
                SyncDiagnosticLog.Write(runId, $"WARNING {warning}");
                ReportProgress("Skipped safely", relativePath, force: true);
            }

            bool IsProtectedSourcePath(string relativePath)
            {
                lock (traversalLock)
                    return protectedSourcePaths.Any(path => IsSameOrDescendant(relativePath, path));
            }

            void AddTraversalWarning(string relativePath, string warning)
            {
                lock (traversalLock) traversalWarnings.Add(warning);
                SyncDiagnosticLog.Write(runId, $"WARNING {warning}");
                ReportProgress("Skipped safely", relativePath, force: true);
            }

            async Task ExecuteDiscoveredActionAsync(
                SyncAction action, int workerId, CancellationToken actionCancellation)
            {
                await WaitIfPausedAsync(actionCancellation).ConfigureAwait(false);
                actionCancellation.ThrowIfCancellationRequested();
                var processesFile = action.Kind is SyncActionKind.CopyFile or
                    SyncActionKind.UpdateFile or SyncActionKind.ReplaceFileWithDirectory or
                    SyncActionKind.ReplaceDirectoryWithFile or SyncActionKind.ArchiveDeletedFile;
                var reservation = Math.Max(0, action.BytesToCopy);
                if (reservation > 0)
                {
                    lock (spaceReservationLock)
                    {
                        var required = reservedCopyBytes > long.MaxValue - reservation
                            ? long.MaxValue : reservedCopyBytes + reservation;
                        EnsureAvailableSpace(destinationRoot, required);
                        reservedCopyBytes += reservation;
                    }
                }

                activeWorkers[workerId] = $"{action.Kind}: {action.RelativePath}";
                ReportProgress("Synchronizing", action.RelativePath, force: true);
                try
                {
                    void ReportCurrentFile(long processedBytes, long totalBytes, string stage)
                    {
                        activeWorkers[workerId] = $"{stage}: {action.RelativePath} ({processedBytes:N0}/{totalBytes:N0})";
                        var completedActions = Volatile.Read(ref completed);
                        var copiedBytes = Interlocked.Read(ref completedBytes);
                        var filesDiscovered = Interlocked.Read(ref sourceFiles) +
                                              Interlocked.Read(ref destinationFiles);
                        progress?.Report(new SyncProgress(stage, action.RelativePath,
                            completedActions, 0, copiedBytes, 0)
                        {
                            FilesDiscovered = filesDiscovered,
                            DirectoriesDiscovered = Interlocked.Read(ref sourceDirectories) +
                                                    Interlocked.Read(ref destinationDirectories),
                            FilesProcessed = Interlocked.Read(ref processedFiles),
                            OverallPercent = GetOverallPercent(),
                            CurrentFileBytes = processedBytes,
                            CurrentFileTotalBytes = totalBytes,
                            CurrentFileStage = stage
                        });
                        activity?.Report(new SyncActivity(action, completedActions, 0, copiedBytes, 0)
                        {
                            State = SyncActivityState.InProgress,
                            CurrentFileBytes = processedBytes,
                            CurrentFileTotalBytes = totalBytes,
                            CurrentFileStage = stage
                        });
                    }

                    await ExecuteActionAsync(executionPlan, runRoot, action, actionCancellation,
                            ReportCurrentFile)
                        .ConfigureAwait(false);
                    if (processesFile) Interlocked.Increment(ref processedFiles);
                    var completedActions = Interlocked.Increment(ref completed);
                    var copiedBytes = Interlocked.Add(ref completedBytes, action.BytesToCopy);
                    await WaitIfPausedAsync(actionCancellation).ConfigureAwait(false);
                    actionCancellation.ThrowIfCancellationRequested();
                    lock (manifestLock)
                    {
                        manifest.PlannedActions++;
                        manifest.CompletedActions.Add(action.RelativePath);
                        var now = Environment.TickCount64;
                        if ((completedActions % 100) == 0 || now - lastManifestWriteAt >= 1000)
                        {
                            actionCancellation.ThrowIfCancellationRequested();
                            WriteManifest(runRoot, manifest);
                            lastManifestWriteAt = now;
                        }
                    }
                    activity?.Report(new SyncActivity(action, completedActions, 0, copiedBytes, 0));
                    ReportProgress("Synchronizing", action.RelativePath, force: true);
                }
                catch (SkippableSourceFileException ex)
                {
                    Interlocked.Increment(ref processedFiles);
                    Interlocked.Increment(ref skippedFiles);
                    var warning = $"Source file was skipped and any matching destination item was preserved: " +
                                  $"{action.RelativePath} ({ex.InnerException?.Message ?? ex.Message})";
                    ProtectSourcePath(action.RelativePath, warning);
                    activity?.Report(new SyncActivity(action, Volatile.Read(ref completed), 0,
                        Interlocked.Read(ref completedBytes), 0)
                    {
                        State = SyncActivityState.Skipped,
                        CurrentFileStage = "Skipped safely"
                    });
                    ReportProgress("Skipped safely", action.RelativePath, force: true);
                }
                catch (Exception ex)
                {
                    SyncDiagnosticLog.Write(runId,
                        $"WORKER ERROR worker={workerId}; action={action.Kind}; path={action.RelativePath}", ex);
                    throw;
                }
                finally
                {
                    activeWorkers.TryRemove(workerId, out _);
                    if (reservation > 0)
                    {
                        lock (spaceReservationLock) reservedCopyBytes -= reservation;
                    }
                }
            }

            async Task RunActionPipelineAsync(
                Func<Func<SyncAction, ValueTask>, CancellationToken, Task> produce)
            {
                using var pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var channel = Channel.CreateBounded<(SyncAction Action, TaskCompletionSource? Completion)>(
                    new BoundedChannelOptions(1024)
                    {
                        SingleReader = request.MaxConcurrentFileWorkers == 1,
                        SingleWriter = true,
                        FullMode = BoundedChannelFullMode.Wait
                    });

                async ValueTask EnqueueAsync(SyncAction action)
                {
                    // A destination file must be replaced before discovery probes children below
                    // that path. Other actions remain buffered so discovery and copying overlap.
                    var completion = action.Kind == SyncActionKind.ReplaceFileWithDirectory
                        ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                        : null;
                    await channel.Writer.WriteAsync((action, completion), pipelineCancellation.Token)
                        .ConfigureAwait(false);
                    if (completion is not null)
                        await completion.Task.WaitAsync(pipelineCancellation.Token).ConfigureAwait(false);
                }

                async Task ConsumeAsync(int workerId)
                {
                    try
                    {
                        await foreach (var pending in channel.Reader.ReadAllAsync(pipelineCancellation.Token)
                                           .ConfigureAwait(false))
                        {
                            try
                            {
                                await ExecuteDiscoveredActionAsync(
                                        pending.Action, workerId, pipelineCancellation.Token)
                                    .ConfigureAwait(false);
                                pending.Completion?.TrySetResult();
                            }
                            catch (Exception ex)
                            {
                                pending.Completion?.TrySetException(ex);
                                throw;
                            }
                        }
                    }
                    catch
                    {
                        pipelineCancellation.Cancel();
                        throw;
                    }
                }

                var consumers = Enumerable.Range(1, request.MaxConcurrentFileWorkers)
                    .Select(ConsumeAsync)
                    .ToArray();
                try
                {
                    await produce(EnqueueAsync, pipelineCancellation.Token)
                        .ConfigureAwait(false);
                    channel.Writer.TryComplete();
                    await Task.WhenAll(consumers).ConfigureAwait(false);
                }
                catch (Exception producerException)
                {
                    pipelineCancellation.Cancel();
                    channel.Writer.TryComplete();
                    try { await Task.WhenAll(consumers).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (producerException is not OperationCanceledException) { }
                    catch { throw; }
                    throw;
                }
            }

            try
            {
                await RunActionPipelineAsync(async (enqueue, pipelineToken) =>
                {
                    var pendingSourceDirectories = new Stack<(string FullPath, string RelativePath)>();
                    pendingSourceDirectories.Push((sourceRoot, string.Empty));
                    while (pendingSourceDirectories.TryPop(out var directory))
                    {
                        await WaitIfPausedAsync(pipelineToken).ConfigureAwait(false);
                        pipelineToken.ThrowIfCancellationRequested();
                        FileSystemInfo[] entries;
                        try
                        {
                            entries = await EnumerateDirectoryAsync(directory.FullPath, pipelineToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsFileSystemException(ex) &&
                                                   !string.IsNullOrEmpty(directory.RelativePath))
                        {
                            ProtectSourcePath(directory.RelativePath,
                                $"Source subtree was preserved because it could not be read: {directory.FullPath} ({ex.Message})");
                            continue;
                        }

                        var names = new HashSet<string>(PathComparer);
                        foreach (var entry in entries)
                        {
                            await WaitIfPausedAsync(pipelineToken).ConfigureAwait(false);
                            pipelineToken.ThrowIfCancellationRequested();
                            var relativePath = string.IsNullOrEmpty(directory.RelativePath)
                                ? entry.Name : Path.Combine(directory.RelativePath, entry.Name);
                            FileAttributes attributes;
                            try
                            {
                                entry.Refresh();
                                attributes = entry.Attributes;
                            }
                            catch (Exception ex) when (IsFileSystemException(ex))
                            {
                                ProtectSourcePath(relativePath,
                                    $"Source path was preserved because it could not be inspected: {entry.FullName} ({ex.Message})");
                                continue;
                            }
                            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                            {
                                ProtectSourcePath(relativePath,
                                    $"Source reparse point was skipped and preserved: {entry.FullName}");
                                continue;
                            }
                            if (!names.Add(entry.Name))
                                throw new InvalidOperationException($"Case-colliding path cannot be mirrored safely: {relativePath}");

                            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                            SyncEntrySnapshot sourceSnapshot;
                            try
                            {
                                sourceSnapshot = isDirectory
                                    ? new SyncEntrySnapshot(true, 0, entry.LastWriteTimeUtc, attributes)
                                    : CreateFileSnapshot((FileInfo)entry, attributes);
                            }
                            catch (Exception ex) when (IsFileSystemException(ex))
                            {
                                ProtectSourcePath(relativePath,
                                    $"Source path was preserved because its metadata could not be read: {entry.FullName} ({ex.Message})");
                                continue;
                            }
                            if (isDirectory)
                            {
                                Interlocked.Increment(ref sourceDirectories);
                            }
                            else
                            {
                                var sourceFileNumber = Interlocked.Increment(ref sourceFiles);
                                discovery?.Report(new SyncDiscovery(SyncInventorySide.Source, relativePath,
                                    sourceSnapshot.Length, sourceFileNumber,
                                    sourceFileNumber + Interlocked.Read(ref destinationFiles)));
                            }
                            ReportProgress("Discovering source and synchronizing", relativePath);

                            SyncEntrySnapshot? destinationSnapshot;
                            var destinationPath = Path.Combine(destinationRoot, relativePath);
                            try
                            {
                                destinationSnapshot = SnapshotPath(destinationPath);
                            }
                            catch (Exception ex) when (IsFileSystemException(ex))
                            {
                                if (!isDirectory) Interlocked.Increment(ref processedFiles);
                                ProtectSourcePath(relativePath,
                                    $"Destination path was preserved because it could not be inspected: {destinationPath} ({ex.Message})");
                                continue;
                            }
                            if (destinationSnapshot?.Attributes.HasFlag(FileAttributes.ReparsePoint) == true)
                            {
                                if (!isDirectory) Interlocked.Increment(ref processedFiles);
                                ProtectSourcePath(relativePath,
                                    $"Destination reparse point was preserved: {destinationPath}");
                                continue;
                            }
                            SyncAction? action = null;
                            if (isDirectory)
                            {
                                if (destinationSnapshot is null)
                                    action = new SyncAction(SyncActionKind.CreateDirectory, relativePath, 0,
                                        sourceSnapshot, null);
                                else if (!destinationSnapshot.IsDirectory)
                                {
                                    var destinationFileNumber = Interlocked.Increment(ref destinationFiles);
                                    discovery?.Report(new SyncDiscovery(SyncInventorySide.Destination, relativePath,
                                        destinationSnapshot.Length, destinationFileNumber,
                                        Interlocked.Read(ref sourceFiles) + destinationFileNumber));
                                    action = new SyncAction(SyncActionKind.ReplaceFileWithDirectory, relativePath, 0,
                                        sourceSnapshot, destinationSnapshot);
                                }
                            }
                            else if (destinationSnapshot is null)
                            {
                                action = new SyncAction(SyncActionKind.CopyFile, relativePath,
                                    sourceSnapshot.Length, sourceSnapshot, null);
                            }
                            else if (destinationSnapshot.IsDirectory)
                            {
                                action = new SyncAction(SyncActionKind.ReplaceDirectoryWithFile, relativePath,
                                    sourceSnapshot.Length, sourceSnapshot, destinationSnapshot);
                            }
                            else if (!FilesMatch(sourceSnapshot, destinationSnapshot))
                            {
                                action = new SyncAction(SyncActionKind.UpdateFile, relativePath,
                                    sourceSnapshot.Length, sourceSnapshot, destinationSnapshot);
                            }

                            if (action is not null)
                                await enqueue(action).ConfigureAwait(false);
                            else if (!isDirectory)
                                Interlocked.Increment(ref processedFiles);
                            if (isDirectory) pendingSourceDirectories.Push((entry.FullName, relativePath));
                        }
                    }
                }).ConfigureAwait(false);

                if (Directory.Exists(destinationRoot))
                {
                    await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    VerifySourceRootAccessible(sourceRoot);
                    await RunActionPipelineAsync(async (enqueue, pipelineToken) =>
                    {
                        var pendingDestinationDirectories = new Stack<(string FullPath, string RelativePath)>();
                        pendingDestinationDirectories.Push((destinationRoot, string.Empty));
                        while (pendingDestinationDirectories.TryPop(out var directory))
                        {
                            await WaitIfPausedAsync(pipelineToken).ConfigureAwait(false);
                            pipelineToken.ThrowIfCancellationRequested();
                            FileSystemInfo[] entries;
                            try
                            {
                                entries = await EnumerateDirectoryAsync(directory.FullPath, pipelineToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ex) when (IsFileSystemException(ex))
                            {
                                AddTraversalWarning(directory.RelativePath,
                                    $"Destination subtree was preserved because it could not be read: {directory.FullPath} ({ex.Message})");
                                continue;
                            }

                            var names = new HashSet<string>(PathComparer);
                            foreach (var entry in entries)
                            {
                                await WaitIfPausedAsync(pipelineToken).ConfigureAwait(false);
                                pipelineToken.ThrowIfCancellationRequested();
                                var relativePath = string.IsNullOrEmpty(directory.RelativePath)
                                    ? entry.Name : Path.Combine(directory.RelativePath, entry.Name);
                                if (IsProtectedSourcePath(relativePath)) continue;

                                FileAttributes attributes;
                                try
                                {
                                    entry.Refresh();
                                    attributes = entry.Attributes;
                                }
                                catch (Exception ex) when (IsFileSystemException(ex))
                                {
                                    AddTraversalWarning(relativePath,
                                        $"Destination path was preserved because it could not be inspected: {entry.FullName} ({ex.Message})");
                                    continue;
                                }
                                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                                {
                                    AddTraversalWarning(relativePath,
                                        $"Destination reparse point was preserved: {entry.FullName}");
                                    continue;
                                }
                                if (!names.Add(entry.Name))
                                    throw new InvalidOperationException($"Case-colliding path cannot be mirrored safely: {relativePath}");

                                var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                                SyncEntrySnapshot destinationSnapshot;
                                try
                                {
                                    destinationSnapshot = isDirectory
                                        ? new SyncEntrySnapshot(true, 0, entry.LastWriteTimeUtc, attributes)
                                        : CreateFileSnapshot((FileInfo)entry, attributes);
                                }
                                catch (Exception ex) when (IsFileSystemException(ex))
                                {
                                    AddTraversalWarning(relativePath,
                                        $"Destination path was preserved because its metadata could not be read: {entry.FullName} ({ex.Message})");
                                    continue;
                                }
                                if (isDirectory)
                                {
                                    Interlocked.Increment(ref destinationDirectories);
                                }
                                else
                                {
                                    var destinationFileNumber = Interlocked.Increment(ref destinationFiles);
                                    discovery?.Report(new SyncDiscovery(SyncInventorySide.Destination, relativePath,
                                        destinationSnapshot.Length, destinationFileNumber,
                                        Interlocked.Read(ref sourceFiles) + destinationFileNumber));
                                }
                                ReportProgress("Reconciling destination", relativePath);

                                SyncEntrySnapshot? sourceSnapshot;
                                var sourcePath = Path.Combine(sourceRoot, relativePath);
                                try
                                {
                                    sourceSnapshot = SnapshotPath(sourcePath);
                                }
                                catch (Exception ex) when (IsFileSystemException(ex))
                                {
                                    if (!isDirectory) Interlocked.Increment(ref processedFiles);
                                    AddTraversalWarning(relativePath,
                                        $"Destination path was preserved because its source could not be inspected: {sourcePath} ({ex.Message})");
                                    continue;
                                }
                                if (sourceSnapshot?.Attributes.HasFlag(FileAttributes.ReparsePoint) == true)
                                {
                                    if (!isDirectory) Interlocked.Increment(ref processedFiles);
                                    AddTraversalWarning(relativePath,
                                        $"Destination path was preserved because its source became a reparse point: {sourcePath}");
                                    continue;
                                }
                                if (sourceSnapshot is null)
                                {
                                    var action = new SyncAction(isDirectory
                                            ? SyncActionKind.ArchiveDeletedDirectory
                                            : SyncActionKind.ArchiveDeletedFile,
                                        relativePath, 0, null, destinationSnapshot);
                                    await enqueue(action).ConfigureAwait(false);
                                    continue;
                                }

                                if (sourceSnapshot.IsDirectory != isDirectory)
                                    throw new IOException($"Source changed while synchronizing: {Path.Combine(sourceRoot, relativePath)}");
                                if (isDirectory)
                                {
                                    pendingDestinationDirectories.Push((entry.FullName, relativePath));
                                }
                                else if (!FilesMatch(sourceSnapshot, destinationSnapshot))
                                {
                                    var action = new SyncAction(SyncActionKind.UpdateFile, relativePath,
                                        sourceSnapshot.Length, sourceSnapshot, destinationSnapshot);
                                    await enqueue(action).ConfigureAwait(false);
                                }
                                else
                                {
                                    Interlocked.Increment(ref processedFiles);
                                }
                            }
                        }
                    }).ConfigureAwait(false);
                }

                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                manifest.State = "Completed";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                cancellationToken.ThrowIfCancellationRequested();
                WriteManifest(runRoot, manifest);
                var retentionWarnings = await CleanupRetentionAsync(historyRoot, runRoot,
                    request.RetentionDays, CancellationToken.None).ConfigureAwait(false);
                traversalWarnings.AddRange(retentionWarnings);
                progress?.Report(new SyncProgress("Complete", string.Empty, completed, completed,
                    completedBytes, completedBytes)
                {
                    FilesDiscovered = sourceFiles + destinationFiles,
                    DirectoriesDiscovered = sourceDirectories + destinationDirectories,
                    FilesProcessed = processedFiles,
                    OverallPercent = GetOverallPercent(isComplete: true)
                });
                SyncDiagnosticLog.Write(runId,
                    $"COMPLETE actions={completed}; sourceFiles={sourceFiles}; destinationFiles={destinationFiles}; " +
                    $"sourceDirectories={sourceDirectories}; destinationDirectories={destinationDirectories}; " +
                    $"processedFiles={processedFiles}; skippedFiles={skippedFiles}; warnings={traversalWarnings.Count}");
                return new SyncRunResult(true, false, completed, runRoot, traversalWarnings.ToImmutable())
                {
                    SkippedFiles = skippedFiles
                };
            }
            catch (OperationCanceledException)
            {
                manifest.State = "Cancelled";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                manifest.Error = "Cancelled by the user.";
                WriteManifest(runRoot, manifest);
                SyncDiagnosticLog.Write(runId,
                    $"CANCELLED actions={completed}; sourceFiles={sourceFiles}; destinationFiles={destinationFiles}; " +
                    $"sourceDirectories={sourceDirectories}; destinationDirectories={destinationDirectories}; " +
                    $"processedFiles={processedFiles}; skippedFiles={skippedFiles}; warnings={traversalWarnings.Count}");
                return new SyncRunResult(false, true, completed, runRoot, traversalWarnings.ToImmutable())
                {
                    SkippedFiles = skippedFiles
                };
            }
            catch (Exception ex)
            {
                manifest.State = "Failed";
                manifest.CompletedAt = DateTimeOffset.UtcNow;
                manifest.Error = ex.Message;
                WriteManifest(runRoot, manifest);
                SyncDiagnosticLog.Write(runId,
                    $"FAILED actions={completed}; phase={currentPhase}; path={currentDiscoveryPath}", ex);
                throw;
            }
            finally
            {
                heartbeatCancellation.Cancel();
                try { await heartbeatTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            CurrentPauseController.Value = previousPauseController;
            _executionLock.Release();
        }
    }

    public void ValidateAvailableSpace(SyncPlan plan) =>
        EnsureAvailableSpace(plan.DestinationRoot, plan.TotalBytesToCopy);

    public string GetHistoryRoot(SyncRequest request)
    {
        var source = NormalizeDirectory(request.SourcePath);
        var destination = NormalizeDirectory(request.DestinationPath);
        return CreateHistoryRoot(source, destination);
    }

    private static SyncPlan BuildPlan(
        SyncRequest request,
        IProgress<SyncProgress>? progress,
        IProgress<SyncDiscovery>? discovery,
        CancellationToken cancellationToken)
    {
        if (request.RetentionDays is < 1 or > 3650)
            throw new ArgumentOutOfRangeException(nameof(request), "Retention must be between 1 and 3650 days.");

        var sourceRoot = NormalizeDirectory(request.SourcePath);
        var destinationRoot = NormalizeDirectory(request.DestinationPath);
        if (!Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException($"Source directory does not exist: {sourceRoot}");
        if (File.Exists(destinationRoot))
            throw new IOException("The destination path points to a file.");
        if (PathsOverlap(sourceRoot, destinationRoot))
            throw new InvalidOperationException("Source and destination must not be identical or nested inside one another.");
        if (Directory.GetParent(destinationRoot) is null)
            throw new InvalidOperationException("A volume root cannot be used as the destination. Choose a folder on the volume instead.");

        var historyRoot = CreateHistoryRoot(sourceRoot, destinationRoot);
        if (PathsOverlap(sourceRoot, historyRoot) || PathsOverlap(destinationRoot, historyRoot))
            throw new InvalidOperationException("The managed history location overlaps the source or destination.");

        ReportPlanningProgress(progress, "Reading source", sourceRoot, 0, 0);
        var source = ReadInventory(sourceRoot, mustExist: true, SyncInventorySide.Source,
            priorFilesDiscovered: 0, priorDirectoriesDiscovered: 0,
            phaseStart: 0, phaseEnd: 35, progress, discovery, cancellationToken);
        ReportPlanningProgress(progress, "Source inventory complete", sourceRoot,
            source.FileCount, 35, source.DirectoryCount);

        ReportPlanningProgress(progress, "Reading destination", destinationRoot,
            source.FileCount, 35, source.DirectoryCount);
        var destination = ReadInventory(destinationRoot, mustExist: false, SyncInventorySide.Destination,
            source.FileCount, source.DirectoryCount,
            phaseStart: 35, phaseEnd: 70, progress, discovery, cancellationToken);
        var totalFiles = source.FileCount + destination.FileCount;
        var totalDirectories = source.DirectoryCount + destination.DirectoryCount;
        ReportPlanningProgress(progress, "Destination inventory complete", destinationRoot,
            totalFiles, 70, totalDirectories);

        var blockers = source.Issues.Concat(destination.Issues).ToImmutableArray();
        var actions = BuildActions(source.Entries, destination.Entries, totalFiles, progress, cancellationToken);
        var plan = new SyncPlan(request, sourceRoot, destinationRoot, historyRoot,
            DateTimeOffset.UtcNow, actions, blockers)
        {
            SourceFilesDiscovered = source.FileCount,
            DestinationFilesDiscovered = destination.FileCount,
            SourceDirectoriesDiscovered = source.DirectoryCount,
            DestinationDirectoriesDiscovered = destination.DirectoryCount
        };
        ReportPlanningProgress(progress, "Preview complete", string.Empty,
            totalFiles, 100, totalDirectories);
        return plan;
    }

    private static void ReportPlanningProgress(
        IProgress<SyncProgress>? progress, string phase, string path, long filesDiscovered,
        double percent, long directoriesDiscovered = 0) =>
        progress?.Report(new SyncProgress(phase, path, 0, 0, 0, 0)
        {
            FilesDiscovered = filesDiscovered,
            DirectoriesDiscovered = directoriesDiscovered,
            OverallPercent = percent,
            IsEstimate = percent < 100
        });

    private static ImmutableArray<SyncAction> BuildActions(
        Dictionary<string, SyncEntrySnapshot> source,
        Dictionary<string, SyncEntrySnapshot> destination,
        long filesDiscovered,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        var actions = ImmutableArray.CreateBuilder<SyncAction>();
        var directoryReplacements = new HashSet<string>(PathComparer);
        var totalEntries = Math.Max(1, source.Count + destination.Count(pair => !source.ContainsKey(pair.Key)));
        var processedEntries = 0;

        void ReportEntryProgress(string path)
        {
            processedEntries++;
            if ((processedEntries & 1023) != 0) return;
            var percent = 70 + Math.Min(28, processedEntries * 28d / totalEntries);
            ReportPlanningProgress(progress, "Building preview", path, filesDiscovered, percent);
        }

        ReportPlanningProgress(progress, "Building preview", string.Empty, filesDiscovered, 70);

        foreach (var pair in source.OrderBy(pair => Depth(pair.Key)).ThenBy(pair => pair.Key, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportEntryProgress(pair.Key);
            var relativePath = pair.Key;
            var sourceEntry = pair.Value;
            destination.TryGetValue(relativePath, out var destinationEntry);

            if (sourceEntry.IsDirectory)
            {
                if (destinationEntry is null)
                    actions.Add(new SyncAction(SyncActionKind.CreateDirectory, relativePath, 0, sourceEntry, null));
                else if (!destinationEntry.IsDirectory)
                    actions.Add(new SyncAction(SyncActionKind.ReplaceFileWithDirectory, relativePath, 0, sourceEntry, destinationEntry));
                continue;
            }

            if (destinationEntry is null)
                actions.Add(new SyncAction(SyncActionKind.CopyFile, relativePath, sourceEntry.Length, sourceEntry, null));
            else if (destinationEntry.IsDirectory)
            {
                actions.Add(new SyncAction(SyncActionKind.ReplaceDirectoryWithFile,
                    relativePath, sourceEntry.Length, sourceEntry, destinationEntry));
                directoryReplacements.Add(relativePath);
            }
            else if (!FilesMatch(sourceEntry, destinationEntry))
                actions.Add(new SyncAction(SyncActionKind.UpdateFile,
                    relativePath, sourceEntry.Length, sourceEntry, destinationEntry));
        }

        var selectedExtraDirectories = new List<string>();
        foreach (var pair in destination
                     .Where(pair => !source.ContainsKey(pair.Key))
                     .OrderBy(pair => Depth(pair.Key)).ThenBy(pair => pair.Key, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportEntryProgress(pair.Key);
            if (directoryReplacements.Any(path => IsSameOrDescendant(pair.Key, path))) continue;
            if (selectedExtraDirectories.Any(path => IsSameOrDescendant(pair.Key, path))) continue;

            actions.Add(new SyncAction(pair.Value.IsDirectory
                    ? SyncActionKind.ArchiveDeletedDirectory
                    : SyncActionKind.ArchiveDeletedFile,
                pair.Key, 0, null, pair.Value));
            if (pair.Value.IsDirectory) selectedExtraDirectories.Add(pair.Key);
        }

        ReportPlanningProgress(progress, "Finalizing preview", string.Empty, filesDiscovered, 98);
        return actions
            .OrderBy(ActionPhase)
            .ThenBy(action => ActionPhase(action) == 0 ? Depth(action.RelativePath) : -Depth(action.RelativePath))
            .ThenBy(action => action.RelativePath, PathComparer)
            .ToImmutableArray();
    }

    private static int ActionPhase(SyncAction action) => action.Kind switch
    {
        SyncActionKind.CreateDirectory or SyncActionKind.ReplaceFileWithDirectory => 0,
        SyncActionKind.CopyFile or SyncActionKind.UpdateFile or SyncActionKind.ReplaceDirectoryWithFile => 1,
        _ => 2
    };

    private static bool FilesMatch(SyncEntrySnapshot source, SyncEntrySnapshot destination) =>
        source.Length == destination.Length &&
        Math.Abs((source.LastWriteTimeUtc - destination.LastWriteTimeUtc).TotalSeconds) <= 2;

    private static Inventory ReadInventory(
        string root,
        bool mustExist,
        SyncInventorySide side,
        long priorFilesDiscovered,
        long priorDirectoriesDiscovered,
        double phaseStart,
        double phaseEnd,
        IProgress<SyncProgress>? progress,
        IProgress<SyncDiscovery>? discovery,
        CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, SyncEntrySnapshot>(PathComparer);
        var issues = ImmutableArray.CreateBuilder<string>();
        long fileCount = 0;
        long directoryCount = 0;
        if (!Directory.Exists(root))
        {
            if (mustExist) issues.Add($"Directory does not exist: {root}");
            return new Inventory(entries, issues.ToImmutable(), fileCount, directoryCount);
        }

        try
        {
            if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            {
                issues.Add($"Reparse-point roots are not supported: {root}");
                return new Inventory(entries, issues.ToImmutable(), fileCount, directoryCount);
            }
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            issues.Add($"Could not inspect {root}: {ex.Message}");
            return new Inventory(entries, issues.ToImmutable(), fileCount, directoryCount);
        }

        var pending = new Stack<(string FullPath, string RelativePath)>();
        pending.Push((root, string.Empty));
        long completedDirectories = 0;
        var lastReportedPercent = phaseStart;
        var lastProgressReportAt = Environment.TickCount64;

        void ReportDiscoveryProgress(string path)
        {
            var now = Environment.TickCount64;
            if (now - lastProgressReportAt < 100) return;
            lastProgressReportAt = now;

            // Directory completion is the best progress signal available without an expensive
            // second traversal. The file-count curve keeps large, flat folders visibly moving.
            var knownDirectoryFraction = completedDirectories /
                Math.Max(1d, completedDirectories + pending.Count + 1d);
            var fileCountFraction = 1d - 1d / Math.Sqrt(1d + fileCount / 2048d);
            var estimatedFraction = Math.Min(0.98d, Math.Max(knownDirectoryFraction, fileCountFraction));
            var percent = Math.Max(lastReportedPercent,
                phaseStart + ((phaseEnd - phaseStart) * estimatedFraction));
            lastReportedPercent = percent;
            ReportPlanningProgress(progress, $"Reading {side.ToString().ToLowerInvariant()}", path,
                priorFilesDiscovered + fileCount, percent,
                priorDirectoriesDiscovered + directoryCount);
        }

        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerator<FileSystemInfo>? enumerator = null;
            try
            {
                enumerator = new DirectoryInfo(directory.FullPath).EnumerateFileSystemInfos().GetEnumerator();
                while (true)
                {
                    FileSystemInfo entry;
                    try
                    {
                        if (!enumerator.MoveNext()) break;
                        entry = enumerator.Current;
                        entry.Refresh();
                    }
                    catch (Exception ex) when (IsFileSystemException(ex))
                    {
                        issues.Add($"Could not completely read {directory.FullPath}: {ex.Message}");
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = entry.Attributes;
                        var relativePath = string.IsNullOrEmpty(directory.RelativePath)
                            ? entry.Name : Path.Combine(directory.RelativePath, entry.Name);
                        if (attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            issues.Add($"Reparse points are not followed: {entry.FullName}");
                            continue;
                        }

                        var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                        var snapshot = isDirectory
                            ? new SyncEntrySnapshot(true, 0, entry.LastWriteTimeUtc, attributes)
                            : CreateFileSnapshot((FileInfo)entry, attributes);
                        if (!entries.TryAdd(relativePath, snapshot))
                        {
                            issues.Add($"Case-colliding path cannot be mirrored safely: {relativePath}");
                            continue;
                        }

                        if (isDirectory)
                        {
                            directoryCount++;
                            pending.Push((entry.FullName, relativePath));
                        }
                        else
                        {
                            fileCount++;
                            discovery?.Report(new SyncDiscovery(side, relativePath, snapshot.Length,
                                fileCount, priorFilesDiscovered + fileCount));
                            if ((fileCount & 255) == 0) ReportDiscoveryProgress(relativePath);
                        }
                    }
                    catch (Exception ex) when (IsFileSystemException(ex))
                    {
                        issues.Add($"Could not inspect {entry.FullName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                issues.Add($"Could not enumerate {directory.FullPath}: {ex.Message}");
            }
            finally
            {
                enumerator?.Dispose();
            }

            completedDirectories++;
            ReportDiscoveryProgress(directory.RelativePath);
        }
        return new Inventory(entries, issues.ToImmutable(), fileCount, directoryCount);
    }

    private static Task WaitIfPausedAsync(CancellationToken cancellationToken) =>
        CurrentPauseController.Value?.WaitIfPausedAsync(cancellationToken) ?? Task.CompletedTask;

    private static async Task<FileSystemInfo[]> EnumerateDirectoryAsync(
        string path, CancellationToken cancellationToken)
    {
        var entries = new List<FileSystemInfo>();
        IEnumerator<FileSystemInfo>? enumerator = null;
        try
        {
            enumerator = new DirectoryInfo(path).EnumerateFileSystemInfos().GetEnumerator();
            while (true)
            {
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!enumerator.MoveNext()) break;
                entries.Add(enumerator.Current);
            }
            return entries.ToArray();
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            throw new IOException($"Could not completely read {path}: {ex.Message}", ex);
        }
        finally
        {
            enumerator?.Dispose();
        }
    }

    private static void VerifySourceRootAccessible(string sourceRoot)
    {
        try
        {
            var attributes = File.GetAttributes(sourceRoot);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Source root changed or is no longer a normal directory: {sourceRoot}");

            // Opening the enumeration and requesting one entry verifies that the directory can
            // actually be read without materializing a potentially enormous source root.
            using var enumerator = new DirectoryInfo(sourceRoot).EnumerateFileSystemInfos().GetEnumerator();
            _ = enumerator.MoveNext();
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            throw new IOException(
                $"Source root is not accessible; destination cleanup was stopped safely: {sourceRoot}", ex);
        }
    }

    private static void ConfirmSourcePathAbsent(string sourceRoot, string relativePath)
    {
        VerifySourceRootAccessible(sourceRoot);
        var sourcePath = Path.Combine(sourceRoot, relativePath);
        var missingChildName = Path.GetFileName(sourcePath);
        var parentPath = Path.GetDirectoryName(sourcePath)
            ?? throw new IOException($"Could not validate the missing source path: {sourcePath}");

        // A missing directory can make all of its descendants appear absent. Walk to the nearest
        // existing parent, then perform one throwing, exact-name enumeration to distinguish a
        // genuine deletion from an inaccessible or disconnected source.
        while (!string.Equals(parentPath, sourceRoot, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var attributes = File.GetAttributes(parentPath);
                if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Source changed while synchronizing: {parentPath}");
                break;
            }
            catch (DirectoryNotFoundException)
            {
                missingChildName = Path.GetFileName(parentPath);
                parentPath = Path.GetDirectoryName(parentPath)
                    ?? throw new IOException($"Could not validate the missing source path: {sourcePath}");
            }
            catch (FileNotFoundException)
            {
                missingChildName = Path.GetFileName(parentPath);
                parentPath = Path.GetDirectoryName(parentPath)
                    ?? throw new IOException($"Could not validate the missing source path: {sourcePath}");
            }
        }

        try
        {
            var matches = new DirectoryInfo(parentPath)
                .EnumerateFileSystemInfos(missingChildName, SearchOption.TopDirectoryOnly)
                .Where(entry => PathComparer.Equals(entry.Name, missingChildName))
                .Take(2)
                .ToArray();
            if (matches.Length == 0) return;
            if (matches.Length > 1)
                throw new IOException($"Source changed while synchronizing (case-colliding path): {relativePath}");
            throw new IOException($"Source changed while synchronizing; a path scheduled for cleanup reappeared: " +
                                  Path.Combine(sourceRoot, relativePath));
        }
        catch (IOException ex) when (ex.Message.StartsWith(
                   "Source changed while synchronizing", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            throw new IOException(
                $"Source path availability could not be confirmed; destination cleanup was stopped safely: {sourcePath}", ex);
        }
    }

    private static FileSystemInfo[] EnumerateDirectory(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFileSystemInfos().ToArray();
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            throw new IOException($"Could not completely read {path}: {ex.Message}", ex);
        }
    }

    private static void EnsureAvailableSpace(string destinationRoot, long requiredBytes)
    {
        if (requiredBytes <= 0) return;

        long availableBytes;
        try
        {
            var volumeRoot = Path.GetPathRoot(destinationRoot);
            if (string.IsNullOrEmpty(volumeRoot)) return;
            var drive = new DriveInfo(volumeRoot);
            if (!drive.IsReady) return;
            availableBytes = drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Some network and virtual filesystems do not expose reliable free-space data.
            return;
        }

        if (availableBytes < requiredBytes)
            throw new IOException($"Not enough free space on the destination volume. " +
                                  $"The next operation requires {requiredBytes:N0} bytes, but only " +
                                  $"{availableBytes:N0} bytes are available.");
    }

    private static SyncEntrySnapshot CreateFileSnapshot(FileInfo file, FileAttributes attributes)
    {
        file.Refresh();
        return new SyncEntrySnapshot(false, file.Length, file.LastWriteTimeUtc, attributes);
    }

    private static async Task ExecuteActionAsync(
        SyncPlan plan,
        string runRoot,
        SyncAction action,
        CancellationToken cancellationToken,
        Action<long, long, string>? fileProgress = null)
    {
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var sourcePath = Path.Combine(plan.SourceRoot, action.RelativePath);
        var destinationPath = Path.Combine(plan.DestinationRoot, action.RelativePath);
        switch (action.Kind)
        {
            case SyncActionKind.CreateDirectory:
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ValidateDestination(destinationPath, action.ExpectedDestination);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(destinationPath);
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                break;

            case SyncActionKind.CopyFile:
                await InstallFileAsync(plan, runRoot, action, sourcePath,
                    destinationPath, archiveExisting: false, cancellationToken, fileProgress).ConfigureAwait(false);
                break;

            case SyncActionKind.UpdateFile:
                await InstallFileAsync(plan, runRoot, action, sourcePath,
                    destinationPath, archiveExisting: true, cancellationToken, fileProgress).ConfigureAwait(false);
                break;

            case SyncActionKind.ArchiveDeletedFile:
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ValidateDestination(destinationPath, action.ExpectedDestination);
                ConfirmSourcePathAbsent(plan.SourceRoot, action.RelativePath);
                cancellationToken.ThrowIfCancellationRequested();
                MoveFileToArchive(destinationPath, ArchivePath(runRoot, "deleted", action.RelativePath));
                break;

            case SyncActionKind.ArchiveDeletedDirectory:
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ValidateDestination(destinationPath, action.ExpectedDestination);
                ConfirmSourcePathAbsent(plan.SourceRoot, action.RelativePath);
                cancellationToken.ThrowIfCancellationRequested();
                MoveDirectoryToArchive(destinationPath, ArchivePath(runRoot, "deleted", action.RelativePath));
                break;

            case SyncActionKind.ReplaceFileWithDirectory:
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ValidateDestination(destinationPath, action.ExpectedDestination);
                cancellationToken.ThrowIfCancellationRequested();
                var archivedFile = ArchivePath(runRoot, "replaced", action.RelativePath);
                // Keep this rollback-protected archive/install pair atomic with respect to pausing.
                MoveFileToArchive(destinationPath, archivedFile);
                try { Directory.CreateDirectory(destinationPath); }
                catch
                {
                    if (!File.Exists(destinationPath) && !Directory.Exists(destinationPath))
                        File.Move(archivedFile, destinationPath);
                    throw;
                }
                break;

            case SyncActionKind.ReplaceDirectoryWithFile:
                await ReplaceDirectoryWithFileAsync(plan, runRoot, action,
                    sourcePath, destinationPath, cancellationToken, fileProgress).ConfigureAwait(false);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private static async Task InstallFileAsync(
        SyncPlan plan,
        string runRoot,
        SyncAction action,
        string sourcePath,
        string destinationPath,
        bool archiveExisting,
        CancellationToken cancellationToken,
        Action<long, long, string>? fileProgress)
    {
        ValidateSource(sourcePath, action.ExpectedSource);
        ValidateDestination(destinationPath, action.ExpectedDestination);
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var staged = await StageFileAsync(sourcePath, destinationPath,
            action.ExpectedSource!, plan.Request.VerifyCopiedFiles, cancellationToken, fileProgress).ConfigureAwait(false);
        try
        {
            if (archiveExisting)
            {
                var archivePath = ArchivePath(runRoot, "replaced", action.RelativePath);
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
                if (File.Exists(archivePath) || Directory.Exists(archivePath))
                    throw new IOException($"History already contains {action.RelativePath}.");
            }

            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSource(sourcePath, action.ExpectedSource);
            ValidateDestination(destinationPath, action.ExpectedDestination);
            cancellationToken.ThrowIfCancellationRequested();
            if (!archiveExisting)
            {
                File.Move(staged.TemporaryPath, destinationPath);
            }
            else
            {
                var archivePath = ArchivePath(runRoot, "replaced", action.RelativePath);
                var oldAttributes = File.GetAttributes(destinationPath);
                if (oldAttributes.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(destinationPath, oldAttributes & ~FileAttributes.ReadOnly);
                try
                {
                    File.Replace(staged.TemporaryPath, destinationPath, archivePath, true);
                    File.SetAttributes(archivePath, oldAttributes);
                }
                catch
                {
                    if (File.Exists(destinationPath)) File.SetAttributes(destinationPath, oldAttributes);
                    throw;
                }
            }
            ApplySourceMetadata(destinationPath, staged.SourceSnapshot);
        }
        finally
        {
            TryDeleteFile(staged.TemporaryPath);
        }
    }

    private static async Task ReplaceDirectoryWithFileAsync(
        SyncPlan plan,
        string runRoot,
        SyncAction action,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken,
        Action<long, long, string>? fileProgress)
    {
        ValidateSource(sourcePath, action.ExpectedSource);
        ValidateDestination(destinationPath, action.ExpectedDestination);
        var staged = await StageFileAsync(sourcePath, destinationPath,
            action.ExpectedSource!, plan.Request.VerifyCopiedFiles, cancellationToken, fileProgress).ConfigureAwait(false);
        var archivePath = ArchivePath(runRoot, "replaced", action.RelativePath);
        try
        {
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSource(sourcePath, action.ExpectedSource);
            ValidateDestination(destinationPath, action.ExpectedDestination);
            cancellationToken.ThrowIfCancellationRequested();
            // Do not pause inside this rollback-protected archive/install group.
            MoveDirectoryToArchive(destinationPath, archivePath);
            try
            {
                File.Move(staged.TemporaryPath, destinationPath);
                ApplySourceMetadata(destinationPath, staged.SourceSnapshot);
            }
            catch
            {
                if (!File.Exists(destinationPath) && !Directory.Exists(destinationPath))
                    Directory.Move(archivePath, destinationPath);
                throw;
            }
        }
        finally
        {
            TryDeleteFile(staged.TemporaryPath);
        }
    }

    private static async Task<StagedFile> StageFileAsync(
        string sourcePath,
        string destinationPath,
        SyncEntrySnapshot expectedSource,
        bool verify,
        CancellationToken cancellationToken,
        Action<long, long, string>? fileProgress)
    {
        var directory = Path.GetDirectoryName(destinationPath)!;
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var temporaryPath = Path.Combine(directory, $".diskpulse-{Guid.NewGuid():N}.tmp");
        var workMultiplier = verify ? 3 : 1;
        var totalWork = expectedSource.Length <= long.MaxValue / workMultiplier
            ? expectedSource.Length * workMultiplier
            : long.MaxValue;
        var lastProgressReportAt = 0L;

        void ReportWork(long completedWork, string stage, bool force = false)
        {
            if (fileProgress is null) return;
            var now = Environment.TickCount64;
            if (!force && now - lastProgressReportAt < 5000) return;
            lastProgressReportAt = now;
            fileProgress(Math.Min(completedWork, totalWork), totalWork, stage);
        }

        try
        {
            ReportWork(0, "Copying", force: true);
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            FileStream source;
            try
            {
                source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                throw new SourceFileUnavailableException(sourcePath, ex);
            }

            await using (source)
            await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 128];
                long copiedBytes = 0;
                while (true)
                {
                    await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsFileSystemException(ex))
                    {
                        throw new SourceFileUnavailableException(sourcePath, ex);
                    }
                    if (read == 0) break;
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    copiedBytes += read;
                    ReportWork(copiedBytes, "Copying");
                }
                ReportWork(expectedSource.Length, "Copying", force: true);
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                destination.Flush(flushToDisk: true);
            }

            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var stagedInfo = new FileInfo(temporaryPath);
            stagedInfo.Refresh();
            if (stagedInfo.Length != expectedSource.Length)
                throw new SourceFileChangedException(sourcePath);
            ValidateSource(sourcePath, expectedSource);

            if (verify)
            {
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ReportWork(expectedSource.Length, "Verifying source", force: true);
                byte[] sourceHash;
                try
                {
                    sourceHash = await HashFileAsync(sourcePath, cancellationToken,
                        bytes => ReportWork(expectedSource.Length + bytes, "Verifying source")).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFileSystemException(ex))
                {
                    throw new SourceFileUnavailableException(sourcePath, ex);
                }
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ReportWork(expectedSource.Length * 2, "Verifying copy", force: true);
                var destinationHash = await HashFileAsync(temporaryPath, cancellationToken,
                    bytes => ReportWork(expectedSource.Length * 2 + bytes, "Verifying copy")).ConfigureAwait(false);
                ReportWork(totalWork, "Verifying copy", force: true);
                if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                    throw new IOException($"Verification failed while copying: {sourcePath}");
                ValidateSource(sourcePath, expectedSource);
            }

            return new StagedFile(temporaryPath, expectedSource);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
        }
    }

    private static async Task<byte[]> HashFileAsync(
        string path,
        CancellationToken cancellationToken,
        Action<long>? progress = null)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 128];
        long processedBytes = 0;
        while (true)
        {
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
            processedBytes += read;
            progress?.Invoke(processedBytes);
        }
        return hash.GetHashAndReset();
    }

    private static void ValidateSource(string path, SyncEntrySnapshot? expected)
    {
        SyncEntrySnapshot? current;
        try { current = SnapshotPath(path); }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            throw new SourceFileUnavailableException(path, ex);
        }
        if (!SnapshotsMatch(current, expected))
            throw new SourceFileChangedException(path);
    }

    private static void ValidateDestination(string path, SyncEntrySnapshot? expected)
    {
        var current = SnapshotPath(path);
        if (!SnapshotsMatch(current, expected))
            throw new IOException($"Destination changed after preview: {path}");
    }

    private static SyncEntrySnapshot? SnapshotPath(string path)
    {
        if (File.Exists(path))
        {
            var file = new FileInfo(path);
            file.Refresh();
            return CreateFileSnapshot(file, file.Attributes);
        }
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            directory.Refresh();
            return new SyncEntrySnapshot(true, 0, directory.LastWriteTimeUtc, directory.Attributes);
        }
        return null;
    }

    private static bool SnapshotsMatch(SyncEntrySnapshot? actual, SyncEntrySnapshot? expected)
    {
        if (actual is null || expected is null) return actual is null && expected is null;
        if (actual.IsDirectory != expected.IsDirectory) return false;
        return actual.IsDirectory ||
               (actual.Length == expected.Length && actual.LastWriteTimeUtc == expected.LastWriteTimeUtc);
    }

    private static void ApplySourceMetadata(string destinationPath, SyncEntrySnapshot source)
    {
        File.SetLastWriteTimeUtc(destinationPath, source.LastWriteTimeUtc);
        var safeAttributes = source.Attributes &
            (FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.NotContentIndexed);
        File.SetAttributes(destinationPath, safeAttributes == 0 ? FileAttributes.Normal : safeAttributes);
    }

    private static void MoveFileToArchive(string path, string archivePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        if (File.Exists(archivePath) || Directory.Exists(archivePath))
            throw new IOException($"History path already exists: {archivePath}");
        File.Move(path, archivePath);
    }

    private static void MoveDirectoryToArchive(string path, string archivePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        if (File.Exists(archivePath) || Directory.Exists(archivePath))
            throw new IOException($"History path already exists: {archivePath}");
        Directory.Move(path, archivePath);
    }

    private static string ArchivePath(string runRoot, string category, string relativePath) =>
        Path.Combine(runRoot, category, relativePath);

    private static bool PlansMatch(SyncPlan expected, SyncPlan actual) =>
        string.Equals(expected.SourceRoot, actual.SourceRoot, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(expected.DestinationRoot, actual.DestinationRoot, StringComparison.OrdinalIgnoreCase) &&
        expected.Actions.SequenceEqual(actual.Actions);

    private static void PrepareHistory(string historyRoot, string runRoot)
    {
        Directory.CreateDirectory(runRoot);
        var managedRoot = Directory.GetParent(historyRoot)?.FullName;
        if (managedRoot is not null)
        {
            try { File.SetAttributes(managedRoot, File.GetAttributes(managedRoot) | FileAttributes.Hidden); }
            catch { /* The history remains safe even if the hidden attribute cannot be set. */ }
        }
    }

    private static async Task<ImmutableArray<string>> CleanupRetentionAsync(
        string historyRoot,
        string currentRunRoot,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var warnings = ImmutableArray.CreateBuilder<string>();
            var runsRoot = Path.Combine(historyRoot, "runs");
            if (!Directory.Exists(runsRoot)) return warnings.ToImmutable();
            var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
            foreach (var runDirectory in Directory.EnumerateDirectories(runsRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(runDirectory, currentRunRoot, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var manifestPath = Path.Combine(runDirectory, "manifest.json");
                    if (!File.Exists(manifestPath)) continue;
                    var manifest = JsonSerializer.Deserialize<RunManifest>(
                        File.ReadAllText(manifestPath), JsonOptions);
                    if (manifest is not { State: "Completed", CompletedAt: { } completedAt } || completedAt >= cutoff) continue;
                    if (File.GetAttributes(runDirectory).HasFlag(FileAttributes.ReparsePoint))
                    {
                        warnings.Add($"Skipped reparse-point history entry: {runDirectory}");
                        continue;
                    }
                    Directory.Delete(runDirectory, recursive: true);
                }
                catch (Exception ex) when (IsFileSystemException(ex) || ex is JsonException)
                {
                    warnings.Add($"Could not prune {Path.GetFileName(runDirectory)}: {ex.Message}");
                }
            }
            return warnings.ToImmutable();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteManifest(string runRoot, RunManifest manifest)
    {
        Directory.CreateDirectory(runRoot);
        var path = Path.Combine(runRoot, "manifest.json");
        var temporaryPath = path + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A source and destination are required.");
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath) ?? throw new ArgumentException($"Path has no root: {path}");
        return fullPath.Length == root.Length ? root : Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static string CreateHistoryRoot(string sourceRoot, string destinationRoot)
    {
        var parent = Directory.GetParent(destinationRoot)?.FullName
            ?? throw new InvalidOperationException("The destination must have a parent directory.");
        var identity = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(sourceRoot.ToUpperInvariant() + "\0" + destinationRoot.ToUpperInvariant())))[..16];
        return Path.Combine(parent, ".diskpulse-history", identity);
    }

    private static bool PathsOverlap(string left, string right) =>
        IsSameOrDescendant(left, right) || IsSameOrDescendant(right, left);

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        if (string.Equals(candidate, ancestor, StringComparison.OrdinalIgnoreCase)) return true;
        if (!candidate.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase)) return false;
        if (Path.EndsInDirectorySeparator(ancestor)) return true;
        return candidate.Length > ancestor.Length &&
               (candidate[ancestor.Length] == Path.DirectorySeparatorChar ||
                candidate[ancestor.Length] == Path.AltDirectorySeparatorChar);
    }

    private static int Depth(string path) => path.Count(character =>
        character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar);

    private static bool IsFileSystemException(Exception exception) => exception is
        IOException or UnauthorizedAccessException or System.Security.SecurityException or
        NotSupportedException or ArgumentException;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed record Inventory(
        Dictionary<string, SyncEntrySnapshot> Entries,
        ImmutableArray<string> Issues,
        long FileCount,
        long DirectoryCount);

    private sealed record StagedFile(string TemporaryPath, SyncEntrySnapshot SourceSnapshot);

    private abstract class SkippableSourceFileException : IOException
    {
        protected SkippableSourceFileException(string message, Exception? innerException = null)
            : base(message, innerException) { }
    }

    private sealed class SourceFileUnavailableException(string path, Exception innerException)
        : SkippableSourceFileException(
            $"Source file could not be read and was skipped safely: {path} ({innerException.Message})",
            innerException);

    private sealed class SourceFileChangedException(string path)
        : SkippableSourceFileException($"Source file changed while being synchronized: {path}");

    private sealed class RunManifest
    {
        public string RunId { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public string SourceRoot { get; set; } = string.Empty;
        public string DestinationRoot { get; set; } = string.Empty;
        public int PlannedActions { get; set; }
        public List<string> CompletedActions { get; set; } = [];
        public string? Error { get; set; }
    }
}
