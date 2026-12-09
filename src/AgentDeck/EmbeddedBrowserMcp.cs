using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal static class EmbeddedBrowserMcp
{
    public const string Name = "agentdeck_browser";
    public const string Argument = "--embedded-browser-mcp";
    public const string PipeVariable = "AGENTDECK_BROWSER_PIPE";
    public const string ReadTool = "read_current_page";

    public static async Task ServePagesAsync(string pipeName, Func<Task<string?>> readPage, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                try
                {
                    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
                    var page = await readPage();
                    await writer.WriteLineAsync(JsonSerializer.Serialize(page).AsMemory(), ct);
                    await writer.FlushAsync(ct);
                }
                catch (IOException) { /* The requesting process exited. */ }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public static async Task RunStdioAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        while (await input.ReadLineAsync() is string line)
        {
            JsonNode? request;
            try { request = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (request is not JsonObject call || call["id"] is not JsonNode id) continue;

            var method = call["method"]?.GetValue<string>();
            object? result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "AgentDeck Browser", version = "1.0" }
                },
                "ping" => new { },
                "tools/list" => new
                {
                    tools = new[]
                    {
                        new { name = ReadTool, description = "Read visible text from the active AgentDeck browser tab the user has open.",
                            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
                            annotations = new { readOnlyHint = true, openWorldHint = true } }
                    }
                },
                "tools/call" when call["params"]?["name"]?.GetValue<string>() == ReadTool => await ReadPageAsync(),
                _ => null
            };
            var response = result is null
                ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found." } })
                : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
            await output.WriteLineAsync(response);
        }
    }

    private static async Task<object> ReadPageAsync()
    {
        string? text = null;
        if (Environment.GetEnvironmentVariable(PipeVariable) is { Length: > 0 } pipeName)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(timeout.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                if (await reader.ReadLineAsync(timeout.Token) is string data)
                    text = JsonSerializer.Deserialize<string>(data);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
        }

        return new
        {
            content = new[] { new { type = "text", text = text ?? "Open a web page in the AgentDeck Browser tab during this run." } },
            isError = text is null
        };
    }
}
