using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DiskPulse.App;

public sealed record ElevatedScanRequest(string[] Paths, bool IncludeHidden);

internal static class Elevation
{
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool TryRestartElevated(ElevatedScanRequest request, out bool cancelled, out string? error)
    {
        cancelled = false;
        error = null;
        try
        {
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
            var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = $"--elevated-scan {payload}"
            });
            if (process is not null) return true;

            error = "Windows did not start the administrator process.";
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            cancelled = true;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static ElevatedScanRequest? ReadElevatedRequest(string[] args)
    {
        if (!IsElevated() || args.Length != 2 || args[0] != "--elevated-scan") return null;
        try
        {
            var request = JsonSerializer.Deserialize<ElevatedScanRequest>(Encoding.UTF8.GetString(Convert.FromBase64String(args[1])));
            return request is { Paths.Length: > 0 } && request.Paths.All(Path.IsPathRooted) ? request : null;
        }
        catch { return null; }
    }
}