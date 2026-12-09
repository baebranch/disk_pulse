using DiskPulse.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiskPulse.Mcp;

/// <summary>Transport-independent MCP (JSON-RPC 2.0) request handling for the tools capability.</summary>
public sealed class McpRequestHandler
{
    public static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private const string Instructions =
        "DiskPulse analyzes disk usage. Call list_drives, then start_scan on a drive or folder, poll get_scan_status, " +
        "then use find_space_hogs, get_space_summary, find_largest, summarize_by_extension, list_directory and search_files. " +
        "All tools are read-only: they measure and search but never modify or delete files.";

    private static readonly JsonSerializerOptions ResultJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // The wire format is JSON-RPC, never HTML, so relaxed escaping keeps messages compact and readable.
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>The DiskPulse release version, taken from the assembly metadata.</summary>
    public static string DefaultVersion { get; } =
        (typeof(McpRequestHandler).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
         ?? "1.0.0").Split('+')[0];

    private readonly Dictionary<string, McpTool> _tools;
    private readonly IReadOnlyList<McpTool> _toolList;
    private readonly string _serverVersion;

    public McpRequestHandler(IReadOnlyList<McpTool> tools, string serverVersion)
    {
        _toolList = tools;
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _serverVersion = serverVersion;
    }

    /// <summary>Handles one JSON-RPC message or batch. Returns null when no response is due (notifications).</summary>
    public async Task<string?> HandleAsync(string body, CancellationToken token)
    {
        JsonNode? message;
        try { message = JsonNode.Parse(body); }
        catch (JsonException ex)
        {
            AppLog.Warn("Mcp", $"Client sent invalid JSON ({body.Length:N0} chars)", ex);
            return Error(null, -32700, "Parse error").ToJsonString(WireJson);
        }

        if (message is JsonArray batch)
        {
            if (batch.Count == 0) return Error(null, -32600, "Invalid Request").ToJsonString(WireJson);
            var responses = new JsonArray();
            foreach (var item in batch)
                if (await HandleMessageAsync(item, token).ConfigureAwait(false) is { } response) responses.Add(response);
            return responses.Count == 0 ? null : responses.ToJsonString(WireJson);
        }

        return (await HandleMessageAsync(message, token).ConfigureAwait(false))?.ToJsonString(WireJson);
    }

    private async Task<JsonNode?> HandleMessageAsync(JsonNode? node, CancellationToken token)
    {
        if (node is not JsonObject message) return Error(null, -32600, "Invalid Request");

        var id = message["id"]?.DeepClone();
        var method = message["method"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        // Responses to server requests and notifications never get a reply; this server sends neither.
        if (method is null) return message.ContainsKey("result") || message.ContainsKey("error") ? null : Error(id, -32600, "Invalid Request");
        if (id is null) return null;

        try
        {
            return method switch
            {
                "initialize" => Success(id, Initialize(message["params"] as JsonObject)),
                "ping" => Success(id, new JsonObject()),
                "tools/list" => Success(id, ListTools()),
                "tools/call" => Success(id, await CallToolAsync(message["params"] as JsonObject, token).ConfigureAwait(false)),
                _ => UnknownMethod(id, method)
            };
        }
        catch (McpProtocolException ex) { return Error(id, ex.Code, ex.Message); } // logged where it was thrown
        catch (OperationCanceledException) { return Error(id, -32800, "Request cancelled"); }
        catch (Exception ex)
        {
            AppLog.Error("Mcp", $"MCP method {method} failed unexpectedly", ex);
            return Error(id, -32603, $"Internal error: {ex.Message}");
        }
    }

    private static JsonObject UnknownMethod(JsonNode id, string method)
    {
        AppLog.Info("Mcp", $"Client called unsupported method {method}.");
        return Error(id, -32601, $"Method not found: {method}");
    }

    private JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var version) ? version : null;
        var negotiated = requested is not null && SupportedProtocolVersions.Contains(requested)
            ? requested : SupportedProtocolVersions[0];
        var client = parameters?["clientInfo"]?["name"]?.ToString() ?? "unknown client";
        AppLog.Info("Mcp", $"MCP session initialised by {client}: requested protocol {requested ?? "(none)"}, using {negotiated}.");
        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "diskpulse", ["title"] = "DiskPulse", ["version"] = _serverVersion },
            ["instructions"] = Instructions
        };
    }

    private JsonObject ListTools()
    {
        var tools = new JsonArray();
        foreach (var tool in _toolList)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Title,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["title"] = tool.Title,
                    ["readOnlyHint"] = tool.ReadOnly,
                    ["destructiveHint"] = false,
                    ["openWorldHint"] = false
                }
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    private async Task<JsonObject> CallToolAsync(JsonObject? parameters, CancellationToken token)
    {
        var name = parameters?["name"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
        if (name is null || !_tools.TryGetValue(name, out var tool))
        {
            AppLog.Warn("Mcp", $"Client called an unknown tool: {name ?? "(missing name)"}");
            throw new McpProtocolException(-32602, $"Unknown tool: {name ?? "(missing name)"}");
        }

        var arguments = parameters?["arguments"] is { } node
            ? JsonSerializer.SerializeToElement(node)
            : default;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await tool.Execute(new ToolArguments(arguments), token).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(result, ResultJson);
            AppLog.Info("Mcp", $"Tool {name} succeeded in {watch.ElapsedMilliseconds:N0} ms ({payload.Length:N0} chars).");
            return ToolResult(payload, isError: false);
        }
        catch (McpToolException ex)
        {
            AppLog.Info("Mcp", $"Tool {name} returned an error to the client: {ex.Message}");
            return ToolResult(ex.Message, isError: true);
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("Mcp", $"Tool {name} cancelled after {watch.ElapsedMilliseconds:N0} ms.");
            throw;
        }
        catch (Exception ex)
        {
            // Clients get the message only; the full stack trace goes to the log.
            AppLog.Error("Mcp", $"Tool {name} failed unexpectedly", ex);
            return ToolResult($"The tool failed unexpectedly: {ex.Message}", isError: true);
        }
    }

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError
    };

    private static JsonObject Success(JsonNode id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private sealed class McpProtocolException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
