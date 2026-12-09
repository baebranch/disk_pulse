using DiskPulse.Core;
using System.Runtime.InteropServices;

namespace DiskPulse.Core.Tests;

public sealed class ContentVerifierTests
{
    private const int Large = 300_000; // larger than 2 x 64 KB, so the full-hash step is exercised

    private static DuplicateOptions Verify => new(MinimumBytes: 1, VerifyContents: true);

    [Fact]
    public async Task IdenticalFilesMatchAcrossNamesAndExtensions()
    {
        using var temp = new TemporaryDirectory();
        var content = Pattern(Large, seed: 1);
        temp.Write(@"a\holiday.jpg", content);
        temp.Write(@"b\IMG_0042.jpeg", content);   // different name and extension, same bytes
        temp.Write(@"c\backup.bak", content);

        var result = await DuplicateFinder.FindAsync([temp.Path], Verify, new DuplicateProgress(), CancellationToken.None);

        var group = Assert.Single(result.Groups);
        Assert.True(group.ContentVerified);
        Assert.Null(group.Extension); // mixed extensions
        Assert.Equal(3, group.Files.Length);
        Assert.Equal(0, result.UnverifiedFiles);
    }

    [Fact]
    public async Task FilesDifferingAtTheStartAreRuledOutByThePartialHash()
    {
        using var temp = new TemporaryDirectory();
        var a = Pattern(Large, seed: 2);
        var b = (byte[])a.Clone();
        b[10] ^= 0xFF;
        temp.Write("a.dat", a);
        temp.Write("b.dat", b);

        var progress = new DuplicateProgress();
        var result = await DuplicateFinder.FindAsync([temp.Path], Verify, progress, CancellationToken.None);

        Assert.Empty(result.Groups);
        // Only the two 64 KB edges of each file were read, not the whole files.
        Assert.Equal(2 * 2 * ContentVerifier.EdgeBytes, progress.VerifyBytesRead);
    }

    [Fact]
    public async Task FilesDifferingOnlyInTheMiddleAreRuledOutByTheFullHash()
    {
        using var temp = new TemporaryDirectory();
        var a = Pattern(Large, seed: 3);
        var b = (byte[])a.Clone();
        b[Large / 2] ^= 0xFF; // outside both 64 KB edges
        temp.Write("a.dat", a);
        temp.Write("b.dat", b);
        temp.Write("c.dat", a);   // identical to a

        var result = await DuplicateFinder.FindAsync([temp.Path], Verify, new DuplicateProgress(), CancellationToken.None);

        var group = Assert.Single(result.Groups);
        Assert.Equal([Path.Combine(temp.Path, "a.dat"), Path.Combine(temp.Path, "c.dat")], group.Files.Select(f => f.FullPath));
    }

    [Fact]
    public async Task SmallFilesAreHashedCompletelyInOneStep()
    {
        using var temp = new TemporaryDirectory();
        var a = Pattern(100_000, seed: 4);   // within 2 x 64 KB
        var b = (byte[])a.Clone();
        b[70_000] ^= 0xFF;
        temp.Write("a.bin", a);
        temp.Write("b.bin", b);
        temp.Write("c.bin", a);

        var progress = new DuplicateProgress();
        var result = await DuplicateFinder.FindAsync([temp.Path], Verify, progress, CancellationToken.None);

        Assert.Equal(2, Assert.Single(result.Groups).Files.Length);
        Assert.Equal(3 * 100_000, progress.VerifyBytesRead); // each file read exactly once
    }

    [Fact]
    public async Task HardLinksToOneFileAreNotReportedAsDuplicates()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TemporaryDirectory();
        var content = Pattern(Large, seed: 5);
        var original = temp.Write("original.dat", content);
        var link = Path.Combine(temp.Path, "link.dat");
        Assert.True(CreateHardLink(link, original, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        var result = await DuplicateFinder.FindAsync([temp.Path], Verify, new DuplicateProgress(), CancellationToken.None);

        Assert.Empty(result.Groups);
        Assert.Equal(1, result.HardLinkFiles);
    }

    [Fact]
    public async Task UnreadableFilesAreCountedNotHidden()
    {
        using var temp = new TemporaryDirectory();
        var content = Pattern(Large, seed: 6);
        temp.Write("a.dat", content);
        temp.Write("b.dat", content);
        var lockedPath = temp.Write("c.dat", content);

        // An exclusive handle makes the file unreadable for the duration of the scan.
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await DuplicateFinder.FindAsync([temp.Path], Verify, new DuplicateProgress(), CancellationToken.None);

            Assert.Equal(2, Assert.Single(result.Groups).Files.Length);
            Assert.Equal(1, result.UnverifiedFiles);
        }
    }

    [Fact]
    public async Task WithoutVerificationSameSizeDifferentContentStillMatches()
    {
        using var temp = new TemporaryDirectory();
        temp.Write("a.dat", Pattern(Large, seed: 7));
        temp.Write("b.dat", Pattern(Large, seed: 8));

        var result = await DuplicateFinder.FindAsync([temp.Path], new DuplicateOptions(MinimumBytes: 1), new DuplicateProgress(), CancellationToken.None);

        var group = Assert.Single(result.Groups);
        Assert.False(group.ContentVerified);
        Assert.Equal(".dat", group.Extension);
    }

    [Fact]
    public async Task VerifiedResultsRoundTripThroughTheStore()
    {
        using var temp = new TemporaryDirectory();
        var content = Pattern(Large, seed: 9);
        temp.Write(@"data\a.jpg", content);
        temp.Write(@"data\b.png", content);

        var previousOverride = ScanCacheStore.StorageDirectoryOverride;
        ScanCacheStore.StorageDirectoryOverride = Path.Combine(temp.Path, "store");
        try
        {
            var result = await DuplicateFinder.FindAsync([Path.Combine(temp.Path, "data")], Verify, new DuplicateProgress(), CancellationToken.None);
            DuplicateResultStore.Save(result);
            var loaded = DuplicateResultStore.Load();

            Assert.NotNull(loaded);
            Assert.True(loaded.Result.Options.VerifyContents);
            var group = Assert.Single(loaded.Result.Groups);
            Assert.True(group.ContentVerified);
            Assert.Null(group.Extension);
        }
        finally { ScanCacheStore.StorageDirectoryOverride = previousOverride; }
    }

    /// <summary>Deterministic, non-repeating bytes so edge and middle regions differ from other seeds.</summary>
    private static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"DiskPulse.VerifyTests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Write(string relativePath, byte[] content)
        {
            var full = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
            return full;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}
