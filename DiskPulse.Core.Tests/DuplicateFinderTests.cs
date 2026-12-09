using DiskPulse.Core;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DiskPulse.Core.Tests;

public sealed class DuplicateFinderTests
{
    [Fact]
    public async Task FindAsync_GroupsBySizeAndExtensionRegardlessOfName()
    {
        using var temp = new TemporaryDirectory();
        Write(temp, @"a\photo.jpg", 100_000);
        Write(temp, @"b\IMG_0042.jpg", 100_000);   // different name, same extension
        Write(temp, @"c\holiday.JPG", 100_000);    // extension case is ignored
        Write(temp, @"d\other.bin", 100_001);

        var result = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);

        var group = Assert.Single(result.Groups);
        Assert.Equal(100_000, group.SizeBytes);
        Assert.Equal(".jpg", group.Extension);
        Assert.Equal(3, group.Files.Length);
        Assert.Equal(200_000, group.ReclaimableBytes);
    }

    [Fact]
    public async Task FindAsync_SeparatesSameSizeFilesWithDifferentExtensions()
    {
        using var temp = new TemporaryDirectory();
        Write(temp, @"a\one.dat", 70_000);
        Write(temp, @"b\two.dat", 70_000);
        Write(temp, @"c\three.png", 70_000);   // same size, different extension: not a match
        Write(temp, @"d\noext", 70_000);
        Write(temp, @"e\alsonoext", 70_000);   // files without an extension group with each other

        var result = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);

        Assert.Equal(2, result.Groups.Count);
        Assert.Equal(2, Assert.Single(result.Groups, g => g.Extension == ".dat").Files.Length);
        Assert.Equal(2, Assert.Single(result.Groups, g => g.Extension == "").Files.Length);
        Assert.DoesNotContain(result.Groups, g => g.Extension == ".png");
    }

    [Fact]
    public async Task FindAsync_IgnoresFilesBelowMinimumAndEmptyFiles()
    {
        using var temp = new TemporaryDirectory();
        Write(temp, "small1.txt", 10);
        Write(temp, "small2.txt", 10);
        Write(temp, "empty1.txt", 0);
        Write(temp, "empty2.txt", 0);

        var defaults = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);
        var anySize = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(MinimumBytes: 1), new DuplicateProgress(), CancellationToken.None);

        Assert.Empty(defaults.Groups);
        Assert.Equal(10, Assert.Single(anySize.Groups).SizeBytes); // zero-byte files are never reported
        Assert.Equal(4, defaults.FilesVisited);
    }

    [Fact]
    public async Task FindAsync_CountsOverlappingLocationsOnce()
    {
        using var temp = new TemporaryDirectory();
        Write(temp, @"a\x.dat", 80_000);
        Write(temp, @"b\y.dat", 80_000);

        var result = await DuplicateFinder.FindAsync(
            [temp.Path, Path.Combine(temp.Path, "a"), temp.Path + @"\"], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);

        Assert.Single(result.Roots);
        Assert.Equal(2, Assert.Single(result.Groups).Files.Length);
    }

    [Fact]
    public async Task FindAsync_RejectsWhenNoLocationExists()
    {
        using var temp = new TemporaryDirectory();
        await Assert.ThrowsAsync<ArgumentException>(() => DuplicateFinder.FindAsync(
            [Path.Combine(temp.Path, "missing")], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None));
    }

    /// <summary>Regression: a folder the user may not open (such as another account's Recycle Bin) used to throw
    /// from the enumerator constructor, outside the try block, and fail the entire scan.</summary>
    [Fact]
    public async Task FindAsync_SkipsUnreadableFoldersAndFinishes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TemporaryDirectory();
        Write(temp, @"readable1\x.dat", 90_000);
        Write(temp, @"readable2\x.dat", 90_000);
        Write(temp, @"locked\hidden.dat", 90_000);
        // An elevated process with SeBackupPrivilege enabled (GitHub's Windows runners, or after a DiskScanner test
        // in this process) bypasses folder ACLs, so the deny rule would have no effect. Turn the privilege off.
        BackupPrivilege.Disable();
        using var denied = DenyListing(Path.Combine(temp.Path, "locked"));
        Assert.Throws<UnauthorizedAccessException>(() => Directory.EnumerateFileSystemEntries(Path.Combine(temp.Path, "locked")).ToList());

        var progress = new DuplicateProgress();
        var result = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(), progress, CancellationToken.None);

        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Length); // the file inside the locked folder could not be seen
        Assert.Equal(1, result.InaccessibleEntries);
    }

    /// <summary>The disk scanner enables backup privilege by design. Where it is available (an elevated process) the
    /// scanner must read the denied folder completely; where it is not, the folder must be reported inaccessible and
    /// the scan must still finish. Both outcomes are asserted so the test is meaningful locally and in CI.</summary>
    [Fact]
    public async Task DiskScanner_SkipsUnreadableFoldersAndFinishes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TemporaryDirectory();
        Write(temp, @"readable\x.dat", 5_000);
        Write(temp, @"locked\hidden.dat", 5_000);
        BackupPrivilege.Disable();
        using var denied = DenyListing(Path.Combine(temp.Path, "locked"));

        var live = new DiskScanner().StartScan([temp.Path], new ScanOptions(), CancellationToken.None);
        await live.Completion;

        Assert.Equal(TaskStatus.RanToCompletion, live.Completion.Status);
        var locked = Assert.Single(live.Root.Children, node => node.Name == "locked");
        if (live.Summary.BackupPrivilegeEnabled)
        {
            // Administrator backup mode: protected folders are measured, not skipped.
            Assert.False(locked.IsInaccessible);
            Assert.Contains(locked.Children, node => node.Name == "hidden.dat");
            Assert.Equal(0, live.Summary.InaccessibleEntries);
        }
        else
        {
            Assert.True(locked.IsInaccessible);
            Assert.True(live.Summary.InaccessibleEntries >= 1);
            Assert.Empty(locked.Children);
        }
    }

    [Fact]
    public async Task ResultStore_RoundTripsAndFallsBackToThePreviousResult()
    {
        using var temp = new TemporaryDirectory();
        Write(temp, @"a\x.dat", 66_000);
        Write(temp, @"b\x.dat", 66_000);
        Write(temp, @"c\y.dat", 77_000);
        Write(temp, @"d\z.dat", 77_000);

        var previousOverride = ScanCacheStore.StorageDirectoryOverride;
        ScanCacheStore.StorageDirectoryOverride = Path.Combine(temp.Path, "store");
        try
        {
            var first = await DuplicateFinder.FindAsync([Path.Combine(temp.Path, "a"), Path.Combine(temp.Path, "b")],
                new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);
            DuplicateResultStore.Save(first);
            await Task.Delay(20); // file names carry a timestamp; keep the two saves distinct
            var second = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(), new DuplicateProgress(), CancellationToken.None);
            DuplicateResultStore.Save(second);

            var newest = DuplicateResultStore.Load();
            Assert.NotNull(newest);
            Assert.False(newest.FromPrevious);
            Assert.Equal(2, newest.Result.Groups.Count);
            Assert.Equal(second.Groups[0].Files.Select(f => f.FullPath), newest.Result.Groups[0].Files.Select(f => f.FullPath));

            // Simulate an interrupted write of the newest file: loading must fall back to the earlier result.
            var newestFile = Directory.GetFiles(Path.Combine(temp.Path, "store", "duplicates"), "*.dup.gz").OrderByDescending(p => p).First();
            var bytes = File.ReadAllBytes(newestFile);
            File.WriteAllBytes(newestFile, bytes[..(bytes.Length / 2)]);

            var fallback = DuplicateResultStore.Load();
            Assert.NotNull(fallback);
            Assert.True(fallback.FromPrevious);
            Assert.Single(fallback.Result.Groups);
        }
        finally { ScanCacheStore.StorageDirectoryOverride = previousOverride; }
    }

    /// <summary>Results saved before extension matching (format 1, size only) still load, split by extension.</summary>
    [Fact]
    public void ResultStore_ConvertsSizeOnlyResultsByExtension()
    {
        using var temp = new TemporaryDirectory();
        var previousOverride = ScanCacheStore.StorageDirectoryOverride;
        ScanCacheStore.StorageDirectoryOverride = Path.Combine(temp.Path, "store");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "store", "duplicates")).FullName;
            var lines = new[]
            {
                """{"format":1,"scannedAt":"2026-12-08T13:42:49+02:00","roots":["C:\\"],"minimumBytes":65536,"includeHidden":true,"filesVisited":10,"foldersVisited":2,"bytesVisited":1000,"inaccessibleEntries":0,"groupCount":2}""",
                // One size group mixing extensions: the two .jpg files stay together, the lone .png is dropped.
                """[500000,0,"C:\\a\\one.jpg",1,"C:\\b\\two.JPG",2,"C:\\c\\three.png",3]""",
                // A size group with no extension pair left after splitting disappears entirely.
                """[400000,0,"C:\\a\\x.mp4",1,"C:\\b\\y.mkv",2]""",
                """{"end":2}"""
            };
            using (var file = File.Create(Path.Combine(directory, "duplicates-20261208000000000000.dup.gz")))
            using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
            using (var writer = new StreamWriter(gzip))
                foreach (var line in lines) writer.WriteLine(line);

            var loaded = DuplicateResultStore.Load();

            Assert.NotNull(loaded);
            var group = Assert.Single(loaded.Result.Groups);
            Assert.Equal(".jpg", group.Extension);
            Assert.Equal(500_000, group.SizeBytes);
            Assert.Equal([@"C:\a\one.jpg", @"C:\b\two.JPG"], group.Files.Select(f => f.FullPath));
        }
        finally { ScanCacheStore.StorageDirectoryOverride = previousOverride; }
    }

    private static void Write(TemporaryDirectory temp, string relativePath, int bytes)
    {
        var path = Path.Combine(temp.Path, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    /// <summary>Denies the current user permission to list a folder, and removes the rule again on dispose.
    /// Callers check <see cref="OperatingSystem.IsWindows"/> first.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IDisposable DenyListing(string path)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var rule = new FileSystemAccessRule(user, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return new Restore(() =>
        {
            var current = directory.GetAccessControl();
            current.RemoveAccessRule(rule);
            directory.SetAccessControl(current);
        });
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"DiskPulse.DupTests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}
