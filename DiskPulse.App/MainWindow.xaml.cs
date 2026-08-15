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
    private CancellationTokenSource? _scanCancellation;
    private LiveScan? _liveScan;
    private ScanNode? _current;
    private HwndSource? _windowSource;
    private bool _isDarkTheme;

    public MainWindow()
    {
        InitializeComponent();
        _drives = DiskScanner.DiscoverDrives().Where(d => d.IsReady).Select((d, i) => new DriveItem(d, i == 0)).ToList();
        DriveList.ItemsSource = _drives;
        SpaceChart.SyncRoot = _scanner.SyncRoot;
        SourceInitialized += OnSourceInitialized;
        SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        Closed += OnWindowClosed;
        ApplyTheme();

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
        SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
        _windowSource?.RemoveHook(WindowMessageHook);
        _windowSource = null;
    }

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
        await StartScanAsync(roots);
    }

    private async void RefreshCurrent_Click(object sender, RoutedEventArgs e)
    {
        var target = _current?.FullPath;
        if (string.IsNullOrEmpty(target)) { StatusText.Text = "Navigate to a specific directory before refreshing."; return; }
        await StartScanAsync([target]);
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
        if (_liveScan?.Root is { } root) NavigateTo(root);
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
        NavigateTo(live.Root);
        StatusText.Text = $"Scanning {(paths.Count == 1 ? paths[0] : $"{paths.Count} locations")}…";
        _liveTimer.Start();

        try { await live.Completion; }
        catch (OperationCanceledException) { /* surfaced via status text below */ }
        finally
        {
            if (ReferenceEquals(_liveScan, live))
            {
                _liveTimer.Stop();
                RenderLiveState();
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
            lock (_scanner.SyncRoot)
                StatusText.Text = $"Scan complete — {live.Summary.FilesVisited:N0} files, {live.Summary.InaccessibleEntries:N0} inaccessible entries.";
        }
    }

    /// <summary>Redraws the focused chart and refreshes its directory list while the scanner
    /// continues populating that portion of the tree.</summary>
    private void RenderLiveState()
    {
        if (_current is null) return;
        SpaceChart.InvalidateVisual();
        lock (_scanner.SyncRoot) SummaryText.Text = BuildSummary(_current);
        RefreshItems();
    }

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
        RootButton.IsEnabled = _liveScan is not null && !ReferenceEquals(node, _liveScan.Root);
        RefreshItems();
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
                    "Type" => node => node.IsInaccessible ? "Access denied" : node.IsDirectory ? "Folder" : "File",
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
        var fullPath = Path.GetFullPath(folderPath);
        var item = _drives.FirstOrDefault(d => d.IsSessionFolder &&
            string.Equals(d.RootPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            item = DriveItem.ForSessionFolder(fullPath);
            _drives.Add(item);
        }

        // Browse has always scanned only the chosen folder. Mirror that behavior in the sidebar.
        foreach (var location in _drives) location.IsSelected = ReferenceEquals(location, item);
        ApplyDriveFilter();
        return item;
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
        public string Type => node.IsInaccessible ? "Access denied" : node.IsDirectory ? "Folder" : "File";
        public string SizeText => RadialChart.ByteText(node.SizeBytes); public string ItemsText => node.IsDirectory ? $"{node.FileCount + node.DirectoryCount:N0}" : "—";
    }
}
