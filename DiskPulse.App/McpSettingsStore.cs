using DiskPulse.Mcp;
using System.IO;
using System.Text.Json;

namespace DiskPulse.App;

internal sealed record McpSettings(
    int Version = 1,
    bool Enabled = false,
    int Port = McpServerOptions.DefaultPort,
    bool RequireToken = true,
    string Token = "",
    bool AllowStartScans = true,
    string[]? AllowedScanRoots = null)
{
    public static McpSettings Default { get; } = new();

    public McpServerOptions ToOptions() => new(Port, RequireToken, Token, AllowStartScans, AllowedScanRoots);

    /// <summary>Client configuration for MCP hosts that accept a remote HTTP server (Kiro, VS Code, Claude Code, Cursor).</summary>
    public string BuildClientConfiguration()
    {
        var server = new Dictionary<string, object>
        {
            ["url"] = ToOptions().Endpoint
        };
        if (RequireToken) server["headers"] = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" };
        return JsonSerializer.Serialize(
            new Dictionary<string, object> { ["mcpServers"] = new Dictionary<string, object> { ["diskpulse"] = server } },
            new JsonSerializerOptions { WriteIndented = true });
    }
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
        McpSettings settings;
        try
        {
            settings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<McpSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? McpSettings.Default
                : McpSettings.Default;
        }
        catch { settings = McpSettings.Default; }

        var normalized = Normalize(settings);
        // A token is created once and kept, so a client configuration stays valid across restarts.
        if (normalized.Token.Length == 0)
        {
            normalized = normalized with { Token = McpServerOptions.GenerateToken() };
            Save(normalized);
        }
        return normalized;
    }

    public static McpSettings Normalize(McpSettings settings) => settings with
    {
        Version = CurrentVersion,
        Port = settings.Port is >= 1024 and <= 65535 ? settings.Port : McpServerOptions.DefaultPort,
        Token = settings.Token is { Length: >= 16 } token ? token.Trim() : string.Empty,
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
        catch { /* MCP preferences must never prevent the application from running. */ }
        finally { try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { } }
    }
}
