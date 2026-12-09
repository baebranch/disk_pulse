using DiskPulse.Core;
using DiskPulse.Mcp;
using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal sealed record McpSettings(
    int Version = 1,
    bool Enabled = false,
    int Port = McpServerOptions.DefaultPort,
    bool AllowStartScans = true,
    string[]? AllowedScanRoots = null)
{
    public static McpSettings Default { get; } = new();

    public McpServerOptions ToOptions() => new(Port, AllowStartScans, AllowedScanRoots);

    /// <summary>Client configuration for MCP hosts that accept a remote HTTP server (Kiro, VS Code, Claude Code, Cursor).</summary>
    public string BuildClientConfiguration() => JsonSerializer.Serialize(
        new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                ["diskpulse"] = new Dictionary<string, object> { ["url"] = ToOptions().Endpoint }
            }
        },
        new JsonSerializerOptions { WriteIndented = true });
}

internal static class McpSettingsStore
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskPulse");

    private static string SettingsPath => Path.Combine(SettingsDirectory, "mcp-settings.json");

    public static McpSettings Load()
    {
        try
        {
            // Files written by earlier builds may still contain token fields; they are ignored.
            var settings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<McpSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? McpSettings.Default
                : McpSettings.Default;
            return Normalize(settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", $"Could not read {SettingsPath}; the MCP server will use its defaults (disabled)", ex);
            return McpSettings.Default;
        }
    }

    public static McpSettings Normalize(McpSettings settings) => settings with
    {
        Version = CurrentVersion,
        Port = settings.Port is >= 1024 and <= 65535 ? settings.Port : McpServerOptions.DefaultPort,
        AllowedScanRoots = (settings.AllowedScanRoots ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
    };

    public static void Save(McpSettings settings)
    {
        var temporaryPath = SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings with { Version = CurrentVersion }, JsonOptions));
            File.Move(temporaryPath, SettingsPath, true);
        }
        catch (Exception ex) { AppLog.Error("Settings", $"Could not save {SettingsPath}", ex); }
        finally { SettingsFiles.DeleteTemporary(temporaryPath); }
    }
}
