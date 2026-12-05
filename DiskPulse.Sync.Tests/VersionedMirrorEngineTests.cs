using DiskPulse.Sync;
using System.Collections.Concurrent;

namespace DiskPulse.Sync.Tests;

public sealed class VersionedMirrorEngineTests
{
    [Fact]
    public async Task ExecuteStreamingAsync_WithoutPreview_CopiesNestedTreeAndReportsProgress()
    {
        using var temp = new TemporaryDirectory();
        var source = temp.CreateDirectory("source");
        var destination = temp.GetPath("destination");
        var nested = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "root.txt"), "root content");
        await File.WriteAllTextAsync(Path.Combine(nested, "child.txt"), "nested content");
        var discoveries = new ConcurrentQueue<SyncDiscovery>();
        var progress = new ConcurrentQueue<SyncProgress>();
        var activities = new ConcurrentQueue<SyncActivity>();

        var result = await new VersionedMirrorEngine().ExecuteStreamingAsync(
            new SyncRequest(source, destination, VerifyCopiedFiles: true),
            new InlineProgress<SyncProgress>(progress.Enqueue),
            new InlineProgress<SyncDiscovery>(discoveries.Enqueue),
            new InlineProgress<SyncActivity>(activities.Enqueue));

        Assert.True(result.Completed);
        Assert.False(result.Cancelled);
        Assert.Equal("root content", await File.ReadAllTextAsync(Path.Combine(destination, "root.txt")));
        Assert.Equal("nested content", await File.ReadAllTextAsync(Path.Combine(destination, "nested", "child.txt")));
        Assert.Contains(discoveries, item => item.Side == SyncInventorySide.Source && item.RelativePath == "root.txt");
        var completion = Assert.Single(progress, item => item.Phase == "Complete");
        Assert.Equal(completion.FilesDiscovered, completion.FilesProcessed);
        Assert.Equal(2, completion.DirectoriesDiscovered);
        Assert.Equal(100, completion.OverallPercent);
        Assert.All(progress.Where(item => item.OverallPercent is not null), item =>
            Assert.InRange(item.OverallPercent!.Value, 0, 100));
        Assert.Contains(activities, item => item.State == SyncActivityState.InProgress && item.CurrentFileTotalBytes > 0);
        Assert.Contains(activities, item => item.State == SyncActivityState.Completed);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_UpdatesAndDeletes_AreRecoverableFromHistory()
    {
        using var temp = new TemporaryDirectory();
        var source = temp.CreateDirectory("source");
        var destination = temp.CreateDirectory("destination");
        await File.WriteAllTextAsync(Path.Combine(source, "updated.txt"), "new content is longer");
        await File.WriteAllTextAsync(Path.Combine(destination, "updated.txt"), "old content");
        await File.WriteAllTextAsync(Path.Combine(destination, "deleted.txt"), "deleted content");

        var engine = new VersionedMirrorEngine();
        var result = await engine.ExecuteStreamingAsync(
            new SyncRequest(source, destination, VerifyCopiedFiles: false, MaxConcurrentFileWorkers: 2));

        Assert.True(result.Completed);
        Assert.NotNull(result.HistoryRunPath);
        Assert.Equal("new content is longer", await File.ReadAllTextAsync(Path.Combine(destination, "updated.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "deleted.txt")));
        Assert.Equal("old content", await File.ReadAllTextAsync(
            Path.Combine(result.HistoryRunPath!, "replaced", "updated.txt")));
        Assert.Equal("deleted content", await File.ReadAllTextAsync(
            Path.Combine(result.HistoryRunPath!, "deleted", "deleted.txt")));

        var secondRun = await engine.ExecuteStreamingAsync(
            new SyncRequest(source, destination, VerifyCopiedFiles: false));
        Assert.True(secondRun.Completed);
        Assert.Equal(0, secondRun.CompletedActions);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_MultipleWorkers_HandleBothTypeReplacements()
    {
        using var temp = new TemporaryDirectory();
        var source = temp.CreateDirectory("source");
        var destination = temp.CreateDirectory("destination");
        var sourceFolder = Directory.CreateDirectory(Path.Combine(source, "folder")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "child.txt"), "child");
        await File.WriteAllTextAsync(Path.Combine(source, "item.txt"), "source file");
        await File.WriteAllTextAsync(Path.Combine(destination, "folder"), "old file");
        var destinationItem = Directory.CreateDirectory(Path.Combine(destination, "item.txt")).FullName;
        await File.WriteAllTextAsync(Path.Combine(destinationItem, "old-child.txt"), "old child");

        var result = await new VersionedMirrorEngine().ExecuteStreamingAsync(
            new SyncRequest(source, destination, VerifyCopiedFiles: false, MaxConcurrentFileWorkers: 4));

        Assert.True(result.Completed);
        Assert.True(Directory.Exists(Path.Combine(destination, "folder")));
        Assert.Equal("child", await File.ReadAllTextAsync(Path.Combine(destination, "folder", "child.txt")));
        Assert.Equal("source file", await File.ReadAllTextAsync(Path.Combine(destination, "item.txt")));
        Assert.Equal("old file", await File.ReadAllTextAsync(
            Path.Combine(result.HistoryRunPath!, "replaced", "folder")));
        Assert.Equal("old child", await File.ReadAllTextAsync(
            Path.Combine(result.HistoryRunPath!, "replaced", "item.txt", "old-child.txt")));
    }

    [Fact]
    public async Task ExecuteStreamingAsync_LockedSourceFile_IsSkippedAndDestinationIsPreserved()
    {
        using var temp = new TemporaryDirectory();
        var source = temp.CreateDirectory("source");
        var destination = temp.CreateDirectory("destination");
        var lockedPath = Path.Combine(source, "locked.txt");
        await File.WriteAllTextAsync(lockedPath, "new source content");
        await File.WriteAllTextAsync(Path.Combine(source, "available.txt"), "available");
        await File.WriteAllTextAsync(Path.Combine(destination, "locked.txt"), "preserve this destination");
        var activities = new ConcurrentQueue<SyncActivity>();
        using var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await new VersionedMirrorEngine().ExecuteStreamingAsync(
            new SyncRequest(source, destination, VerifyCopiedFiles: false, MaxConcurrentFileWorkers: 2),
            activity: new InlineProgress<SyncActivity>(activities.Enqueue));

        Assert.True(result.Completed);
        Assert.Contains(result.Warnings, warning => warning.Contains("locked.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("preserve this destination",
            await File.ReadAllTextAsync(Path.Combine(destination, "locked.txt")));
        Assert.Equal("available", await File.ReadAllTextAsync(Path.Combine(destination, "available.txt")));
        Assert.Contains(activities, item => item.Action.RelativePath == "locked.txt" &&
                                            item.State == SyncActivityState.Skipped);
    }

    [Fact]
    public async Task ExecuteStreamingAsync_RejectsInvalidWorkerCount()
    {
        using var temp = new TemporaryDirectory();
        var source = temp.CreateDirectory("source");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new VersionedMirrorEngine().ExecuteStreamingAsync(
                new SyncRequest(source, temp.GetPath("destination"), MaxConcurrentFileWorkers: 0)));
    }

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"DiskPulse.Sync.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public string GetPath(string relativePath) => System.IO.Path.Combine(Path, relativePath);

        public string CreateDirectory(string relativePath) =>
            Directory.CreateDirectory(GetPath(relativePath)).FullName;

        public void Dispose()
        {
            if (!Directory.Exists(Path)) return;
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Path, recursive: true);
        }
    }
}
