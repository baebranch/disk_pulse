using System.Diagnostics;
using System.Text;

namespace DiskPulse.Core;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// The single diagnostic log for every DiskPulse process (app, CLI and MCP). Each day gets its own file in
/// <c>%LOCALAPPDATA%\DiskPulse\logs</c>; files older than <see cref="RetentionDays"/> are removed.
///
/// Rules: every caught exception is written here with its full stack trace, and every early exit that refuses a
/// user's action is written with its reason. Entries are also mirrored to the debugger output. Logging itself never
/// throws; if the file cannot be written the failure goes to the debugger and <see cref="LastWriteFailure"/>.
/// </summary>
public static class AppLog
{
    public const int RetentionDays = 14;
    private const long MaximumFileBytes = 25L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly int ProcessId = Environment.ProcessId;
    private static bool _sessionStarted;
    private static int _failedWrites;

    public static string Directory => Path.Combine(ScanCacheStore.StorageDirectory, "logs");

    /// <summary>The file currently being written. A second file is started if a day's log grows very large.</summary>
    public static string CurrentPath
    {
        get
        {
            var basePath = Path.Combine(Directory, $"diskpulse-{DateTime.Now:yyyyMMdd}.log");
            try
            {
                if (File.Exists(basePath) && new FileInfo(basePath).Length > MaximumFileBytes)
                    return Path.Combine(Directory, $"diskpulse-{DateTime.Now:yyyyMMdd}-2.log");
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"DiskPulse log: could not inspect {basePath}: {ex}"); }
            return basePath;
        }
    }

    /// <summary>The most recent reason the log file could not be written, or null when logging is healthy.</summary>
    public static string? LastWriteFailure { get; private set; }

    public static void Debug(string area, string message) => Write(LogLevel.Debug, area, message, null);
    public static void Info(string area, string message) => Write(LogLevel.Info, area, message, null);
    public static void Warn(string area, string message, Exception? exception = null) => Write(LogLevel.Warn, area, message, exception);
    public static void Error(string area, string message, Exception? exception = null) => Write(LogLevel.Error, area, message, exception);

    /// <summary>Writes a header identifying this process. Call once at startup.</summary>
    public static void StartSession(string component, string? details = null)
    {
        lock (Gate)
        {
            if (_sessionStarted) return;
            _sessionStarted = true;
        }
        var version = typeof(AppLog).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown";
        Info("Session", $"==== {component} started · version {version.Split('+')[0]} · pid {ProcessId} · " +
                        $"{Environment.OSVersion} · .NET {Environment.Version} · {Environment.ProcessPath}" +
                        (details is null ? string.Empty : $" · {details}"));
        DeleteExpiredLogs();
    }

    public static void Write(LogLevel level, string area, string message, Exception? exception)
    {
        var line = new StringBuilder(128)
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fffzzz"))
            .Append(' ').Append(LevelText(level))
            .Append(" [P").Append(ProcessId).Append(" T").Append(Environment.CurrentManagedThreadId).Append("] ")
            .Append(area).Append(": ").Append(message);
        if (exception is not null) line.AppendLine().Append(exception);
        var text = line.ToString();

        System.Diagnostics.Debug.WriteLine(text);
        lock (Gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                // Opened per write with shared access, so the app, CLI and an elevated instance can all append.
                using var stream = new FileStream(CurrentPath, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(text);
                if (_failedWrites > 0)
                {
                    writer.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fffzzz} WARN  [P{ProcessId}] Log: " +
                                     $"{_failedWrites} earlier entr{(_failedWrites == 1 ? "y" : "ies")} could not be written: {LastWriteFailure}");
                    _failedWrites = 0;
                }
                LastWriteFailure = null;
            }
            catch (Exception ex)
            {
                _failedWrites++;
                LastWriteFailure = ex.Message;
                System.Diagnostics.Debug.WriteLine($"DiskPulse log: could not write to {Directory}: {ex}");
            }
        }
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO ",
        LogLevel.Warn => "WARN ",
        _ => "ERROR"
    };

    private static void DeleteExpiredLogs()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return;
            foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "diskpulse-*.log"))
            {
                if (DateTime.Now - File.GetLastWriteTime(path) <= TimeSpan.FromDays(RetentionDays)) continue;
                try { File.Delete(path); }
                catch (Exception ex) { Warn("Log", $"Could not delete expired log {path}", ex); }
            }
        }
        catch (Exception ex) { Warn("Log", "Could not clean up expired logs", ex); }
    }
}

/// <summary>Counts a category of repetitive failures (for example inaccessible folders) and logs the first
/// <c>limit</c> in full, then a single summary, so the log stays readable without hiding that they happened.</summary>
public sealed class LimitedLog(string area, string what, int limit = 100)
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Warn(string message, Exception? exception = null)
    {
        var count = Interlocked.Increment(ref _count);
        if (count <= limit)
            AppLog.Warn(area, exception is null ? message : $"{message}: {exception.GetType().Name}: {exception.Message}");
        else if (count == limit + 1)
            AppLog.Warn(area, $"More than {limit} {what}; further ones are counted but not listed.");
    }

    /// <summary>Writes the total. Call when the operation finishes.</summary>
    public void Summarize()
    {
        var count = Count;
        if (count > 0) AppLog.Warn(area, $"{count:N0} {what} in total.");
    }
}
