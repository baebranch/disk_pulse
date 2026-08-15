using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DiskPulse.Core;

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

public static class ScanCacheStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiskPulse", "scans-v1.json.gz");

    public static SavedScanState Load()
    {
        try
        {
            if (!File.Exists(CachePath)) return EmptyState();
            using var file = File.OpenRead(CachePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return JsonSerializer.Deserialize<SavedScanState>(reader.ReadToEnd(), JsonOptions) is { Version: CurrentVersion } state
                ? state : EmptyState();
        }
        catch
        {
            // A stale or interrupted cache must never prevent DiskPulse from starting.
            return EmptyState();
        }
    }

    public static void Save(SavedScanState state)
    {
        var directory = Path.GetDirectoryName(CachePath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = CachePath + ".tmp";
        try
        {
            using (var file = File.Create(temporaryPath))
            using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
            using (var writer = new StreamWriter(gzip, Encoding.UTF8))
                writer.Write(JsonSerializer.Serialize(state with { Version = CurrentVersion }, JsonOptions));

            File.Move(temporaryPath, CachePath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static ScanNode CreateAggregate(IReadOnlyList<ScanNode> roots)
    {
        if (roots.Count == 1) return roots[0];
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

    private static SavedScanState EmptyState() => new(CurrentVersion, [], []);
}
