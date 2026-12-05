namespace DiskPulse.Mcp;

/// <summary>Runs MCP over standard input/output using newline-delimited JSON-RPC messages.</summary>
public static class McpStdioHost
{
    public static async Task RunAsync(McpRequestHandler handler, TextReader input, TextWriter output, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null) break; // client closed stdin
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = await handler.HandleAsync(line, token).ConfigureAwait(false);
            if (response is null) continue;

            // Responses must stay on a single line; the serializer never emits raw newlines.
            await output.WriteLineAsync(response.AsMemory(), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
        }
    }
}
