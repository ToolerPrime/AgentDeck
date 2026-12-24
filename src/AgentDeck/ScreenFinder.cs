using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum FinderStatus { Found, NotFound, Unavailable, Failed, Stopped }

/// <summary>What one look brought back. Points are picture pixels and are there only when Status is Found; Text is what the agent reads.</summary>
internal sealed record FinderReply(FinderStatus Status, (int X, int Y)[] Points, string Text);

/// <summary>Something that can point at a described thing in a picture. LocateAnything is the only one now; another model can take its place here without touching the desktop tools.</summary>
internal interface IScreenFinder
{
    string Name { get; }
    /// <summary>Its files are on this PC, so agents are offered find.</summary>
    bool Installed { get; }
    /// <summary>Why it cannot be used although it is installed, or null.</summary>
    string? Problem { get; }
    /// <summary>The model's own words for where the thing is. Throws when it could not look.</summary>
    Task<string> AskAsync(string png, string what, CancellationToken ct);
    (int X, int Y)[] Parse(string reply, int width, int height);
    void Shutdown();
}

/// <summary>
/// Finds a described thing in the picture of a window or a web page, so a model that gets only text can still press an icon that has no name. Optional and experimental:
/// on only when the person has put a finder's files on this PC. AgentDeck does not ship or fetch them.
/// </summary>
internal static class ScreenFinder
{
    /// <summary>The finder in use. Replaceable, so another model or a test can stand in.</summary>
    internal static IScreenFinder Provider { get; set; } = new LocateAnythingFinder();
    internal static bool Installed => Provider.Installed;
    internal static void Shutdown() => Provider.Shutdown();

    internal static void Describe(JsonArray tools)
    {
        foreach (var (name, place, press) in new[] { ("computer_elements", "the window's picture", "computer_action"), ("browser_elements", "a picture of the visible part of the page", "browser_click") })
        {
            if (tools.OfType<JsonObject>().FirstOrDefault(t => t["name"]?.GetValue<string>() == name) is not { } tool) continue;
            tool["description"] = tool["description"]!.GetValue<string>() + " If what you need is not in the list (an icon, picture or game button with no name), call it again with find.";
            tool["inputSchema"]!["properties"]!["find"] = new JsonObject { ["type"] = "string", ["description"] = $"One thing to look for in {place}, described by how it looks, for example: the gear icon at the top right. Returns its x, y for {press}. Takes a few seconds, so only for what the list does not have." };
        }
    }

    /// <summary>Where the described thing is, or why it was not found. Never throws for a finder problem or a stop, so the list of controls itself still arrives.</summary>
    internal static async Task<FinderReply> FindAsync(string png, string what, int width, int height, CancellationToken ct, string press = "computer_action")
    {
        what = Phrase(what);
        if (what.Length == 0) return new(FinderStatus.NotFound, [], "");
        FinderReply Without(FinderStatus status, string why) => new(status, [], $"\n(Could not look for \"{what}\" in the picture: {why})");
        try
        {
            if (Provider.Problem is { } problem) return Without(FinderStatus.Unavailable, problem);
            var spots = Provider.Parse(await Provider.AskAsync(png, what, ct), width, height);
            ct.ThrowIfCancellationRequested(); // an answer that arrives after a stop is not used
            return spots.Length == 0 ? new(FinderStatus.NotFound, [], $"\nLooked for \"{what}\" in the picture: not found. Describe it another way or scroll.")
                : new(FinderStatus.Found, spots, $"\nLooked for \"{what}\" in the picture; best guess for {press} x, y (it can be wrong when the thing is not there, so check the result after pressing): " + string.Join("; ", spots.Select(s => $"({s.X}, {s.Y})")));
        }
        catch (OperationCanceledException) { return ct.IsCancellationRequested ? Without(FinderStatus.Stopped, "it was stopped.") : Without(FinderStatus.Failed, "it took too long."); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return Without(FinderStatus.Failed, TextSafety.Clean(ex.Message));
        }
    }

    /// <summary>One line, without the angle brackets the model's own control tokens use.</summary>
    internal static string Phrase(string what)
    {
        var text = Regex.Replace(what, @"[<>\s\p{C}]+", " ").Trim();
        return text.Length > 200 ? text[..200] : text;
    }
}

/// <summary>
/// NVIDIA LocateAnything-3B on a llama.cpp server that lives for one look. Its weights are licensed for research and evaluation only, so AgentDeck never
/// bundles, downloads or passes them on; the person puts the runtime and weights in Folder themselves.
/// </summary>
internal sealed class LocateAnythingFinder(string? folder = null) : IScreenFinder
{
    private const string Server = "llama-server.exe", Model = "model.gguf", Eyes = "mmproj.gguf", Vision = "mtmd.dll", Kind = "locateanything";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Ending = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly object sync = new(); // guards running and closed, so a start and the app's exit cannot miss each other
    private Process? running;
    private bool closed;
    private (string Stamp, string? Problem)? tested;

    internal string Folder => folder ?? Path.Combine(LocalInference.DataDirectory, "runtimes", "locate-anything");
    public string Name => "LocateAnything";
    public bool Installed => new[] { Server, Model, Eyes }.All(f => File.Exists(Path.Combine(Folder, f)));

    /// <summary>How the server is started, given its port and key. Replaceable so tests can use a stand-in.</summary>
    internal Func<int, string, ProcessStartInfo>? Launch { get; init; }
    /// <summary>Called while a look is being cleaned up. Only tests set it.</summary>
    internal Action? Cleaning { get; init; }
    /// <summary>The server's process id while a look is running.</summary>
    internal int? RunningPid { get { lock (sync) return running?.Id; } }

    /// <summary>The stock llama.cpp picture library cannot read this model's picture part, and loading it would only fail after gigabytes were read. The rebuilt one names the model type inside.</summary>
    public string? Problem
    {
        get
        {
            try
            {
                var files = new[] { Server, Model, Eyes, Vision }.Select(f => new FileInfo(Path.Combine(Folder, f))).ToArray();
                if (files.FirstOrDefault(f => !f.Exists) is { } missing) return $"the finder is missing {missing.Name}.";
                var stamp = string.Join('|', files.Select(f => $"{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
                if (tested is { } known && known.Stamp == stamp) return known.Problem;
                var problem = !Holds(files[2].FullName, 1 << 20) ? "its picture file is not for LocateAnything."
                    : !Holds(files[3].FullName, int.MaxValue) ? "its mtmd.dll does not support LocateAnything. Put back the rebuilt mtmd.dll that came with these files." : null;
                tested = (stamp, problem);
                return problem;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "its files could not be read."; }
        }
    }

    private static bool Holds(string path, int most)
    {
        using var file = File.OpenRead(path);
        var bytes = new byte[Math.Min(file.Length, most)];
        file.ReadExactly(bytes);
        return bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Kind)) >= 0;
    }

    /// <summary>Centers, in picture pixels, of the boxes or points in the reply. Coordinates run 0 to 1000 over the picture.</summary>
    public (int X, int Y)[] Parse(string reply, int width, int height) =>
        Regex.Matches(reply, @"<box>\s*((?:<\d{1,4}>\s*){2,4})</box>").Select(m => Regex.Matches(m.Groups[1].Value, @"\d+").Select(n => int.Parse(n.Value, CultureInfo.InvariantCulture)).ToArray())
            .Where(n => n.Length is 2 or 4 && n.All(v => v <= 1000))
            .Select(n => n.Length == 2 ? (X: n[0] / 1000d, Y: n[1] / 1000d) : (X: (n[0] + n[2]) / 2000d, Y: (n[1] + n[3]) / 2000d))
            .Select(p => (Math.Min((int)(p.X * width), width - 1), Math.Min((int)(p.Y * height), height - 1))).Distinct().Take(5).ToArray();

    // Loaded for one look and stopped again, about 4 seconds: left on the card it pushes a big local model out of video memory, and that model then crawls.
    public async Task<string> AskAsync(string png, string what, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, closing.Token);
        await gate.WaitAsync(stop.Token);
        try
        {
            stop.CancelAfter(Limit); // the start, reading the picture and the answer together
            var picture = await File.ReadAllBytesAsync(png, stop.Token);
            using var http = await StartAsync(stop.Token);
            using var response = await http.PostAsJsonAsync("v1/chat/completions", new
            {
                temperature = 0, max_tokens = 64,
                messages = new[] { new { role = "user", content = new object[]
                {
                    new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(picture) } },
                    new { type = "text", text = $"Point to: {what}." },
                } } },
            }, stop.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the finder answered with an error ({(int)response.StatusCode}).");
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(stop.Token);
            return answer.Get("choices").Items().FirstOrDefault().Get("message").Str("content") ?? "";
        }
        finally
        {
            // The next look must get its turn whatever happens to this one's server.
            try { await EndAsync(); Cleaning?.Invoke(); }
            catch (Exception ex) { Trace.WriteLine("ScreenFinder: cleanup failed (" + ex.GetType().Name + ")"); }
            finally { gate.Release(); }
        }
    }

    private async Task<HttpClient> StartAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (port, key) = (LocalInference.ReservePort(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            Process server;
            lock (sync)
            {
                if (closed) throw new OperationCanceledException("AgentDeck is closing.");
                if (running is { HasExited: false }) throw new InvalidOperationException("the finder from the last look is still closing. Try again in a moment.");
                server = Process.Start((Launch ?? Command)(port, key)) ?? throw new InvalidOperationException("the finder could not start.");
                running = server;
                if (!ProcessJob.Assign(server)) // without this it could outlive AgentDeck and keep 3 GB of the graphics card
                {
                    server.Kill(entireProcessTree: true);
                    throw new InvalidOperationException("Windows would not let AgentDeck own the finder's process, so it was not used.");
                }
            }
            var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1 << 20 };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            try
            {
                await LocalInference.WaitUntilReadyAsync(server, http, ct);
                // The picture shows the person's screen: it goes only to the process started above, never to a stranger that took the port.
                if (LoopbackPeer.ListenerPid(port) != server.Id) throw new LocalInference.ServerExitedException("another program answered on the finder's port, so the picture was not sent.");
                return http;
            }
            catch (Exception ex)
            {
                http.Dispose();
                await EndAsync();
                if (ex is not LocalInference.ServerExitedException || !LocalInference.ShouldRetryStart(attempt, true)) throw; // most often the port was taken between ReservePort and the launch
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private ProcessStartInfo Command(int port, string key)
    {
        var start = new ProcessStartInfo(Path.Combine(Folder, Server)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
        foreach (var name in start.Environment.Keys.Where(n => n.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
        start.Environment["LLAMA_API_KEY"] = key;
        // --special: coordinates are control tokens, dropped otherwise. --fit off: the rebuilt mtmd.dll cannot answer the size question --fit asks.
        // Always on the graphics card (about 3 GB): on the processor one look took 49 to 85 seconds.
        foreach (var arg in new[] { "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "--model", Path.Combine(Folder, Model), "--mmproj", Path.Combine(Folder, Eyes),
            "--ctx-size", "4096", "--parallel", "1", "--no-webui", "--special", "--fit", "off", "--gpu-layers", "all" })
            start.ArgumentList.Add(arg);
        return start;
    }

    /// <summary>Ends the server and waits until it is gone, so its video memory is free again when the look returns. One that will not end stays known, and no second one starts beside it.</summary>
    private async Task EndAsync()
    {
        Process? old;
        lock (sync) old = running;
        if (old is null) return;
        for (var attempt = 0; attempt < 2 && !old.HasExited; attempt++)
        {
            Kill(old);
            using var wait = new CancellationTokenSource(Ending);
            try { await old.WaitForExitAsync(wait.Token); } catch (OperationCanceledException) { }
        }
        if (!old.HasExited) return;
        lock (sync) if (ReferenceEquals(running, old)) running = null;
        old.Dispose();
    }

    private static void Kill(Process server)
    {
        try { if (!server.HasExited) server.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    /// <summary>AgentDeck is closing: stops a look under way, keeps a new one from starting and waits a moment for the server to be gone. The process job ends it in any case.</summary>
    public void Shutdown()
    {
        Process? old;
        lock (sync) { closed = true; old = running; }
        closing.Cancel();
        if (old is null) return;
        Kill(old);
        try { old.WaitForExit(3000); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
