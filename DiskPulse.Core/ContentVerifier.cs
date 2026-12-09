using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DiskPulse.Core;

/// <summary>
/// Proves that same-size candidate files are byte-for-byte identical, reading as little as possible:
/// <list type="number">
/// <item>Each file is opened once to get its Windows file ID, so hard links (one physical file under several
/// names, which uses no extra space) are merged instead of reported as duplicates.</item>
/// <item>The first and last 64 KB are hashed. Files that differ almost always differ here, so most candidates are
/// ruled out after reading at most 128 KB each. Files of 128 KB or less are hashed completely in this step.</item>
/// <item>Files whose partial hashes still match are hashed completely with SHA-256. Only groups with equal full
/// hashes are reported.</item>
/// </list>
/// Files that cannot be read, change while being verified, or are cloud-only placeholders (reading them would
/// download them) are left out of the results, counted, and logged with the reason.
/// </summary>
public static class ContentVerifier
{
    public const int EdgeBytes = 64 * 1024;
    private const int ReadBufferBytes = 1024 * 1024;

    // FILE_ATTRIBUTE_OFFLINE and FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS / RECALL_ON_OPEN mark files whose data is not
    // on this disk (for example OneDrive "online-only" files). Reading them would trigger a download.
    private const FileAttributes RecallAttributes =
        FileAttributes.Offline | (FileAttributes)0x00400000 | (FileAttributes)0x00040000;

    public sealed record Result(List<DuplicateGroup> Groups, long UnverifiedFiles, long HardLinkFiles);

    public static async Task<Result> VerifyAsync(IReadOnlyList<DuplicateGroup> candidates, DuplicateProgress progress, CancellationToken token)
    {
        progress.Verifying = true;
        Interlocked.Exchange(ref progress.VerifyFilesTotal, candidates.Sum(g => (long)g.Files.Length));
        Interlocked.Exchange(ref progress.VerifyBytesTotal, candidates.Sum(g => g.SizeBytes * g.Files.Length));

        var skipped = new LimitedLog("Duplicates", "files left out of content verification");
        var hardLinkLog = new LimitedLog("Duplicates", "hard links merged", limit: 20);
        long unverified = 0, hardLinks = 0;
        var verified = new ConcurrentBag<DuplicateGroup>();

        // Disk reads are the bottleneck; a few files at a time keeps SSDs busy without thrashing a hard drive.
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token };
        // Small groups first gives quick early progress; large files are verified as the scan winds down.
        await Parallel.ForEachAsync(candidates.OrderBy(g => g.SizeBytes), parallel, async (group, ct) =>
        {
            var outcome = await VerifyGroupAsync(group, progress, skipped, hardLinkLog, ct).ConfigureAwait(false);
            Interlocked.Add(ref unverified, outcome.Unverified);
            Interlocked.Add(ref hardLinks, outcome.HardLinks);
            foreach (var identical in outcome.Groups) verified.Add(identical);
        }).ConfigureAwait(false);

        skipped.Summarize();
        hardLinkLog.Summarize();
        var groups = verified.ToList();
        groups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        AppLog.Info("Duplicates", $"Content verification read {ByteText(Interlocked.Read(ref progress.VerifyBytesRead))}: " +
                                  $"{candidates.Count:N0} candidate groups → {groups.Count:N0} identical groups.");
        return new Result(groups, unverified, hardLinks);
    }

    private sealed record GroupOutcome(List<DuplicateGroup> Groups, long Unverified, long HardLinks);

    private sealed class Candidate(DuplicateFile file)
    {
        public DuplicateFile File { get; } = file;
        public byte[]? PartialHash { get; set; }
    }

    private static async Task<GroupOutcome> VerifyGroupAsync(DuplicateGroup group, DuplicateProgress progress,
        LimitedLog skipped, LimitedLog hardLinkLog, CancellationToken token)
    {
        var size = group.SizeBytes;
        var wholeFileInPartial = size <= 2L * EdgeBytes;
        var partialBytes = wholeFileInPartial ? size : 2L * EdgeBytes;
        long unverified = 0, hardLinks = 0;

        void Drop(DuplicateFile file, string reason, long bytesNoLongerNeeded, Exception? exception = null)
        {
            unverified++;
            Interlocked.Add(ref progress.VerifyBytesTotal, -bytesNoLongerNeeded);
            skipped.Warn($"Not verified, {reason}: {file.FullPath}", exception);
        }

        // Step 1 and 2: file identity (hard links) and a hash of the first and last 64 KB.
        var seenIds = new Dictionary<(uint Volume, ulong Index), string>();
        var candidates = new List<Candidate>(group.Files.Length);
        foreach (var file in group.Files)
        {
            token.ThrowIfCancellationRequested();
            progress.CurrentFile = file.FullPath;
            try
            {
                var attributes = System.IO.File.GetAttributes(file.FullPath);
                if ((attributes & RecallAttributes) != 0)
                {
                    Drop(file, "cloud-only file (reading it would download it)", size);
                    continue;
                }

                using var handle = System.IO.File.OpenHandle(file.FullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                if (RandomAccess.GetLength(handle) != size)
                {
                    Drop(file, "its size changed since the scan", size);
                    continue;
                }
                if (TryGetFileId(handle, out var id))
                {
                    if (seenIds.TryGetValue(id, out var original))
                    {
                        hardLinks++;
                        Interlocked.Add(ref progress.VerifyBytesTotal, -size);
                        hardLinkLog.Warn($"Hard link to the same physical file, not a duplicate: {file.FullPath} = {original}");
                        continue;
                    }
                    seenIds[id] = file.FullPath;
                }

                var candidate = new Candidate(file) { PartialHash = await HashEdgesAsync(handle, size, progress, token).ConfigureAwait(false) };
                candidates.Add(candidate);
                // A partial read rules out the rest of the file unless it survives to the full hash.
                Interlocked.Add(ref progress.VerifyBytesTotal, -(size - partialBytes));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Drop(file, "it could not be read", size, ex);
            }
            finally { Interlocked.Increment(ref progress.VerifyFilesDone); }
        }

        var survivors = candidates
            .GroupBy(c => Convert.ToHexString(c.PartialHash!))
            .Where(g => g.Count() >= 2)
            .ToList();
        // A file whose partial hash matches no other file is different from all of them and is dropped here.
        // For small files the partial hash covered the whole file, so the surviving groups are already proven.
        if (wholeFileInPartial)
            return new GroupOutcome(survivors.Select(g => ToGroup(size, g.Select(c => c.File))).ToList(), unverified, hardLinks);

        // Step 3: full SHA-256 for files whose edges still match. Their remaining bytes are now expected to be read.
        var identicalGroups = new List<DuplicateGroup>();
        foreach (var partialMatch in survivors)
        {
            var byFullHash = new Dictionary<string, List<DuplicateFile>>();
            foreach (var candidate in partialMatch)
            {
                token.ThrowIfCancellationRequested();
                progress.CurrentFile = candidate.File.FullPath;
                Interlocked.Add(ref progress.VerifyBytesTotal, size - partialBytes);
                try
                {
                    using var handle = System.IO.File.OpenHandle(candidate.File.FullPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                    if (RandomAccess.GetLength(handle) != size)
                    {
                        Drop(candidate.File, "its size changed while it was being verified", size - partialBytes);
                        continue;
                    }
                    var hash = Convert.ToHexString(await HashWholeAsync(handle, size, partialBytes, progress, token).ConfigureAwait(false));
                    if (!byFullHash.TryGetValue(hash, out var list)) byFullHash[hash] = list = [];
                    list.Add(candidate.File);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    Drop(candidate.File, "it could not be read completely", size - partialBytes, ex);
                }
            }
            identicalGroups.AddRange(byFullHash.Values.Where(list => list.Count >= 2).Select(list => ToGroup(size, list)));
        }
        return new GroupOutcome(identicalGroups, unverified, hardLinks);
    }

    private static DuplicateGroup ToGroup(long size, IEnumerable<DuplicateFile> files)
    {
        var members = files.OrderBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
        return new DuplicateGroup(size, DuplicateGroup.CommonExtension(members), members, ContentVerified: true);
    }

    /// <summary>SHA-256 of the first and last <see cref="EdgeBytes"/> (the whole file when it is small).</summary>
    private static async Task<byte[]> HashEdgesAsync(SafeFileHandle handle, long size, DuplicateProgress progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (size <= 2L * EdgeBytes)
        {
            await HashRangeAsync(handle, hash, 0, size, progress, token).ConfigureAwait(false);
        }
        else
        {
            await HashRangeAsync(handle, hash, 0, EdgeBytes, progress, token).ConfigureAwait(false);
            await HashRangeAsync(handle, hash, size - EdgeBytes, EdgeBytes, progress, token).ConfigureAwait(false);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>SHA-256 of the entire file. <paramref name="alreadyCounted"/> bytes were read for the partial hash
    /// and are already in the progress total, so only the remainder is added as it is read.</summary>
    private static async Task<byte[]> HashWholeAsync(SafeFileHandle handle, long size, long alreadyCounted,
        DuplicateProgress progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var counting = new ProgressDiscount(alreadyCounted);
        await HashRangeAsync(handle, hash, 0, size, progress, token, counting).ConfigureAwait(false);
        return hash.GetHashAndReset();
    }

    /// <summary>Skips progress credit for the first bytes of a full hash, which were already counted.</summary>
    private sealed class ProgressDiscount(long bytes)
    {
        private long _remaining = bytes;

        public long Credit(long read)
        {
            var discounted = Math.Min(_remaining, read);
            _remaining -= discounted;
            return read - discounted;
        }
    }

    private static async Task HashRangeAsync(SafeFileHandle handle, IncrementalHash hash, long offset, long count,
        DuplicateProgress progress, CancellationToken token, ProgressDiscount? discount = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(ReadBufferBytes, Math.Max(count, 1)));
        try
        {
            var end = offset + count;
            while (offset < end)
            {
                token.ThrowIfCancellationRequested();
                var want = (int)Math.Min(buffer.Length, end - offset);
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, want), offset, token).ConfigureAwait(false);
                if (read == 0) throw new IOException("The file ended before its recorded size; it may have been truncated.");
                hash.AppendData(buffer, 0, read);
                offset += read;
                Interlocked.Add(ref progress.VerifyBytesRead, discount?.Credit(read) ?? read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool TryGetFileId(SafeFileHandle handle, out (uint Volume, ulong Index) id)
    {
        id = default;
        if (!OperatingSystem.IsWindows() || !GetFileInformationByHandle(handle, out var info)) return false;
        id = (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
        return true;
    }

    private static string ByteText(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{value:N0} B" : $"{value:N1} {units[unit]}";
    }

    // BY_HANDLE_FILE_INFORMATION. The times are FILETIME (two DWORDs, 4-byte aligned); declaring them as long
    // would insert padding and shift every later field, including the file index.
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
}
