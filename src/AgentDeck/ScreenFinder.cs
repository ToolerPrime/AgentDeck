using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Finds a described thing in a window's picture with NVIDIA LocateAnything-3B, so a model that gets only text can still press an icon that has no name.
/// On only when the person has put the runtime and weights in Folder. AgentDeck does not ship or fetch them: the weights are licensed for research and evaluation only.
/// </summary>
internal static class ScreenFinder
{
    internal static string Folder => Path.Combine(LocalInference.DataDirectory, "runtimes", "locate-anything");
    private const string Server = "llama-server.exe", Model = "model.gguf", Eyes = "mmproj.gguf";
    internal static bool Installed => new[] { Server, Model, Eyes }.All(f => File.Exists(Path.Combine(Folder, f)));

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Process? running;

    internal static void Describe(JsonArray tools)
    {
        if (tools.OfType<JsonObject>().FirstOrDefault(t => t["name"]?.GetValue<string>() == "computer_elements") is not { } tool) return;
        tool["description"] = tool["description"]!.GetValue<string>() + " If what you need is not in the list (an icon, picture or game button with no name), call it again with find.";
        tool["inputSchema"]!["properties"]!["find"] = JsonNode.Parse("""{"type":"string","description":"One thing to look for in the window's picture, described by how it looks, for example: the gear icon at the top right. Returns its x, y for computer_action."}""");
    }

    /// <summary>What to add to the controls list: where the described thing is, or why it was not found. Never throws for a finder problem, so the list itself still arrives.</summary>
    internal static async Task<string> FindAsync(string png, string what, int width, int height, CancellationToken ct)
    {
        what = Phrase(what);
        if (what.Length == 0) return "";
        try
        {
            var spots = Parse(await AskAsync(png, what, ct), width, height);
            return spots.Length == 0 ? $"\nLooked for \"{what}\" in the picture: not found. Describe it another way or scroll."
                : $"\nLooked for \"{what}\" in the picture; best guess for computer_action x, y (it can be wrong when the thing is not there, so check the result after pressing): " + string.Join("; ", spots.Select(s => $"({s.X}, {s.Y})"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or JsonException or System.ComponentModel.Win32Exception || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return $"\n(Could not look for \"{what}\" in the picture: {ex.Message})";
        }
    }

    /// <summary>One line, without the angle brackets the model's own control tokens use.</summary>
    internal static string Phrase(string what)
    {
        var text = Regex.Replace(what, @"[<>\s\p{C}]+", " ").Trim();
        return text.Length > 200 ? text[..200] : text;
    }

    /// <summary>Centers, in picture pixels, of the boxes or points in the reply. Coordinates run 0 to 1000 over the picture.</summary>
    internal static (int X, int Y)[] Parse(string reply, int width, int height) =>
        Regex.Matches(reply, @"<box>\s*((?:<\d{1,4}>\s*){2,4})</box>").Select(m => Regex.Matches(m.Groups[1].Value, @"\d+").Select(n => int.Parse(n.Value, CultureInfo.InvariantCulture)).ToArray())
            .Where(n => n.Length is 2 or 4 && n.All(v => v <= 1000))
            .Select(n => n.Length == 2 ? (X: n[0] / 1000d, Y: n[1] / 1000d) : (X: (n[0] + n[2]) / 2000d, Y: (n[1] + n[3]) / 2000d))
            .Select(p => (Math.Min((int)(p.X * width), width - 1), Math.Min((int)(p.Y * height), height - 1))).Distinct().Take(5).ToArray();

    // Loaded for one look and stopped again, about 4 seconds: left on the card it pushes a big local model out of video memory, and that model then crawls.
    private static async Task<string> AskAsync(string png, string what, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            using var http = await StartAsync(limit.Token);
            using var response = await http.PostAsJsonAsync("v1/chat/completions", new
            {
                temperature = 0, max_tokens = 64,
                messages = new[] { new { role = "user", content = new object[]
                {
                    new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(png, ct)) } },
                    new { type = "text", text = $"Point to: {what}." },
                } } },
            }, limit.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the finder answered with an error ({(int)response.StatusCode}).");
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(limit.Token);
            return answer.Get("choices").Items().FirstOrDefault().Get("message").Str("content") ?? "";
        }
        finally { Shutdown(); Gate.Release(); }
    }

    private static async Task<HttpClient> StartAsync(CancellationToken ct)
    {
        var (port, key) = (LocalInference.ReservePort(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var start = new ProcessStartInfo(Path.Combine(Folder, Server)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
        foreach (var name in start.Environment.Keys.Where(n => n.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
        start.Environment["LLAMA_API_KEY"] = key;
        // --special: coordinates are control tokens, dropped otherwise. --fit off: the rebuilt mtmd.dll cannot answer the size question --fit asks.
        // Always on the graphics card (about 3 GB): on the processor one look took 49 to 85 seconds.
        foreach (var arg in new[] { "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--model", Path.Combine(Folder, Model), "--mmproj", Path.Combine(Folder, Eyes),
            "--ctx-size", "4096", "--parallel", "1", "--no-webui", "--special", "--fit", "off", "--gpu-layers", "all" })
            start.ArgumentList.Add(arg);
        running = ProcessJob.Start(start) ?? throw new InvalidOperationException("the finder could not start.");
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try { await LocalInference.WaitUntilReadyAsync(running, http, ct); return http; }
        catch { http.Dispose(); throw; }
    }

    internal static void Shutdown()
    {
        if (Interlocked.Exchange(ref running, null) is not { } old) return;
        try { if (!old.HasExited) old.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        old.Dispose();
    }
}
