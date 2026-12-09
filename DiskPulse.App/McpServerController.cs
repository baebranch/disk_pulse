using DiskPulse.Core;
using DiskPulse.Mcp;
using System.Net;

namespace DiskPulse.App;

/// <summary>Owns the in-app MCP server: starts, stops and restarts it as settings change.</summary>
internal sealed class McpServerController : IDisposable
{
    private readonly object _gate = new();
    private readonly DiskAnalysisService _service;
    private readonly McpRequestHandler _handler;
    private volatile McpSettings _settings;
    private McpHttpServer? _server;

    public McpServerController(McpSettings settings)
    {
        _settings = settings;
        // Scan permissions are read per call, so toggling them takes effect without a restart.
        _service = new DiskAnalysisService(() => _settings.ToOptions());
        _handler = new McpRequestHandler(McpToolRegistry.Create(_service), McpRequestHandler.DefaultVersion);
    }

    public McpSettings Settings => _settings;
    public bool IsRunning { get { lock (_gate) return _server?.IsRunning == true; } }
    public string? LastError { get; private set; }
    public long RequestCount { get { lock (_gate) return _server?.RequestCount ?? 0; } }
    public DateTimeOffset? LastRequestAt { get { lock (_gate) return _server?.LastRequestAt; } }

    public string StatusText => IsRunning
        ? $"Running at {_settings.ToOptions().Endpoint}"
        : LastError is { } error ? $"Not running: {error}" : "Stopped";

    /// <summary>Applies new settings, restarting the listener when the server is enabled.</summary>
    public void Apply(McpSettings settings)
    {
        lock (_gate)
        {
            _settings = settings;
            StopServer();
            LastError = null;
            if (settings.Enabled) StartServer();
        }
    }

    private void StartServer()
    {
        try
        {
            var server = new McpHttpServer(_handler, _settings.ToOptions());
            server.Start();
            _server = server;
            AppLog.Info("Mcp", $"MCP server listening at {server.Endpoint} · start scans {(_settings.AllowStartScans ? "allowed" : "disabled")} · " +
                               $"allowed folders [{string.Join(", ", _settings.AllowedScanRoots ?? [])}]");
        }
        catch (HttpListenerException ex) when (ex.ErrorCode is 32 or 183 or 10048)
        {
            LastError = $"port {_settings.Port} is already in use. Choose another port in MCP settings.";
            AppLog.Error("Mcp", $"MCP server could not start: {LastError}", ex);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("Mcp", "MCP server could not start", ex);
        }
    }

    private void StopServer()
    {
        if (_server is not null) AppLog.Info("Mcp", $"MCP server stopping after {_server.RequestCount:N0} request(s).");
        _server?.Dispose();
        _server = null;
        _service.CancelAll();
    }

    public void Dispose()
    {
        lock (_gate) StopServer();
    }
}
