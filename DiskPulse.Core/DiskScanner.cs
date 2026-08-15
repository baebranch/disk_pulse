using System.Runtime.InteropServices;

namespace DiskPulse.Core;

public sealed record ScanOptions(bool IncludeHidden = true, long MinimumBytes = 0);
public sealed record DriveSnapshot(string Name, string RootPath, string Format, long TotalBytes, long FreeBytes, bool IsReady);

public sealed class ScanNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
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
        .Select(d => new DriveSnapshot(d.Name, d.RootDirectory.FullName,
            Safe(() => d.DriveFormat, "Unknown"), Safe(() => d.TotalSize, 0L),
            Safe(() => d.AvailableFreeSpace, 0L), d.IsReady)).ToList();

    /// <summary>Starts scanning one or more roots. The returned tree is populated incrementally on
    /// background threads and can be read/navigated immediately; await <see cref="LiveScan.Completion"/>
    /// to know when every path has finished.</summary>
    public LiveScan StartScan(IReadOnlyList<string> paths, ScanOptions options, CancellationToken token)
    {
        var distinctPaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctPaths.Length == 0) throw new ArgumentException("At least one path is required.", nameof(paths));
        var summary = new ScanSummary();
        var roots = distinctPaths.Select(path => CreateRoot(path, options, summary)).ToList();

        ScanNode resultRoot;
        if (roots.Count == 1) resultRoot = roots[0].Node;
        else
        {
            resultRoot = new ScanNode { Name = "Selected drives", FullPath = string.Empty, IsDirectory = true };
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
        var tasks = roots.Select(root => Task.Run(() => root.Populate(token), token)).ToArray();
        return new LiveScan(resultRoot, summary, Task.WhenAll(tasks));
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
        var directoryRoot = new ScanNode { Name = directory.Name.Length == 0 ? directory.FullName : directory.Name,
            FullPath = directory.FullName, IsDirectory = true };
        Interlocked.Increment(ref summary.DirectoriesVisited);
        return (directoryRoot, token => PopulateDirectory(directoryRoot, directory, options, summary, token));
    }

    private void PopulateDirectory(ScanNode node, DirectoryInfo directory, ScanOptions options, ScanSummary summary, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileSystemInfo[] entries;
        try { entries = directory.EnumerateFileSystemInfos().ToArray(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { node.IsInaccessible = true; Interlocked.Increment(ref summary.InaccessibleEntries); return; }

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var attributes = entry.Attributes;
                var isHidden = attributes.HasFlag(FileAttributes.Hidden) || attributes.HasFlag(FileAttributes.System);
                if (isHidden && !options.IncludeHidden) continue;

                if (entry is DirectoryInfo childDirectory)
                {
                    if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // Prevent cycles and duplicate junction data.
                    var childNode = new ScanNode { Name = childDirectory.Name, FullPath = childDirectory.FullName, IsDirectory = true, Parent = node };
                    lock (SyncRoot) node.Children.Add(childNode);
                    Interlocked.Increment(ref summary.DirectoriesVisited);
                    AddSize(node, 0, 0, 1);
                    PopulateDirectory(childNode, childDirectory, options, summary, token);
                }
                else if (entry is FileInfo file)
                {
                    var childNode = ScanFile(file, node, summary);
                    if (childNode.SizeBytes >= options.MinimumBytes) lock (SyncRoot) node.Children.Add(childNode);
                    AddSize(node, childNode.SizeBytes, 1, 0);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            { Interlocked.Increment(ref summary.InaccessibleEntries); }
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
        try { size = GetAllocatedSize(file); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { Interlocked.Increment(ref summary.InaccessibleEntries); }
        Interlocked.Increment(ref summary.FilesVisited);
        return new ScanNode { Name = file.Name, FullPath = file.FullName, IsDirectory = false, SizeBytes = size, Parent = parent };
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

    private static T Safe<T>(Func<T> getter, T fallback) { try { return getter(); } catch { return fallback; } }
}
