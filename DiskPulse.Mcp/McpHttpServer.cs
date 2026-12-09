using DiskPulse.Core;
using System.Net;
using System.Text;

namespace DiskPulse.Mcp;

/// <summary>
/// Streamable-HTTP MCP endpoint bound to the loopback interface only. It validates the Host and
/// Origin headers to block DNS-rebinding attacks from web pages. It does not authenticate clients:
/// any process on this computer can connect while the server is running.
/// </summary>
public sealed class McpHttpServer : IDisposable
{
    private const int MaxBodyBytes = 1024 * 1024;

    private readonly McpRequestHandler _handler;
    private readonly McpServerOptions _options;
    private HttpListener? _listener;
    private CancellationTokenSource? _stop;
    private long _requestCount;
    private long _lastRequestTicks;

    public McpHttpServer(McpRequestHandler handler, McpServerOptions options)
    {
        _handler = handler;
        _options = options;
    }

    public bool IsRunning => _listener?.IsListening == true;
    public string Endpoint => _options.Endpoint;
    public long RequestCount => Interlocked.Read(ref _requestCount);
    public DateTimeOffset? LastRequestAt
    {
        get { var ticks = Interlocked.Read(ref _lastRequestTicks); return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero); }
    }

    /// <summary>Starts listening. Throws if the port is unavailable or the settings are unsafe.</summary>
    public void Start()
    {
        if (_options.Port is < 1024 or > 65535) throw new InvalidOperationException("The MCP port must be between 1024 and 65535.");

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_options.Port}/");
        listener.Prefixes.Add($"http://localhost:{_options.Port}/");
        listener.Start();
        _listener = listener;
        _stop = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(listener, _stop.Token));
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) when (token.IsCancellationRequested || !listener.IsListening) { break; } // normal shutdown
            catch (HttpListenerException ex)
            {
                AppLog.Warn("Mcp", "The MCP listener failed to accept a connection; continuing", ex);
                continue;
            }
            catch (ObjectDisposedException) { break; } // listener disposed during shutdown

            _ = Task.Run(() => HandleAsync(context, token), token);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        try
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";

            if (!string.Equals(request.Url?.AbsolutePath.TrimEnd('/'), McpServerOptions.EndpointPath, StringComparison.Ordinal))
            {
                AppLog.Info("Mcp", $"MCP request rejected (404): path {request.Url?.AbsolutePath}");
                Reply(response, 404, "Not found");
                return;
            }
            if (!IsLoopbackHost(request.Headers["Host"]))
            {
                AppLog.Warn("Mcp", $"MCP request rejected (403): Host header '{request.Headers["Host"]}' is not loopback");
                Reply(response, 403, "Forbidden host");
                return;
            }
            if (request.Headers["Origin"] is { Length: > 0 } origin && !IsLoopbackOrigin(origin))
            {
                AppLog.Warn("Mcp", $"MCP request rejected (403): Origin '{origin}' is not loopback (possible browser cross-site request)");
                Reply(response, 403, "Forbidden origin");
                return;
            }

            if (request.HttpMethod != "POST")
            {
                response.Headers["Allow"] = "POST";
                Reply(response, 405, "Use POST with a JSON-RPC message.");
                return;
            }
            if (request.ContentLength64 > MaxBodyBytes) { Reply(response, 413, "Request too large"); return; }

            var body = await ReadBodyAsync(request, token).ConfigureAwait(false);
            if (body is null) { Reply(response, 413, "Request too large"); return; }

            Interlocked.Increment(ref _requestCount);
            Interlocked.Exchange(ref _lastRequestTicks, DateTimeOffset.UtcNow.UtcTicks);

            var result = await _handler.HandleAsync(body, token).ConfigureAwait(false);
            if (result is null) { response.StatusCode = 202; response.Close(); return; }

            var bytes = Encoding.UTF8.GetBytes(result);
            response.StatusCode = 200;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
            response.Close();
        }
        catch (Exception ex)
        {
            AppLog.Error("Mcp", $"MCP request {context.Request.HttpMethod} {context.Request.Url?.AbsolutePath} failed; connection aborted", ex);
            try { context.Response.Abort(); }
            catch (Exception abortException) { AppLog.Warn("Mcp", "Could not abort the failed MCP response", abortException); }
        }
    }

    private static async Task<string?> ReadBodyAsync(HttpListenerRequest request, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) return null;
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private bool IsLoopbackHost(string? host)
    {
        if (host is null) return false;
        var name = host.Contains(':') ? host[..host.LastIndexOf(':')] : host;
        return (name is "127.0.0.1" or "localhost") &&
               (!host.Contains(':') || host.EndsWith($":{_options.Port}", StringComparison.Ordinal));
    }

    private static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private static void Reply(HttpListenerResponse response, int status, string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes);
        response.Close();
    }

    public void Dispose()
    {
        _stop?.Cancel();
        try { _listener?.Stop(); }
        catch (Exception ex) { AppLog.Warn("Mcp", "Could not stop the MCP listener cleanly", ex); }
        try { _listener?.Close(); }
        catch (Exception ex) { AppLog.Warn("Mcp", "Could not close the MCP listener cleanly", ex); }
        _listener = null;
        _stop?.Dispose();
        _stop = null;
    }
}
