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
            return settings is { Version: CurrentVersion }
                ? settings with
                {
                    SourcePath = settings.SourcePath ?? string.Empty,
                    DestinationPath = settings.DestinationPath ?? string.Empty,
                    RetentionDays = settings.RetentionDays is >= 1 and <= 3650 ? settings.RetentionDays : 30
                }
                : SyncSettings.Default;
        }
        catch { return SyncSettings.Default; }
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
        catch { /* Sync preferences must never prevent the application from running. */ }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
            catch { }
        }
    }
}
