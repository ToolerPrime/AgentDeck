using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;

namespace AgentDeck;

// Runs the Jarvis V5 Next.js backend (its resources\app bundle, started with `node server.js`) as a localhost sidecar and
// proxies HTTP routes to it, so a delegated agent can reach every Jarvis capability the bundle exposes as an /api route:
// web search, weather, memory, system stats, app/media control, automations, document ingestion, printers, CAD and more.
// The sidecar starts on first use, binds 127.0.0.1 only, and is killed when this MCP process exits.
internal static class JarvisBridge
{
    private const int Port = 37193;
    private static readonly string Base = $"http://127.0.0.1:{Port}";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Process? server;

    // The app's resources\app folder (the one holding server.js). JARVIS_BUNDLE wins; otherwise the usual install spots.
    internal static string? Bundle()
    {
        if (Environment.GetEnvironmentVariable("JARVIS_BUNDLE") is { Length: > 0 } set && File.Exists(Path.Combine(set, "server.js"))) return set;
        string[] guesses =
        [
            @"G:\Jarvisdesktop\resources\app",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "jarvis", "resources", "app"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Jarvis", "resources", "app"),
        ];
        return guesses.FirstOrDefault(g => File.Exists(Path.Combine(g, "server.js")));
    }

    private static async Task EnsureAsync(CancellationToken ct)
    {
        if (server is { HasExited: false }) return;
        await Gate.WaitAsync(ct);
        try
        {
            if (server is { HasExited: false }) return;
            var bundle = Bundle() ?? throw new InvalidOperationException(
                "Jarvis backend not found. Set the JARVIS_BUNDLE environment variable to the app's resources\\app folder (the one holding server.js).");
            var start = new ProcessStartInfo("node", "server.js") { WorkingDirectory = bundle, UseShellExecute = false, CreateNoWindow = true };
            start.Environment["PORT"] = Port.ToString();
            start.Environment["HOSTNAME"] = "127.0.0.1";
            start.Environment["NODE_ENV"] = "production";
            var proc = Process.Start(start) ?? throw new InvalidOperationException("Jarvis backend failed to start. Is Node.js on PATH?");
            server = proc;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } };
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(60));
            while (true)
            {
                ready.Token.ThrowIfCancellationRequested();
                try { if ((await Http.GetAsync(Base + "/api/host-check", ready.Token)).IsSuccessStatusCode) return; }
                catch (HttpRequestException) { /* still starting */ }
                await Task.Delay(500, ready.Token);
            }
        }
        finally { Gate.Release(); }
    }

    internal static async Task<(int Status, string Body)> CallAsync(string route, string method, string? body, CancellationToken ct)
    {
        await EnsureAsync(ct);
        var verb = method.Trim().ToUpperInvariant();
        using var request = new HttpRequestMessage(new HttpMethod(verb), Base + (route.StartsWith('/') ? route : "/" + route));
        if (body is { Length: > 0 } && verb is not ("GET" or "HEAD"))
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var reply = await Http.SendAsync(request, ct);
        return ((int)reply.StatusCode, await reply.Content.ReadAsStringAsync(ct));
    }
}
