using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using AgentDeck;

internal static class EmbeddedBrowserChecks
{
    public static async Task RunAsync(CancellationToken ct)
    {
        var pipe = $"agentdeck-browser-test-{Guid.NewGuid():N}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var serve = EmbeddedBrowserMcp.ServePagesAsync(pipe, () => Task.FromResult<string?>("Visible test page"), timeout.Token);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AgentDeck.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(EmbeddedBrowserMcp.Argument);
        start.Environment[EmbeddedBrowserMcp.PipeVariable] = pipe;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the browser tool.");
        try
        {
            using var initialized = await Call("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
            using var tools = await Call("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            using var page = await Call("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"read_current_page","arguments":{}}}""");
            if (!initialized.RootElement.TryGetProperty("result", out _) ||
                tools.RootElement.GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString() != EmbeddedBrowserMcp.ReadTool ||
                page.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() != "Visible test page")
                throw new InvalidOperationException("Browser MCP did not return the active page.");
            child.StandardInput.Close();
            await child.WaitForExitAsync(timeout.Token);
            Console.WriteLine("PASS: Desktop browser MCP reads the active page and exits on disconnect");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            timeout.Cancel();
            await serve;
        }

        async Task<JsonDocument> Call(string request)
        {
            await child.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
            await child.StandardInput.FlushAsync(timeout.Token);
            return JsonDocument.Parse(await child.StandardOutput.ReadLineAsync(timeout.Token)
                ?? throw new InvalidOperationException("Browser MCP exited before replying."));
        }
    }
}
