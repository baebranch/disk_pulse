using DiskPulse.Core;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace DiskPulse.App;

public partial class MainWindow : Window
{
    private readonly DiskScanner _scanner = new();
    private readonly List<DriveItem> _drives = [];
    private readonly DispatcherTimer _liveTimer;
    private readonly System.Diagnostics.Stopwatch _scanStopwatch = new();
    private readonly Dictionary<string, SavedScanRoot> _savedRoots = new(StringComparer.OrdinalIgnoreCase);
    private string[] _lastSavedSelection = [];
    private CancellationTokenSource? _scanCancellation;
    private LiveScan? _liveScan;
    private ScanNode? _displayRoot;
    private ScanNode? _current;
    private DateTimeOffset? _displayScanTime;
    private int _displayRootCount;
    private bool _restoringSavedState;
    private HwndSource? _windowSource;
    private readonly ElevatedScanRequest? _elevatedScanRequest;
    private bool _isDarkTheme;

    public MainWindow()
    {
        _elevatedScanRequest = Elevation.ReadElevatedRequest(Environment.GetCommandLineArgs().Skip(1).ToArray());
        InitializeComponent();
        _drives = DiskScanner.DiscoverDrives().Where(d => d.IsReady).Select((d, i) => new DriveItem(d, i == 0)).ToList();
        foreach (var drive in _drives) ObserveDrive(drive);
        DriveList.ItemsSource = _drives;
        SpaceChart.SyncRoot = _scanner.SyncRoot;
        SourceInitialized += OnSourceInitialized;
        SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        Closed += OnWindowClosed;
        Loaded += MainWindow_Loaded;
        Dispatcher.BeginInvoke(RestorePanelSizes, DispatcherPriority.Loaded);
        ApplyTheme();
        UpdateElevationButton();

        // Repaints the chart and the current directory list on a fixed cadence while a scan is
        // running, so the UI stays responsive instead of redrawing on every filesystem entry.
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _liveTimer.Tick += (_, _) => RenderLiveState();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        UpdateNativeTitleBar();
        _windowSource = PresentationSource.FromVisual(this) as HwndSource;
        _windowSource?.AddHook(WindowMessageHook);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        SavePanelSizes();
        SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        _windowSource?.RemoveHook(WindowMessageHook);
        _windowSource = null;
    }

    private void RestorePanelSizes()
    {
        var settings = UiSettingsStore.Load();
        ScanLocationsColumn.Width = new GridLength(Math.Clamp(settings.ScanLocationsWidth,
            ScanLocationsColumn.MinWidth, ScanLocationsColumn.MaxWidth));

        var maximumDirectoryHeight = Math.Max(DirectoryPanelRow.MinHeight,
            WorkspaceGrid.ActualHeight - ChartRow.MinHeight - PanelSplitterRow.ActualHeight);
        DirectoryPanelRow.Height = new GridLength(Math.Clamp(settings.DirectoryPanelHeight,
            DirectoryPanelRow.MinHeight, maximumDirectoryHeight));
    }

    private void PanelSplitter_DragCompleted(
        object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => SavePanelSizes();

    private void SavePanelSizes() => UiSettingsStore.Save(new UiSettings(
        1, ScanLocationsColumn.ActualWidth, DirectoryPanelRow.ActualHeight));

    private static readonly IntPtr Zero = IntPtr.Zero;
    private const int WmMouseHWheel = 0x020E;

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmMouseHWheel || !ResultsList.IsMouseOver) return Zero;
        var scrollViewer = FindDescendant<ScrollViewer>(ResultsList);
        if (scrollViewer is null || scrollViewer.ScrollableWidth <= 0) return Zero;

        var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
        ScrollResultsHorizontally(scrollViewer, delta / 120d * 24);
        handled = true;
        return Zero;
    }

    private async void ScanSelected_Click(object sender, RoutedEventArgs e)
    {
        var roots = _drives.Where(d => d.IsSelected).Select(d => d.RootPath).ToArray();
        if (roots.Length == 0) { StatusText.Text = "Select at least one ready drive."; return; }
        if (!Elevation.IsElevated() && RequestElevatedRestart(roots)) return;

        await StartScanAsync(roots);
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        var roots = _drives.Where(d => d.IsSelected).Select(d => d.RootPath).ToArray();
        if (roots.Length == 0) { StatusText.Text = "Select at least one location before restarting as administrator."; return; }
        RequestElevatedRestart(roots);
    }

    private bool RequestElevatedRestart(IReadOnlyList<string> paths)
    {
        if (Elevation.IsElevated()) return false;

        var answer = MessageBox.Show(
            "Administrator access lets DiskPulse inspect data Windows normally protects. " +
            "Without it, DiskPulse can still scan, but some protected files and directories may not be discovered. " +
            "Restart now as administrator? Your checked locations and hidden/system-file setting will be preserved.",
            "Administrator access recommended",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes)
        {
            StatusText.Text = "Administrator restart was not requested. No scan was started.";
            return false;
        }

        if (Elevation.TryRestartElevated(new ElevatedScanRequest(paths.ToArray(), HiddenCheck.IsChecked == true), out var cancelled, out var error))
        {
            _scanCancellation?.Cancel();
            Application.Current.Shutdown();
            return true;
        }

        StatusText.Text = cancelled
            ? "Administrator access was cancelled. DiskPulse is still running normally."
            : $"Could not restart as administrator: {error ?? "unknown error"}";
        return false;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadSavedScansAsync();

        if (_elevatedScanRequest is not { } request) return;
        HiddenCheck.IsChecked = request.IncludeHidden;
        RestoreSelectedLocations(request.Paths);
        StatusText.Text = "Administrator mode enabled. Starting protected scan…";
        _ = Dispatcher.BeginInvoke(async () => await StartScanAsync(request.Paths), DispatcherPriority.ContextIdle);
    }

    private async Task LoadSavedScansAsync()
    {
        var savedState = await Task.Run(ScanCacheStore.Load);
        _savedRoots.Clear();
        foreach (var savedRoot in savedState.Roots)
            _savedRoots[Path.GetFullPath(savedRoot.RootPath)] = savedRoot;
        _lastSavedSelection = savedState.LastSelectedPaths;

        if (_savedRoots.Count == 0) return;
        _restoringSavedState = true;
        try
        {
            var selectedPaths = _lastSavedSelection
                .Select(Path.GetFullPath)
                .Where(_savedRoots.ContainsKey)
                .ToArray();
            if (selectedPaths.Length > 0)
            {
                foreach (var drive in _drives) drive.IsSelected = false;
                foreach (var path in selectedPaths)
                {
                    var drive = _drives.FirstOrDefault(item => string.Equals(item.RootPath, path, StringComparison.OrdinalIgnoreCase));
                    if (drive is null && Directory.Exists(path)) drive = GetOrAddSessionFolder(path);
                    if (drive is not null) drive.IsSelected = true;
                }
            }
        }
        finally
        {
            _restoringSavedState = false;
        }

        ApplyDriveFilter();
        ShowSelectedSavedScan();
    }

    private void RestoreSelectedLocations(IReadOnlyList<string> paths)
    {
        _restoringSavedState = true;
        try
        {
            foreach (var location in _drives) location.IsSelected = false;
            foreach (var path in paths)
            {
                var fullPath = Path.GetFullPath(path);
                var location = _drives.FirstOrDefault(d => string.Equals(d.RootPath, fullPath, StringComparison.OrdinalIgnoreCase))
                    ?? GetOrAddSessionFolder(fullPath);
                location.IsSelected = true;
            }
        }
        finally
        {
            _restoringSavedState = false;
        }
        ApplyDriveFilter();
    }

    private void UpdateElevationButton()
    {
        if (Elevation.IsElevated())
        {
            ElevateButton.Content = "Administrator mode";
            ElevateButton.IsEnabled = false;
            ElevateButton.ToolTip = "DiskPulse is running with administrator access for protected folders.";
            return;
        }

        ElevateButton.Content = "Run as administrator";
        ElevateButton.IsEnabled = true;
        ElevateButton.ToolTip = "Restart with administrator access for protected folders";
    }

    private async void RefreshCurrent_Click(object sender, RoutedEventArgs e)
    {
        var target = _current;
        if (target is null || string.IsNullOrEmpty(target.FullPath))
        {
            StatusText.Text = "Navigate to a specific directory before refreshing.";
            return;
        }

        ScanNode? parent;
        lock (_scanner.SyncRoot) parent = target.Parent;
        if (parent is null) await StartScanAsync([target.FullPath]);
        else await RefreshSubtreeAsync(target);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        var node = _current;
        if (node is null) return;
        ScanNode? parent;
        lock (_scanner.SyncRoot) parent = node.Parent;
        if (parent is not null) NavigateTo(parent);
    }

    private void ScanRoot_Click(object sender, RoutedEventArgs e)
    {
        if (_displayRoot is { } root) NavigateTo(root);
    }

    private void SpaceChart_NodeInvoked(object? sender, ScanNodeEventArgs e) => NavigateTo(e.Node);

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder to analyze", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;

        var location = AddSessionFolder(dialog.FolderName);
        await StartScanAsync([location.RootPath]);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _scanCancellation?.Cancel();

    private async Task StartScanAsync(IReadOnlyList<string> paths)
    {
        _scanCancellation?.Cancel();
        var cts = _scanCancellation = new CancellationTokenSource();
        var options = new ScanOptions(HiddenCheck.IsChecked == true);

        LiveScan live;
        try { live = _scanner.StartScan(paths, options, cts.Token); }
        catch (Exception ex) { StatusText.Text = $"Could not start scan: {ex.Message}"; return; }

        _liveScan = live;
        _displayRoot = live.Root;
        _displayScanTime = null;
        _displayRootCount = GetRoots(live.Root).Count;
        BeginScanProgress();
        NavigateTo(live.Root);
        StatusText.Text = $"Scanning {(paths.Count == 1 ? paths[0] : $"{paths.Count} locations")}…" +
            (live.Summary.BackupPrivilegeEnabled ? " Backup-mode access enabled." : string.Empty);
        _liveTimer.Start();

        try { await live.Completion; }
        catch (OperationCanceledException) { /* surfaced via status text below */ }
        finally
        {
            if (ReferenceEquals(_liveScan, live))
            {
                _liveTimer.Stop();
                RenderLiveState();
                CompleteScanProgress(live.Completion.Status == TaskStatus.RanToCompletion);
                if (ReferenceEquals(_scanCancellation, cts)) _scanCancellation = null;
            }
            cts.Dispose();
        }

        // A newer scan may already own the UI; an older completion must not overwrite it.
        if (!ReferenceEquals(_liveScan, live)) return;
        if (live.Completion.IsCanceled) StatusText.Text = "Scan cancelled. Partial results were kept.";
        else if (live.Completion.IsFaulted) StatusText.Text = $"Scan finished with errors: {live.Completion.Exception?.InnerException?.Message}";
        else
        {
            await SaveCompletedScanAsync(live.Root, options, live.Summary);
            lock (_scanner.SyncRoot)
                StatusText.Text = $"Scan complete — {live.Summary.FilesVisited:N0} files, {live.Summary.InaccessibleEntries:N0} inaccessible entries.";
        }
    }

    private async Task RefreshSubtreeAsync(ScanNode target)
    {
        var displayRoot = _displayRoot;
        if (displayRoot is null) return;

        _scanCancellation?.Cancel();
        var cts = _scanCancellation = new CancellationTokenSource();
        var options = new ScanOptions(HiddenCheck.IsChecked == true);

        LiveScan live;
        try { live = _scanner.StartScan([target.FullPath], options, cts.Token); }
        catch (Exception ex)
        {
            if (ReferenceEquals(_scanCancellation, cts)) _scanCancellation = null;
            cts.Dispose();
            StatusText.Text = $"Could not refresh directory: {ex.Message}";
            return;
        }

        _liveScan = live;
        BeginScanProgress();
        StatusText.Text = $"Refreshing {target.FullPath}…" +
            (live.Summary.BackupPrivilegeEnabled ? " Backup-mode access enabled." : string.Empty);
        _liveTimer.Start();

        try { await live.Completion; }
        catch (OperationCanceledException) { /* surfaced via status text below */ }
        finally
        {
            if (ReferenceEquals(_liveScan, live))
            {
                _liveTimer.Stop();
                RenderLiveState();
                CompleteScanProgress(live.Completion.Status == TaskStatus.RanToCompletion);
                if (ReferenceEquals(_scanCancellation, cts)) _scanCancellation = null;
            }
            cts.Dispose();
        }

        // Keep the existing connected tree unless this refresh completed successfully and still
        // owns the UI. A cancelled or superseded refresh must not replace good cached results.
        if (!ReferenceEquals(_liveScan, live)) return;
        if (live.Completion.IsCanceled)
        {
            StatusText.Text = "Directory refresh cancelled. Existing results were kept.";
            return;
        }
        if (live.Completion.IsFaulted)
        {
            StatusText.Text = $"Directory refresh failed; existing results were kept: {live.Completion.Exception?.InnerException?.Message}";
            return;
        }

        string? currentPath = null;
        lock (_scanner.SyncRoot)
        {
            if (IsDescendantOrSelf(_current, target)) currentPath = _current?.FullPath;
        }

        if (!_scanner.ReplaceSubtree(target, live.Root))
        {
            StatusText.Text = "Directory refresh finished, but the original scan changed before it could be updated.";
            return;
        }

        ScanNode? destination;
        lock (_scanner.SyncRoot)
            destination = currentPath is null ? _current : FindNodeByPath(live.Root, currentPath) ?? live.Root;
        if (destination is not null) NavigateTo(destination);

        await SaveCompletedScanAsync(displayRoot, options, live.Summary);
        lock (_scanner.SyncRoot)
            StatusText.Text = $"Directory refreshed — {live.Summary.FilesVisited:N0} files, {live.Summary.InaccessibleEntries:N0} inaccessible entries.";
    }

    private static bool IsDescendantOrSelf(ScanNode? node, ScanNode ancestor)
    {
        for (var current = node; current is not null; current = current.Parent)
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private static ScanNode? FindNodeByPath(ScanNode root, string path)
    {
        var pending = new Stack<ScanNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (string.Equals(node.FullPath, path, StringComparison.OrdinalIgnoreCase)) return node;
            foreach (var child in node.Children)
                if (child.IsDirectory) pending.Push(child);
        }
        return null;
    }

    private async Task SaveCompletedScanAsync(ScanNode root, ScanOptions options, ScanSummary summary)
    {
        var scannedAt = DateTimeOffset.Now;
        List<SavedScanRoot> snapshots;
        lock (_scanner.SyncRoot)
        {
            snapshots = GetRoots(root).Select(scanRoot => new SavedScanRoot(
                scanRoot.FullPath, scannedAt, options.IncludeHidden, summary.FilesVisited,
                summary.DirectoriesVisited, summary.InaccessibleEntries, ScanNodeSnapshot.Capture(scanRoot))).ToList();
        }

        foreach (var snapshot in snapshots) _savedRoots[Path.GetFullPath(snapshot.RootPath)] = snapshot;
        _lastSavedSelection = snapshots.Select(snapshot => snapshot.RootPath).ToArray();
        _displayScanTime = scannedAt;
        _displayRootCount = snapshots.Count;
        UpdateScanMetadata();

        var state = new SavedScanState(1, _lastSavedSelection, _savedRoots.Values.ToList());
        try { await Task.Run(() => ScanCacheStore.Save(state)); }
        catch { /* The completed in-memory scan remains usable if the user profile is unavailable. */ }
    }

    private static IReadOnlyList<ScanNode> GetRoots(ScanNode root) => root.IsAggregateRoot ? root.Children : [root];

    /// <summary>Redraws the focused chart and refreshes its directory list while the scanner
    /// continues populating that portion of the tree.</summary>
    private void RenderLiveState()
    {
        UpdateScanProgress();
        if (_current is null) return;
        SpaceChart.InvalidateVisual();
        lock (_scanner.SyncRoot) SummaryText.Text = BuildSummary(_current);
        RefreshItems();
    }

    private void BeginScanProgress()
    {
        _scanStopwatch.Restart();
        ScanProgressBar.Value = 0;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanTimerText.Visibility = Visibility.Visible;
        UpdateScanProgress();
    }

    private void UpdateScanProgress()
    {
        if (ScanTimerText.Visibility != Visibility.Visible) return;

        double? progress = null;
        if (_liveScan is { } live)
        {
            lock (_scanner.SyncRoot)
            {
                var roots = live.Root.IsAggregateRoot ? live.Root.Children : [live.Root];
                if (roots.Count > 0 && roots.All(root => root.DriveTotalBytes is > 0 && root.DriveFreeBytes is not null))
                {
                    var totalUsed = roots.Sum(root => (double)Math.Max(0L,
                        root.DriveTotalBytes.GetValueOrDefault() - root.DriveFreeBytes.GetValueOrDefault()));
                    var scanned = roots.Sum(root => (double)Math.Max(0L, root.SizeBytes));
                    if (totalUsed > 0) progress = Math.Clamp(scanned / totalUsed * 100, 0, 99);
                }
            }
        }

        ScanProgressBar.IsIndeterminate = progress is null;
        if (progress is { } value) ScanProgressBar.Value = value;
        ScanTimerText.Text = progress is { } percentage
            ? $"Elapsed {FormatElapsed(_scanStopwatch.Elapsed)} · {percentage:N0}%"
            : $"Elapsed {FormatElapsed(_scanStopwatch.Elapsed)}";
    }

    private void CompleteScanProgress(bool completed)
    {
        _scanStopwatch.Stop();
        ScanProgressBar.IsIndeterminate = false;
        if (completed) ScanProgressBar.Value = 100;
        ScanTimerText.Text = $"Elapsed {FormatElapsed(_scanStopwatch.Elapsed)}" + (completed ? " · complete" : string.Empty);
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    private void NavigateTo(ScanNode node)
    {
        _current = node;
        SpaceChart.Root = node;
        lock (_scanner.SyncRoot)
        {
            CurrentPathText.Text = string.IsNullOrEmpty(node.FullPath) ? node.Name : node.FullPath;
            SummaryText.Text = BuildSummary(node);
            UpButton.IsEnabled = node.Parent is not null;
        }
        RootButton.IsEnabled = _displayRoot is not null && !ReferenceEquals(node, _displayRoot);
        UpdateScanMetadata();
        RefreshItems();
    }

    private void UpdateScanMetadata()
    {
        ScanMetadataText.Text = _displayScanTime is { } scannedAt
            ? $"Last scan: {scannedAt.ToLocalTime():g}" + (_displayRootCount > 1 ? $" · {_displayRootCount} locations" : string.Empty)
            : _displayRoot is not null ? "Scan in progress" : string.Empty;
    }

    private static string BuildSummary(ScanNode node) =>
        $"{RadialChart.ByteText(node.SizeBytes)} · {node.FileCount:N0} files · {node.DirectoryCount:N0} folders" +
        (node.IsInaccessible ? " · access denied" : "");

    private void RefreshItems()
    {
        if (_current is null) return;
        var filter = ResultFilterBox.Text.Trim();
        List<NodeItem> items;
        lock (_scanner.SyncRoot)
        {
            IEnumerable<ScanNode> nodes = _current.Children.Where(n =>
                string.IsNullOrEmpty(filter) || n.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

            if (ResultsList.Tag is ValueTuple<string, bool> sort)
            {
                Func<ScanNode, IComparable> key = sort.Item1 switch
                {
                    "Type" => node => node.IsReconciliation ? "Protected / system" : node.IsInaccessible ? "Access denied" : node.IsDirectory ? "Folder" : "File",
                    "Size" => node => node.SizeBytes,
                    "Items" => node => node.FileCount + node.DirectoryCount,
                    "Path" => node => node.FullPath,
                    _ => node => node.Name
                };
                nodes = sort.Item2 ? nodes.OrderByDescending(key) : nodes.OrderBy(key);
            }
            else
            {
                nodes = nodes.OrderByDescending(node => node.IsDirectory).ThenByDescending(node => node.SizeBytes);
            }

            items = nodes.Select(node => new NodeItem(node)).ToList();
        }
        ResultsList.ItemsSource = items;
    }

    private void ResultsHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader { Tag: string column }) return;

        var descending = ResultsList.Tag is ValueTuple<string, bool> previous && previous.Item1 == column
            ? !previous.Item2
            : column is "Size" or "Items";
        ResultsList.Tag = (column, descending);

        if (ResultsList.View is GridView grid)
        {
            foreach (var header in grid.Columns.Select(column => column.Header).OfType<GridViewColumnHeader>())
            {
                header.Content = header.Tag is string label && label == column
                    ? $"{label} {(descending ? "↓" : "↑")}" : header.Tag;
            }
        }
        RefreshItems();
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is NodeItem { Node.IsDirectory: true } item) NavigateTo(item.Node);
    }

    private void ResultsList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(ResultsList);
        if (scrollViewer is null) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && scrollViewer.ScrollableWidth > 0)
        {
            ScrollResultsHorizontally(scrollViewer, -e.Delta / 120d * 24);
            e.Handled = true;
            return;
        }
        if (scrollViewer.ScrollableHeight <= 0) return;

        // 24 pixels per detent is intentionally gentler than WPF's normal three-line wheel step.
        var offset = scrollViewer.VerticalOffset - e.Delta / 120d * 24;
        scrollViewer.ScrollToVerticalOffset(Math.Clamp(offset, 0, scrollViewer.ScrollableHeight));
        e.Handled = true;
    }

    private static void ScrollResultsHorizontally(ScrollViewer scrollViewer, double amount) =>
        scrollViewer.ScrollToHorizontalOffset(Math.Clamp(scrollViewer.HorizontalOffset + amount, 0, scrollViewer.ScrollableWidth));

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void ResultFilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshItems();
    private void DriveFilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyDriveFilter();

    private void ApplyDriveFilter()
    {
        var filter = DriveFilterBox.Text.Trim();
        DriveList.ItemsSource = _drives.Where(d => string.IsNullOrEmpty(filter) ||
            d.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            d.RootPath.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private DriveItem AddSessionFolder(string folderPath)
    {
        var item = GetOrAddSessionFolder(folderPath);

        // Browse has always scanned only the chosen folder. Mirror that behavior in the sidebar.
        foreach (var location in _drives) location.IsSelected = ReferenceEquals(location, item);
        ApplyDriveFilter();
        return item;
    }

    private DriveItem GetOrAddSessionFolder(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        var item = _drives.FirstOrDefault(d => d.IsSessionFolder &&
            string.Equals(d.RootPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (item is not null) return item;

        item = DriveItem.ForSessionFolder(fullPath);
        ObserveDrive(item);
        _drives.Add(item);
        return item;
    }

    private void ObserveDrive(DriveItem drive) => drive.PropertyChanged += Drive_PropertyChanged;

    private void Drive_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DriveItem.IsSelected) || _restoringSavedState || _scanCancellation is not null) return;
        Dispatcher.BeginInvoke(ShowSelectedSavedScan, DispatcherPriority.Background);
    }

    private void ShowSelectedSavedScan()
    {
        if (_restoringSavedState || _scanCancellation is not null) return;
        var selectedPaths = _drives.Where(drive => drive.IsSelected).Select(drive => drive.RootPath).ToArray();
        var saved = selectedPaths
            .Select(path => _savedRoots.TryGetValue(Path.GetFullPath(path), out var root) ? root : null)
            .Where(root => root is not null)
            .Cast<SavedScanRoot>()
            .ToList();

        if (saved.Count == 0)
        {
            _displayRoot = null;
            _current = null;
            _displayScanTime = null;
            _displayRootCount = 0;
            SpaceChart.Root = null;
            CurrentPathText.Text = "No saved scan selected";
            SummaryText.Text = string.Empty;
            ScanMetadataText.Text = string.Empty;
            RootButton.IsEnabled = false;
            UpButton.IsEnabled = false;
            ResultsList.ItemsSource = null;
            SpaceChart.InvalidateVisual();
            if (selectedPaths.Length > 0) StatusText.Text = "No saved scan for the selected location. Click Start scan to create one.";
            return;
        }

        var roots = saved.Select(root => root.Root.Restore()).ToList();
        _displayRoot = ScanCacheStore.CreateAggregate(roots);
        _displayScanTime = saved.Max(root => root.ScannedAt);
        _displayRootCount = roots.Count;
        NavigateTo(_displayRoot);
        StatusText.Text = saved.Count == selectedPaths.Length
            ? "Loaded saved scan results."
            : $"Loaded saved results for {saved.Count:N0} of {selectedPaths.Length:N0} selected locations.";
    }

    private void DriveList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // A drive row has one meaning: include or exclude that drive. Do not let the unused
        // ListBox selection area look active without changing the checked state.
        if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not DriveItem drive) return;

        drive.IsSelected = !drive.IsSelected;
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

    private void ThemePicker_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyTheme();

    private void ApplyTheme()
    {
        if (ThemePicker?.SelectedItem is not ComboBoxItem item) return;
        var requested = item.Content?.ToString();
        _isDarkTheme = requested == "Dark" || (requested == "System" && IsSystemDark());

        if (_isDarkTheme)
            SetThemeBrushes("#11161C", "#1A222B", "#222D38", "#F3F6F8", "#AEBBC8", "#3D4A58", "#151C24", "#294F73", "#4CA6E8", "#FFFFFF");
        else
            SetThemeBrushes("#F3F6F9", "#FFFFFF", "#E9EFF5", "#17212B", "#526273", "#C3CED9", "#FFFFFF", "#D8EAF9", "#0F6CBD", "#FFFFFF");

        UpdateNativeTitleBar();
        SpaceChart?.InvalidateVisual();
    }

    private void SystemThemeChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (ThemePicker?.SelectedItem is ComboBoxItem { Content: "System" })
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    private static bool IsSystemDark() => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int value && value == 0;

    private static void SetThemeBrushes(string background, string surface, string surfaceAlt, string text,
        string mutedText, string border, string input, string selection, string accent, string onAccent)
    {
        var resources = Application.Current.Resources;
        Brush Make(string hex) { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); brush.Freeze(); return brush; }
        void Set(string key, string value) => resources[key] = Make(value);

        Set("AppBackgroundBrush", background); Set("SurfaceBrush", surface); Set("SurfaceAltBrush", surfaceAlt);
        Set("TextBrush", text); Set("MutedTextBrush", mutedText); Set("BorderBrush", border);
        Set("InputBrush", input); Set("SelectionBrush", selection); Set("AccentBrush", accent); Set("OnAccentBrush", onAccent);

        // Preserve readable colors in native WPF template parts that still consult system keys.
        resources[SystemColors.WindowBrushKey] = Make(surface);
        resources[SystemColors.WindowTextBrushKey] = Make(text);
        resources[SystemColors.ControlBrushKey] = Make(surfaceAlt);
        resources[SystemColors.ControlTextBrushKey] = Make(text);
        resources[SystemColors.ActiveBorderBrushKey] = Make(border);
        resources[SystemColors.HighlightBrushKey] = Make(selection);
        resources[SystemColors.HighlightTextBrushKey] = Make(text);
        // Native ScrollBar templates use the following system colors for their arrows, track,
        // and bevels. Keeping them in the app palette preserves standard drag behavior in both themes.
        resources[SystemColors.ScrollBarBrushKey] = Make(surfaceAlt);
        resources[SystemColors.ControlLightBrushKey] = Make(surfaceAlt);
        resources[SystemColors.ControlLightLightBrushKey] = Make(surface);
        resources[SystemColors.ControlDarkBrushKey] = Make(border);
        resources[SystemColors.ControlDarkDarkBrushKey] = Make(background);
        resources[SystemColors.GrayTextBrushKey] = Make(mutedText);
    }

    private void UpdateNativeTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var enabled = _isDarkTheme ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);

    private sealed class DriveItem : INotifyPropertyChanged
    {
        private readonly string _label;
        private readonly string _rootPath;
        private readonly string _details;
        private bool _isSelected;

        public DriveItem(DriveSnapshot drive, bool selected)
        {
            _label = drive.Name.TrimEnd('\\');
            _rootPath = drive.RootPath;
            _details = $"{drive.Format} · {RadialChart.ByteText(drive.FreeBytes)} free of {RadialChart.ByteText(drive.TotalBytes)}";
            _isSelected = selected;
        }

        private DriveItem(string folderPath)
        {
            var folder = new DirectoryInfo(folderPath);
            _label = $"Folder · {folder.Name}";
            _rootPath = folder.FullName;
            _details = $"Session folder · {folder.FullName}";
            IsSessionFolder = true;
        }

        public static DriveItem ForSessionFolder(string folderPath) => new(folderPath);
        public string Label => _label;
        public string RootPath => _rootPath;
        public string Details => _details;
        public bool IsSessionFolder { get; }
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
    private sealed class NodeItem(ScanNode node)
    {
        public ScanNode Node => node; public string Name => node.Name; public string FullPath => node.FullPath;
        public string Type => node.IsReconciliation ? "Protected / system" : node.IsInaccessible ? "Access denied" : node.IsDirectory ? "Folder" : "File";
        public string SizeText => RadialChart.ByteText(node.SizeBytes); public string ItemsText => node.IsDirectory ? $"{node.FileCount + node.DirectoryCount:N0}" : "—";
    }
}
