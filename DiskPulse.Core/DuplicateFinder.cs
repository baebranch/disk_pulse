using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace DiskPulse.Core;

/// <param name="MinimumBytes">Files smaller than this are ignored. Small files share sizes by chance, so a larger
/// minimum gives far fewer false matches. Zero-byte files are never reported.</param>
/// <param name="VerifyContents">When true, candidates are grouped by size alone (any name or extension) and then
/// proven identical by hashing their contents (see <see cref="ContentVerifier"/>). When false, files are only
/// grouped by size and extension and never read.</param>
public sealed record DuplicateOptions(long MinimumBytes = 64 * 1024, bool IncludeHidden = true, bool VerifyContents = false);

public sealed record DuplicateFile(string FullPath, long ModifiedTicksUtc)
{
    public string Name => Path.GetFileName(FullPath);
}

/// <summary>
/// Files that share one exact size. Without content verification they also share an extension; with it, their
/// contents are byte-for-byte identical (equal SHA-256) and the extensions may differ.
/// <see cref="Extension"/> is the shared lower-case extension with its dot, empty for files without one, or null
/// when a verified group mixes extensions.
/// </summary>
public sealed record DuplicateGroup(long SizeBytes, string? Extension, DuplicateFile[] Files, bool ContentVerified = false)
{
    /// <summary>Space freed if every copy but one were removed.</summary>
    public long ReclaimableBytes => SizeBytes * (Files.Length - 1);

    /// <summary>The shared extension of <paramref name="files"/>, or null when they differ.</summary>
    public static string? CommonExtension(IEnumerable<DuplicateFile> files)
    {
        string? common = null;
        foreach (var file in files)
        {
            var extension = DuplicateFinder.NormalizeExtension(Path.GetExtension(file.FullPath));
            if (common is null) common = extension;
            else if (common != extension) return null;
        }
        return common;
    }
}

/// <summary>Live counters for a running duplicate scan. Safe to read from another thread.</summary>
public sealed class DuplicateProgress
{
    public long FilesVisited;
    public long FoldersVisited;
    public long BytesVisited;
    public long InaccessibleEntries;
    public volatile string? CurrentDirectory;

    /// <summary>True once the scan has moved on to reading and hashing candidate files.</summary>
    public volatile bool Verifying;
    public long VerifyFilesTotal;
    public long VerifyFilesDone;
    /// <summary>Bytes that may still have to be read. It shrinks as files are ruled out early.</summary>
    public long VerifyBytesTotal;
    public long VerifyBytesRead;
    public volatile string? CurrentFile;
}

/// <param name="UnverifiedFiles">Files left out of verified groups because they could not be read, changed during
/// the scan, or are cloud-only (reading them would download them). Each is listed in the log.</param>
/// <param name="HardLinkFiles">Extra names of the same physical file (hard links). They use no extra space, so
/// they are not reported as duplicates.</param>
public sealed record DuplicateScanResult(
    DateTimeOffset ScannedAt,
    IReadOnlyList<string> Roots,
    DuplicateOptions Options,
    long FilesVisited,
    long FoldersVisited,
    long BytesVisited,
    long InaccessibleEntries,
    IReadOnlyList<DuplicateGroup> Groups,
    long UnverifiedFiles = 0,
    long HardLinkFiles = 0)
{
    public long FileCount => Groups.Sum(group => (long)group.Files.Length);
    public long ReclaimableBytes => Groups.Sum(group => group.ReclaimableBytes);
}

/// <summary>
/// Finds duplicate files. By default files match on exact size and extension (ignoring case) and are never read.
/// With <see cref="DuplicateOptions.VerifyContents"/>, files match on size alone and are then confirmed identical by
/// hashing. Nothing is ever modified. Memory stays proportional to the files at or above the minimum size,
/// because smaller files are counted but not stored.
/// </summary>
public static class DuplicateFinder
{
    /// <summary>The comparison key for an extension: lower case with its dot (".jpg"), or empty when there is none.</summary>
    public static string NormalizeExtension(string? extension) =>
        string.IsNullOrEmpty(extension) ? string.Empty : extension.ToLowerInvariant();

    /// <summary>Resolves, de-duplicates and removes nested roots so a file reachable through two selected
    /// locations is never reported as a duplicate of itself.</summary>
    public static IReadOnlyList<string> NormalizeRoots(IEnumerable<string> paths)
    {
        var candidates = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                AppLog.Warn("Duplicates", $"Skipping location '{path}': not a valid path", ex);
                continue;
            }
            if (!Directory.Exists(full))
            {
                AppLog.Warn("Duplicates", $"Skipping location '{full}': it does not exist or is not accessible.");
                continue;
            }
            candidates.Add(TrimPath(full));
        }

        var kept = new List<string>();
        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length))
        {
            var parent = kept.FirstOrDefault(parent => IsSameOrUnder(path, parent));
            if (parent is null) kept.Add(path);
            else AppLog.Info("Duplicates", $"Location '{path}' is inside '{parent}', so it is scanned once as part of it.");
        }
        return kept;
    }

    public static async Task<DuplicateScanResult> FindAsync(
        IEnumerable<string> paths, DuplicateOptions options, DuplicateProgress progress, CancellationToken token)
    {
        var requested = paths.ToList();
        var roots = NormalizeRoots(requested);
        if (roots.Count == 0)
        {
            AppLog.Error("Duplicates", $"Duplicate scan refused: none of the {requested.Count} selected location(s) exist ({string.Join(", ", requested)}).");
            throw new ArgumentException("Choose at least one existing drive or folder.", nameof(paths));
        }

        var workerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        AppLog.Info("Duplicates", $"Duplicate scan started: {string.Join(", ", roots)} · minimum {options.MinimumBytes:N0} bytes · " +
                                  $"hidden {(options.IncludeHidden ? "included" : "excluded")} · {workerCount} workers · " +
                                  (options.VerifyContents ? "verify contents (size match, then SHA-256)" : "match size and extension"));
        var watch = Stopwatch.StartNew();
        var scan = new ScanState(roots, options, progress, token);
        try
        {
            var workers = Enumerable.Range(0, workerCount)
                .Select(_ => Task.Factory.StartNew(scan.Work, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default))
                .ToArray();
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var failed in workers.Where(w => w.IsFaulted))
                    AppLog.Error("Duplicates", "A duplicate scan worker failed", failed.Exception?.GetBaseException() ?? ex);
                throw;
            }
            token.ThrowIfCancellationRequested();

            var groups = scan.BuildGroups();
            long unverified = 0, hardLinks = 0;
            if (options.VerifyContents)
            {
                AppLog.Info("Duplicates", $"Found {groups.Count:N0} same-size candidate groups ({groups.Sum(g => (long)g.Files.Length):N0} files) " +
                                          $"in {watch.Elapsed:hh\\:mm\\:ss}; verifying contents.");
                var verified = await ContentVerifier.VerifyAsync(groups, progress, token).ConfigureAwait(false);
                groups = verified.Groups;
                unverified = verified.UnverifiedFiles;
                hardLinks = verified.HardLinkFiles;
            }

            var result = new DuplicateScanResult(DateTimeOffset.Now, roots, options,
                Interlocked.Read(ref progress.FilesVisited), Interlocked.Read(ref progress.FoldersVisited),
                Interlocked.Read(ref progress.BytesVisited), Interlocked.Read(ref progress.InaccessibleEntries), groups,
                unverified, hardLinks);
            AppLog.Info("Duplicates", $"Duplicate scan finished in {watch.Elapsed:hh\\:mm\\:ss}: {result.FilesVisited:N0} files · " +
                                      $"{result.FoldersVisited:N0} folders · {groups.Count:N0} groups · {result.InaccessibleEntries:N0} inaccessible" +
                                      (options.VerifyContents
                                          ? $" · {unverified:N0} files could not be verified · {hardLinks:N0} hard links ignored"
                                          : string.Empty));
            return result;
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("Duplicates", $"Duplicate scan cancelled after {watch.Elapsed:hh\\:mm\\:ss}.");
            throw;
        }
        finally { scan.InaccessibleLog.Summarize(); }
    }

    private static string TrimPath(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is not null && path.Length == root.Length ? path : path.TrimEnd('\\', '/');
    }

    private static bool IsSameOrUnder(string path, string ancestor)
    {
        if (path.Equals(ancestor, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = ancestor.EndsWith('\\') || ancestor.EndsWith('/') ? ancestor : ancestor + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private struct Bucket
    {
        public string? FirstPath;
        public long FirstTicks;
        public List<(string Path, long Ticks)>? Rest;
    }

    private readonly record struct Entry(bool IsDirectory, string FullPath, long Length, FileAttributes Attributes, long ModifiedTicks);

    private sealed class ScanState
    {
        private readonly DuplicateProgress _progress;
        private readonly CancellationToken _token;
        private readonly long _minimumBytes;
        private readonly bool _includeHidden;
        // Content verification proves identity, so its candidates only need the same size; otherwise the
        // extension is part of the match to keep unverified results believable.
        private readonly bool _groupByExtension;
        private readonly string? _componentStorePath;
        private readonly EnumerationOptions _enumeration = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };
        public LimitedLog InaccessibleLog { get; } = new("Duplicates", "inaccessible folders");
        private readonly ConcurrentQueue<string> _queue = new();
        private readonly Dictionary<(long Size, string Extension), Bucket> _buckets = [];
        private readonly Dictionary<string, string> _extensions = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private long _outstanding;

        public ScanState(IReadOnlyList<string> roots, DuplicateOptions options, DuplicateProgress progress, CancellationToken token)
        {
            _progress = progress;
            _token = token;
            _minimumBytes = Math.Max(1, options.MinimumBytes);
            _includeHidden = options.IncludeHidden;
            _groupByExtension = !options.VerifyContents;

            // WinSxS is a hard-link store: the same file appears under many names there, so it would be
            // reported as thousands of false duplicates.
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            _componentStorePath = string.IsNullOrEmpty(windows) ? null : Path.Combine(windows, "WinSxS");

            foreach (var root in roots)
            {
                _outstanding++;
                _queue.Enqueue(root);
            }
        }

        public void Work()
        {
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                if (_queue.TryDequeue(out var directory))
                {
                    try { ProcessDirectory(directory); }
                    finally { Interlocked.Decrement(ref _outstanding); }
                }
                else if (Volatile.Read(ref _outstanding) == 0) return;
                else Thread.Sleep(1);
            }
        }

        private void ProcessDirectory(string directory)
        {
            _progress.CurrentDirectory = directory;
            Interlocked.Increment(ref _progress.FoldersVisited);

            try
            {
                // The constructor opens the directory handle, so it throws for a folder we may not open
                // (for example another user's Recycle Bin). It must be inside the try with the enumeration.
                var entries = new FileSystemEnumerable<Entry>(directory, Transform, _enumeration) { ShouldIncludePredicate = Include };
                var seen = 0;
                foreach (var entry in entries)
                {
                    if ((++seen & 1023) == 0) _token.ThrowIfCancellationRequested();
                    if (entry.IsDirectory) QueueDirectory(entry);
                    else AddFile(entry);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // Keep what was read from this folder; a protected or vanished folder must not stop the scan.
                Interlocked.Increment(ref _progress.InaccessibleEntries);
                InaccessibleLog.Warn($"Could not read {directory}", ex);
            }
        }

        private static Entry Transform(ref FileSystemEntry entry) => new(
            entry.IsDirectory, entry.ToFullPath(), entry.IsDirectory ? 0 : entry.Length,
            entry.Attributes, entry.LastWriteTimeUtc.UtcTicks);

        // Runs for every entry before any path string is built, so files under the minimum cost almost nothing.
        private bool Include(ref FileSystemEntry entry)
        {
            if (!_includeHidden && (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return false;
            if (entry.IsDirectory) return true;

            Interlocked.Increment(ref _progress.FilesVisited);
            Interlocked.Add(ref _progress.BytesVisited, entry.Length);
            return entry.Length >= _minimumBytes;
        }

        private void QueueDirectory(Entry entry)
        {
            // Symbolic links and junctions redirect elsewhere and would double count or loop.
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 &&
                WindowsBackupEnumeration.ShouldSkipReparseDirectory(entry.FullPath)) return;
            if (_componentStorePath is not null &&
                entry.FullPath.Equals(_componentStorePath, StringComparison.OrdinalIgnoreCase)) return;

            Interlocked.Increment(ref _outstanding);
            _queue.Enqueue(entry.FullPath);
        }

        private void AddFile(Entry entry)
        {
            lock (_gate)
            {
                // Extensions repeat constantly, so one shared string per extension keeps the key cheap.
                var raw = _groupByExtension ? NormalizeExtension(Path.GetExtension(entry.FullPath)) : string.Empty;
                if (!_extensions.TryGetValue(raw, out var extension)) _extensions[raw] = extension = raw;

                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(_buckets, (entry.Length, extension), out _);
                if (bucket.FirstPath is null)
                {
                    bucket.FirstPath = entry.FullPath;
                    bucket.FirstTicks = entry.ModifiedTicks;
                }
                else (bucket.Rest ??= []).Add((entry.FullPath, entry.ModifiedTicks));
            }
        }

        public List<DuplicateGroup> BuildGroups()
        {
            var groups = new List<DuplicateGroup>();
            foreach (var ((size, extension), bucket) in _buckets)
            {
                if (bucket.Rest is not { Count: > 0 } rest) continue;
                var files = new DuplicateFile[rest.Count + 1];
                files[0] = new DuplicateFile(bucket.FirstPath!, bucket.FirstTicks);
                for (var i = 0; i < rest.Count; i++) files[i + 1] = new DuplicateFile(rest[i].Path, rest[i].Ticks);
                Array.Sort(files, (a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
                groups.Add(new DuplicateGroup(size, extension, files));
            }
            _buckets.Clear();
            groups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
            return groups;
        }
    }
}
