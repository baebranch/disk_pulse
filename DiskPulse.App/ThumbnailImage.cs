using System.Windows;
using System.Windows.Controls;

namespace DiskPulse.App;

/// <summary>
/// An image that shows a preview of <see cref="FilePath"/> only while it is on screen. It requests the preview when
/// loaded or re-bound and drops it (and cancels any pending decode) when it leaves the visual tree, which is what
/// keeps memory flat in a virtualized list of thousands of files.
/// </summary>
public sealed class ThumbnailImage : Image
{
    public static readonly DependencyProperty FilePathProperty = DependencyProperty.Register(
        nameof(FilePath), typeof(string), typeof(ThumbnailImage),
        new PropertyMetadata(null, (d, _) => ((ThumbnailImage)d).Refresh()));

    public static readonly DependencyProperty DecodeSizeProperty = DependencyProperty.Register(
        nameof(DecodeSize), typeof(int), typeof(ThumbnailImage),
        new PropertyMetadata(192, (d, _) => ((ThumbnailImage)d).Refresh()));

    private CancellationTokenSource? _pending;

    public ThumbnailImage()
    {
        Stretch = System.Windows.Media.Stretch.Uniform;
        StretchDirection = StretchDirection.DownOnly;
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => { CancelPending(); Source = null; };
    }

    public string? FilePath
    {
        get => (string?)GetValue(FilePathProperty);
        set => SetValue(FilePathProperty, value);
    }

    public int DecodeSize
    {
        get => (int)GetValue(DecodeSizeProperty);
        set => SetValue(DecodeSizeProperty, value);
    }

    private void CancelPending()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = null;
    }

    private void Refresh()
    {
        CancelPending();
        var path = FilePath;
        var size = DecodeSize;
        if (!IsLoaded || string.IsNullOrEmpty(path))
        {
            Source = null;
            return;
        }

        if (ThumbnailService.TryGetCached(path, size, out var cached))
        {
            Source = cached;
            return;
        }

        Source = null;
        var cancellation = _pending = new CancellationTokenSource();
        _ = LoadAsync(path, size, cancellation);
    }

    private async Task LoadAsync(string path, int size, CancellationTokenSource cancellation)
    {
        try
        {
            var image = await ThumbnailService.LoadAsync(path, size, cancellation.Token);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(_pending, cancellation)) Source = image;
        }
        catch (OperationCanceledException) { /* the row scrolled away or was re-bound */ }
    }
}
