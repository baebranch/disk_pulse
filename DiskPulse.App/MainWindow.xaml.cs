using DiskPulse.Core;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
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
    private readonly Dictionary<string, SavedScanInfo> _savedRoots = new(StringComparer.OrdinalIgnoreCase);
    // Trees currently on screen, keyed by root path with the file they came from, so re-selecting
    // drives does not re-read large scans from disk. Only the displayed set is kept in memory.
    private Dictionary<string, (string File, ScanNode Root)> _displayedRoots = new(StringComparer.OrdinalIgnoreCase);
    private int _savedLoadVersion;
    private string[] _lastSavedSelection = [];
    private CancellationTokenSource? _scanCancellation;
    private LiveScan? _liveScan;
    private ScanNode? _displayRoot;
    private ScanNode? _current;
    private DateTimeOffset? _displayScanTime;
    private int _displayRootCount;
    private bool _restoringSavedState;
    private ScrollViewer? _resultsScrollViewer;
    private HwndSource? _windowSource;
    private readonly ElevatedScanRequest? _elevatedScanRequest;
    private readonly DesktopNotificationService _notifications;
    private bool _isDarkTheme;
    private bool _updatingModePicker;
    private bool _updatingThemePicker = true;
    private readonly McpServerController _mcp;
    private DateTime _lastMenuClosedUtc = DateTime.MinValue;
    private int _nextScanId;
    private int _activeScanId;
    private (TaskbarItemProgressState State, double Value) _scanTaskbar = (TaskbarItemProgressState.None, 0);
    private (TaskbarItemProgressState State, double Value) _syncTaskbar = (TaskbarItemProgressState.None, 0);
    private (TaskbarItemProgressState State, double Value) _duplicateTaskbar = (TaskbarItemProgressState.None, 0);

    public MainWindow()
    {
        _elevatedScanRequest = Elevation.ReadElevatedRequest(Environment.GetCommandLineArgs().Skip(1).ToArray());
        InitializeComponent();
        _notifications = new DesktopNotificationService(this);
        _mcp = StartMcpServer();
        SyncFeatureView.SyncCompleted += SyncFeatureView_SyncCompleted;
        SyncFeatureView.SyncProgressChanged += SyncFeatureView_SyncProgressChanged;
        DuplicateFeatureView.ProgressChanged += DuplicateFeatureView_ProgressChanged;
        DuplicateFeatureView.Completed += DuplicateFeatureView_Completed;
        _drives = DiskScanner.DiscoverDrives().Where(d => d.IsReady).Select((d, i) => new DriveItem(d, i == 0)).ToList();
        foreach (var drive in _drives) ObserveDrive(drive);
        DriveList.ItemsSource = _drives;
        SpaceChart.SyncRoot = _scanner.SyncRoot;
        SourceInitialized += OnSourceInitialized;
        SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        Closed += OnWindowClosed;
        Loaded += MainWindow_Loaded;
        Dispatcher.BeginInvoke(RestorePanelSizes, DispatcherPriority.Loaded);
        RestoreTheme();
        UpdateElevationButton();
        RestoreAppMode();

        // Repaints the chart and the current directory list on a fixed cadence while a scan is
        // running, so the UI stays responsive instead of redrawing on every filesystem entry.
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _liveTimer.Tick += (_, _) => RenderLiveState();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(handle);
        _windowSource?.AddHook(WindowMessageHook);
        UpdateNativeTitleBar();

        // Ask Windows 11 for rounded corners. DWM squares them automatically when maximized,
        // and Windows 10 simply rejects the attribute, leaving square corners.
        var cornerPreference = DwmWindowCornerRound;
        DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref cornerPreference, sizeof(int));
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _scanCancellation?.Cancel();
        _mcp.Dispose();
        SyncFeatureView.CancelOperation();
        DuplicateFeatureView.CancelOperation();
        DuplicateFeatureView.ProgressChanged -= DuplicateFeatureView_ProgressChanged;
        DuplicateFeatureView.Completed -= DuplicateFeatureView_Completed;
        SyncFeatureView.SyncCompleted -= SyncFeatureView_SyncCompleted;
        SyncFeatureView.SyncProgressChanged -= SyncFeatureView_SyncProgressChanged;
        SavePanelSizes();
        _notifications.Dispose();
        SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        if (_resultsScrollViewer is not null)
            _resultsScrollViewer.ScrollChanged -= ResultsScrollViewer_ScrollChanged;
        _resultsScrollViewer = null;
        _windowSource?.RemoveHook(WindowMessageHook);
        _windowSource = null;
    }

    private void RestorePanelSizes()
    {
        if (ScannerFeatureGrid.Visibility != Visibility.Visible || WorkspaceGrid.ActualHeight <= 0) return;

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

    private void SavePanelSizes()
    {
        if (ScannerFeatureGrid.Visibility != Visibility.Visible) return;

        var settings = UiSettingsStore.Load();
        var scanLocationsWidth = ScanLocationsColumn.ActualWidth;
        var directoryPanelHeight = DirectoryPanelRow.ActualHeight;
        UiSettingsStore.Save(settings with
        {
            ScanLocationsWidth = double.IsFinite(scanLocationsWidth) && scanLocationsWidth > 0
                ? scanLocationsWidth : settings.ScanLocationsWidth,
            DirectoryPanelHeight = double.IsFinite(directoryPanelHeight) && directoryPanelHeight > 0
                ? directoryPanelHeight : settings.DirectoryPanelHeight
        });
    }

    private void SyncFeatureView_SyncCompleted(object? sender, SyncCompletedEventArgs e)
    {
        var message = $"{e.CompletedActions:N0} action(s) completed.";
        if (e.WarningCount > 0)
            message += $" {e.WarningCount:N0} sync warning(s) were reported.";
        _notifications.Show("File sync complete", message);
    }

    private void SyncFeatureView_SyncProgressChanged(object? sender, SyncProgressChangedEventArgs e)
    {
        SyncCaptionStatusText.Text = e.Status;
        SyncProgressLabel.Text = e.ProgressLabel;
        SyncProgressLabel.Visibility = e.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        SyncCaptionProgressBar.Visibility = e.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        SyncCaptionProgressBar.IsIndeterminate = e.IsIndeterminate;
        SyncCaptionProgressBar.Value = e.Value;

        _syncTaskbar = !e.IsVisible ? (TaskbarItemProgressState.None, 0)
            : e.IsPaused ? (TaskbarItemProgressState.Paused, e.Value / 100)
            : e.IsIndeterminate ? (TaskbarItemProgressState.Indeterminate, 0)
            : (TaskbarItemProgressState.Normal, e.Value / 100);
        ApplyTaskbarProgress();
    }

    private void DuplicateFeatureView_ProgressChanged(object? sender, DuplicateProgressChangedEventArgs e)
    {
        DuplicateCaptionStatusText.Text = e.Status;
        DuplicateCaptionStatusText.ToolTip = e.Status;
        DuplicateProgressLabel.Text = e.ProgressLabel;
        DuplicateProgressLabel.Visibility = e.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        DuplicateCaptionProgressBar.Visibility = e.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        DuplicateCaptionProgressBar.IsIndeterminate = e.IsIndeterminate;
        DuplicateCaptionProgressBar.Value = e.Value;

        _duplicateTaskbar = !e.IsVisible ? (TaskbarItemProgressState.None, 0)
            : e.IsIndeterminate ? (TaskbarItemProgressState.Indeterminate, 0)
            : (TaskbarItemProgressState.Normal, e.Value / 100);
        ApplyTaskbarProgress();
    }

    private void DuplicateFeatureView_Completed(object? sender, DuplicateCompletedEventArgs e)
    {
        var message = e.Groups == 0
            ? "No files with the same size and extension were found."
            : $"{e.Groups:N0} duplicate group(s); {RadialChart.ByteText(e.ReclaimableBytes)} reclaimable.";
        if (e.SaveFailure is not null) message += " Results could not be saved.";
        _notifications.Show("Duplicate scan complete", message);
    }

    /// <summary>Mirrors progress on the taskbar button. A running sync takes precedence, then a duplicate
    /// scan, then a disk scan, because several can run at once while the user is looking at another mode.</summary>
    private void ApplyTaskbarProgress()
    {
        var (state, value) = _syncTaskbar.State != TaskbarItemProgressState.None ? _syncTaskbar
            : _duplicateTaskbar.State != TaskbarItemProgressState.None ? _duplicateTaskbar
            : _scanTaskbar;
        TaskbarProgress.ProgressState = state;
        TaskbarProgress.ProgressValue = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1);
    }

    private async void ScanSelected_Click(object sender, RoutedEventArgs e)
    {
        var roots = _drives.Where(d => d.IsSelected).Select(d => d.RootPath).ToArray();
        AppLog.Info("Scanner", $"Start scan clicked: selected [{string.Join(", ", roots)}]");
        if (_scanCancellation is not null)
        {
            AppLog.Warn("Scanner", $"Start scan ignored: scan #{_activeScanId} is still running" +
                                   (_scanCancellation.IsCancellationRequested ? " (cancellation requested, waiting for it to stop)." : "."));
            StatusText.Text = "A scan is still running. Cancel it or wait for it to finish.";
            return;
        }
        if (roots.Length == 0)
        {
            AppLog.Info("Scanner", "Start scan refused: no location selected.");
            StatusText.Text = "Select at least one ready drive.";
            return;
        }
        if (!Elevation.IsElevated() && RequestElevatedRestart(roots)) return;

        await StartScanAsync(roots);
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        var roots = _drives.Where(d => d.IsSelected).Select(d => d.RootPath).ToArray();
        if (roots.Length == 0)
        {
            AppLog.Info("Scanner", "Run as administrator refused: no location selected.");
            StatusText.Text = "Select at least one location before restarting as administrator.";
            return;
        }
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
            // The caller continues with a normal (non-elevated) scan, so say that rather than "no scan".
            AppLog.Info("Elevation", "Administrator restart declined; continuing without administrator access.");
            StatusText.Text = "Continuing without administrator access. Some protected folders may not be measured.";
            return false;
        }

        AppLog.Info("Elevation", $"Restarting as administrator to scan [{string.Join(", ", paths)}].");
        if (Elevation.TryRestartElevated(new ElevatedScanRequest(paths.ToArray(), HiddenCheck.IsChecked == true), out var cancelled, out var error))
        {
            AppLog.Info("Elevation", "Administrator process started; this instance is closing.");
            _scanCancellation?.Cancel();
            Application.Current.Shutdown();
            return true;
        }

        if (cancelled) AppLog.Info("Elevation", "The administrator prompt (UAC) was cancelled.");
        else AppLog.Error("Elevation", $"Could not restart as administrator: {error ?? "unknown error"}");
        StatusText.Text = cancelled
            ? "Administrator access was cancelled. DiskPulse is still running normally."
            : $"Could not restart as administrator: {error ?? "unknown error"}";
        return false;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadSavedScansAsync();

        if (_elevatedScanRequest is not { } request) return;
        AppLog.Info("Elevation", $"Administrator instance starting the requested scan of [{string.Join(", ", request.Paths)}].");
        HiddenCheck.IsChecked = request.IncludeHidden;
        RestoreSelectedLocations(request.Paths);
        StatusText.Text = "Administrator mode enabled. Starting protected scan…";
        _ = Dispatcher.BeginInvoke(async () => await StartScanAsync(request.Paths), DispatcherPriority.ContextIdle);
    }

    private async Task LoadSavedScansAsync()
    {
        // Only the small index is read here; each scan file is loaded when its drive is shown.
        var savedIndex = await Task.Run(ScanCacheStore.LoadIndex);
        _savedRoots.Clear();
        foreach (var savedRoot in savedIndex.Roots)
            _savedRoots[Path.GetFullPath(savedRoot.RootPath)] = savedRoot;
        _lastSavedSelection = savedIndex.LastSelectedPaths;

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
        await ShowSelectedSavedScanAsync();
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
            AppLog.Info("Scanner", "Directory refresh refused: no specific directory is open (the multi-drive overview cannot be refreshed directly).");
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

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCancellation is null) AppLog.Info("Scanner", "Cancel clicked with no scan running.");
        else AppLog.Info("Scanner", $"Cancel requested for scan #{_activeScanId}.");
        _scanCancellation?.Cancel();
        UpdateScanButtons();
    }

    /// <summary>Start is available only while idle; Cancel only while a scan runs and has not
    /// already been asked to stop. A cancelled scan keeps Start disabled until it has really stopped.</summary>
    private void UpdateScanButtons()
    {
        var running = _scanCancellation;
        StartScanButton.IsEnabled = running is null;
        CancelScanButton.IsEnabled = running is { IsCancellationRequested: false };
    }

    private async Task StartScanAsync(IReadOnlyList<string> paths)
    {
        // A saved scan may still be loading; the live scan replaces it on screen.
        HideLoading();
        if (_scanCancellation is not null)
            AppLog.Warn("Scanner", $"Starting a new scan cancels scan #{_activeScanId}, which is still running.");
        _scanCancellation?.Cancel();
        var cts = _scanCancellation = new CancellationTokenSource();
        var options = new ScanOptions(HiddenCheck.IsChecked == true);
        var scanId = _activeScanId = ++_nextScanId;
        AppLog.Info("Scanner", $"Scan #{scanId} requested: [{string.Join(", ", paths)}] · elevated {(Elevation.IsElevated() ? "yes" : "no")}");

        LiveScan live;
        try { live = _scanner.StartScan(paths, options, cts.Token); }
        catch (Exception ex)
        {
            AppLog.Error("Scanner", $"Scan #{scanId} could not start", ex);
            if (ReferenceEquals(_scanCancellation, cts)) _scanCancellation = null;
            cts.Dispose();
            UpdateScanButtons();
            StatusText.Text = $"Could not start scan: {ex.Message}";
            return;
        }

        _liveScan = live;
        UpdateScanButtons();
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
            UpdateScanButtons();
        }

        // A newer scan may already own the UI; an older completion must not overwrite it.
        if (!ReferenceEquals(_liveScan, live))
        {
            AppLog.Info("Scanner", $"Scan #{scanId} ended ({live.Completion.Status}) after a newer scan replaced it; its results are discarded.");
            return;
        }
        if (live.Completion.IsCanceled)
        {
            AppLog.Info("Scanner", $"Scan #{scanId} cancelled; partial results kept on screen and not saved.");
            StatusText.Text = "Scan cancelled. Partial results were kept.";
        }
        else if (live.Completion.IsFaulted)
        {
            AppLog.Error("Scanner", $"Scan #{scanId} failed; partial results kept on screen and not saved", live.Completion.Exception);
            StatusText.Text = $"Scan finished with errors: {live.Completion.Exception?.InnerException?.Message} (details in the log: Help → Open log)";
        }
        else
        {
            AppLog.Info("Scanner", $"Scan #{scanId} completed; saving results.");
            var saveFailure = await SaveCompletedScanAsync(live.Root, options, live.Summary);
            var completionMessage = $"{live.Summary.FilesVisited:N0} files scanned; " +
                                    $"{live.Summary.InaccessibleEntries:N0} inaccessible entries.";
            lock (_scanner.SyncRoot)
                StatusText.Text = $"Scan complete — {live.Summary.FilesVisited:N0} files, {live.Summary.InaccessibleEntries:N0} inaccessible entries." +
                                  SaveFailureSuffix(saveFailure);
            _notifications.Show("Disk scan complete", saveFailure is null ? completionMessage : completionMessage + " Results could not be saved.");
        }
    }

    private async Task RefreshSubtreeAsync(ScanNode target)
    {
        var displayRoot = _displayRoot;
        if (displayRoot is null)
        {
            AppLog.Warn("Scanner", $"Directory refresh of {target.FullPath} refused: no scan is displayed.");
            return;
        }

        HideLoading();
        if (_scanCancellation is not null)
            AppLog.Warn("Scanner", $"Directory refresh cancels scan #{_activeScanId}, which is still running.");
        _scanCancellation?.Cancel();
        var cts = _scanCancellation = new CancellationTokenSource();
        var options = new ScanOptions(HiddenCheck.IsChecked == true);
        var scanId = _activeScanId = ++_nextScanId;
        AppLog.Info("Scanner", $"Scan #{scanId} (directory refresh) requested: {target.FullPath}");

        LiveScan live;
        try { live = _scanner.StartScan([target.FullPath], options, cts.Token); }
        catch (Exception ex)
        {
            AppLog.Error("Scanner", $"Scan #{scanId} (directory refresh of {target.FullPath}) could not start", ex);
            if (ReferenceEquals(_scanCancellation, cts)) _scanCancellation = null;
            cts.Dispose();
            UpdateScanButtons();
            StatusText.Text = $"Could not refresh directory: {ex.Message}";
            return;
        }

        _liveScan = live;
        UpdateScanButtons();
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
            UpdateScanButtons();
        }

        // Keep the existing connected tree unless this refresh completed successfully and still
        // owns the UI. A cancelled or superseded refresh must not replace good cached results.
        if (!ReferenceEquals(_liveScan, live))
        {
            AppLog.Info("Scanner", $"Scan #{scanId} (directory refresh) ended ({live.Completion.Status}) after a newer scan replaced it; discarded.");
            return;
        }
        if (live.Completion.IsCanceled)
        {
            AppLog.Info("Scanner", $"Scan #{scanId} (directory refresh) cancelled; existing results kept.");
            StatusText.Text = "Directory refresh cancelled. Existing results were kept.";
            return;
        }
        if (live.Completion.IsFaulted)
        {
            AppLog.Error("Scanner", $"Scan #{scanId} (directory refresh of {target.FullPath}) failed; existing results kept", live.Completion.Exception);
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
            AppLog.Error("Scanner", $"Scan #{scanId} (directory refresh of {target.FullPath}) finished, but the folder is no longer part of " +
                                    "the displayed scan (it was detached or the view changed), so the refreshed results were not applied or saved.");
            StatusText.Text = "Directory refresh finished, but the original scan changed before it could be updated.";
            return;
        }
        AppLog.Info("Scanner", $"Scan #{scanId} (directory refresh) completed and merged into the displayed scan; saving.");

        ScanNode? destination;
        lock (_scanner.SyncRoot)
            destination = currentPath is null ? _current : FindNodeByPath(live.Root, currentPath) ?? live.Root;
        if (destination is not null) NavigateTo(destination);

        var saveFailure = await SaveCompletedScanAsync(displayRoot, options, live.Summary);
        var refreshMessage = $"{live.Summary.FilesVisited:N0} files scanned; " +
                             $"{live.Summary.InaccessibleEntries:N0} inaccessible entries.";
        lock (_scanner.SyncRoot)
            StatusText.Text = $"Directory refreshed — {live.Summary.FilesVisited:N0} files, {live.Summary.InaccessibleEntries:N0} inaccessible entries." +
                              SaveFailureSuffix(saveFailure);
        _notifications.Show("Directory scan complete", saveFailure is null ? refreshMessage : refreshMessage + " Results could not be saved.");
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

    private static string SaveFailureSuffix(string? failure) => failure is null
        ? string.Empty
        : $" Results could not be saved ({failure}); details are in {ScanCacheStore.LogPath}.";

    /// <summary>Saves every root of a completed scan as its own file, keeping the previous scan of each
    /// root. Returns a message when something could not be saved, otherwise null.</summary>
    private async Task<string?> SaveCompletedScanAsync(ScanNode root, ScanOptions options, ScanSummary summary)
    {
        var scannedAt = DateTimeOffset.Now;
        List<ScanNode> roots;
        lock (_scanner.SyncRoot) roots = GetRoots(root).ToList();
        _displayScanTime = scannedAt;
        _displayRootCount = roots.Count;
        UpdateScanMetadata();

        var saved = new List<(SavedScanInfo Info, ScanNode Root)>();
        string? failure = null;
        await Task.Run(() =>
        {
            foreach (var scanRoot in roots)
            {
                try
                {
                    long files, directories;
                    lock (_scanner.SyncRoot) { files = scanRoot.FileCount; directories = scanRoot.DirectoryCount; }
                    var info = ScanCacheStore.SaveRoot(scanRoot, _scanner.SyncRoot, scannedAt, options.IncludeHidden,
                        files, directories, summary.InaccessibleEntries);
                    saved.Add((info, scanRoot));
                }
                catch (Exception ex)
                {
                    // SaveRoot has already logged the full exception; record which root and keep saving the others.
                    AppLog.Error("Scanner", $"Results for {scanRoot.FullPath} were not saved; other locations are still saved.");
                    failure ??= $"{scanRoot.FullPath}: {ex.Message}";
                }
            }
            if (saved.Count > 0) ScanCacheStore.SetLastSelection(saved.Select(s => s.Info.RootPath));
        });

        foreach (var (info, scanRoot) in saved)
        {
            var key = Path.GetFullPath(info.RootPath);
            _savedRoots[key] = info;
            _displayedRoots[key] = (info.File, scanRoot);
        }
        if (saved.Count > 0) _lastSavedSelection = saved.Select(s => s.Info.RootPath).ToArray();
        return failure;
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
        if (_scanStopwatch.IsRunning)
        {
            _scanTaskbar = progress is { } percent
                ? (TaskbarItemProgressState.Normal, percent / 100)
                : (TaskbarItemProgressState.Indeterminate, 0);
            ApplyTaskbarProgress();
        }
        ScanTimerText.Text = progress is { } percentage
            ? $"Elapsed {FormatElapsed(_scanStopwatch.Elapsed)} · {percentage:N0}%"
            : $"Elapsed {FormatElapsed(_scanStopwatch.Elapsed)}";
    }

    private void CompleteScanProgress(bool completed)
    {
        _scanStopwatch.Stop();
        _scanTaskbar = (TaskbarItemProgressState.None, 0);
        ApplyTaskbarProgress();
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

    private void ResultsList_Loaded(object sender, RoutedEventArgs e)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(ResultsList);
        if (!ReferenceEquals(_resultsScrollViewer, scrollViewer))
        {
            if (_resultsScrollViewer is not null)
                _resultsScrollViewer.ScrollChanged -= ResultsScrollViewer_ScrollChanged;
            _resultsScrollViewer = scrollViewer;
            if (_resultsScrollViewer is not null)
                _resultsScrollViewer.ScrollChanged += ResultsScrollViewer_ScrollChanged;
        }
        Dispatcher.BeginInvoke(FitResultsColumns, DispatcherPriority.Loaded);
    }

    private void ResultsList_SizeChanged(object sender, SizeChangedEventArgs e) =>
        Dispatcher.BeginInvoke(FitResultsColumns, DispatcherPriority.Loaded);

    private void ResultsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.ViewportWidthChange) > double.Epsilon) FitResultsColumns();
    }

    private void FitResultsColumns()
    {
        var viewportWidth = _resultsScrollViewer?.ViewportWidth ?? ResultsList.ActualWidth;
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 2) return;

        // Keep the sum just inside the viewport. This removes the horizontal extent entirely,
        // so the GridView header and every row use exactly the same column geometry.
        var available = Math.Floor(viewportWidth - 2);
        ResultsNameColumn.Width = Math.Floor(available * 0.28);
        ResultsTypeColumn.Width = Math.Floor(available * 0.14);
        ResultsSizeColumn.Width = Math.Floor(available * 0.12);
        ResultsItemsColumn.Width = Math.Floor(available * 0.11);
        ResultsPathColumn.Width = Math.Max(0, available - ResultsNameColumn.Width -
            ResultsTypeColumn.Width - ResultsSizeColumn.Width - ResultsItemsColumn.Width);
    }

    private void ResultsList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = _resultsScrollViewer ?? FindDescendant<ScrollViewer>(ResultsList);
        if (scrollViewer is null || scrollViewer.ScrollableHeight <= 0) return;

        // 24 pixels per detent is intentionally gentler than WPF's normal three-line wheel step.
        var offset = scrollViewer.VerticalOffset - e.Delta / 120d * 24;
        scrollViewer.ScrollToVerticalOffset(Math.Clamp(offset, 0, scrollViewer.ScrollableHeight));
        e.Handled = true;
    }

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

    private void RefreshLocations_Click(object sender, RoutedEventArgs e)
    {
        List<DriveSnapshot> discovered;
        try
        {
            discovered = DiskScanner.DiscoverDrives().Where(drive => drive.IsReady).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Error("Scanner", "Could not refresh the list of drives", ex);
            if (_scanCancellation is null)
                StatusText.Text = $"Could not refresh scan locations: {ex.Message}";
            return;
        }

        var selectedPaths = _drives
            .Where(location => location.IsSelected)
            .Select(location => location.RootPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sessionFolders = _drives
            .Where(location => location.IsSessionFolder && Directory.Exists(location.RootPath))
            .Select(location => location.RootPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _restoringSavedState = true;
        try
        {
            foreach (var location in _drives)
                location.PropertyChanged -= Drive_PropertyChanged;
            _drives.Clear();

            foreach (var drive in discovered)
            {
                var item = new DriveItem(drive, selectedPaths.Contains(drive.RootPath));
                ObserveDrive(item);
                _drives.Add(item);
            }

            foreach (var folderPath in sessionFolders)
            {
                var item = GetOrAddSessionFolder(folderPath);
                item.IsSelected = selectedPaths.Contains(folderPath);
            }
        }
        finally
        {
            _restoringSavedState = false;
        }

        ApplyDriveFilter();
        if (_scanCancellation is null)
            StatusText.Text = $"Scan locations refreshed — {_drives.Count:N0} available.";
    }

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
        Dispatcher.BeginInvoke(() => { _ = ShowSelectedSavedScanAsync(); }, DispatcherPriority.Background);
    }

    private void ClearSavedDisplay(string? status)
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
        if (status is not null) StatusText.Text = status;
    }

    private async Task ShowSelectedSavedScanAsync()
    {
        if (_restoringSavedState || _scanCancellation is not null) return;

        // Several selection changes can arrive quickly; only the latest request may update the screen. A newer
        // request takes over the loading indicator, so an older one never hides or leaves it behind.
        var version = ++_savedLoadVersion;
        HideLoading();
        try { await ShowSelectedSavedScanCoreAsync(version); }
        finally
        {
            // Hide after the chart has had a chance to render, so the spinner covers the whole wait.
            if (version == _savedLoadVersion)
                _ = Dispatcher.BeginInvoke(() => { if (version == _savedLoadVersion) HideLoading(); }, DispatcherPriority.Background);
        }
    }

    private void ShowLoading(string message)
    {
        LoadingText.Text = message;
        LoadingOverlay.Visibility = Visibility.Visible;
    }

    private void HideLoading() => LoadingOverlay.Visibility = Visibility.Collapsed;

    private async Task ShowSelectedSavedScanCoreAsync(int version)
    {
        var selectedPaths = _drives.Where(drive => drive.IsSelected).Select(drive => drive.RootPath).ToArray();
        var saved = selectedPaths
            .Select(path => _savedRoots.TryGetValue(Path.GetFullPath(path), out var info) ? info : null)
            .Where(info => info is not null)
            .Cast<SavedScanInfo>()
            .ToList();

        var unsaved = selectedPaths.Where(path => !_savedRoots.ContainsKey(Path.GetFullPath(path))).ToArray();
        if (unsaved.Length > 0)
            AppLog.Info("Scanner", $"No saved scan exists for [{string.Join(", ", unsaved)}] " +
                                   $"(saved: [{string.Join(", ", _savedRoots.Keys)}]).");
        if (saved.Count == 0)
        {
            ClearSavedDisplay(selectedPaths.Length > 0
                ? "No saved scan for the selected location. Click Start scan to create one." : null);
            return;
        }

        var needed = saved.Where(info =>
            !(_displayedRoots.TryGetValue(Path.GetFullPath(info.RootPath), out var cached) && cached.File == info.File)).ToList();
        var loaded = new List<LoadedScan>();
        if (needed.Count > 0)
        {
            var loadingMessage = needed.Count == 1
                ? $"Loading saved scan of {needed[0].RootPath}…"
                : $"Loading {needed.Count:N0} saved scans…";
            StatusText.Text = loadingMessage;
            ShowLoading(loadingMessage);
            loaded = await Task.Run(() => needed.Select(ScanCacheStore.LoadRoot).Where(l => l is not null).Cast<LoadedScan>().ToList());
            if (version != _savedLoadVersion || _scanCancellation is not null)
            {
                AppLog.Info("Scanner", _scanCancellation is not null
                    ? "Saved-scan load finished after a scan started; the scan's live results stay on screen."
                    : "Saved-scan load superseded by a newer selection change; showing the newer one.");
                return;
            }
            foreach (var missing in needed.Where(info => !loaded.Any(l =>
                         string.Equals(Path.GetFullPath(l.Info.RootPath), Path.GetFullPath(info.RootPath), StringComparison.OrdinalIgnoreCase))))
                AppLog.Error("Scanner", $"Saved scan of {missing.RootPath} could not be loaded (see the ScanCache entries above).");
        }

        var displayed = new Dictionary<string, (string File, ScanNode Root)>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<ScanNode>();
        var scannedTimes = new List<DateTimeOffset>();
        var usedEarlierScan = false;
        foreach (var info in saved)
        {
            var key = Path.GetFullPath(info.RootPath);
            var fresh = loaded.FirstOrDefault(l => string.Equals(Path.GetFullPath(l.Info.RootPath), key, StringComparison.OrdinalIgnoreCase));
            if (fresh is not null)
            {
                displayed[key] = (info.File, fresh.Root);
                roots.Add(fresh.Root);
                scannedTimes.Add(fresh.Info.ScannedAt);
                usedEarlierScan |= fresh.FromPrevious;
            }
            else if (_displayedRoots.TryGetValue(key, out var cached) && cached.File == info.File)
            {
                displayed[key] = cached;
                roots.Add(cached.Root);
                scannedTimes.Add(info.ScannedAt);
            }
        }

        if (roots.Count == 0)
        {
            ClearSavedDisplay("The saved scan could not be read. Click Start scan to create a new one.");
            return;
        }

        _displayedRoots = displayed;
        _displayRoot = ScanCacheStore.CreateAggregate(roots);
        _displayScanTime = scannedTimes.Max();
        _displayRootCount = roots.Count;
        NavigateTo(_displayRoot);
        StatusText.Text = roots.Count == selectedPaths.Length
            ? "Loaded saved scan results."
            : $"Loaded saved results for {roots.Count:N0} of {selectedPaths.Length:N0} selected locations.";
        if (usedEarlierScan)
            StatusText.Text += " The newest saved scan was unreadable, so the previous one is shown.";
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

    private void ModePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingModePicker || ModePicker.SelectedIndex < 0) return;
        SetAppMode(ModePicker.SelectedIndex switch { 1 => "Sync", 2 => "Duplicates", _ => "Scanner" }, persist: true);
    }

    private void RestoreAppMode()
    {
        var mode = _elevatedScanRequest is not null ? "Scanner" : UiSettingsStore.Load().LastMode;
        SetAppMode(mode, persist: false);
    }

    private void SetAppMode(string mode, bool persist)
    {
        mode = mode is "Sync" or "Duplicates" ? mode : "Scanner";
        var showScanner = mode == "Scanner";
        var showSync = mode == "Sync";
        var showDuplicates = mode == "Duplicates";
        _updatingModePicker = true;
        try
        {
            var selectedIndex = showSync ? 1 : showDuplicates ? 2 : 0;
            if (ModePicker.SelectedIndex != selectedIndex) ModePicker.SelectedIndex = selectedIndex;
        }
        finally
        {
            _updatingModePicker = false;
        }

        ScannerFeatureGrid.Visibility = showScanner ? Visibility.Visible : Visibility.Collapsed;
        ScannerHeaderBar.Visibility = showScanner ? Visibility.Visible : Visibility.Collapsed;
        ScannerCaptionStatus.Visibility = showScanner ? Visibility.Visible : Visibility.Collapsed;
        SyncCaptionStatus.Visibility = showSync ? Visibility.Visible : Visibility.Collapsed;
        SyncFeatureView.Visibility = showSync ? Visibility.Visible : Visibility.Collapsed;
        DuplicateCaptionStatus.Visibility = showDuplicates ? Visibility.Visible : Visibility.Collapsed;
        DuplicateFeatureView.Visibility = showDuplicates ? Visibility.Visible : Visibility.Collapsed;
        Title = showSync ? "DiskPulse — File Sync"
            : showDuplicates ? "DiskPulse — Duplicate Finder"
            : "DiskPulse — Disk Scanner";

        if (showScanner)
            Dispatcher.BeginInvoke(RestorePanelSizes, DispatcherPriority.Loaded);

        if (persist)
        {
            var settings = UiSettingsStore.Load();
            UiSettingsStore.Save(settings with { LastMode = mode });
        }
    }

    private McpServerController StartMcpServer()
    {
        var settings = McpSettingsStore.Load();
        var controller = new McpServerController(settings);
        if (settings.Enabled)
        {
            controller.Apply(settings);
            if (!controller.IsRunning)
                _notifications.Show("MCP server could not start", controller.LastError ?? "Unknown error.");
        }
        return controller;
    }

    private void SettingsMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (RecentlyClosedMenu()) return;
        RefreshMcpMenu();
        HelpMenuPopup.IsOpen = false;
        SettingsMenuPopup.IsOpen = true;
    }

    private void HelpMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (RecentlyClosedMenu()) return;
        SettingsMenuPopup.IsOpen = false;
        HelpMenuPopup.IsOpen = true;
    }

    // A StaysOpen=false popup closes on the mouse-down that precedes the button's Click, so a
    // second click on the same button would immediately reopen it. Ignore that Click.
    private bool RecentlyClosedMenu() => (DateTime.UtcNow - _lastMenuClosedUtc).TotalMilliseconds < 250;

    private void MenuPopup_Closed(object? sender, EventArgs e) => _lastMenuClosedUtc = DateTime.UtcNow;

    private void MenuPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || sender is not System.Windows.Controls.Primitives.Popup popup) return;
        popup.IsOpen = false;
        e.Handled = true;
    }

    private void CloseMenus()
    {
        SettingsMenuPopup.IsOpen = false;
        HelpMenuPopup.IsOpen = false;
    }

    private void RefreshMcpMenu()
    {
        var settings = _mcp.Settings;
        McpToggleCheck.Visibility = settings.Enabled ? Visibility.Visible : Visibility.Hidden;
        McpMenuStatusText.Text = _mcp.StatusText;
    }

    private void McpToggle_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var next = _mcp.Settings with { Enabled = !_mcp.Settings.Enabled };
        McpSettingsStore.Save(next);
        _mcp.Apply(next);
        if (next.Enabled && !_mcp.IsRunning)
            MessageBox.Show(this, $"The MCP server could not start: {_mcp.LastError}", "MCP server",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (next.Enabled)
            _notifications.Show("MCP server started", _mcp.Settings.ToOptions().Endpoint);
        else
            _notifications.Show("MCP server stopped", "AI assistants can no longer connect to DiskPulse.");
    }

    private void McpSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        new McpSettingsWindow(_mcp) { Owner = this }.ShowDialog();
    }

    private void CopyMcpConfig_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        try
        {
            Clipboard.SetText(_mcp.Settings.BuildClientConfiguration());
            _notifications.Show("MCP configuration copied",
                _mcp.IsRunning ? "Paste it into your MCP client's configuration." : "Paste it into your MCP client, then enable the server.");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            AppLog.Warn("Mcp", "Could not copy the MCP configuration to the clipboard", ex);
            MessageBox.Show(this, "The clipboard is busy. Try again.", "MCP server", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        try
        {
            Directory.CreateDirectory(McpSettingsStore.SettingsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(McpSettingsStore.SettingsDirectory)
            { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("App", $"Could not open {McpSettingsStore.SettingsDirectory}", ex);
            MessageBox.Show(this, $"Could not open the folder: {ex.Message}", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var path = AppLog.CurrentPath;
        AppLog.Info("App", "Log opened from the Help menu.");
        try
        {
            if (!File.Exists(path))
            {
                MessageBox.Show(this, $"No log has been written yet.\n\n{path}", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("App", $"Could not open the log {path}", ex);
            MessageBox.Show(this, $"Could not open the log: {ex.Message}\n\n{path}", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        try
        {
            Directory.CreateDirectory(AppLog.Directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppLog.Directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("App", $"Could not open the log folder {AppLog.Directory}", ex);
            MessageBox.Show(this, $"Could not open the log folder: {ex.Message}", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HelpLink_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (sender is Button { Tag: string url } && url.StartsWith("https://github.com/baebranch/disk_pulse", StringComparison.Ordinal))
            OpenLink(url);
    }

    private void OpenLink(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            AppLog.Error("App", $"Could not open {url}", ex);
            MessageBox.Show(this, $"Could not open {url}: {ex.Message}", "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        new AboutWindow(_mcp.StatusText) { Owner = this }.ShowDialog();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            e.Handled = true;
            OpenLink("https://github.com/baebranch/disk_pulse#readme");
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeRestoreButton is null) return;
        var maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            var resizeFrame = SystemParameters.WindowResizeBorderThickness;
            var paddedBorder = SystemParameters.WindowNonClientFrameThickness.Left;
            RootLayout.Margin = new Thickness(
                resizeFrame.Left + paddedBorder,
                resizeFrame.Top + paddedBorder,
                resizeFrame.Right + paddedBorder,
                resizeFrame.Bottom + paddedBorder);
        }
        else
        {
            RootLayout.Margin = new Thickness(0);
        }
        MaximizeRestoreButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeRestoreButton.ToolTip = maximized ? "Restore" : "Maximize";
    }

    private void RestoreTheme()
    {
        var themeMode = UiSettingsStore.Load().ThemeMode;
        _updatingThemePicker = true;
        try
        {
            ThemePicker.SelectedIndex = themeMode switch
            {
                "Light" => 1,
                "Dark" => 2,
                _ => 0
            };
        }
        finally
        {
            _updatingThemePicker = false;
        }

        ApplyTheme();
    }

    private void ThemePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingThemePicker || ThemePicker?.SelectedItem is not ComboBoxItem item) return;

        ApplyTheme();
        var selected = item.Content?.ToString();
        var themeMode = selected is "Light" or "Dark" ? selected : "System";
        var settings = UiSettingsStore.Load();
        UiSettingsStore.Save(settings with { ThemeMode = themeMode });
    }

    private void ApplyTheme()
    {
        if (ThemePicker?.SelectedItem is not ComboBoxItem item) return;
        var requested = item.Content?.ToString();
        _isDarkTheme = requested == "Dark" || (requested == "System" && IsSystemDark());

        if (_isDarkTheme)
            SetThemeBrushes("#11161C", "#1A222B", "#222D38", "#F3F6F8", "#AEBBC8", "#3D4A58", "#151C24", "#294F73", "#4CA6E8", "#FFFFFF");
        else
            SetThemeBrushes("#F3F6F9", "#FFFFFF", "#E9EFF5", "#17212B", "#526273", "#C3CED9", "#FFFFFF", "#D8EAF9", "#0F6CBD", "#FFFFFF");

        Application.Current.Resources["IsDarkTheme"] = _isDarkTheme;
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

    private const int DwmWindowCornerPreference = 33;
    private const int DwmWindowCornerRound = 2;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo || lParam == IntPtr.Zero) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return IntPtr.Zero;

        var bounds = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        bounds.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.MonitorArea.Left;
        bounds.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.MonitorArea.Top;
        bounds.MaxSize.X = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
        bounds.MaxSize.Y = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        Marshal.StructureToPtr(bounds, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    private void UpdateNativeTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var enabled = _isDarkTheme ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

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
