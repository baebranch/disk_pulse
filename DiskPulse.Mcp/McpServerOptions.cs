namespace DiskPulse.Mcp;

/// <summary>Runtime options shared by the HTTP transport and the tool implementations.</summary>
/// <param name="Port">Loopback TCP port used by the HTTP transport.</param>
/// <param name="RequireToken">When true, HTTP requests must carry <c>Authorization: Bearer &lt;Token&gt;</c>.</param>
/// <param name="Token">Shared secret for HTTP clients.</param>
/// <param name="AllowStartScans">When false, clients can only query existing results.</param>
/// <param name="AllowedScanRoots">When non-empty, scans may only start inside these folders.</param>
public sealed record McpServerOptions(
    int Port = McpServerOptions.DefaultPort,
    bool RequireToken = true,
    string Token = "",
    bool AllowStartScans = true,
    string[]? AllowedScanRoots = null)
{
    public const int DefaultPort = 38475;
    public const string EndpointPath = "/mcp";

    public string[] ScanRoots => AllowedScanRoots ?? [];
    public string Endpoint => $"http://127.0.0.1:{Port}{EndpointPath}";

    /// <summary>Creates a URL-safe random token with 256 bits of entropy.</summary>
    public static string GenerateToken() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
