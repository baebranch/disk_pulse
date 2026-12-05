using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal sealed record UiSettings(
    int Version = 1,
    double ScanLocationsWidth = 250,
    double DirectoryPanelHeight = 220,
    string LastMode = "Scanner",
    string ThemeMode = "System")
{
    public static UiSettings Default { get; } = new();
}

internal static class UiSettingsStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiskPulse", "ui-settings.json");

    public static UiSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return UiSettings.Default;
            var settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(SettingsPath), JsonOptions);
            return settings is { Version: CurrentVersion } &&
                   double.IsFinite(settings.ScanLocationsWidth) && settings.ScanLocationsWidth > 0 &&
                   double.IsFinite(settings.DirectoryPanelHeight) && settings.DirectoryPanelHeight > 0
                ? settings with
                {
                    LastMode = settings.LastMode == "Sync" ? "Sync" : "Scanner",
                    ThemeMode = settings.ThemeMode is "Light" or "Dark" ? settings.ThemeMode : "System"
                }
                : UiSettings.Default;
        }
        catch { return UiSettings.Default; }
    }

    public static void Save(UiSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        var temporaryPath = SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings with { Version = CurrentVersion }, JsonOptions));
            File.Move(temporaryPath, SettingsPath, true);
        }
        catch { /* UI preferences must never prevent the app from running or closing. */ }
        finally { try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { } }
    }
}
