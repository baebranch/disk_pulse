using DiskPulse.Core;

namespace DiskPulse.Core.Tests;

public sealed class DiskScannerTests
{
    [Fact]
    public async Task StartScan_BuildsHierarchyAndAccurateCounts()
    {
        using var temp = new TemporaryDirectory();
        var nestedPath = Directory.CreateDirectory(Path.Combine(temp.Path, "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "root.txt"), "root");
        await File.WriteAllTextAsync(Path.Combine(nestedPath, "nested.txt"), "nested");

        var live = new DiskScanner().StartScan([temp.Path], new ScanOptions(), CancellationToken.None);
        await live.Completion;

        var root = live.Root;
        var nested = Assert.Single(root.Children, node => node.IsDirectory);
        Assert.Equal("nested", nested.Name);
        Assert.Same(root, nested.Parent);
        Assert.Single(root.Children, node => !node.IsDirectory);
        Assert.Single(nested.Children, node => !node.IsDirectory);
        Assert.All(nested.Children, child => Assert.Same(nested, child.Parent));
        Assert.Equal((2, 1), (root.FileCount, root.DirectoryCount));
        Assert.Equal((2, 2), (live.Summary.FilesVisited, live.Summary.DirectoriesVisited));
        Assert.Equal(SumFileSizes(root), root.SizeBytes);
    }

    [Fact]
    public async Task StartScan_CountsFilesFilteredFromTheTree()
    {
        using var temp = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "small.txt"), "content");

        var live = new DiskScanner().StartScan(
            [temp.Path], new ScanOptions(MinimumBytes: long.MaxValue), CancellationToken.None);
        await live.Completion;

        Assert.Empty(live.Root.Children);
        Assert.Equal(1, live.Root.FileCount);
        Assert.Equal(1, live.Summary.FilesVisited);
        Assert.True(live.Root.SizeBytes > 0);
    }

    [Fact]
    public void StartScan_RequiresAtLeastOnePath()
    {
        var scanner = new DiskScanner();
        Assert.Throws<ArgumentException>(() =>
            scanner.StartScan([], new ScanOptions(), CancellationToken.None));
    }


    private static long SumFileSizes(ScanNode node) => node.IsDirectory
        ? node.Children.Sum(SumFileSizes)
        : node.SizeBytes;

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"DiskPulse.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}
