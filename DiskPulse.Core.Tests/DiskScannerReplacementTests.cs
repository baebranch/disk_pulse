using DiskPulse.Core;

namespace DiskPulse.Core.Tests;

public sealed class DiskScannerReplacementTests
{
    [Fact]
    public void ReplaceSubtree_ReconnectsTreeAndPropagatesDeltas()
    {
        var tree = Snapshot("all", "", 180, 18, 6,
            Snapshot("root", @"C:\root", 100, 10, 4,
                Snapshot("before", @"C:\root\before", 10, 1, 0),
                Snapshot("target", @"C:\root\target", 40, 4, 2),
                Snapshot("after", @"C:\root\after", 50, 5, 1)),
            Snapshot("other", @"D:\", 80, 8, 1)).Restore();
        var root = tree.Children[0];
        var existing = root.Children[1];
        var replacement = Snapshot("target", @"c:\ROOT\target", 70, 7, 5).Restore();

        var replaced = new DiskScanner().ReplaceSubtree(existing, replacement);

        Assert.True(replaced);
        Assert.Same(replacement, root.Children[1]);
        Assert.Equal(["before", "target", "after"], root.Children.Select(node => node.Name));
        Assert.Same(root, replacement.Parent);
        Assert.Null(existing.Parent);
        Assert.Equal((130, 13, 7), (root.SizeBytes, root.FileCount, root.DirectoryCount));
        Assert.Equal((210, 21, 9), (tree.SizeBytes, tree.FileCount, tree.DirectoryCount));
    }

    [Fact]
    public void ReplaceSubtree_ReturnsFalseForRootOrStaleNode()
    {
        var scanner = new DiskScanner();
        var detached = Snapshot("root", @"C:\root", 1, 1, 0).Restore();
        Assert.False(scanner.ReplaceSubtree(detached, Snapshot("root", @"C:\root", 2, 2, 0).Restore()));

        var parent = Snapshot("parent", @"C:\", 1, 1, 1,
            Snapshot("child", @"C:\child", 1, 1, 0)).Restore();
        var stale = parent.Children.Single();
        parent.Children.Clear();
        Assert.False(scanner.ReplaceSubtree(stale, Snapshot("child", @"C:\child", 2, 2, 0).Restore()));
    }


    [Fact]
    public void ReplaceSubtree_RejectsAttachedReplacement()
    {
        var existingParent = Snapshot("parent", @"C:\", 1, 1, 1,
            Snapshot("target", @"C:\target", 1, 1, 0)).Restore();
        var replacementParent = Snapshot("other", @"D:\", 2, 2, 1,
            Snapshot("target", @"C:\target", 2, 2, 0)).Restore();

        Assert.Throws<ArgumentException>(() => new DiskScanner().ReplaceSubtree(
            existingParent.Children.Single(), replacementParent.Children.Single()));
    }

    [Fact]
    public void ReplaceSubtree_RejectsDifferentPath()
    {
        var parent = Snapshot("parent", @"C:\", 1, 1, 1,
            Snapshot("target", @"C:\target", 1, 1, 0)).Restore();

        Assert.Throws<ArgumentException>(() => new DiskScanner().ReplaceSubtree(
            parent.Children.Single(), Snapshot("other", @"C:\other", 2, 2, 0).Restore()));
    }

    private static ScanNodeSnapshot Snapshot(string name, string path, long bytes, long files,
        long directories, params ScanNodeSnapshot[] children) => new()
    {
        Name = name,
        FullPath = path,
        IsDirectory = true,
        SizeBytes = bytes,
        FileCount = files,
        DirectoryCount = directories,
        Children = [.. children]
    };
}
