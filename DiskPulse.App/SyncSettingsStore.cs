using DiskPulse.Core;
using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal sealed record SyncSettings(
    int Version = 1,
    string SourcePath = "",
    string DestinationPath = "",
    int RetentionDays = 30,
    bool VerifyCopiedFiles = true)
{
    public static SyncSettings Default { get; } = new();
}

internal static class SyncSettingsStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiskPulse", "sync-settings.json");

    public static SyncSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return SyncSettings.Default;
            var settings = JsonSerializer.Deserialize<SyncSettings>(File.ReadAllText(SettingsPath), JsonOptions);
            if (settings is { Version: CurrentVersion })
                return settings with
                {
                    SourcePath = settings.SourcePath ?? string.Empty,
                    DestinationPath = settings.DestinationPath ?? string.Empty,
                    RetentionDays = settings.RetentionDays is >= 1 and <= 3650 ? settings.RetentionDays : 30
                };
            AppLog.Warn("Settings", $"{SettingsPath} has an unsupported version; using defaults.");
            return SyncSettings.Default;
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", $"Could not read {SettingsPath}; using defaults", ex);
            return SyncSettings.Default;
        }
    }

    public static void Save(SyncSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        var temporaryPath = SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(
                settings with { Version = CurrentVersion }, JsonOptions));
            File.Move(temporaryPath, SettingsPath, true);
        }
        catch (Exception ex) { AppLog.Error("Settings", $"Could not save {SettingsPath}", ex); }
        finally { SettingsFiles.DeleteTemporary(temporaryPath); }
    }
}
