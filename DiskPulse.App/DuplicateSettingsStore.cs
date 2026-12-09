using DiskPulse.Core;
using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal sealed record DuplicateSettings(
    int Version = 1,
    string[]? Folders = null,
    string[]? SelectedPaths = null,
    long MinimumBytes = 64 * 1024,
    bool IncludeHidden = true,
    string SortMode = "Reclaimable",
    bool VerifyContents = false)
{
    public static DuplicateSettings Default { get; } = new();
}

internal static class DuplicateSettingsStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiskPulse", "duplicate-settings.json");

    public static DuplicateSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return DuplicateSettings.Default;
            var settings = JsonSerializer.Deserialize<DuplicateSettings>(File.ReadAllText(SettingsPath), JsonOptions);
            if (settings is { Version: CurrentVersion })
                return settings with
                {
                    Folders = settings.Folders ?? [],
                    SelectedPaths = settings.SelectedPaths ?? [],
                    MinimumBytes = settings.MinimumBytes >= 1 ? settings.MinimumBytes : 64 * 1024,
                    SortMode = settings.SortMode is "Reclaimable" or "Size" or "Copies" or "Name" ? settings.SortMode : "Reclaimable"
                };
            AppLog.Warn("Settings", $"{SettingsPath} has an unsupported version; using defaults.");
            return DuplicateSettings.Default;
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", $"Could not read {SettingsPath}; using defaults", ex);
            return DuplicateSettings.Default;
        }
    }

    public static void Save(DuplicateSettings settings)
    {
        var temporaryPath = SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings with { Version = CurrentVersion }, JsonOptions));
            File.Move(temporaryPath, SettingsPath, true);
        }
        catch (Exception ex) { AppLog.Error("Settings", $"Could not save {SettingsPath}", ex); }
        finally { SettingsFiles.DeleteTemporary(temporaryPath); }
    }
}
