using DiskPulse.Core;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskPulse.App;

/// <summary>
/// Decodes small previews on demand. Only a bounded number of previews exist at once: results are kept in a
/// least-recently-used cache, decoding is limited to a few files at a time, and a request that is no longer
/// needed (the row scrolled away) is cancelled before it starts. Images are decoded at thumbnail size, never full size.
/// </summary>
internal static class ThumbnailService
{
    private static readonly LimitedLog PreviewFailures = new("Preview", "preview failures this session", limit: 50);
    private const int MaximumCachedPreviews = 160;
    private const long MaximumImageFileBytes = 256L * 1024 * 1024;

    private static readonly SemaphoreSlim DecodeSlots = new(3);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<(string Path, int Size), LinkedListNode<CacheEntry>> Index = new();
    private static readonly LinkedList<CacheEntry> Recent = new();

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff",
        ".ico", ".jxr", ".wdp", ".webp", ".heic", ".heif", ".avif"
    };

    private sealed record CacheEntry((string Path, int Size) Key, ImageSource Image);

    public static bool TryGetCached(string path, int size, out ImageSource? image)
    {
        lock (CacheLock)
        {
            if (Index.TryGetValue((path, size), out var node))
            {
                Recent.Remove(node);
                Recent.AddFirst(node);
                image = node.Value.Image;
                return true;
            }
        }
        image = null;
        return false;
    }

    public static async Task<ImageSource?> LoadAsync(string path, int size, CancellationToken token)
    {
        if (TryGetCached(path, size, out var cached)) return cached;

        await DecodeSlots.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var image = await Task.Run(() => Decode(path, size), token);
            if (image is not null) Store((path, size), image);
            return image;
        }
        finally { DecodeSlots.Release(); }
    }

    private static void Store((string Path, int Size) key, ImageSource image)
    {
        lock (CacheLock)
        {
            if (Index.TryGetValue(key, out var existing)) Recent.Remove(existing);
            Index[key] = Recent.AddFirst(new CacheEntry(key, image));
            while (Recent.Count > MaximumCachedPreviews)
            {
                var oldest = Recent.Last!;
                Recent.RemoveLast();
                Index.Remove(oldest.Value.Key);
            }
        }
    }

    private static ImageSource? Decode(string path, int size)
    {
        try
        {
            if (ImageExtensions.Contains(Path.GetExtension(path)) && TryDecodeImage(path, size) is { } image) return image;
            return ShellIcon(path);
        }
        catch (Exception ex)
        {
            PreviewFailures.Warn($"No preview for {path}", ex);
            return null;
        }
    }

    private static BitmapSource? TryDecodeImage(string path, int size)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                PreviewFailures.Warn($"No preview for {path}: the file no longer exists");
                return null;
            }
            if (info.Length > MaximumImageFileBytes) return null; // deliberate: too large to decode for a thumbnail; falls back to the icon

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

            // Read the dimensions first so the longer side is the one scaled; this keeps tall or wide images small.
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None).Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            stream.Position = 0;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width >= height && width > size) bitmap.DecodePixelWidth = size;
            else if (height > width && height > size) bitmap.DecodePixelHeight = size;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            // Expected for formats without an installed Windows codec (for example HEIC); the file icon is shown instead.
            PreviewFailures.Warn($"Could not decode image {path}; showing its icon", ex);
            return null;
        }
    }

    private static ImageSource? ShellIcon(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex)
        {
            PreviewFailures.Warn($"Could not read the icon of {path}", ex);
            return null;
        }
    }
}
