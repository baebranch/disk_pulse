using DiskPulse.Core;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace DiskPulse.App;

public partial class App : Application
{
    private const string ErrorLogFileName = "startup-error.log";
    private static readonly object ErrorLogLock = new();
    private static int _fatalErrorReported;

    public App()
    {
        AppLog.StartSession("DiskPulse app",
            $"elevated {(Elevation.IsElevated() ? "yes" : "no")} · args [{string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Select(Redact))}]");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // WPF reports binding and resource errors only to the debugger by default. Send them to the log too,
        // so a broken binding in a release build is visible instead of silently showing nothing.
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(new WpfTraceListener("Binding"));
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        PresentationTraceSources.ResourceDictionarySource.Listeners.Add(new WpfTraceListener("Resources"));
        PresentationTraceSources.ResourceDictionarySource.Switch.Level = SourceLevels.Warning;
    }

    // The elevated-restart payload is a scan request, not a secret, but it is long; keep the log readable.
    private static string Redact(string argument) => argument.Length > 80 ? argument[..20] + "…" : argument;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            ReportFatalError("Application startup", exception, showDialog: true);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("Session", $"==== DiskPulse app exiting with code {e.ApplicationExitCode}");
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(
        object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Mark the exception handled before showing UI. MessageBox runs a nested dispatcher loop,
        // so doing this afterward allows the handler to recursively open error dialogs.
        e.Handled = true;
        ReportFatalError("Unhandled UI exception", e.Exception, showDialog: true);
        Shutdown(-1);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception
            ?? new InvalidOperationException($"Unhandled exception object: {e.ExceptionObject}");
        ReportFatalError("Unhandled application exception", exception, showDialog: false);
    }

    /// <summary>A background task failed and nothing awaited it. These are bugs, but not fatal: log and continue.</summary>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("App", "A background task failed and its error was never observed", e.Exception);
        e.SetObserved();
    }

    private static void ReportFatalError(string context, Exception exception, bool showDialog)
    {
        // Keep the first failure and suppress re-entry from nested dispatcher loops or secondary
        // failures during shutdown. The first exception is the useful diagnostic.
        if (Interlocked.Exchange(ref _fatalErrorReported, 1) != 0)
        {
            AppLog.Error("App", $"{context} (after an earlier fatal error)", exception);
            return;
        }

        AppLog.Error("App", $"FATAL {context}", exception);
        var logPath = WriteErrorLog(context, exception);
        if (!showDialog) return;

        try
        {
            MessageBox.Show(
                $"DiskPulse could not continue. Details were written to:\n\n{AppLog.CurrentPath}\n{logPath}",
                "DiskPulse application error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (Exception dialogException)
        {
            // The original failure is already logged; record why it could not also be shown.
            AppLog.Error("App", "Could not show the fatal error dialog", dialogException);
        }
    }

    private static string WriteErrorLog(string context, Exception exception)
    {
        var preferredPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DiskPulse", ErrorLogFileName);

        if (TryAppendError(preferredPath, context, exception)) return preferredPath;

        var fallbackPath = Path.Combine(Path.GetTempPath(), $"DiskPulse-{ErrorLogFileName}");
        TryAppendError(fallbackPath, context, exception);
        return fallbackPath;
    }

    private static bool TryAppendError(string path, string context, Exception exception)
    {
        try
        {
            lock (ErrorLogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var entry = new StringBuilder()
                    .AppendLine(new string('=', 80))
                    .AppendLine($"Time: {DateTimeOffset.Now:O}")
                    .AppendLine($"Context: {context}")
                    .AppendLine($"Executable: {Environment.ProcessPath ?? "Unknown"}")
                    .AppendLine($"OS: {Environment.OSVersion}")
                    .AppendLine($"Runtime: {Environment.Version}")
                    .AppendLine()
                    .AppendLine(exception.ToString())
                    .ToString();
                File.AppendAllText(path, entry);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("App", $"Could not write the fatal error file {path}", ex);
            return false;
        }
    }

    /// <summary>Forwards WPF trace output (binding and resource errors) to the DiskPulse log.</summary>
    private sealed class WpfTraceListener(string area) : TraceListener
    {
        private readonly StringBuilder _pending = new();

        public override void Write(string? message) { lock (_pending) _pending.Append(message); }

        public override void WriteLine(string? message)
        {
            string text;
            lock (_pending)
            {
                text = _pending.Append(message).ToString();
                _pending.Clear();
            }
            if (text.Length > 0) AppLog.Warn("Wpf" + area, text);
        }
    }
}
