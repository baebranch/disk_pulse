namespace DiskPulse.Mcp;

/// <summary>Runtime options shared by the HTTP transport and the tool implementations.</summary>
/// <param name="Port">Loopback TCP port used by the HTTP transport.</param>
/// <param name="AllowStartScans">When false, clients can only query existing results.</param>
/// <param name="AllowedScanRoots">When non-empty, scans may only start inside these folders.</param>
public sealed record McpServerOptions(
    int Port = McpServerOptions.DefaultPort,
    bool AllowStartScans = true,
    string[]? AllowedScanRoots = null)
{
    public const int DefaultPort = 38475;
    public const string EndpointPath = "/mcp";

    public string[] ScanRoots => AllowedScanRoots ?? [];
    public string Endpoint => $"http://127.0.0.1:{Port}{EndpointPath}";
}
