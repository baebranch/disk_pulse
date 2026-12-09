using DiskPulse.Core;
using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal static class SettingsFiles
{
    /// <summary>Removes a leftover temporary settings file, logging (not hiding) a failure to do so.</summary>
    public static void DeleteTemporary(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { AppLog.Warn("Settings", $"Could not delete temporary file {path}", ex); }
    }
}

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
            if (settings is { Version: CurrentVersion } &&
                double.IsFinite(settings.ScanLocationsWidth) && settings.ScanLocationsWidth > 0 &&
                double.IsFinite(settings.DirectoryPanelHeight) && settings.DirectoryPanelHeight > 0)
                return settings with
                {
                    LastMode = settings.LastMode is "Sync" or "Duplicates" ? settings.LastMode : "Scanner",
                    ThemeMode = settings.ThemeMode is "Light" or "Dark" ? settings.ThemeMode : "System"
                };
            AppLog.Warn("Settings", $"{SettingsPath} has an unsupported version or invalid panel sizes; using defaults.");
            return UiSettings.Default;
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", $"Could not read {SettingsPath}; using defaults", ex);
            return UiSettings.Default;
        }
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
        catch (Exception ex)
        {
            // Preferences must never stop the app from running or closing, but the failure is recorded.
            AppLog.Error("Settings", $"Could not save {SettingsPath}", ex);
        }
        finally { SettingsFiles.DeleteTemporary(temporaryPath); }
    }
}
