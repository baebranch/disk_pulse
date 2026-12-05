using System.Diagnostics;
using System.Text;

namespace DiskPulse.Sync;

internal static class SyncDiagnosticLog
{
    public static void Write(string runId, string message, Exception? exception = null)
    {
#if DEBUG
        var entry = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("O"))
            .Append(" [run ").Append(runId).Append("] [thread ")
            .Append(Environment.CurrentManagedThreadId).Append("] ")
            .Append(message);
        if (exception is not null) entry.AppendLine().Append(exception);
        var text = entry.ToString();
        Debug.WriteLine(text);
        Console.WriteLine(text);
#endif
    }
}
