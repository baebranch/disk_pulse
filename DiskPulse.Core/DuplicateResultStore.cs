using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DiskPulse.Core;

/// <param name="FromPrevious">True when the newest saved file was unreadable and the one before it was used.</param>
public sealed record LoadedDuplicateResult(DuplicateScanResult Result, bool FromPrevious);

/// <summary>
/// Persists the most recent completed duplicate scan, keeping the one before it. Like the scan cache it streams
/// one line per group (no depth or string-size limits), writes to a temporary file first, and ends with a trailer
/// so an interrupted write can never replace good results.
/// </summary>
public static class DuplicateResultStore
{
    // Format 3 (current): header adds verifyContents/unverifiedFiles/hardLinkFiles; each line is
    //   [size, extension-or-null, verified (0/1), path, ticks, path, ticks, ...].
    // Format 2: [size, extension, path, ticks, ...] (size and extension, never verified). Still read.
    // Format 1: [size, matchingNamesFlag, path, ticks, ...] (size only). Still read, and split by extension.
    private const int FormatVersion = 3;
    private const int SizeAndExtensionFormat = 2;
    private const int LegacySizeOnlyFormat = 1;
    private const int KeptFiles = 2;
    private const string FileSuffix = ".dup.gz";

    private static string StoreDirectory => Path.Combine(ScanCacheStore.StorageDirectory, "duplicates");

    public static void Save(DuplicateScanResult result)
    {
        try
        {
            Directory.CreateDirectory(StoreDirectory);
            var fileName = $"duplicates-{DateTime.UtcNow:yyyyMMddHHmmssfffffff}{FileSuffix}";
            var finalPath = Path.Combine(StoreDirectory, fileName);
            var temporaryPath = finalPath + ".tmp";
            try
            {
                Write(temporaryPath, result);
                File.Move(temporaryPath, finalPath, true);
            }
            finally { TryDelete(temporaryPath); }
            DeleteOld();
            AppLog.Info("Duplicates", $"Saved {result.Groups.Count:N0} duplicate groups to {fileName}.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Duplicates", $"Could not save duplicate results to {StoreDirectory}", ex);
            throw;
        }
    }

    /// <summary>Loads the newest readable result, or null when none has been saved.</summary>
    public static LoadedDuplicateResult? Load()
    {
        if (!Directory.Exists(StoreDirectory))
        {
            AppLog.Info("Duplicates", "No saved duplicate results yet.");
            return null;
        }
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(StoreDirectory, "*" + FileSuffix)
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Error("Duplicates", $"Could not list saved duplicate results in {StoreDirectory}", ex);
            return null;
        }

        for (var i = 0; i < files.Count; i++)
        {
            try
            {
                var result = Read(files[i]);
                AppLog.Info("Duplicates", $"Loaded {result.Groups.Count:N0} saved duplicate groups from {Path.GetFileName(files[i])}" +
                                          (i > 0 ? " (an earlier file, because the newest could not be read)." : "."));
                return new LoadedDuplicateResult(result, FromPrevious: i > 0);
            }
            catch (Exception ex) { AppLog.Error("Duplicates", $"Could not read saved duplicate results '{Path.GetFileName(files[i])}'", ex); }
        }
        if (files.Count > 0) AppLog.Error("Duplicates", $"None of the {files.Count} saved duplicate result files could be read.");
        return null;
    }

    private static void Write(string path, DuplicateScanResult result)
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
            writer.WriteString("scannedAt", result.ScannedAt);
            writer.WriteStartArray("roots");
            foreach (var root in result.Roots) writer.WriteStringValue(root);
            writer.WriteEndArray();
            writer.WriteNumber("minimumBytes", result.Options.MinimumBytes);
            writer.WriteBoolean("includeHidden", result.Options.IncludeHidden);
            writer.WriteNumber("filesVisited", result.FilesVisited);
            writer.WriteNumber("foldersVisited", result.FoldersVisited);
            writer.WriteNumber("bytesVisited", result.BytesVisited);
            writer.WriteNumber("inaccessibleEntries", result.InaccessibleEntries);
            writer.WriteBoolean("verifyContents", result.Options.VerifyContents);
            writer.WriteNumber("unverifiedFiles", result.UnverifiedFiles);
            writer.WriteNumber("hardLinkFiles", result.HardLinkFiles);
            writer.WriteNumber("groupCount", result.Groups.Count);
            writer.WriteEndObject();
            EmitLine();

            foreach (var group in result.Groups)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(group.SizeBytes);
                if (group.Extension is null) writer.WriteNullValue(); else writer.WriteStringValue(group.Extension);
                writer.WriteNumberValue(group.ContentVerified ? 1 : 0);
                foreach (var file2 in group.Files)
                {
                    writer.WriteStringValue(file2.FullPath);
                    writer.WriteNumberValue(file2.ModifiedTicksUtc);
                }
                writer.WriteEndArray();
                EmitLine();
            }

            writer.WriteStartObject();
            writer.WriteNumber("end", result.Groups.Count);
            writer.WriteEndObject();
            EmitLine();
        }
        file.Flush(true);
    }

    private static DuplicateScanResult Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8, false, 1 << 16);

        var headerLine = reader.ReadLine() ?? throw new InvalidDataException("The duplicate results file is empty.");
        DateTimeOffset scannedAt;
        List<string> roots;
        DuplicateOptions options;
        long files, folders, bytes, inaccessible, expected, unverifiedFiles, hardLinkFiles;
        int format;
        using (var document = JsonDocument.Parse(headerLine))
        {
            var h = document.RootElement;
            format = h.GetProperty("format").GetInt32();
            if (format is not (FormatVersion or SizeAndExtensionFormat or LegacySizeOnlyFormat))
                throw new InvalidDataException($"Unsupported duplicate results format {format}.");
            scannedAt = h.GetProperty("scannedAt").GetDateTimeOffset();
            roots = h.GetProperty("roots").EnumerateArray().Select(e => e.GetString()!).ToList();
            var verify = format >= FormatVersion && h.GetProperty("verifyContents").GetBoolean();
            options = new DuplicateOptions(h.GetProperty("minimumBytes").GetInt64(), h.GetProperty("includeHidden").GetBoolean(), verify);
            files = h.GetProperty("filesVisited").GetInt64();
            folders = h.GetProperty("foldersVisited").GetInt64();
            bytes = h.GetProperty("bytesVisited").GetInt64();
            inaccessible = h.GetProperty("inaccessibleEntries").GetInt64();
            unverifiedFiles = format >= FormatVersion ? h.GetProperty("unverifiedFiles").GetInt64() : 0;
            hardLinkFiles = format >= FormatVersion ? h.GetProperty("hardLinkFiles").GetInt64() : 0;
            expected = h.GetProperty("groupCount").GetInt64();
        }
        // Format 3 lines carry [size, extension, verified, files...]; older formats [size, extension-or-flag, files...].
        var firstFile = format >= FormatVersion ? 3 : 2;

        var groups = new List<DuplicateGroup>((int)Math.Min(expected, 2_000_000));
        var linesRead = 0L;
        var sawTrailer = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith('{'))
            {
                using var trailer = JsonDocument.Parse(line);
                if (trailer.RootElement.GetProperty("end").GetInt64() != linesRead || linesRead != expected)
                    throw new InvalidDataException("The duplicate results file's group count does not match.");
                sawTrailer = true;
                break;
            }

            using var document = JsonDocument.Parse(line);
            var a = document.RootElement;
            var count = (a.GetArrayLength() - firstFile) / 2;
            if (count < 2) throw new InvalidDataException("A duplicate group has fewer than two files.");
            var members = new DuplicateFile[count];
            for (var i = 0; i < count; i++)
                members[i] = new DuplicateFile(a[firstFile + i * 2].GetString()!, a[firstFile + 1 + i * 2].GetInt64());
            linesRead++;

            var size = a[0].GetInt64();
            if (format == FormatVersion)
            {
                var extension = a[1].ValueKind == JsonValueKind.Null ? null : DuplicateFinder.NormalizeExtension(a[1].GetString());
                groups.Add(new DuplicateGroup(size, extension, members, ContentVerified: a[2].GetInt32() != 0));
                continue;
            }
            if (format == SizeAndExtensionFormat)
            {
                groups.Add(new DuplicateGroup(size, DuplicateFinder.NormalizeExtension(a[1].GetString()), members));
                continue;
            }

            // Format 1 grouped by size only. Apply the current rule: split by extension, keep groups of two or more.
            foreach (var byExtension in members.GroupBy(m => DuplicateFinder.NormalizeExtension(Path.GetExtension(m.FullPath))))
            {
                var split = byExtension.ToArray();
                if (split.Length >= 2) groups.Add(new DuplicateGroup(size, byExtension.Key, split));
            }
        }

        if (!sawTrailer) throw new InvalidDataException("The duplicate results file is incomplete.");
        if (format == LegacySizeOnlyFormat)
        {
            groups.Sort((x, y) => y.ReclaimableBytes.CompareTo(x.ReclaimableBytes));
            AppLog.Info("Duplicates", $"Converted saved results from the size-only format: {expected:N0} size groups became " +
                                      $"{groups.Count:N0} size-and-extension groups. Run a new scan to refresh them.");
        }
        return new DuplicateScanResult(scannedAt, roots, options, files, folders, bytes, inaccessible, groups,
            unverifiedFiles, hardLinkFiles);
    }

    private static void DeleteOld()
    {
        try
        {
            var files = Directory.EnumerateFiles(StoreDirectory, "*" + FileSuffix)
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var old in files.Skip(KeptFiles)) TryDelete(old);
            foreach (var temporary in Directory.EnumerateFiles(StoreDirectory, "*.tmp"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temporary) > TimeSpan.FromHours(1)) TryDelete(temporary);
        }
        catch (Exception ex) { AppLog.Warn("Duplicates", "Could not clean up old duplicate results", ex); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { AppLog.Warn("Duplicates", $"Could not delete {path}", ex); }
    }
}
