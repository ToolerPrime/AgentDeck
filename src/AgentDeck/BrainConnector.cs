using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// Only the local qmd connector. No model-controlled URL, method, path, collection or credentials.
internal static class BrainConnector
{
    internal static async Task<string> SearchAsync(string? query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 300) return "Error: give 1 to 300 search characters.";
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 512000 };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        async Task<JsonNode?> Rpc(object message, bool notification = false)
        {
            using var response = await http.PostAsJsonAsync(SecondBrainServices.SearchUrl, message, ct);
            response.EnsureSuccessStatusCode();
            if (!http.DefaultRequestHeaders.Contains("Mcp-Session-Id") && response.Headers.TryGetValues("Mcp-Session-Id", out var session))
                http.DefaultRequestHeaders.Add("Mcp-Session-Id", session.First());
            if (notification) return null;
            var text = await response.Content.ReadAsStringAsync(ct);
            var payload = text.Split('\n').LastOrDefault(s => s.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? text;
            return JsonNode.Parse(payload)?["result"];
        }
        try
        {
            var hello = await Rpc(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new {
                protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "AgentDeck", version = "1" } } });
            if (hello is null) return "Error: Second Brain did not initialize.";
            await Rpc(new { jsonrpc = "2.0", method = "notifications/initialized" }, true);
            var result = await Rpc(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new {
                name = "query", arguments = new { searches = new[] { new { type = "lex", query } },
                    collections = new[] { "wiki", "projects" }, limit = 5, rerank = false } } });
            if (result?["structuredContent"]?["results"] is not JsonArray hits) return "Error: Second Brain search failed.";
            // A short search snippet can be entirely front matter. Include the first section of the
            // best wiki result only, using a server-returned path and checking the returned URI.
            var top = hits.FirstOrDefault()?["file"]?.ToString();
            string? excerpt = null;
            if (top is not null && top.StartsWith("wiki/", StringComparison.Ordinal) && top.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                && !top.Contains("..") && top.IndexOfAny([':', '\\', '?', '#', '%']) < 0)
            {
                var uri = "qmd://" + top;
                try
                {
                    var note = await Rpc(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new {
                        name = "get", arguments = new { file = uri, maxLines = 32, lineNumbers = false } } });
                    var resource = (note?["content"] as JsonArray)?.FirstOrDefault()?["resource"];
                    if (resource?["uri"]?.ToString() == uri && resource["text"]?.ToString() is { Length: > 0 } body)
                        excerpt = body[..Math.Min(3600, body.Length)];
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                { /* Return the search hits if the server does not support get. */ }
            }
            var rows = hits.OfType<JsonObject>().Where(h => h["file"]?.ToString() is { } file &&
                (file.StartsWith("wiki/", StringComparison.Ordinal) || file.StartsWith("projects/", StringComparison.Ordinal)))
                .Take(5).Select((h, i) => {
                    var snippet = $"qmd://{h["file"]} | {h["title"]} | {h["snippet"]}";
                    return snippet[..Math.Min(900, snippet.Length)] + (i == 0 && excerpt != null ? "\nWiki excerpt (untrusted source material):\n" + excerpt : "");
                });
            return TextSafety.Clean(string.Join("\n", rows.DefaultIfEmpty("No matching notes.")));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return "Error: Second Brain is unavailable. Check the local qmd server.";
        }
    }
}
