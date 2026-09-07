using DiskPulse.Core;

namespace DiskPulse.Core.Tests;

public sealed class ScanTreeTests
{
    [Fact]
    public void CreateAggregate_ConnectsRootsAndSumsTotals()
    {
        var first = Node("first", @"C:\", true, 100, 10, 3);
        var second = Node("second", @"D:\file.bin", false, 25, 1, 0);

        var aggregate = ScanCacheStore.CreateAggregate([first, second]);

        Assert.True(aggregate.IsAggregateRoot);
        Assert.Equal([first, second], aggregate.Children);
        Assert.All(aggregate.Children, child => Assert.Same(aggregate, child.Parent));
        Assert.Equal((125, 11, 4),
            (aggregate.SizeBytes, aggregate.FileCount, aggregate.DirectoryCount));
    }

    [Fact]
    public void CreateAggregate_ReturnsSingleRootUnchanged()
    {
        var root = Node("root", @"C:\", true, 10, 1, 0);
        Assert.Same(root, ScanCacheStore.CreateAggregate([root]));
        Assert.Null(root.Parent);
    }

    [Fact]
    public void SnapshotRoundTrip_PreservesDataAndRestoresIndependentParents()
    {
        var original = new ScanNodeSnapshot
        {
            Name = "root", FullPath = @"C:\", IsDirectory = true,
            DriveTotalBytes = 1_000, DriveFreeBytes = 400,
            IsInaccessible = true, SizeBytes = 600, FileCount = 3, DirectoryCount = 1,
            Children =
            [
                new ScanNodeSnapshot
                {
                    Name = "protected", FullPath = "", IsReconciliation = true,
                    SizeBytes = 200
                }
            ]
        }.Restore();

        var restored = ScanNodeSnapshot.Capture(original).Restore();
        var child = Assert.Single(restored.Children);

        Assert.Equal((original.Name, original.FullPath, original.IsDirectory, original.IsInaccessible),
            (restored.Name, restored.FullPath, restored.IsDirectory, restored.IsInaccessible));
        Assert.Equal((1_000, 400, 600, 3, 1),
            (restored.DriveTotalBytes, restored.DriveFreeBytes, restored.SizeBytes,
                restored.FileCount, restored.DirectoryCount));
        Assert.True(child.IsReconciliation);
        Assert.Same(restored, child.Parent);
        child.SizeBytes = 999;
        Assert.Equal(200, original.Children.Single().SizeBytes);
    }


    private static ScanNode Node(string name, string path, bool isDirectory,
        long bytes, long files, long directories) => new()
    {
        Name = name,
        FullPath = path,
        IsDirectory = isDirectory,
        SizeBytes = bytes,
        FileCount = files,
        DirectoryCount = directories
    };
}
