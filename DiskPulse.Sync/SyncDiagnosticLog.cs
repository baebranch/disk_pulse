using DiskPulse.Core;

namespace DiskPulse.Sync;

/// <summary>Sync engine diagnostics, written to the shared DiskPulse log in every build (not only Debug).</summary>
internal static class SyncDiagnosticLog
{
    public static void Write(string runId, string message, Exception? exception = null)
    {
        var text = $"[run {runId}] {message}";
        // The engine prefixes each event with a keyword (START, COMPLETE, WARNING, FAILED, HEARTBEAT, ...).
        // Heartbeats are frequent progress snapshots, so they are Debug; problems are never logged below Warn.
        if (message.StartsWith("FAILED", StringComparison.Ordinal) || message.StartsWith("WORKER ERROR", StringComparison.Ordinal))
            AppLog.Error("Sync", text, exception);
        else if (exception is not null || message.StartsWith("WARNING", StringComparison.Ordinal))
            AppLog.Warn("Sync", text, exception);
        else if (message.StartsWith("HEARTBEAT", StringComparison.Ordinal)) AppLog.Debug("Sync", text);
        else AppLog.Info("Sync", text);
    }
}
