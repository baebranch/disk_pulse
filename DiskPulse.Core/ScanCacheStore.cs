using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DiskPulse.Core;

// ---- Legacy (format 1) types: kept so old caches can be migrated and for snapshot-based tests. ----

public sealed record SavedScanState(int Version, string[] LastSelectedPaths, List<SavedScanRoot> Roots);

public sealed record SavedScanRoot(
    string RootPath,
    DateTimeOffset ScannedAt,
    bool IncludeHidden,
    long FilesVisited,
    long DirectoriesVisited,
    long InaccessibleEntries,
    ScanNodeSnapshot Root);

public sealed class ScanNodeSnapshot
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsAggregateRoot { get; init; }
    public bool IsReconciliation { get; init; }
    public long? DriveTotalBytes { get; init; }
    public long? DriveFreeBytes { get; init; }
    public bool IsInaccessible { get; init; }
    public long SizeBytes { get; init; }
    public long FileCount { get; init; }
    public long DirectoryCount { get; init; }
    public List<ScanNodeSnapshot> Children { get; init; } = [];

    public static ScanNodeSnapshot Capture(ScanNode node) => new()
    {
        Name = node.Name, FullPath = node.FullPath, IsDirectory = node.IsDirectory,
        IsAggregateRoot = node.IsAggregateRoot, IsReconciliation = node.IsReconciliation,
        DriveTotalBytes = node.DriveTotalBytes, DriveFreeBytes = node.DriveFreeBytes,
        IsInaccessible = node.IsInaccessible, SizeBytes = node.SizeBytes,
        FileCount = node.FileCount, DirectoryCount = node.DirectoryCount,
        Children = node.Children.Select(Capture).ToList()
    };

    public ScanNode Restore(ScanNode? parent = null)
    {
        var node = new ScanNode
        {
            Name = Name, FullPath = FullPath, IsDirectory = IsDirectory,
            IsAggregateRoot = IsAggregateRoot, IsReconciliation = IsReconciliation,
            DriveTotalBytes = DriveTotalBytes, DriveFreeBytes = DriveFreeBytes,
            IsInaccessible = IsInaccessible, SizeBytes = SizeBytes,
            FileCount = FileCount, DirectoryCount = DirectoryCount, Parent = parent
        };
        foreach (var child in Children) node.Children.Add(child.Restore(node));
        return node;
    }
}

// ---- Current (format 2) types ----

/// <summary>Index entry for one saved root: the current scan file and, when present, the one before it.</summary>
public sealed record SavedScanInfo(
    string RootPath,
    DateTimeOffset ScannedAt,
    bool IncludeHidden,
    long FilesVisited,
    long DirectoriesVisited,
    long InaccessibleEntries,
    long SizeBytes,
    string File,
    string? PreviousFile = null,
    DateTimeOffset? PreviousScannedAt = null);

public sealed record SavedScanIndex(int Version, string[] LastSelectedPaths, List<SavedScanInfo> Roots);

/// <summary>A scan read back from disk. <see cref="FromPrevious"/> is true when the newest file was
/// unreadable (for example after an interrupted write) and the previous scan was used instead.</summary>
public sealed record LoadedScan(ScanNode Root, SavedScanInfo Info, bool FromPrevious);

/// <summary>
/// Persists completed scans, one file per scanned root, keeping the current and the previous scan.
///
/// Scans are stored as a flat, line-based stream (one JSON array per node that points at its parent's
/// line number), compressed with gzip. Unlike a nested document this has no depth limit, never builds
/// the whole scan as one string, and detects truncated files through a trailer line. A new scan is
/// written to a temporary file and only becomes current when the small index is atomically updated, so
/// an interrupted save leaves the previous results untouched.
/// </summary>
public static class ScanCacheStore
{
    private const int FormatVersion = 2;
    private const int KeptGenerations = 2;
    private const string IndexFileName = "index.json";
    private const string FileSuffix = ".scan.gz";

    private static readonly JsonSerializerOptions IndexJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    // Legacy documents nest two levels per folder, so reading them needs a much higher limit than the default 64.
    private static readonly JsonSerializerOptions LegacyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 4096
    };


    /// <summary>Overrides the storage folder (used by tests and diagnostics). Null uses %LOCALAPPDATA%\DiskPulse.</summary>
    public static string? StorageDirectoryOverride { get; set; }

    public static string StorageDirectory => StorageDirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskPulse");

    private static string ScansDirectory => Path.Combine(StorageDirectory, "scans");
    private static string IndexPath => Path.Combine(ScansDirectory, IndexFileName);
    private static string LegacyPath => Path.Combine(StorageDirectory, "scans-v1.json.gz");
    public static string LogPath => AppLog.CurrentPath;

    // ------------------------------------------------------------------ index

    /// <summary>Reads the index of saved scans (metadata only; no scan data is loaded).</summary>
    public static SavedScanIndex LoadIndex()
    {
        try
        {
            using var _ = AcquireIndexLock();
            MigrateLegacyCache();
            return ReadIndex();
        }
        catch (Exception ex)
        {
            AppLog.Error("ScanCache", "Could not read the scan index; no saved scans will be shown", ex);
            return EmptyIndex();
        }
    }

    /// <summary>Records which roots were selected for the most recent scan.</summary>
    public static void SetLastSelection(IEnumerable<string> paths)
    {
        try
        {
            using var _ = AcquireIndexLock();
            var index = ReadIndex();
            WriteIndex(index with { LastSelectedPaths = paths.ToArray() });
        }
        catch (Exception ex) { AppLog.Error("ScanCache", "Could not save the last selection", ex); }
    }

    // ------------------------------------------------------------------ save

    /// <summary>
    /// Saves one completed root. The tree is copied into a compact flat list while holding
    /// <paramref name="syncRoot"/>, then compressed and written without the lock. Throws if the scan
    /// could not be saved; the previously saved scan is left untouched in that case.
    /// </summary>
    public static SavedScanInfo SaveRoot(ScanNode root, object syncRoot, DateTimeOffset scannedAt, bool includeHidden,
        long filesVisited, long directoriesVisited, long inaccessibleEntries)
    {
        try
        {
            List<FlatNode> nodes;
            long sizeBytes;
            lock (syncRoot)
            {
                nodes = Flatten(root);
                sizeBytes = root.SizeBytes;
            }

            Directory.CreateDirectory(ScansDirectory);
            var key = KeyFor(root.FullPath);
            var fileName = $"{key}-{DateTime.UtcNow:yyyyMMddHHmmssfffffff}{FileSuffix}";
            var finalPath = Path.Combine(ScansDirectory, fileName);
            var temporaryPath = finalPath + ".tmp";
            var header = new SavedScanInfo(root.FullPath, scannedAt, includeHidden, filesVisited,
                directoriesVisited, inaccessibleEntries, sizeBytes, fileName);

            try
            {
                WriteScanFile(temporaryPath, header, nodes);
                File.Move(temporaryPath, finalPath, true);
            }
            finally
            {
                TryDelete(temporaryPath);
            }

            using var _ = AcquireIndexLock();
            var index = ReadIndex();
            var existing = index.Roots.FirstOrDefault(r => SamePath(r.RootPath, root.FullPath));
            var entry = header with { PreviousFile = existing?.File, PreviousScannedAt = existing?.ScannedAt };
            index.Roots.RemoveAll(r => SamePath(r.RootPath, root.FullPath));
            index.Roots.Add(entry);
            WriteIndex(index);
            DeleteSuperseded(key, entry);
            AppLog.Info("ScanCache", $"Saved scan of '{root.FullPath}': {nodes.Count:N0} nodes, " +
                                     $"{new FileInfo(finalPath).Length / 1048576.0:N1} MB, file {fileName}" +
                                     (existing is null ? string.Empty : $", previous kept {existing.File}"));
            return entry;
        }
        catch (Exception ex)
        {
            AppLog.Error("ScanCache", $"Could not save the scan of '{root.FullPath}'", ex);
            throw;
        }
    }

    // ------------------------------------------------------------------ load

    /// <summary>Loads a saved root, falling back to the previous scan when the newest file is unreadable.</summary>
    public static LoadedScan? LoadRoot(SavedScanInfo info)
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var loaded = ReadScanFile(Path.Combine(ScansDirectory, info.File), fromPrevious: false);
            AppLog.Info("ScanCache", $"Loaded saved scan of '{info.RootPath}' from {info.ScannedAt:g} in {watch.ElapsedMilliseconds:N0} ms.");
            return loaded;
        }
        catch (Exception ex) { AppLog.Warn("ScanCache", $"Could not read '{info.File}' for '{info.RootPath}'", ex); }

        if (info.PreviousFile is null)
        {
            AppLog.Error("ScanCache", $"No readable saved scan for '{info.RootPath}' (no previous scan to fall back to).");
            return null;
        }
        try
        {
            var previous = ReadScanFile(Path.Combine(ScansDirectory, info.PreviousFile), fromPrevious: true);
            AppLog.Warn("ScanCache", $"Using the previous saved scan of '{info.RootPath}' from {previous.Info.ScannedAt:g}.");
            return previous;
        }
        catch (Exception ex) { AppLog.Error("ScanCache", $"Could not read previous '{info.PreviousFile}' for '{info.RootPath}'", ex); }
        return null;
    }

    public static ScanNode CreateAggregate(IReadOnlyList<ScanNode> roots)
    {
        if (roots.Count == 1)
        {
            // A tree reused from an earlier multi-drive view must not keep that view's aggregate as its parent.
            roots[0].Parent = null;
            return roots[0];
        }
        var aggregate = new ScanNode { Name = "Selected drives", FullPath = string.Empty, IsDirectory = true, IsAggregateRoot = true };
        foreach (var root in roots)
        {
            root.Parent = aggregate;
            aggregate.Children.Add(root);
            aggregate.SizeBytes += root.SizeBytes;
            aggregate.FileCount += root.FileCount;
            aggregate.DirectoryCount += root.DirectoryCount + (root.IsDirectory ? 1 : 0);
        }
        return aggregate;
    }

    // ------------------------------------------------------------------ flat file format

    // Drive capacity uses -1 for "none" so a multi-million node copy stays compact.
    private readonly record struct FlatNode(
        int Parent, string Name, string FullPath, byte Flags, long Size, long Files, long Directories,
        long DriveTotal, long DriveFree);

    private const byte DirectoryFlag = 1, AggregateFlag = 2, ReconciliationFlag = 4, InaccessibleFlag = 8;

    /// <summary>Pre-order, iterative copy of a tree. Strings are shared, so this is cheap even for millions of nodes.</summary>
    private static List<FlatNode> Flatten(ScanNode root)
    {
        // The file and folder counts are a close upper bound on the node count; sizing up front avoids
        // the doubling copies that would otherwise double peak memory for very large scans.
        var capacity = (int)Math.Clamp(root.FileCount + root.DirectoryCount + 2, 16, 20_000_000);
        var result = new List<FlatNode>(capacity);
        var pending = new Stack<(ScanNode Node, int Parent)>();
        pending.Push((root, -1));
        while (pending.Count > 0)
        {
            var (node, parent) = pending.Pop();
            var index = result.Count;
            var flags = (byte)((node.IsDirectory ? DirectoryFlag : 0) | (node.IsAggregateRoot ? AggregateFlag : 0) |
                               (node.IsReconciliation ? ReconciliationFlag : 0) | (node.IsInaccessible ? InaccessibleFlag : 0));
            result.Add(new FlatNode(parent, node.Name, node.FullPath, flags, node.SizeBytes, node.FileCount,
                node.DirectoryCount, node.DriveTotalBytes ?? -1, node.DriveFreeBytes ?? -1));
            for (var i = node.Children.Count - 1; i >= 0; i--) pending.Push((node.Children[i], index));
        }
        return result;
    }

    private static void WriteScanFile(string path, SavedScanInfo header, List<FlatNode> nodes)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true))
        {
            var buffer = new ArrayBufferWriter<byte>(4096);
            using var writer = new Utf8JsonWriter(buffer);

            void EmitLine()
            {
                writer.Flush();
                gzip.Write(buffer.WrittenSpan);
                gzip.WriteByte((byte)'\n');
                buffer.ResetWrittenCount();
                writer.Reset(buffer);
            }

            writer.WriteStartObject();
            writer.WriteNumber("format", FormatVersion);
            writer.WriteString("rootPath", header.RootPath);
            writer.WriteString("scannedAt", header.ScannedAt);
            writer.WriteBoolean("includeHidden", header.IncludeHidden);
            writer.WriteNumber("filesVisited", header.FilesVisited);
            writer.WriteNumber("directoriesVisited", header.DirectoriesVisited);
            writer.WriteNumber("inaccessibleEntries", header.InaccessibleEntries);
            writer.WriteNumber("sizeBytes", header.SizeBytes);
            writer.WriteNumber("nodeCount", nodes.Count);
            writer.WriteEndObject();
            EmitLine();

            foreach (var node in nodes)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(node.Parent);
                writer.WriteStringValue(node.Name);
                writer.WriteStringValue(node.FullPath);
                writer.WriteNumberValue(node.Flags);
                writer.WriteNumberValue(node.Size);
                writer.WriteNumberValue(node.Files);
                writer.WriteNumberValue(node.Directories);
                if (node.DriveTotal >= 0) writer.WriteNumberValue(node.DriveTotal); else writer.WriteNullValue();
                if (node.DriveFree >= 0) writer.WriteNumberValue(node.DriveFree); else writer.WriteNullValue();
                writer.WriteEndArray();
                EmitLine();
            }

            // The trailer proves the file was written completely.
            writer.WriteStartObject();
            writer.WriteNumber("end", nodes.Count);
            writer.WriteEndObject();
            EmitLine();
        }
        file.Flush(true);
    }

    private static LoadedScan ReadScanFile(string path, bool fromPrevious)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8, false, 1 << 16);

        var headerLine = reader.ReadLine() ?? throw new InvalidDataException("The scan file is empty.");
        SavedScanInfo info;
        long expected;
        using (var headerDocument = JsonDocument.Parse(headerLine))
        {
            var h = headerDocument.RootElement;
            if (h.GetProperty("format").GetInt32() != FormatVersion) throw new InvalidDataException("Unsupported scan file format.");
            expected = h.GetProperty("nodeCount").GetInt64();
            info = new SavedScanInfo(
                h.GetProperty("rootPath").GetString()!, h.GetProperty("scannedAt").GetDateTimeOffset(),
                h.GetProperty("includeHidden").GetBoolean(), h.GetProperty("filesVisited").GetInt64(),
                h.GetProperty("directoriesVisited").GetInt64(), h.GetProperty("inaccessibleEntries").GetInt64(),
                h.GetProperty("sizeBytes").GetInt64(), Path.GetFileName(path));
        }

        var nodes = new List<ScanNode>((int)Math.Min(expected, 4_000_000));
        string? line;
        var sawTrailer = false;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith('{'))
            {
                using var trailer = JsonDocument.Parse(line);
                if (trailer.RootElement.GetProperty("end").GetInt64() != nodes.Count || nodes.Count != expected)
                    throw new InvalidDataException("The scan file's node count does not match.");
                sawTrailer = true;
                break;
            }

            using var document = JsonDocument.Parse(line);
            var a = document.RootElement;
            var parentIndex = a[0].GetInt32();
            var flags = (byte)a[3].GetInt32();
            var node = new ScanNode
            {
                Name = a[1].GetString()!,
                FullPath = a[2].GetString()!,
                IsDirectory = (flags & DirectoryFlag) != 0,
                IsAggregateRoot = (flags & AggregateFlag) != 0,
                IsReconciliation = (flags & ReconciliationFlag) != 0,
                IsInaccessible = (flags & InaccessibleFlag) != 0,
                SizeBytes = a[4].GetInt64(),
                FileCount = a[5].GetInt64(),
                DirectoryCount = a[6].GetInt64(),
                DriveTotalBytes = a[7].ValueKind == JsonValueKind.Null ? null : a[7].GetInt64(),
                DriveFreeBytes = a[8].ValueKind == JsonValueKind.Null ? null : a[8].GetInt64()
            };
            if (parentIndex >= 0)
            {
                if (parentIndex >= nodes.Count) throw new InvalidDataException("A scan node refers to a missing parent.");
                node.Parent = nodes[parentIndex];
                nodes[parentIndex].Children.Add(node);
            }
            else if (nodes.Count != 0) throw new InvalidDataException("A scan has more than one root.");
            nodes.Add(node);
        }

        if (!sawTrailer || nodes.Count == 0) throw new InvalidDataException("The scan file is incomplete.");
        return new LoadedScan(nodes[0], info, fromPrevious);
    }

    // ------------------------------------------------------------------ index storage

    private static SavedScanIndex EmptyIndex() => new(FormatVersion, [], []);

    private static SavedScanIndex ReadIndex()
    {
        if (!File.Exists(IndexPath)) return EmptyIndex();
        try
        {
            var index = JsonSerializer.Deserialize<SavedScanIndex>(File.ReadAllText(IndexPath), IndexJson);
            if (index is not { Version: FormatVersion })
            {
                AppLog.Error("ScanCache", $"The scan index {IndexPath} has an unsupported version ({index?.Version.ToString() ?? "empty"}); ignoring it.");
                return EmptyIndex();
            }

            var roots = new List<SavedScanInfo>();
            foreach (var root in index.Roots ?? [])
            {
                if (root?.File is null) { AppLog.Warn("ScanCache", "Skipping an empty entry in the scan index."); continue; }
                var hasCurrent = File.Exists(Path.Combine(ScansDirectory, root.File));
                var hasPrevious = root.PreviousFile is not null && File.Exists(Path.Combine(ScansDirectory, root.PreviousFile));
                if (hasCurrent || hasPrevious) roots.Add(root);
                else AppLog.Error("ScanCache", $"Saved scan of '{root.RootPath}' is listed in the index but its file " +
                                               $"'{root.File}' (and any previous file) is missing; it will not be shown.");
            }
            return index with { LastSelectedPaths = index.LastSelectedPaths ?? [], Roots = roots };
        }
        catch (Exception ex)
        {
            AppLog.Error("ScanCache", $"The scan index {IndexPath} is unreadable and will be rebuilt as scans are saved", ex);
            return EmptyIndex();
        }
    }

    private static void WriteIndex(SavedScanIndex index)
    {
        Directory.CreateDirectory(ScansDirectory);
        var temporaryPath = IndexPath + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(index with { Version = FormatVersion }, IndexJson));
            File.Move(temporaryPath, IndexPath, true);
        }
        finally { TryDelete(temporaryPath); }
    }

    /// <summary>Removes scan files for a root other than the kept generations, and stale temporary files.</summary>
    private static void DeleteSuperseded(string key, SavedScanInfo entry)
    {
        try
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.File };
            if (KeptGenerations > 1 && entry.PreviousFile is not null) keep.Add(entry.PreviousFile);
            foreach (var path in Directory.EnumerateFiles(ScansDirectory, key + "-*"))
            {
                var name = Path.GetFileName(path);
                var isTemporary = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                if (keep.Contains(name)) continue;
                // A temporary file may belong to a save that is still running in another process.
                if (isTemporary && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromHours(1)) continue;
                TryDelete(path);
            }
        }
        catch (Exception ex) { AppLog.Warn("ScanCache", "Could not clean up old scan files", ex); }
    }

    // ------------------------------------------------------------------ migration from format 1

    private static void MigrateLegacyCache()
    {
        if (File.Exists(IndexPath) || !File.Exists(LegacyPath)) return;
        try
        {
            SavedScanState? state;
            using (var file = File.OpenRead(LegacyPath))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                state = JsonSerializer.Deserialize<SavedScanState>(gzip, LegacyJson);
            if (state is null) return;

            var gate = new object();
            foreach (var root in state.Roots)
                SaveMigratedRoot(root, gate);
            WriteIndex(ReadIndex() with { LastSelectedPaths = state.LastSelectedPaths ?? [] });
            File.Move(LegacyPath, LegacyPath + ".migrated", true);
            AppLog.Info("ScanCache", $"Migrated {state.Roots.Count} saved scan(s) from the previous cache format.");
        }
        catch (Exception ex) { AppLog.Error("ScanCache", $"Could not migrate the previous scan cache {LegacyPath}", ex); }
    }

    private static void SaveMigratedRoot(SavedScanRoot saved, object gate)
    {
        var node = saved.Root.Restore();
        // Called while the index lock is held by the caller; SaveRoot re-enters the same named mutex on this thread.
        SaveRoot(node, gate, saved.ScannedAt, saved.IncludeHidden, saved.FilesVisited,
            saved.DirectoriesVisited, saved.InaccessibleEntries);
    }

    // ------------------------------------------------------------------ helpers

    private static IDisposable AcquireIndexLock()
    {
        var mutex = new Mutex(false, @"Local\DiskPulse.ScanCache." + KeyFor(StorageDirectory));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15))) throw new TimeoutException("Another DiskPulse process is using the scan cache.");
        }
        catch (AbandonedMutexException)
        {
            // Every write goes through a temporary file, so the cache is still consistent after an abnormal exit.
            AppLog.Warn("ScanCache", "Another DiskPulse process exited while holding the scan cache lock; continuing.");
        }
        return new MutexReleaser(mutex);
    }

    private sealed class MutexReleaser(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException ex) { AppLog.Warn("ScanCache", "Could not release the scan cache lock", ex); }
            mutex.Dispose();
        }
    }

    private static string KeyFor(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.TrimEnd('\\', '/').ToLowerInvariant())))[..16];

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { AppLog.Warn("ScanCache", $"Could not delete {path}", ex); }
    }

    /// <summary>Writes a scan-cache problem to the shared DiskPulse log.</summary>
    public static void Log(string message) => AppLog.Warn("ScanCache", message);
}
