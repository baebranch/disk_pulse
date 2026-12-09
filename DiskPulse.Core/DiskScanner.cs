using System.Runtime.InteropServices;

namespace DiskPulse.Core;

public sealed record ScanOptions(bool IncludeHidden = true, long MinimumBytes = 0);
public sealed record DriveSnapshot(string Name, string RootPath, string Format, long TotalBytes, long FreeBytes, bool IsReady);

public sealed class ScanNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsAggregateRoot { get; init; }
    /// <summary>True for the explicit residual that reconciles a completed drive tree to physical used capacity.</summary>
    public bool IsReconciliation { get; init; }
    /// <summary>Physical capacity metadata for a scanned volume root; null for arbitrary folders.</summary>
    public long? DriveTotalBytes { get; init; }
    public long? DriveFreeBytes { get; init; }
    public bool IsInaccessible { get; set; }
    public long SizeBytes { get; set; }
    public long FileCount { get; set; }
    public long DirectoryCount { get; set; }
    public ScanNode? Parent { get; internal set; }
    public List<ScanNode> Children { get; } = [];
}

public sealed class ScanSummary
{
    public long FilesVisited;
    public long DirectoriesVisited;
    public long InaccessibleEntries;
    public bool BackupPrivilegeEnabled;
    /// <summary>Logs which paths could not be read and why (the first 100 in full, then a total).</summary>
    public LimitedLog InaccessibleLog { get; } = new("Scanner", "inaccessible paths");
}

/// <summary>
/// A scan that starts returning a live, mutating tree immediately. The tree is safe to read
/// from another thread as long as callers take <see cref="DiskScanner.SyncRoot"/> for the
/// duration of the read (matching the short-lived locks taken during each mutation).
/// </summary>
public sealed class LiveScan(ScanNode root, ScanSummary summary, Task completion)
{
    public ScanNode Root { get; } = root;
    public ScanSummary Summary { get; } = summary;
    public Task Completion { get; } = completion;
}

public sealed class DiskScanner
{
    /// <summary>Single coarse-grained lock guarding every mutation of a live tree. Callers reading
    /// the tree from the UI thread while a scan is in flight should hold this lock for the duration
    /// of the read to avoid torn/half-updated collections.</summary>
    public object SyncRoot { get; } = new();

    public static IReadOnlyList<DriveSnapshot> DiscoverDrives() => DriveInfo.GetDrives()
        .Select(d => d.IsReady
            ? new DriveSnapshot(d.Name, d.RootDirectory.FullName,
                Safe(() => d.DriveFormat, "Unknown", $"the file system of {d.Name}"),
                Safe(() => d.TotalSize, 0L, $"the size of {d.Name}"),
                Safe(() => d.TotalFreeSpace, 0L, $"the free space of {d.Name}"), true)
            // Drives that are not ready (empty card readers, disconnected network drives) are expected; no warning.
            : new DriveSnapshot(d.Name, d.RootDirectory.FullName, "Unknown", 0, 0, false)).ToList();

    /// <summary>Starts scanning one or more roots. The returned tree is populated incrementally on
    /// background threads and can be read/navigated immediately; await <see cref="LiveScan.Completion"/>
    /// to know when every path has finished.</summary>
    public LiveScan StartScan(IReadOnlyList<string> paths, ScanOptions options, CancellationToken token)
    {
        var distinctPaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctPaths.Length == 0) throw new ArgumentException("At least one path is required.", nameof(paths));
        foreach (var path in distinctPaths)
            if (!Directory.Exists(path) && !File.Exists(path))
                AppLog.Warn("Scanner", $"Scan path does not exist or is not accessible: {path}");
        var summary = new ScanSummary
        {
            BackupPrivilegeEnabled = WindowsBackupEnumeration.TryEnableBackupPrivilege()
        };
        var roots = distinctPaths.Select(path => CreateRoot(path, options, summary)).ToList();

        ScanNode resultRoot;
        if (roots.Count == 1) resultRoot = roots[0].Node;
        else
        {
            resultRoot = new ScanNode { Name = "Selected drives", FullPath = string.Empty, IsDirectory = true, IsAggregateRoot = true };
            lock (SyncRoot)
            {
                foreach (var root in roots)
                {
                    root.Node.Parent = resultRoot;
                    resultRoot.Children.Add(root.Node);
                    if (root.Node.IsDirectory) resultRoot.DirectoryCount++;
                }
            }
        }

        // Start workers only after every parent link is established. Otherwise a fast worker can
        // propagate early file sizes before its drive root is attached to the combined root.
        AppLog.Info("Scanner", $"Scan started: {string.Join(", ", distinctPaths)} · hidden {(options.IncludeHidden ? "included" : "excluded")} · " +
                               $"backup privilege {(summary.BackupPrivilegeEnabled ? "enabled" : "not available (not elevated)")}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var tasks = roots.Select(root => Task.Run(() => root.Populate(token), token)).ToArray();
        return new LiveScan(resultRoot, summary, CompleteScanAsync());

        async Task CompleteScanAsync()
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
                ReconcileDriveUsage(roots.Select(root => root.Node));
                AppLog.Info("Scanner", $"Scan finished in {watch.Elapsed:hh\\:mm\\:ss}: {string.Join(", ", distinctPaths)} · " +
                                       $"{summary.FilesVisited:N0} files · {summary.DirectoriesVisited:N0} folders · " +
                                       $"{summary.InaccessibleEntries:N0} inaccessible");
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Scanner", $"Scan cancelled after {watch.Elapsed:hh\\:mm\\:ss}: {string.Join(", ", distinctPaths)} · " +
                                       $"{summary.FilesVisited:N0} files so far");
                throw;
            }
            catch (Exception ex)
            {
                // Only the first failure surfaces through Task.WhenAll; log every failed root.
                foreach (var failed in tasks.Where(t => t.IsFaulted))
                    AppLog.Error("Scanner", $"Scan of {string.Join(", ", distinctPaths)} failed", failed.Exception?.GetBaseException() ?? ex);
                throw;
            }
            finally { summary.InaccessibleLog.Summarize(); }
        }
    }

    private void ReconcileDriveUsage(IEnumerable<ScanNode> roots)
    {
        lock (SyncRoot)
        {
            foreach (var root in roots)
            {
                if (root.DriveTotalBytes is not { } total || root.DriveFreeBytes is not { } free) continue;
                var used = Math.Clamp(total - free, 0, total);
                var missing = used - root.SizeBytes;
                if (missing <= 0 || root.Children.Any(child => child.IsReconciliation)) continue;

                root.Children.Add(new ScanNode
                {
                    Name = "Unaccounted protected / volume data",
                    FullPath = string.Empty,
                    IsDirectory = false,
                    IsReconciliation = true,
                    SizeBytes = missing,
                    Parent = root
                });

                // The residual is a byte-only accounting entry: it has no file or folder count,
                // but keeps this root and any selected-drive aggregate in physical balance.
                for (var current = root; current is not null; current = current.Parent)
                    current.SizeBytes += missing;
            }
        }
    }

    private (ScanNode Node, Action<CancellationToken> Populate) CreateRoot(string path, ScanOptions options, ScanSummary summary)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            var file = new FileInfo(fullPath);
            var root = new ScanNode { Name = file.Name, FullPath = file.FullName, IsDirectory = false };
            return (root, token =>
            {
                token.ThrowIfCancellationRequested();
                var scanned = ScanFile(file, root.Parent, summary);
                AddSize(root, scanned.SizeBytes, 1, 0);
            });
        }

        var directory = new DirectoryInfo(fullPath);
        var capacity = GetDriveCapacity(directory);
        var directoryRoot = new ScanNode
        {
            Name = directory.Name.Length == 0 ? directory.FullName : directory.Name,
            FullPath = directory.FullName,
            IsDirectory = true,
            DriveTotalBytes = capacity?.TotalBytes,
            DriveFreeBytes = capacity?.FreeBytes
        };
        Interlocked.Increment(ref summary.DirectoriesVisited);
        return (directoryRoot, token => PopulateDirectory(directoryRoot, directory, options, summary, token));
    }

    private void PopulateDirectory(ScanNode node, DirectoryInfo directory, ScanOptions options, ScanSummary summary, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (summary.BackupPrivilegeEnabled)
        {
            var complete = WindowsBackupEnumeration.TryEnumerateDirectory(directory.FullName, out var backupEntries);
            foreach (var entry in backupEntries)
            {
                token.ThrowIfCancellationRequested();
                ProcessEntry(node, entry.Name, entry.FullPath, entry.Attributes,
                    entry.AllocationSize, options, summary, token);
            }
            if (complete) return;
            if (backupEntries.Count > 0)
            {
                MarkInaccessible(node, summary, null, "backup-mode enumeration stopped part way");
                return;
            }
        }

        // Non-elevated and non-Windows fallback. MoveNext is handled incrementally so a late
        // enumeration error no longer discards entries that were already scanned in this folder.
        IEnumerator<FileSystemInfo>? enumerator = null;
        try
        {
            enumerator = directory.EnumerateFileSystemInfos().GetEnumerator();
            while (true)
            {
                FileSystemInfo entry;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    entry = enumerator.Current;
                }
                catch (Exception ex) when (IsAccessException(ex))
                {
                    MarkInaccessible(node, summary, ex);
                    break;
                }

                token.ThrowIfCancellationRequested();
                try
                {
                    ProcessEntry(node, entry.Name, entry.FullName, entry.Attributes,
                        null, options, summary, token);
                }
                catch (Exception ex) when (IsAccessException(ex))
                {
                    Interlocked.Increment(ref summary.InaccessibleEntries);
                    summary.InaccessibleLog.Warn($"Could not read {entry.FullName}", ex);
                }
            }
        }
        catch (Exception ex) when (IsAccessException(ex))
        {
            MarkInaccessible(node, summary, ex);
        }
        finally
        {
            enumerator?.Dispose();
        }
    }

    private void ProcessEntry(ScanNode parent, string name, string fullPath, FileAttributes attributes,
        long? knownAllocationSize, ScanOptions options, ScanSummary summary, CancellationToken token)
    {
        var isHidden = attributes.HasFlag(FileAttributes.Hidden) || attributes.HasFlag(FileAttributes.System);
        if (isHidden && !options.IncludeHidden) return;

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            if (attributes.HasFlag(FileAttributes.ReparsePoint) &&
                WindowsBackupEnumeration.ShouldSkipReparseDirectory(fullPath)) return;

            var child = new ScanNode { Name = name, FullPath = fullPath, IsDirectory = true, Parent = parent };
            lock (SyncRoot) parent.Children.Add(child);
            Interlocked.Increment(ref summary.DirectoriesVisited);
            AddSize(parent, 0, 0, 1);
            PopulateDirectory(child, new DirectoryInfo(fullPath), options, summary, token);
            return;
        }

        var file = knownAllocationSize is { } allocationSize
            ? new ScanNode { Name = name, FullPath = fullPath, IsDirectory = false, SizeBytes = allocationSize, Parent = parent }
            : ScanFile(new FileInfo(fullPath), parent, summary);
        if (knownAllocationSize is not null) Interlocked.Increment(ref summary.FilesVisited);
        if (file.SizeBytes >= options.MinimumBytes) lock (SyncRoot) parent.Children.Add(file);
        AddSize(parent, file.SizeBytes, 1, 0);
    }

    private void MarkInaccessible(ScanNode node, ScanSummary summary, Exception? exception, string? reason = null)
    {
        lock (SyncRoot) node.IsInaccessible = true;
        Interlocked.Increment(ref summary.InaccessibleEntries);
        summary.InaccessibleLog.Warn(reason is null ? $"Could not read {node.FullPath}" : $"Could not fully read {node.FullPath}: {reason}", exception);
    }

    private static bool IsAccessException(Exception exception) => exception is
        UnauthorizedAccessException or IOException or System.Security.SecurityException;

    /// <summary>Replaces a completed directory subtree and applies its total deltas to every
    /// ancestor. The replacement must still be detached so scan totals are not counted twice.</summary>
    public bool ReplaceSubtree(ScanNode existing, ScanNode replacement)
    {
        lock (SyncRoot)
        {
            var parent = existing.Parent;
            if (parent is null) return false;
            if (replacement.Parent is not null)
                throw new ArgumentException("The replacement subtree must be detached.", nameof(replacement));
            if (!string.Equals(existing.FullPath, replacement.FullPath, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The replacement subtree must represent the same path.", nameof(replacement));

            var index = parent.Children.IndexOf(existing);
            if (index < 0) return false;

            var bytesDelta = replacement.SizeBytes - existing.SizeBytes;
            var filesDelta = replacement.FileCount - existing.FileCount;
            var directoriesDelta = replacement.DirectoryCount - existing.DirectoryCount;

            replacement.Parent = parent;
            parent.Children[index] = replacement;
            existing.Parent = null;

            for (var current = parent; current is not null; current = current.Parent)
            {
                current.SizeBytes += bytesDelta;
                current.FileCount += filesDelta;
                current.DirectoryCount += directoriesDelta;
            }
            return true;
        }
    }

    /// <summary>Applies a size/count delta to a node and every ancestor so totals stay live and
    /// accurate while children are still being discovered.</summary>
    private void AddSize(ScanNode? node, long bytes, long files, long directories)
    {
        lock (SyncRoot)
        {
            for (var current = node; current is not null; current = current.Parent)
            {
                current.SizeBytes += bytes; current.FileCount += files; current.DirectoryCount += directories;
            }
        }
    }

    private static ScanNode ScanFile(FileInfo file, ScanNode? parent, ScanSummary summary)
    {
        long size = 0;
        var inaccessible = false;
        try
        {
            if (!summary.BackupPrivilegeEnabled ||
                !WindowsBackupEnumeration.TryGetAllocationSize(file.FullName, out size))
                size = GetAllocatedSize(file);
        }
        catch (Exception ex) when (IsAccessException(ex))
        {
            inaccessible = true;
            Interlocked.Increment(ref summary.InaccessibleEntries);
            summary.InaccessibleLog.Warn($"Could not read the size of {file.FullName}", ex);
        }
        Interlocked.Increment(ref summary.FilesVisited);
        return new ScanNode
        {
            Name = file.Name, FullPath = file.FullName, IsDirectory = false,
            SizeBytes = size, Parent = parent, IsInaccessible = inaccessible
        };
    }

    private static long GetAllocatedSize(FileInfo file)
    {
        if (!OperatingSystem.IsWindows()) return file.Length;
        var low = GetCompressedFileSize(file.FullName, out var high);
        if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0) return file.Length;
        return ((long)high << 32) | low;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSize(string fileName, out uint fileSizeHigh);

    private static (long TotalBytes, long FreeBytes)? GetDriveCapacity(DirectoryInfo directory)
    {
        try
        {
            var drive = new DriveInfo(directory.FullName);
            if (!drive.IsReady || !string.Equals(drive.RootDirectory.FullName, directory.FullName,
                    StringComparison.OrdinalIgnoreCase)) return null;
            return (drive.TotalSize, drive.TotalFreeSpace);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Scanner", $"Could not read drive capacity for {directory.FullName}; progress will be shown without a percentage", ex);
            return null;
        }
    }

    private static T Safe<T>(Func<T> getter, T fallback, string what)
    {
        try { return getter(); }
        catch (Exception ex)
        {
            AppLog.Warn("Scanner", $"Could not read {what}", ex);
            return fallback;
        }
    }
}
