using DiskPulse.Sync;
using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DiskPulse.App;

public sealed class SyncCompletedEventArgs(int completedActions, int warningCount) : EventArgs
{
    public int CompletedActions { get; } = completedActions;
    public int WarningCount { get; } = warningCount;
}

public sealed class SyncProgressChangedEventArgs(
    string status, string progressLabel, bool isVisible, bool isIndeterminate, double value,
    bool isPaused = false) : EventArgs
{
    public bool IsPaused { get; } = isPaused;
    public string Status { get; } = status;
    public string ProgressLabel { get; } = progressLabel;
    public bool IsVisible { get; } = isVisible;
    public bool IsIndeterminate { get; } = isIndeterminate;
    public double Value { get; } = value;
}

public partial class SyncView : UserControl
{
    private const int MaximumDisplayedRows = 10_000;
    private const int MaximumPendingRows = MaximumDisplayedRows;
    private const int ActivityRowsPerTick = 500;
    private const int ListRefreshIntervalMilliseconds = 250;
    private readonly VersionedMirrorEngine _engine = new();
    private readonly BulkObservableCollection<SyncListRow> _planRows = [];
    private readonly ConcurrentQueue<SyncListRow> _pendingRows = new();
    private CancellationTokenSource? _operationCancellation;
    private SyncPauseController? _pauseController;
    private SyncPlan? _plan;
    private readonly Stopwatch _operationStopwatch = new();
    private readonly DispatcherTimer _operationTimer;
    private readonly object _progressStateLock = new();
    private string _status = "No preview has been created.";
    private double _progressValue;
    private bool _progressVisible;
    private bool _progressIndeterminate;
    private bool _progressHasPercentage;
    private bool _progressIsEstimate;
    private bool _showDiscoveryCount;
    private bool _isStreamingSync;
    private volatile bool _isPaused;
    private bool _currentFileProgressActive;
    private long _lastListRefreshAt;
    private long _filesDiscovered;
    private long _directoriesDiscovered;
    private long _filesProcessed;
    private int _pendingRowCount;
    public event EventHandler<SyncCompletedEventArgs>? SyncCompleted;
    public event EventHandler<SyncProgressChangedEventArgs>? SyncProgressChanged;
    // XAML raises TextChanged/Checked events while InitializeComponent is still constructing
    // named controls, so suppress persistence until every field has been assigned.
    private bool _loadingSettings = true;

    public SyncView()
    {
        InitializeComponent();
        PlanList.ItemsSource = _planRows;
        _operationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _operationTimer.Tick += (_, _) =>
        {
            var now = Environment.TickCount64;
            if (now - _lastListRefreshAt >= ListRefreshIntervalMilliseconds)
            {
                _lastListRefreshAt = now;
                DrainActivityRows();
            }
            RaiseSyncProgressChanged();
        };
        LoadSettings();
    }

    public void CancelOperation() => _operationCancellation?.Cancel();

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            var settings = SyncSettingsStore.Load();
            SourcePathBox.Text = settings.SourcePath;
            DestinationPathBox.Text = settings.DestinationPath;
            RetentionDaysBox.Text = settings.RetentionDays.ToString();
            VerifyCopiesCheck.IsChecked = settings.VerifyCopiedFiles;
        }
        finally
        {
            _loadingSettings = false;
            InvalidatePlan();
        }
    }

    private void SaveSettings()
    {
        if (!int.TryParse(RetentionDaysBox.Text, out var retentionDays)) retentionDays = 30;
        SyncSettingsStore.Save(new SyncSettings(
            1, SourcePathBox.Text.Trim(), DestinationPathBox.Text.Trim(),
            Math.Clamp(retentionDays, 1, 3650), VerifyCopiesCheck.IsChecked == true));
    }

    private void SyncInput_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        InvalidatePlan();
        SaveSettings();
    }

    private void InvalidatePlan()
    {
        _plan = null;
        if (PlanList is not null) _planRows.Clear();
        ClearPendingRows();
        if (PlanSummaryText is not null)
            PlanSummaryText.Text = "Choose source and destination folders, then preview or start the mirror.";
        UpdateCommandStates();
    }

    private void UpdateCommandStates()
    {
        if (StartSyncButton is null || PreviewButton is null) return;
        var isIdle = _operationCancellation is null;
        PreviewButton.IsEnabled = isIdle;
        StartSyncButton.IsEnabled = isIdle &&
            !string.IsNullOrWhiteSpace(SourcePathBox.Text) &&
            !string.IsNullOrWhiteSpace(DestinationPathBox.Text);
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseFolder("Choose the authoritative source folder", SourcePathBox.Text) is { } path)
            SourcePathBox.Text = path;
    }

    private void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseFolder("Choose the active mirror destination", DestinationPathBox.Text) is { } path)
            DestinationPathBox.Text = path;
    }

    private string? ChooseFolder(string title, string initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false,
            InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : null
        };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    private SyncRequest BuildRequest()
    {
        if (!int.TryParse(RetentionDaysBox.Text, out var retentionDays) || retentionDays is < 1 or > 3650)
            throw new InvalidOperationException("History retention must be between 1 and 3650 days.");
        return new SyncRequest(SourcePathBox.Text.Trim(), DestinationPathBox.Text.Trim(),
            retentionDays, VerifyCopiesCheck.IsChecked == true);
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        CancellationTokenSource? cts = null;
        try
        {
            var request = BuildRequest();
            cts = BeginOperation("Comparing source and destination…", showDiscoveryCount: true);
            PrepareLiveActivity("Discovering files…");
            var plan = await _engine.PlanAsync(request, CreateProgress(),
                CreateDiscoveryProgress(), cts.Token);
            _plan = plan;
            Interlocked.Exchange(ref _filesDiscovered, plan.TotalFilesDiscovered);
            Interlocked.Exchange(ref _directoriesDiscovered, plan.TotalDirectoriesDiscovered);
            ClearPendingRows();
            _planRows.ReplaceAll(plan.Actions
                .TakeLast(MaximumDisplayedRows)
                .Reverse()
                .Select(action => (SyncListRow)new SyncActionRow(action)));
            OpenHistoryButton.IsEnabled = Directory.Exists(plan.HistoryRoot);
            ShowPlanSummary(plan);
            _showDiscoveryCount = false;

            if (!plan.IsReady)
            {
                SetStatus(string.Join("  ", plan.Blockers.Take(3)));
                return;
            }

            SetStatus(plan.Actions.IsEmpty
                ? "The destination already matches the source."
                : "Preview complete. Review the actions or start the sync.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Preview cancelled.");
        }
        catch (Exception ex)
        {
            DiskPulse.Core.AppLog.Error("Sync", "Could not create the sync preview", ex);
            SetStatus($"Could not create preview: {ex.Message}");
        }
        finally
        {
            EndOperation(cts);
        }
    }

    private void ShowPlanSummary(SyncPlan plan)
    {
        var displayNote = $" · showing latest {Math.Min(plan.Actions.Length, MaximumDisplayedRows):N0} " +
                          "file-sync actions";
        var discoverySummary = $"{plan.TotalFilesDiscovered:N0} files · " +
                               $"{plan.TotalDirectoriesDiscovered:N0} directories discovered";
        if (!plan.IsReady)
        {
            PlanSummaryText.Text = $"Preview blocked — {plan.Blockers.Length:N0} issue(s) must be resolved · " +
                                   $"{discoverySummary}{displayNote}";
            return;
        }

        var copies = plan.Actions.Count(action => action.Kind == SyncActionKind.CopyFile);
        var updates = plan.Actions.Count(action => action.Kind is SyncActionKind.UpdateFile or SyncActionKind.ReplaceDirectoryWithFile);
        var deletions = plan.Actions.Count(action => action.Kind is SyncActionKind.ArchiveDeletedFile or SyncActionKind.ArchiveDeletedDirectory);
        PlanSummaryText.Text = $"{copies:N0} new · {updates:N0} updated · {deletions:N0} deleted · " +
                               $"{FormatBytes(plan.TotalBytesToCopy)} to copy · {discoverySummary}{displayNote}";
    }

    private async void StartSync_Click(object sender, RoutedEventArgs e)
    {
        CancellationTokenSource? cts = null;
        try
        {
            var request = BuildRequest();
            var preview = _plan;
            if (preview is not null)
            {
                if (!preview.IsReady)
                {
                    SetStatus(string.Join("  ", preview.Blockers.Take(3)));
                    return;
                }
                if (!ConfirmDestructiveActions(preview))
                {
                    SetStatus("Sync cancelled before changes were made.");
                    return;
                }
                _engine.ValidateAvailableSpace(preview);
            }
            else if (!ConfirmStreamingSync())
            {
                SetStatus("Sync cancelled before changes were made.");
                return;
            }

            cts = BeginOperation("Discovering and synchronizing…", showDiscoveryCount: true);
            _isStreamingSync = true;
            var pauseController = _pauseController = new SyncPauseController();
            _isPaused = false;
            PauseButton.Content = "Pause";
            PauseButton.IsEnabled = true;
            _progressHasPercentage = true;
            _progressIsEstimate = false;
            _progressValue = 0;
            PublishSyncProgress(isVisible: true, isIndeterminate: false);
            PrepareLiveActivity("Discovering and synchronizing files…");
            await Dispatcher.Yield(DispatcherPriority.Render);
            // The streaming engine can perform substantial synchronous enumeration before a
            // channel write has to wait. Start it on the thread pool so that work never occupies
            // the WPF dispatcher and the elapsed timer/progress controls continue rendering.
            var engineProgress = CreateProgress();
            var discoveryProgress = CreateDiscoveryProgress();
            var activityProgress = CreateActivityProgress();
            var result = await Task.Run(() => _engine.ExecuteStreamingAsync(request, engineProgress,
                discoveryProgress, activityProgress, cts.Token, pauseController), cts.Token);
            DrainActivityRows(MaximumPendingRows);
            if ((result.Completed || result.Cancelled) &&
                (!result.Warnings.IsEmpty || result.SkippedFiles > 0))
            {
                _planRows.PrependRangeAndTrim(
                    [new SyncCompletionWarningRow(result.SkippedFiles, result.Warnings.Length)],
                    MaximumDisplayedRows);
            }
            _showDiscoveryCount = false;
            OpenHistoryButton.IsEnabled = result.HistoryRunPath is not null;
            if (result.Cancelled)
            {
                SetStatus($"Sync cancelled after {result.CompletedActions:N0} action(s) · " +
                          $"{result.SkippedFiles:N0} file(s) skipped safely · " +
                          $"{result.Warnings.Length:N0} warning(s). " +
                          (result.Warnings.IsEmpty && result.SkippedFiles == 0
                              ? string.Empty
                              : "Review the file event panel. ") +
                          "Completed changes were retained. Start Sync again to recheck existing files and " +
                          "copy only unmatched files from the beginning.");
                PlanSummaryText.Text = $"Sync cancelled · {result.CompletedActions:N0} action(s) · " +
                                       $"{result.SkippedFiles:N0} skipped safely · " +
                                       $"{result.Warnings.Length:N0} warning(s) · " +
                                       $"showing latest {_planRows.Count:N0} file-sync events";
            }
            else if (result.Completed)
            {
                SetStatus($"Sync complete — {result.CompletedActions:N0} action(s) · " +
                          $"{result.SkippedFiles:N0} file(s) skipped safely · " +
                          $"{result.Warnings.Length:N0} warning(s). " +
                          (result.Warnings.IsEmpty && result.SkippedFiles == 0
                              ? string.Empty
                              : "Review the file event panel."));
                PlanSummaryText.Text = $"Sync complete · {result.CompletedActions:N0} action(s) · " +
                                       $"{result.SkippedFiles:N0} skipped safely · " +
                                       $"{result.Warnings.Length:N0} warning(s) · " +
                                       $"{Interlocked.Read(ref _directoriesDiscovered):N0} directories discovered · " +
                                       $"showing latest {_planRows.Count:N0} file-sync events";
                SyncCompleted?.Invoke(this, new SyncCompletedEventArgs(
                    result.CompletedActions, result.Warnings.Length));
            }
            else
            {
                SetStatus("Sync stopped before completion.");
            }
            _plan = null;
        }
        catch (OperationCanceledException)
        {
            _showDiscoveryCount = false;
            SetStatus("Sync cancelled before changes were made. Start Sync again to recheck the destination.");
            _plan = null;
        }
        catch (Exception ex)
        {
            DiskPulse.Core.AppLog.Error("Sync", "Sync stopped", ex);
            _showDiscoveryCount = false;
            SetStatus($"Sync stopped safely: {ex.Message}");
            _plan = null;
        }
        finally
        {
            EndOperation(cts);
            _isStreamingSync = false;
        }
    }

    private bool ConfirmDestructiveActions(SyncPlan plan)
    {
        if (plan.DestructiveActionCount <= 0) return true;

        var destructivePercentage = plan.DestructiveActionCount * 100d / plan.Actions.Length;
        var warning = $"This sync will archive and replace or remove {plan.DestructiveActionCount:N0} destination item(s). " +
                      "They remain recoverable from History until retention cleanup.";
        if (destructivePercentage >= 50)
            warning += $"\n\nWarning: {destructivePercentage:N0}% of planned actions change or remove existing destination content.";
        warning += "\n\nContinue?";
        return MessageBox.Show(Window.GetWindow(this), warning, "Confirm versioned mirror",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private bool ConfirmStreamingSync()
    {
        const string warning = "This sync will begin copying while files are discovered. " +
                               "Files replaced or removed from the destination are retained in History.\n\n" +
                               "Because no preview was created, the total space requirement is not known in advance. " +
                               "Available space will be checked before each file is copied.\n\nContinue?";
        return MessageBox.Show(Window.GetWindow(this), warning, "Confirm streaming mirror",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private CancellationTokenSource BeginOperation(string status, bool showDiscoveryCount = false)
    {
        _operationCancellation?.Cancel();
        var cts = _operationCancellation = new CancellationTokenSource();
        SetInputsEnabled(false);
        PreviewButton.IsEnabled = false;
        StartSyncButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        PauseButton.Content = "Pause";
        PauseButton.IsEnabled = false;
        _pauseController = null;
        _isPaused = false;
        _progressValue = 0;
        _progressHasPercentage = false;
        _progressIsEstimate = false;
        _showDiscoveryCount = showDiscoveryCount;
        _isStreamingSync = false;
        _currentFileProgressActive = false;
        _lastListRefreshAt = Environment.TickCount64;
        Interlocked.Exchange(ref _filesDiscovered, 0);
        Interlocked.Exchange(ref _directoriesDiscovered, 0);
        Interlocked.Exchange(ref _filesProcessed, 0);
        _status = status;
        _operationStopwatch.Restart();
        _operationTimer.Start();
        PublishSyncProgress(isVisible: true, isIndeterminate: true);
        return cts;
    }

    private void EndOperation(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        if (ReferenceEquals(_operationCancellation, cts))
        {
            _pauseController?.Resume();
            _pauseController = null;
            _isPaused = false;
            PauseButton.Content = "Pause";
            PauseButton.IsEnabled = false;
            DrainActivityRows(MaximumPendingRows, updateHeader: false);
            _operationCancellation = null;
            SetInputsEnabled(true);
            CancelButton.IsEnabled = false;
            _operationTimer.Stop();
            _operationStopwatch.Stop();
            UpdateCommandStates();
            PublishSyncProgress(isVisible: true, isIndeterminate: false);
        }
        cts.Dispose();
    }

    private void SetInputsEnabled(bool enabled)
    {
        SourcePathBox.IsEnabled = enabled;
        DestinationPathBox.IsEnabled = enabled;
        BrowseSourceButton.IsEnabled = enabled;
        BrowseDestinationButton.IsEnabled = enabled;
        RetentionDaysBox.IsEnabled = enabled;
        VerifyCopiesCheck.IsEnabled = enabled;
    }

    private IProgress<SyncProgress> CreateProgress() => new DirectProgress<SyncProgress>(progress =>
    {
        // Engine callbacks can arrive rapidly and concurrently from copy workers. Coalesce them
        // into state only; the 250 ms UI timer publishes the latest snapshot on the dispatcher.
        lock (_progressStateLock)
        {
            if (!_isPaused)
            {
                _status = string.IsNullOrEmpty(progress.CurrentPath)
                    ? progress.Phase
                    : $"{progress.Phase}: {progress.CurrentPath}";
            }
            if (progress.FilesDiscovered > Interlocked.Read(ref _filesDiscovered))
                Interlocked.Exchange(ref _filesDiscovered, progress.FilesDiscovered);
            if (progress.DirectoriesDiscovered > Interlocked.Read(ref _directoriesDiscovered))
                Interlocked.Exchange(ref _directoriesDiscovered, progress.DirectoriesDiscovered);
            if (progress.FilesProcessed > Interlocked.Read(ref _filesProcessed))
                Interlocked.Exchange(ref _filesProcessed, progress.FilesProcessed);

            if (progress.OverallPercent is double overallPercent)
            {
                _currentFileProgressActive = false;
                _progressHasPercentage = true;
                _progressIsEstimate = progress.IsEstimate;
                _progressValue = Math.Clamp(overallPercent, 0, 100);
                _progressVisible = true;
                _progressIndeterminate = false;
                return;
            }

            if (progress.CurrentFileTotalBytes > 0)
            {
                _currentFileProgressActive = true;
                _progressHasPercentage = true;
                _progressIsEstimate = false;
                _progressValue = Math.Clamp(
                    progress.CurrentFileBytes * 100d / progress.CurrentFileTotalBytes, 0, 100);
                _progressVisible = true;
                _progressIndeterminate = false;
                return;
            }

            if (progress.TotalActions <= 0)
            {
                _progressVisible = true;
                _progressIndeterminate = !_currentFileProgressActive;
                return;
            }

            _progressHasPercentage = true;
            _progressIsEstimate = false;
            _progressValue = Math.Clamp(progress.CompletedActions * 100d / progress.TotalActions, 0, 100);
            _progressVisible = true;
            _progressIndeterminate = false;
        }
    });

    private IProgress<SyncDiscovery> CreateDiscoveryProgress() =>
        new DirectProgress<SyncDiscovery>(QueueDiscovery);

    private IProgress<SyncActivity> CreateActivityProgress() =>
        new DirectProgress<SyncActivity>(QueueSyncActivity);

    private void PrepareLiveActivity(string summary)
    {
        _planRows.Clear();
        ClearPendingRows();
        PlanSummaryText.Text = summary;
    }

    private void QueueDiscovery(SyncDiscovery discovery)
    {
        Interlocked.Exchange(ref _filesDiscovered, discovery.TotalFilesDiscovered);
        QueueRow(new SyncDiscoveryRow(discovery));
    }

    private void QueueSyncActivity(SyncActivity activity) =>
        QueueRow(new SyncActivityRow(activity));

    private void QueueRow(SyncListRow row)
    {
        var count = Interlocked.Increment(ref _pendingRowCount);
        _pendingRows.Enqueue(row);
        while (count > MaximumPendingRows && _pendingRows.TryDequeue(out _))
            count = Interlocked.Decrement(ref _pendingRowCount);
    }

    private void DrainActivityRows(
        int maximumRows = ActivityRowsPerTick,
        bool updateHeader = true)
    {
        var rows = new List<SyncListRow>(maximumRows);
        while (rows.Count < maximumRows && _pendingRows.TryDequeue(out var row))
        {
            Interlocked.Decrement(ref _pendingRowCount);
            rows.Add(row);
        }

        if (rows.Count > 0)
            _planRows.PrependRangeAndTrim(rows, MaximumDisplayedRows);

        if (!updateHeader || _operationCancellation is null) return;
        if (_isStreamingSync)
        {
            var discovered = Interlocked.Read(ref _filesDiscovered);
            var directories = Interlocked.Read(ref _directoriesDiscovered);
            var processed = Interlocked.Read(ref _filesProcessed);
            var percentage = discovered > 0
                ? Math.Clamp(processed * 100d / discovered, 0, 99)
                : 0;
            PlanSummaryText.Text = $"{(_isPaused ? "Paused" : "Synchronizing")} · " +
                                   $"{processed:N0}/{discovered:N0} files processed · " +
                                   $"{directories:N0} directories discovered · {percentage:N0}% · " +
                                   $"showing latest {_planRows.Count:N0} file-sync events";
        }
        else if (_showDiscoveryCount)
        {
            var discovered = Interlocked.Read(ref _filesDiscovered);
            var directories = Interlocked.Read(ref _directoriesDiscovered);
            PlanSummaryText.Text = $"{discovered:N0} files · {directories:N0} directories discovered · " +
                                   $"showing latest {_planRows.Count:N0} file-discovery events";
        }
    }

    private void ClearPendingRows()
    {
        while (_pendingRows.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _pendingRowCount, 0);
    }

    private void SetStatus(string status)
    {
        _status = status;
        RaiseSyncProgressChanged();
    }

    private void PublishSyncProgress(bool isVisible, bool isIndeterminate)
    {
        _progressVisible = isVisible;
        _progressIndeterminate = isIndeterminate;
        RaiseSyncProgressChanged();
    }

    private void RaiseSyncProgressChanged()
    {
        SyncProgressChangedEventArgs snapshot;
        lock (_progressStateLock)
        {
            var displayValue = _progressValue;
            if (_isStreamingSync)
            {
                var discovered = Interlocked.Read(ref _filesDiscovered);
                var processed = Interlocked.Read(ref _filesProcessed);
                displayValue = discovered > 0
                    ? Math.Clamp(processed * 100d / discovered, 0,
                        _operationCancellation is null ? 100 : 99)
                    : 0;
            }
            snapshot = new SyncProgressChangedEventArgs(
                _status, BuildProgressLabel(displayValue), _progressVisible,
                _progressIndeterminate, displayValue, _isPaused);
        }
        SyncProgressChanged?.Invoke(this, snapshot);
    }

    private string BuildProgressLabel(double displayValue)
    {
        var elapsed = _operationStopwatch.Elapsed;
        var label = $"Elapsed {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        if (_progressHasPercentage)
            label += _progressIsEstimate ? $" · ~{displayValue:N0}%" : $" · {displayValue:N0}%";
        if (_isPaused) label += " · Paused";
        if (_isStreamingSync)
        {
            var processed = Interlocked.Read(ref _filesProcessed);
            var discovered = Interlocked.Read(ref _filesDiscovered);
            label += $" · {processed:N0}/{discovered:N0} files processed";
        }
        else if (_showDiscoveryCount)
        {
            label += $" · {Interlocked.Read(ref _filesDiscovered):N0} files discovered";
        }
        return label;
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        var controller = _pauseController;
        if (!_isStreamingSync || controller is null) return;

        if (controller.IsPaused)
        {
            controller.Resume();
            _isPaused = false;
            PauseButton.Content = "Pause";
            SetStatus("Resuming sync…");
        }
        else
        {
            controller.Pause();
            _isPaused = true;
            PauseButton.Content = "Resume";
            SetStatus("Sync paused. Cancel remains available.");
        }
        DrainActivityRows(0);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelOperation();

    private void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var history = _plan?.HistoryRoot ?? _engine.GetHistoryRoot(BuildRequest());
            if (!Directory.Exists(history))
            {
                SetStatus("No retained history exists for this source and destination yet.");
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{history}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiskPulse.Core.AppLog.Error("Sync", "Could not open the History folder", ex);
            SetStatus($"Could not open history: {ex.Message}");
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return $"{value:N1} {units[index]}";
    }

    private abstract class SyncListRow
    {
        public abstract string Action { get; }
        public abstract string RelativePath { get; }
        public abstract string Size { get; }
        public abstract string Result { get; }
        public virtual string? UpdateKey => null;
        public virtual bool HasProgress => false;
        public virtual double ProgressValue => 0;
    }

    private sealed class SyncCompletionWarningRow(long skippedFiles, int warningCount) : SyncListRow
    {
        public override string Action => "Sync warning summary";
        public override string RelativePath => skippedFiles > 0
            ? $"{skippedFiles:N0} file(s) skipped safely · {warningCount:N0} warning(s)"
            : $"{warningCount:N0} warning(s) require review";
        public override string Size => "—";
        public override string Result =>
            "Review skipped events; matching destination files were preserved";
        public override string UpdateKey => "sync:completion-warning";
    }

    private sealed class SyncDiscoveryRow(SyncDiscovery discovery) : SyncListRow
    {
        public override string Action => discovery.Side == SyncInventorySide.Source
            ? "Source file" : "Destination file";
        public override string RelativePath => discovery.RelativePath;
        public override string Size => FormatBytes(discovery.Length);
        public override string Result => "Discovered";
    }

    private class SyncActionRow(SyncAction action) : SyncListRow
    {
        public override string Action => action.Kind switch
        {
            SyncActionKind.CreateDirectory => "Create folder",
            SyncActionKind.CopyFile => "Copy new file",
            SyncActionKind.UpdateFile => "Update file",
            SyncActionKind.ArchiveDeletedFile => "Delete file",
            SyncActionKind.ArchiveDeletedDirectory => "Delete folder",
            SyncActionKind.ReplaceFileWithDirectory => "Replace with folder",
            SyncActionKind.ReplaceDirectoryWithFile => "Replace with file",
            _ => action.Kind.ToString()
        };
        public override string RelativePath => action.RelativePath;
        public override string Size => action.BytesToCopy > 0 ? FormatBytes(action.BytesToCopy) : "—";
        public override string Result => action.Kind switch
        {
            SyncActionKind.UpdateFile or SyncActionKind.ReplaceFileWithDirectory or
            SyncActionKind.ReplaceDirectoryWithFile => "Previous version retained",
            SyncActionKind.ArchiveDeletedFile or SyncActionKind.ArchiveDeletedDirectory => "Moved to History",
            _ => "Added to destination"
        };
    }

    private sealed class SyncActivityRow(SyncActivity activity) : SyncActionRow(activity.Action)
    {
        public override string UpdateKey => $"sync:{activity.Action.Kind}:{activity.Action.RelativePath}";
        public override bool HasProgress => activity.State == SyncActivityState.InProgress &&
                                            activity.CurrentFileTotalBytes > 0;
        public override double ProgressValue => HasProgress
            ? Math.Clamp(activity.CurrentFileBytes * 100d / activity.CurrentFileTotalBytes, 0, 100)
            : 100;
        public override string Result => activity.State switch
        {
            SyncActivityState.Completed => "Completed",
            SyncActivityState.Skipped => "Skipped safely",
            _ => $"{activity.CurrentFileStage} · {ProgressValue:N0}%"
        };
    }

    private sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class BulkObservableCollection<T> : ObservableCollection<T> where T : SyncListRow
    {
        public void PrependRangeAndTrim(IEnumerable<T> items, int maximumCount)
        {
            var incoming = items.ToList();
            if (incoming.Count == 0 || maximumCount <= 0) return;

            var lastIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < incoming.Count; index++)
            {
                if (incoming[index].UpdateKey is { } key) lastIndexByKey[key] = index;
            }

            var compact = new List<T>(Math.Min(incoming.Count, maximumCount));
            for (var index = incoming.Count - 1; index >= 0 && compact.Count < maximumCount; index--)
            {
                var key = incoming[index].UpdateKey;
                if (key is null || lastIndexByKey[key] == index) compact.Add(incoming[index]);
            }

            var updatedKeys = compact
                .Select(item => item.UpdateKey)
                .Where(key => key is not null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = Count - 1; index >= 0; index--)
            {
                if (this[index].UpdateKey is { } key && updatedKeys.Contains(key))
                    RemoveAt(index);
            }

            while (Count > Math.Max(0, maximumCount - compact.Count))
                RemoveAt(Count - 1);

            // compact is newest-first. Insert in reverse so the final collection remains
            // newest-first without clearing or resetting the existing virtualized view.
            for (var index = compact.Count - 1; index >= 0; index--)
                Insert(0, compact[index]);
        }

        public void ReplaceAll(IEnumerable<T> items)
        {
            Items.Clear();
            foreach (var item in items) Items.Add(item);
            RaiseReset();
        }

        private void RaiseReset()
        {
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
