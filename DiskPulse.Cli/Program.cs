using DiskPulse.Core;
using DiskPulse.Mcp;
using System.Text.Json;

var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
// Diagnostics go to the shared log file (never stdout, which carries JSON or MCP protocol messages).
AppLog.StartSession("DiskPulse CLI", $"command [{string.Join(' ', args)}]");
try
{
    if (args.Length == 0 || args[0] is "help" or "--help" or "-h") { PrintHelp(); return 0; }
    var command = args[0].ToLowerInvariant();
    if (command == "drives")
    {
        Write(DiskScanner.DiscoverDrives().Select(d => new { d.Name, d.RootPath, d.Format, d.TotalBytes, d.FreeBytes, d.IsReady }), json);
        return 0;
    }
    if (command is "scan" or "refresh")
    {
        if (args.Length < 2) throw new ArgumentException($"{command} requires a directory path.");
        var path = args[1]; var options = ParseOptions(args[2..]);
        var scanner = new DiskScanner();
        var live = scanner.StartScan([path], options.ScanOptions, CancellationToken.None);
        await live.Completion;
        lock (scanner.SyncRoot)
        {
            Write(new {
                command, path = live.Root.FullPath,
                summary = new { totalBytes = live.Root.SizeBytes, live.Summary.FilesVisited, live.Summary.DirectoriesVisited, live.Summary.InaccessibleEntries },
                tree = Export(live.Root, options.Depth, options.Top)
            }, json);
        }
        return 0;
    }
    if (command == "mcp")
    {
        // stdout carries only protocol messages; diagnostics must go to stderr.
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        var service = new DiskAnalysisService(() => new McpServerOptions(AllowStartScans: !args.Contains("--read-only")));
        var handler = new McpRequestHandler(McpToolRegistry.Create(service), McpRequestHandler.DefaultVersion);
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        try { await McpStdioHost.RunAsync(handler, Console.In, Console.Out, shutdown.Token); }
        catch (OperationCanceledException) { }
        finally { service.CancelAll(); }
        return 0;
    }
    throw new ArgumentException($"Unknown command '{command}'. Run 'help' for usage.");
}
catch (Exception ex)
{
    AppLog.Error("Cli", $"Command [{string.Join(' ', args)}] failed", ex);
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.Message, log = AppLog.CurrentPath }, json));
    return 2;
}

static (ScanOptions ScanOptions, int Depth, int Top) ParseOptions(string[] args)
{
    var hidden = true; long minSize = 0; var depth = 2; var top = 20;
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {args[i - 1]}.");
        switch (args[i])
        {
            case "--exclude-hidden": hidden = false; break;
            case "--include-hidden": hidden = true; break;
            case "--min-size": minSize = ParseBytes(Value()); break;
            case "--depth": depth = int.Parse(Value()); break;
            case "--top": top = int.Parse(Value()); break;
            default: throw new ArgumentException($"Unknown option '{args[i]}'.");
        }
    }
    if (depth is < 0 or > 32 || top is < 1 or > 1000) throw new ArgumentException("--depth must be 0–32 and --top must be 1–1000.");
    return (new ScanOptions(hidden, minSize), depth, top);
}

static long ParseBytes(string text)
{
    var suffix = text[^1..].ToUpperInvariant(); var factor = suffix switch { "K" => 1024L, "M" => 1024L * 1024, "G" => 1024L * 1024 * 1024, "T" => 1024L * 1024 * 1024 * 1024, _ => 1 };
    return long.Parse(factor == 1 ? text : text[..^1]) * factor;
}

static object Export(ScanNode node, int depth, int top) => new
{
    node.Name, node.FullPath, node.IsDirectory, node.IsInaccessible, node.IsReconciliation, node.SizeBytes, node.FileCount, node.DirectoryCount,
    children = depth == 0 ? Array.Empty<object>() : node.Children.OrderByDescending(n => n.SizeBytes).Take(top).Select(n => Export(n, depth - 1, top))
};

static void Write<T>(T value, JsonSerializerOptions options) => Console.WriteLine(JsonSerializer.Serialize(value, options));
static void PrintHelp() => Console.WriteLine("""
DiskPulse CLI — JSON is written to stdout; errors are JSON on stderr.

  diskpulse drives
  diskpulse scan <path> [--include-hidden|--exclude-hidden] [--min-size <bytes>] [--depth <0-32>] [--top <1-1000>]
  diskpulse refresh <path> [same options]
  diskpulse mcp [--read-only]     Run an MCP server over stdio (for Kiro, Claude Desktop, VS Code, etc.)

Examples:
  diskpulse drives
  diskpulse scan C:\\ --depth 3 --top 30
  diskpulse refresh "C:\\Users\\example\\Downloads" --exclude-hidden --min-size 100M

Size suffixes: K, M, G, T (base 1024). `refresh` deliberately scans only the supplied directory.
""");
