using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

// The second brain's moving parts that run outside a chat: chat capture into raw/, the Claude Code SessionEnd hook,
// and qmd (free local search over the vault, served as an MCP endpoint with no key).
internal static partial class SecondBrainServices
{
    // ---- Capture: AgentDeck chats become raw notes the translate prompt turns into wiki notes ----

    private const int MaxMessage = 6000;

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotSlug();

    internal static string Slug(string text) => NotSlug().Replace(text.ToLowerInvariant(), "-").Trim('-') is { Length: > 0 } s ? s[..Math.Min(s.Length, 60)].TrimEnd('-') : "chat";

    /// <summary>Writes the messages newer than <paramref name="since"/> to raw/agentdeck. Returns the newest captured time, or null when nothing was written.</summary>
    internal static DateTimeOffset? Capture(string vault, string chatId, string chatName, IReadOnlyList<Entry> entries, DateTimeOffset? since)
    {
        var fresh = entries.Where(e => e.At is { } at && (since is null || at > since) && e.Text.Trim().Length > 0).ToList();
        if (fresh.Count == 0 || !fresh.Any(e => e.Author == "You")) return null; // nothing said by the user: no note worth keeping
        var first = fresh[0].At!.Value.ToLocalTime();
        var folder = Path.Combine(vault, "raw", "agentdeck");
        Directory.CreateDirectory(folder);
        var name = $"{first:yyyy-MM-dd-HHmm}-{Slug(chatName)}";
        var file = Path.Combine(folder, name + ".md");
        for (var n = 2; File.Exists(file); n++) file = Path.Combine(folder, $"{name}-{n}.md");
        var text = new StringBuilder()
            .AppendLine("---")
            .AppendLine($"title: \"{chatName.Replace("\"", "")}\"")
            .AppendLine("source_type: agentdeck-chat")
            .AppendLine($"chat_id: {chatId}")
            .AppendLine($"date: {first:yyyy-MM-dd}")
            .AppendLine($"messages: {fresh.Count}")
            .AppendLine("---").AppendLine();
        foreach (var e in fresh)
        {
            var body = TextSafety.Answer(e.Text).Trim();
            if (body.Length > MaxMessage) body = body[..MaxMessage] + "\n\n[trimmed]";
            text.AppendLine(e.Author == "You" ? "## Me" : "## " + e.Author).AppendLine(body);
            if (e.Attachments.Length > 0) text.AppendLine("Attached: " + string.Join(", ", e.Attachments.Select(a => a.Name)));
            text.AppendLine();
        }
        File.WriteAllText(file, text.ToString());
        return fresh.Max(e => e.At);
    }

    // ---- Claude Code sessions: a SessionEnd hook runs the vault's scripts/session_to_md.py ----

    /// <summary>Adds (or replaces) the session capture hook in Claude Code's settings.json. Keeps every other hook; drops empty entries.</summary>
    internal static void InstallClaudeHook(string settingsPath, string vault, string python)
    {
        var script = Path.Combine(vault, "scripts", "session_to_md.py");
        if (!File.Exists(script)) throw new InvalidOperationException("The vault has no scripts/session_to_md.py. Set up the vault first.");
        var root = File.Exists(settingsPath) ? JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject ?? [] : [];
        if (File.Exists(settingsPath)) File.Copy(settingsPath, settingsPath + ".bak", true);
        var hooks = root["hooks"] as JsonObject ?? [];
        root["hooks"] = hooks;
        var kept = new JsonArray();
        if (hooks["SessionEnd"] is JsonArray old)
            foreach (var item in old)
                if (item is JsonObject entry && !entry.ToJsonString().Contains("session_to_md", StringComparison.OrdinalIgnoreCase)) kept.Add(entry.DeepClone()); // the kit once left a null here
        kept.Add(new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = $"\"{python}\" \"{script.Replace('\\', '/')}\"" }) });
        hooks["SessionEnd"] = kept;
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    internal static bool ClaudeHookInstalled(string settingsPath) =>
        File.Exists(settingsPath) && File.ReadAllText(settingsPath).Contains("session_to_md", StringComparison.OrdinalIgnoreCase);

    internal static string ClaudeSettings => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    // ---- qmd: local hybrid search, served on 127.0.0.1:8181/mcp ----

    internal const string SearchUrl = "http://127.0.0.1:8181/mcp";
    private const string HealthUrl = "http://127.0.0.1:8181/health";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    internal static async Task<bool> SearchUp(HttpMessageHandler? handler = null)
    {
        try
        {
            if (handler is null) return (await Http.GetAsync(HealthUrl)).IsSuccessStatusCode;
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            return (await http.GetAsync(HealthUrl)).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }

    private static async Task<(int Code, string Output)> Run(string exe, string args, int seconds = 600)
    {
        var start = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + exe);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
        return (process.ExitCode, await output + await error);
    }

    internal static int NodeMajor(string version) => Regex.Match(version, @"v?(\d+)\.") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

    /// <summary>The collection name that already indexes <paramref name="folder"/>, parsed from `qmd collection show` output, else null.</summary>
    internal static string? CollectionFor(IEnumerable<(string Name, string Show)> collections, string folder)
    {
        var want = Path.GetFullPath(folder).TrimEnd('\\', '/');
        foreach (var (name, show) in collections)
            if (Regex.Match(show, @"Path:\s*(.+)") is { Success: true } m && Path.GetFullPath(m.Groups[1].Value.Trim()).TrimEnd('\\', '/').Equals(want, StringComparison.OrdinalIgnoreCase))
                return name;
        return null;
    }

    /// <summary>Installs node and qmd if needed, indexes the vault's wiki/ and projects/, and starts the qmd MCP server. Returns true when search answers.</summary>
    internal static async Task<bool> SetUpSearch(string vault, Action<string> log, Func<bool> mayInstallNode)
    {
        if (Indexed(vault) && await SearchUp()) return true;
        var node = ToolPath.Find("node");
        var version = node is null ? "" : (await Run(node, "--version", 30)).Output;
        if (NodeMajor(version) < 22)
        {
            if (!mayInstallNode()) { log("Second brain search needs Node.js 22 or newer."); return false; }
            log("Installing Node.js for second brain search…");
            await Run("winget", "install --id OpenJS.NodeJS.LTS -e --silent --accept-source-agreements --accept-package-agreements", 900);
            node = ToolPath.Find("node") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            if (!File.Exists(node) || NodeMajor((await Run(node, "--version", 30)).Output) < 22) { log("Node.js 22 or newer is not available; search stays off."); return false; }
        }
        var npm = Path.Combine(Path.GetDirectoryName(node)!, "npm.cmd");
        var globalRoot = (await Run(File.Exists(npm) ? npm : "npm.cmd", "root -g", 60)).Output.Trim();
        var qmd = Path.Combine(globalRoot, "@tobilu", "qmd", "dist", "cli", "qmd.js");
        if (!File.Exists(qmd))
        {
            log("Installing qmd (local search)…");
            await Run(File.Exists(npm) ? npm : "npm.cmd", "install -g @tobilu/qmd", 900);
            if (!File.Exists(qmd)) { log("qmd did not install; search stays off."); return false; }
        }
        // The npm shim is unreliable on Windows: call qmd's JS entry with node directly.
        Task<(int, string)> Qmd(string args, int seconds = 600) => Run(node!, $"\"{qmd}\" {args}", seconds);
        var listed = (await Qmd("collection list", 60)).Item2;
        var names = Regex.Matches(listed, @"^(\S+) \(qmd://", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        var shown = new List<(string, string)>();
        foreach (var name in names) shown.Add((name, (await Qmd($"collection show \"{name}\"", 60)).Item2));
        foreach (var part in new[] { "wiki", "projects" })
        {
            var folder = Path.Combine(vault, part);
            if (!Directory.Exists(folder) || CollectionFor(shown, folder) is not null) continue;
            var mine = "agentdeck-" + part; // AgentDeck's own names, so a user's existing collections are never touched
            if (names.Contains(mine)) await Qmd($"collection remove {mine}", 60);
            await Qmd($"collection add \"{folder}\" --name {mine}", 120);
        }
        if (!await SearchUp())
        {
            ProcessJob.Start(new ProcessStartInfo(node!, $"\"{qmd}\" mcp --http --host 127.0.0.1 --port 8181") { UseShellExecute = false, CreateNoWindow = true });
            for (var i = 0; i < 20 && !await SearchUp(); i++) await Task.Delay(1000);
        }
        // Keyword search works now; vectors build in the background (a one-time model download on a new PC).
        _ = Task.Run(async () => { await Qmd("update", 1800); await Qmd("embed", 3600); });
        var up = await SearchUp();
        if (up) MarkIndexed(vault);
        log(up ? "Second brain search is on." : "qmd is installed but its server did not answer on port 8181; search stays off.");
        return up;
    }

    // ponytail: a marker file says this vault's folders were added to qmd; delete it to force a recheck.
    private static bool Indexed(string vault)
    {
        var marker = Path.Combine(vault, ".obsidian", "agentdeck-search");
        return File.Exists(marker) && File.ReadAllText(marker).Trim() == Path.GetFullPath(vault);
    }

    internal static void MarkIndexed(string vault)
    {
        Directory.CreateDirectory(Path.Combine(vault, ".obsidian"));
        File.WriteAllText(Path.Combine(vault, ".obsidian", "agentdeck-search"), Path.GetFullPath(vault));
    }
}
