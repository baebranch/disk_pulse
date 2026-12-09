using DiskPulse.Core;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DiskPulse.App;

public sealed class DuplicateProgressChangedEventArgs(
    string status, string progressLabel, bool isVisible, bool isIndeterminate, double value) : EventArgs
{
    public string Status { get; } = status;
    public string ProgressLabel { get; } = progressLabel;
    public bool IsVisible { get; } = isVisible;
    public bool IsIndeterminate { get; } = isIndeterminate;
    public double Value { get; } = value;
}

public sealed class DuplicateCompletedEventArgs(int groups, long reclaimableBytes, string? saveFailure) : EventArgs
{
    public int Groups { get; } = groups;
    public long ReclaimableBytes { get; } = reclaimableBytes;
    public string? SaveFailure { get; } = saveFailure;
}

public partial class DuplicateView : UserControl
{
    private readonly ObservableCollection<LocationItem> _locations = [];
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _stopwatch = new();
    private List<DuplicateGroupRow> _items = [];
    private DuplicateScanResult? _result;
    private CancellationTokenSource? _cancellation;
    private DuplicateProgress? _progress;
    private long _usedBytesEstimate;
    private int _detailsVersion;
    private bool _loading = true;
    private bool _savedLoadStarted;

    public event EventHandler<DuplicateProgressChangedEventArgs>? ProgressChanged;
    public event EventHandler<DuplicateCompletedEventArgs>? Completed;

    public DuplicateView()
    {
        InitializeComponent();
        LocationList.ItemsSource = _locations;
        // Filters the shared view rather than the collection, so hidden locations keep their checked state.
        System.Windows.Data.CollectionViewSource.GetDefaultView(_locations).Filter = item =>
            item is LocationItem location && MatchesLocationFilter(location);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => ReportProgress();

        var settings = DuplicateSettingsStore.Load();
        LoadLocations(settings);
        SelectByTag(MinSizeCombo, settings.MinimumBytes.ToString(), fallbackIndex: 2);
        SelectByTag(SortCombo, settings.SortMode, fallbackIndex: 0);
        HiddenCheck.IsChecked = settings.IncludeHidden;
        VerifyCheck.IsChecked = settings.VerifyContents;
        UpdateModeHelp();
        _loading = false;

        UpdateEmptyState();
        UpdateButtons();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    /// <summary>Stops a running scan. Called when the window closes.</summary>
    public void CancelOperation() => _cancellation?.Cancel();

    // ------------------------------------------------------------------ locations and options

    private static void SelectByTag(ComboBox box, string tag, int fallbackIndex)
    {
        var match = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == tag);
        box.SelectedItem = match ?? box.Items[fallbackIndex];
    }

    private void LoadLocations(DuplicateSettings settings)
    {
        var selected = new HashSet<string>(settings.SelectedPaths ?? [], StringComparer.OrdinalIgnoreCase);
        RebuildLocations(selected, settings.Folders ?? []);
    }

    private void RebuildLocations(HashSet<string> selected, IEnumerable<string> folders)
    {
        foreach (var location in _locations) location.PropertyChanged -= Location_PropertyChanged;
        _locations.Clear();

        try
        {
            foreach (var drive in DiskScanner.DiscoverDrives().Where(d => d.IsReady))
                AddLocation(new LocationItem(drive.Name.TrimEnd('\\'), drive.RootPath,
                    $"{drive.Format} · {RadialChart.ByteText(drive.FreeBytes)} free of {RadialChart.ByteText(drive.TotalBytes)}",
                    isFolder: false) { IsSelected = selected.Contains(drive.RootPath) });
        }
        catch (Exception ex)
        {
            // A failing drive query must not prevent folders from being used.
            AppLog.Error("Duplicates", "Could not list drives; only added folders are available", ex);
        }

        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(folder)) AddLocation(CreateFolderItem(folder, selected.Contains(folder)));
            else AppLog.Warn("Duplicates", $"Saved folder '{folder}' no longer exists; removing it from the location list.");
        }
    }

    private static LocationItem CreateFolderItem(string folder, bool selected)
    {
        var name = new DirectoryInfo(folder).Name;
        return new LocationItem($"Folder · {(name.Length == 0 ? folder : name)}", folder, folder, isFolder: true) { IsSelected = selected };
    }

    private void AddLocation(LocationItem location)
    {
        location.PropertyChanged += Location_PropertyChanged;
        _locations.Add(location);
    }

    private void Location_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocationItem.IsSelected)) SaveSettings();
    }

    private bool MatchesLocationFilter(LocationItem location)
    {
        var filter = LocationFilterBox?.Text.Trim();
        return string.IsNullOrEmpty(filter) ||
               location.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               location.Path.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void LocationFilter_Changed(object sender, TextChangedEventArgs e) =>
        System.Windows.Data.CollectionViewSource.GetDefaultView(_locations).Refresh();

    private void RefreshLocations_Click(object sender, RoutedEventArgs e)
    {
        var selected = _locations.Where(l => l.IsSelected).Select(l => l.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = _locations.Where(l => l.IsFolder).Select(l => l.Path).ToList();
        _loading = true;
        try { RebuildLocations(selected, folders); }
        finally { _loading = false; }
        SaveSettings();
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose folders to search for duplicates", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        // Clear any filter so the folders just added are visible.
        LocationFilterBox.Clear();

        foreach (var chosen in dialog.FolderNames)
        {
            string full;
            try { full = Path.GetFullPath(chosen); }
            catch (Exception ex)
            {
                AppLog.Warn("Duplicates", $"Could not add folder '{chosen}'", ex);
                continue;
            }

            var existing = _locations.FirstOrDefault(l => string.Equals(l.Path.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (existing is not null) existing.IsSelected = true;
            else AddLocation(CreateFolderItem(full, selected: true));
        }
        SaveSettings();
    }

    private void RemoveLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LocationItem { IsFolder: true } location) return;
        location.PropertyChanged -= Location_PropertyChanged;
        _locations.Remove(location);
        SaveSettings();
    }

    private void LocationList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // A row has one meaning: include or exclude that location. Clicking the empty part of a row toggles it.
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<CheckBox>(source) is not null || FindAncestor<Button>(source) is not null) return;
        if (FindAncestor<ListBoxItem>(source)?.DataContext is not LocationItem location) return;
        location.IsSelected = !location.IsSelected;
        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match) return match;
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        UpdateModeHelp();
        SaveSettings();
    }

    private void UpdateModeHelp() => ModeHelpText.Text = VerifyCheck.IsChecked == true
        ? "Files of the same size are read and compared by SHA-256, so only identical files are reported, whatever their name or " +
          "extension. Most files are ruled out after reading 128 KB; true duplicates are read completely. Cloud-only files are " +
          "skipped. Files are never changed or deleted."
        : "Files match when they have the same size and extension. Files are not read, so this is fast but not proof. " +
          "A higher minimum size gives fewer false matches. Files are never changed or deleted.";

    private long SelectedMinimumBytes() =>
        MinSizeCombo.SelectedItem is ComboBoxItem { Tag: string tag } && long.TryParse(tag, out var bytes) ? Math.Max(1, bytes) : 64 * 1024;

    private string SelectedSortMode() =>
        SortCombo.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "Reclaimable";

    private void SaveSettings()
    {
        if (_loading) return;
        DuplicateSettingsStore.Save(new DuplicateSettings(
            Folders: _locations.Where(l => l.IsFolder).Select(l => l.Path).ToArray(),
            SelectedPaths: _locations.Where(l => l.IsSelected).Select(l => l.Path).ToArray(),
            MinimumBytes: SelectedMinimumBytes(),
            IncludeHidden: HiddenCheck.IsChecked == true,
            VerifyContents: VerifyCheck.IsChecked == true,
            SortMode: SelectedSortMode()));
    }

    // ------------------------------------------------------------------ scanning

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartScanAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cancellation?.Cancel();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        StartButton.IsEnabled = _cancellation is null;
        CancelButton.IsEnabled = _cancellation is { IsCancellationRequested: false };
    }

    private async Task StartScanAsync()
    {
        var roots = _locations.Where(l => l.IsSelected).Select(l => l.Path).ToArray();
        AppLog.Info("Duplicates", $"Start scan clicked: selected [{string.Join(", ", roots)}]");
        if (_cancellation is not null)
        {
            AppLog.Warn("Duplicates", "Start scan ignored: a duplicate scan is still running.");
            return;
        }
        if (roots.Length == 0)
        {
            AppLog.Info("Duplicates", "Start scan refused: no location selected.");
            Raise("Select at least one drive or folder, then click Start scan.", string.Empty, false, false, 0);
            return;
        }

        var options = new DuplicateOptions(SelectedMinimumBytes(), HiddenCheck.IsChecked == true, VerifyCheck.IsChecked == true);
        var cancellation = _cancellation = new CancellationTokenSource();
        var progress = _progress = new DuplicateProgress();
        _usedBytesEstimate = EstimateUsedBytes(roots);
        _stopwatch.Restart();
        _timer.Start();
        UpdateButtons();
        SummaryText.Text = "Scanning…";
        ReportProgress();

        try
        {
            var result = await DuplicateFinder.FindAsync(roots, options, progress, cancellation.Token);

            // Saving is part of completing a scan; a failure is reported but never discards the results on screen.
            string? saveFailure = null;
            try { await Task.Run(() => DuplicateResultStore.Save(result)); }
            catch (Exception ex) { saveFailure = ex.Message; } // DuplicateResultStore has logged the full exception.

            await ShowResultAsync(result);
            var message = $"Scan complete · {result.Groups.Count:N0} {(options.VerifyContents ? "identical groups" : "groups")} · " +
                          $"{RadialChart.ByteText(result.ReclaimableBytes)} reclaimable" +
                          (result.UnverifiedFiles > 0 ? $" · {result.UnverifiedFiles:N0} files could not be verified (see log)" : string.Empty);
            if (saveFailure is not null)
                message += $" · results could not be saved ({saveFailure}); see {ScanCacheStore.LogPath}";
            Raise(message, string.Empty, false, false, 0);
            Completed?.Invoke(this, new DuplicateCompletedEventArgs(result.Groups.Count, result.ReclaimableBytes, saveFailure));
        }
        catch (OperationCanceledException)
        {
            // DuplicateFinder logs the cancellation itself.
            RestoreSummary();
            Raise("Scan cancelled. Previous results were kept.", string.Empty, false, false, 0);
        }
        catch (Exception ex)
        {
            AppLog.Error("Duplicates", "Duplicate scan failed; previous results kept", ex);
            RestoreSummary();
            Raise($"Scan failed: {ex.Message} (details in the log: Help → Open log)", string.Empty, false, false, 0);
        }
        finally
        {
            _timer.Stop();
            _stopwatch.Stop();
            cancellation.Dispose();
            _cancellation = null;
            _progress = null;
            UpdateButtons();
        }
    }

    private void RestoreSummary()
    {
        if (_result is null) SummaryText.Text = "Duplicate groups";
        else ApplyFilter();
    }

    private static long EstimateUsedBytes(IEnumerable<string> roots)
    {
        // A percentage is only meaningful when every location is a whole drive, whose used space is known.
        long used = 0;
        foreach (var root in roots)
        {
            try
            {
                var full = Path.GetFullPath(root);
                if (!string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase)) return 0;
                var drive = new DriveInfo(full);
                if (!drive.IsReady) return 0;
                used += drive.TotalSize - drive.TotalFreeSpace;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Duplicates", $"Could not read the used space of {root}; progress will be shown without a percentage", ex);
                return 0;
            }
        }
        return used;
    }

    private void ReportProgress()
    {
        if (_progress is not { } progress) return;
        if (progress.Verifying)
        {
            // The byte total shrinks as files are ruled out, so the percentage tracks the work actually left.
            var read = Interlocked.Read(ref progress.VerifyBytesRead);
            var total = Math.Max(read, Interlocked.Read(ref progress.VerifyBytesTotal));
            var done = Interlocked.Read(ref progress.VerifyFilesDone);
            var count = Interlocked.Read(ref progress.VerifyFilesTotal);
            var verifyPercent = total > 0 ? Math.Clamp(read * 100d / total, 0, 99) : 0;
            var verifyStatus = $"Verifying contents · {done:N0} of {count:N0} files checked · " +
                               $"{RadialChart.ByteText(read)} of {RadialChart.ByteText(total)} read";
            if (progress.CurrentFile is { Length: > 0 } current) verifyStatus += $" · {current}";
            Raise(verifyStatus, $"Elapsed {FormatElapsed(_stopwatch.Elapsed)} · {verifyPercent:N0}%", true, false, verifyPercent);
            return;
        }

        var files = Interlocked.Read(ref progress.FilesVisited);
        var bytes = Interlocked.Read(ref progress.BytesVisited);
        double? percent = _usedBytesEstimate > 0 ? Math.Clamp(bytes * 100d / _usedBytesEstimate, 0, 99) : null;

        var status = $"Scanning · {files:N0} files · {RadialChart.ByteText(bytes)}";
        if (progress.CurrentDirectory is { Length: > 0 } directory) status += $" · {directory}";
        var label = $"Elapsed {FormatElapsed(_stopwatch.Elapsed)}" + (percent is { } value ? $" · {value:N0}%" : string.Empty);
        Raise(status, label, true, percent is null, percent ?? 0);
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    private void Raise(string status, string label, bool visible, bool indeterminate, double value) =>
        ProgressChanged?.Invoke(this, new DuplicateProgressChangedEventArgs(status, label, visible, indeterminate, value));

    // ------------------------------------------------------------------ saved results

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Saved results are read the first time the view is shown, so they never slow down startup.
        if (!IsVisible || _savedLoadStarted) return;
        _savedLoadStarted = true;

        Raise("Loading saved duplicate results…", string.Empty, false, false, 0);
        var loaded = await Task.Run(DuplicateResultStore.Load);
        if (_cancellation is not null || _result is not null)
        {
            AppLog.Info("Duplicates", "Saved duplicate results loaded after a new scan started; keeping the new scan's results.");
            return;
        }

        if (loaded is null)
        {
            Raise("No saved duplicate results yet.", string.Empty, false, false, 0);
            return;
        }

        await ShowResultAsync(loaded.Result);
        Raise($"Loaded saved results from {loaded.Result.ScannedAt:g}." +
              (loaded.FromPrevious ? " The newest saved file was unreadable, so an earlier one is shown." : string.Empty),
            string.Empty, false, false, 0);
    }

    // ------------------------------------------------------------------ results

    private async Task ShowResultAsync(DuplicateScanResult result)
    {
        var items = await Task.Run(() => result.Groups.Select(group => new DuplicateGroupRow(group)).ToList());
        _result = result;
        _items = items;
        MetaText.Text = $"Scanned {result.ScannedAt:g} · {string.Join(", ", result.Roots)} · files {RadialChart.ByteText(result.Options.MinimumBytes)}+ · " +
                        (result.Options.VerifyContents ? "contents verified" : "size + extension, not verified") +
                        (result.UnverifiedFiles > 0 ? $" · {result.UnverifiedFiles:N0} files could not be verified (see log)" : string.Empty) +
                        (result.HardLinkFiles > 0 ? $" · {result.HardLinkFiles:N0} hard links ignored" : string.Empty);
        MetaText.ToolTip = MetaText.Text;
        ApplyFilter();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) ApplyFilter();
        SaveSettings();
    }

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyFilter();
        SaveSettings();
    }

    private void ApplyFilter()
    {
        if (_loading) return;
        var previous = (GroupList.SelectedItem as DuplicateGroupRow)?.Group;

        IEnumerable<DuplicateGroupRow> query = _items;
        var text = FilterBox.Text.Trim();
        if (text.Length > 0)
            query = query.Where(item => item.Group.Files.Any(file => file.FullPath.Contains(text, StringComparison.OrdinalIgnoreCase)));
        query = SelectedSortMode() switch
        {
            "Size" => query.OrderByDescending(item => item.Group.SizeBytes),
            "Copies" => query.OrderByDescending(item => item.Group.Files.Length),
            "Name" => query.OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase),
            _ => query // already ordered by reclaimable space
        };

        var visible = query.ToList();
        GroupList.ItemsSource = visible;
        var keep = previous is null ? null : visible.FirstOrDefault(item => ReferenceEquals(item.Group, previous));
        GroupList.SelectedItem = keep ?? visible.FirstOrDefault();
        if (GroupList.SelectedItem is not null) GroupList.ScrollIntoView(GroupList.SelectedItem);

        if (_result is not null)
        {
            var files = visible.Sum(item => (long)item.Group.Files.Length);
            var reclaimable = visible.Sum(item => item.Group.ReclaimableBytes);
            SummaryText.Text = $"{visible.Count:N0} groups · {files:N0} files · {RadialChart.ByteText(reclaimable)} reclaimable";
        }
        UpdateEmptyState(visible.Count);
    }

    private void UpdateEmptyState(int visibleCount = 0)
    {
        if (_result is null)
        {
            GroupsEmptyText.Text = "Choose drives or folders, then click Start scan.\n\nWithout verification, files match on exact size and extension. " +
                                   "Turn on Verify contents to read candidates and report only byte-for-byte identical files.";
            GroupsEmptyText.Visibility = Visibility.Visible;
        }
        else if (_items.Count == 0)
        {
            GroupsEmptyText.Text = _result.Options.VerifyContents
                ? "No identical files were found."
                : "No files with the same size and extension were found.";
            GroupsEmptyText.Visibility = Visibility.Visible;
        }
        else if (visibleCount == 0)
        {
            GroupsEmptyText.Text = "No groups match the current filters.";
            GroupsEmptyText.Visibility = Visibility.Visible;
        }
        else GroupsEmptyText.Visibility = Visibility.Collapsed;
    }

    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var version = ++_detailsVersion;
        if (GroupList.SelectedItem is not DuplicateGroupRow item)
        {
            FilesList.ItemsSource = null;
            DetailsTitle.Text = "Files";
            DetailsSubtitle.Text = "Compare the files in a group side by side";
            FilesEmptyText.Visibility = Visibility.Visible;
            return;
        }

        var rows = item.Group.Files.Select(file => new FileItem(file, item.Group.SizeBytes)).ToList();
        FilesList.ItemsSource = rows;
        FilesEmptyText.Visibility = Visibility.Collapsed;
        DetailsTitle.Text = item.Title;
        DetailsSubtitle.Text = $"{item.Summary} · {item.Reclaimable} · {item.ExtensionLabel} · {item.MatchLabel}";
        _ = CheckFilesAsync(rows, item.Group.SizeBytes, version);
    }

    /// <summary>Flags files that were removed or changed since the scan, without blocking the UI.</summary>
    private async Task CheckFilesAsync(List<FileItem> rows, long expectedSize, int version)
    {
        await Task.Run(() =>
        {
            foreach (var row in rows)
            {
                if (version != _detailsVersion) return;
                string? status = null;
                try
                {
                    var info = new FileInfo(row.FullPath);
                    if (!info.Exists) status = "Not found: removed or moved since the scan";
                    else if (info.Length != expectedSize) status = "Changed since the scan";
                }
                catch (Exception ex)
                {
                    status = $"Could not check this file: {ex.Message}";
                    AppLog.Warn("Duplicates", $"Could not check {row.FullPath}", ex);
                }
                if (status is not null) Dispatcher.BeginInvoke(() => row.Status = status);
            }
        });
    }

    // ------------------------------------------------------------------ file actions

    private void FilesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is FileItem file) ShowInFolder(file.FullPath);
    }

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileItem file) ShowInFolder(file.FullPath);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FileItem file) return;
        try { Clipboard.SetText(file.FullPath); }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            AppLog.Warn("Duplicates", "Could not copy a path to the clipboard", ex);
            MessageBox.Show(Window.GetWindow(this), "The clipboard is busy. Try again.", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }
            var folder = Path.GetDirectoryName(path);
            if (folder is not null && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            else
                MessageBox.Show(Window.GetWindow(this), "This file and its folder no longer exist.", "DiskPulse",
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppLog.Error("Duplicates", $"Could not open File Explorer for {path}", ex);
            MessageBox.Show(Window.GetWindow(this), $"Could not open File Explorer: {ex.Message}", "DiskPulse",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ view models

    private sealed class LocationItem(string label, string path, string details, bool isFolder) : INotifyPropertyChanged
    {
        private bool _isSelected;
        public string Label => label;
        public string Path => path;
        public string Details => details;
        public bool IsFolder => isFolder;
        public Visibility RemoveVisibility => isFolder ? Visibility.Visible : Visibility.Collapsed;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class DuplicateGroupRow(DuplicateGroup group)
    {
        public DuplicateGroup Group => group;
        public string Title => group.Files[0].Name;
        public string PreviewPath => group.Files[0].FullPath;
        public string Summary => $"{group.Files.Length:N0} files · {RadialChart.ByteText(group.SizeBytes)} each";
        public string Reclaimable => $"{RadialChart.ByteText(group.ReclaimableBytes)} reclaimable";
        public string ExtensionLabel => group.Extension switch
        {
            null => "mixed types",
            "" => "no extension",
            var extension => extension
        };
        public bool IsVerified => group.ContentVerified;
        public string MatchLabel => group.ContentVerified ? "Identical" : "Size + type match";
        public string MatchToolTip => group.ContentVerified
            ? "Contents were read and are byte-for-byte identical (equal SHA-256)."
            : "Same size and extension; contents were not compared. Scan with Verify contents to confirm.";
    }

    private sealed class FileItem(DuplicateFile file, long sizeBytes) : INotifyPropertyChanged
    {
        private string _status = string.Empty;
        public string FullPath => file.FullPath;
        public string Name => file.Name;
        public string Folder => Path.GetDirectoryName(file.FullPath) ?? string.Empty;
        public string Details => $"{RadialChart.ByteText(sizeBytes)} ({sizeBytes:N0} bytes) · modified " +
                                 $"{new DateTime(file.ModifiedTicksUtc, DateTimeKind.Utc).ToLocalTime():g}";
        public string Status
        {
            get => _status;
            set
            {
                if (_status == value) return;
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
