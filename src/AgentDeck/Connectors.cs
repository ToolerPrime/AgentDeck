using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// Connectors: hosted MCP servers that Codex and Claude get on every run. Keys are kept with Windows DPAPI
// (this user only) and reach the agent CLIs as environment variables of AgentDeck's process, never on a command line.
// SignIn: a hosted MCP endpoint that supports OAuth, so the user signs in in the browser instead of pasting a key.
internal sealed record ConnectorDef(string Id, string Name, string What, string KeyLabel, string? Url, string? Header, string? Prefix, string Signup, string Cost, string? SignIn = null)
{
    /// <summary>A local server that needs no key or sign-in (second brain search).</summary>
    public bool Keyless => Url is not null && Header is null && SignIn is null;
}

// SignedIn: no key; the agent CLIs hold the OAuth token. Name: set for custom MCP servers the user adds by URL.
internal sealed record ConnectorState(string Id, bool On, string? Secret, string? Url = null, Dictionary<string, string>? Headers = null, bool SignedIn = false, string? Name = null, string[]? OAuthProviders = null);

internal sealed record AppInfo(string Slug, string Name, string Description, string Logo, string Url, string[] Categories);

internal static class Connectors
{
    public static readonly ConnectorDef[] All =
    [
        new("composio", "Composio", "1,000+ apps (Gmail, Slack, GitHub, Notion, Orgo cloud computers, ...) behind one MCP server. Agents send you a link the first time they need an account.",
            "Composio API key", null, null, null, "https://dashboard.composio.dev", "Free tier; paid plans from $29/mo", "https://connect.composio.dev/mcp"),
        new("agentmail", "AgentMail", "Real email inboxes for agents: send, receive and read mail.",
            "AgentMail API key", "https://mcp.agentmail.to/mcp", "x-api-key", "", "https://console.agentmail.to", "Free: 3 inboxes, 3,000 emails a month", "https://mcp.agentmail.to/mcp"),
        new("obsidian", "Obsidian", "Optional. Live edits through Obsidian's Local REST API plugin, which needs its own key and Obsidian open. Agents already read and write your second brain folder without it.",
            "Local REST API key", "http://127.0.0.1:27123/mcp/", "Authorization", "Bearer ", "https://github.com/coddingtonbear/obsidian-local-rest-api", "Free"),
        new("brain", "Second brain search", "Searches your second brain (wiki and projects) with qmd on this PC. Free, local, no key.",
            "", SecondBrainServices.SearchUrl, null, null, "https://github.com/tobi/qmd", "Free, runs on this PC"),
        new("agentphone", "AgentPhone", "Phone numbers, SMS and voice calls for agents (US and Canada). Every call and text asks you to confirm first.",
            "AgentPhone API key", "https://mcp.agentphone.ai/mcp", "Authorization", "Bearer ", "https://agentphone.ai", "Paid after $5 credit: $3/mo a number, 13c/min, 2c/SMS", "https://mcp.agentphone.ai/mcp"),
    ];

    public const string PhoneHarness = "phone-harness";

    public static string Env(string id, int index) => $"AGENTDECK_MCP_{id.ToUpperInvariant()}_{index}";

    public static string Protect(string text) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    public static string Unprotect(string text) => Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser));

    // The servers in use, with each header value already exported to an environment variable.
    public static List<(string Id, string Url, (string Name, string Env)[] Headers)> Active { get; private set; } = [];

    public static void Apply(IEnumerable<ConnectorState> states)
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(k => k.StartsWith("AGENTDECK_MCP_")))
            Environment.SetEnvironmentVariable(name, null);
        var active = new List<(string, string, (string, string)[])>();
        Custom.Clear();
        OAuth.Clear();
        foreach (var state in states.Where(s => s.On))
        {
            var def = All.FirstOrDefault(d => d.Id == state.Id);
            if (state.Name is { } custom) Custom[state.Id] = custom;
            (string, string)[] headers;
            string? url;
            try
            {
                if (state.SignedIn)
                {
                    (headers, url) = ([], def?.SignIn ?? state.Url);
                    if (state.OAuthProviders is { } providers) OAuth[state.Id] = providers;
                }
                else if (state.Headers is { Count: > 0 } saved)
                    (headers, url) = (saved.Select(h => (h.Key, Unprotect(h.Value))).ToArray(), state.Url ?? def?.Url);
                else if (state.Secret is not null && def?.Header is { } header)
                    (headers, url) = ([(header, def.Prefix + Unprotect(state.Secret))], state.Url ?? def.Url);
                else if (def is { Keyless: true })
                {
                    if (!BrainUp) continue; // a dead local server would stall every agent start
                    (headers, url) = ([], def.Url);
                }
                else if (state.Name is not null && state.Url is not null)
                    (headers, url) = ([], state.Url); // custom server with no auth, or OAuth handled by the CLIs
                else continue;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { continue; } // damaged or saved by another Windows user
            if (url is null) continue;
            var exported = headers.Select((h, i) =>
            {
                Environment.SetEnvironmentVariable(Env(state.Id, i), h.Item2);
                return (h.Item1, Env(state.Id, i));
            }).ToArray();
            active.Add((state.Id, url, exported));
        }
        Active = active;
    }

    /// <summary>True once qmd answers on 127.0.0.1:8181. Set by second brain setup.</summary>
    internal static bool BrainUp { get; set; }

    private static readonly Dictionary<string, string> Custom = [];
    private static readonly Dictionary<string, string[]> OAuth = [];

    private static bool Available(string id, string provider) => !OAuth.TryGetValue(id, out var providers) || providers.Contains(provider);
    internal static bool AvailableTo(string provider, string[]? ids = null) => Active.Any(a => (ids is null || ids.Contains(a.Id)) && Available(a.Id, provider));
    private static IEnumerable<(string Id, string Url, (string Name, string Env)[] Headers)> ForTask => Active.Where(a => WorkspaceSession.Current.Value?.ConnectionIds is not { } ids || ids.Contains(a.Id));

    /// <summary>True when this app is connected in Connect apps, a signed-in Composio covers it, or a server is named or addressed for it.</summary>
    public static bool Covers(string app) => ConnectedNames.Any(n => n.Equals(app, StringComparison.OrdinalIgnoreCase)) || Active.Any(a => a.Id == "composio" || NameOf(a.Id).Contains(app, StringComparison.OrdinalIgnoreCase) || a.Url.Contains(app, StringComparison.OrdinalIgnoreCase));

    public static string NameOf(string id) => All.FirstOrDefault(d => d.Id == id)?.Name ?? Custom.GetValueOrDefault(id) ?? id;

    public static string ClaudeServers => string.Concat(ForTask.Where(a => Available(a.Id, "Claude")).Select(a =>
        $",\"{a.Id}\":{{\"type\":\"http\",\"url\":{JsonSerializer.Serialize(a.Url)}" +
        (a.Headers.Length == 0 ? "" : $",\"headers\":{{{string.Join(",", a.Headers.Select(h => $"{JsonSerializer.Serialize(h.Name)}:\"${{{h.Env}}}\""))}}}") + "}"));

    public static string ClaudeAllowed => string.Concat(ForTask.Where(a => Available(a.Id, "Claude")).Select(a => ",mcp__" + a.Id));

    public static string CodexServers => string.Concat(ForTask.Where(a => Available(a.Id, "Codex")).Select(a =>
        $", {a.Id} = {{ url = {JsonSerializer.Serialize(a.Url)}" +
        (a.Headers.Length == 0 ? "" : $", env_http_headers = {{ {string.Join(", ", a.Headers.Select(h => $"{JsonSerializer.Serialize(h.Name)} = \"{h.Env}\""))} }}") + ", enabled = true, startup_timeout_sec = 30 }"));

    internal static IEnumerable<string> CodexIds => ForTask.Where(a => Available(a.Id, "Codex")).Select(a => a.Id);

    internal static async Task<int> VerifyCodexAsync(string id, string url, string workspace, CancellationToken ct)
    {
        using var client = new CodexClient(workspace, (id, url));
        await client.InitializeAsync(ct);
        await client.RequestAsync("thread/start", new { ephemeral = true, approvalPolicy = "never", sandbox = "read-only" }, ct);
        var status = await client.RequestAsync("mcpServerStatus/list", new { }, ct);
        var server = status.GetProperty("data").EnumerateArray().FirstOrDefault(x => x.Str("name") == id);
        var count = server.Get("tools") is { ValueKind: JsonValueKind.Object } tools ? tools.EnumerateObject().Count() : 0;
        if (count == 0) throw new InvalidOperationException("No tools are available yet. Connect Codex to finish sign-in, then refresh again.");
        return count;
    }

    // No-key sign-in: both CLIs run their own MCP OAuth flow in the browser and keep the token themselves.
    // Codex takes the server inline (-c), so its config file is untouched; Claude needs the server registered,
    // so it is added in local scope under AgentDeck's data folder, out of the user's own projects.
    public static async Task<string> SignInAsync(string id, string url, string dataFolder, CancellationToken ct, string provider = "Codex")
    {
        Directory.CreateDirectory(dataFolder);
        async Task<bool> Run(string command, bool required, params string[] args)
        {
            using var cli = new ProviderProcess(command, dataFolder, args);
            var output = cli.ReadAllAsync(ct);
            var ok = await cli.ExitAsync(ct) == 0;
            if (!ok && required)
            {
                await output;
                // CLI output may contain OAuth URLs and codes. Keep these out of UI/logs.
                throw new InvalidOperationException($"{provider} could not finish MCP sign-in. Retry with {provider}, or use an API key.");
            }
            await output;
            return ok;
        }
        if (provider == "Codex")
            await Run("codex", true, "mcp", "login", id, "-c", $"mcp_servers.{id}.url={JsonSerializer.Serialize(url)}", "-c", $"mcp_servers.{id}.enabled=true");
        else if (provider == "Claude")
        {
            if (!await Run("claude", false, "mcp", "get", id))
                await Run("claude", true, "mcp", "add-json", "-s", "local", id, JsonSerializer.Serialize(new { type = "http", url }));
            // Claude's OAuth login only runs in a real terminal, so it opens its own small window to finish in.
            var claude = ToolPath.Find("claude") ?? throw new InvalidOperationException("Claude Code is not installed.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c title Sign in to {id} for Claude Code & \"{claude}\" mcp login {id} & pause")
                { WorkingDirectory = dataFolder, UseShellExecute = true });
            return "Claude (finish in the window that opened)";
        }
        else throw new InvalidOperationException("Choose Codex or Claude for MCP sign-in.");
        return provider;
    }

    // Connect apps: Composio's catalog and this account's connections through AgentDeck's backend, which keeps the house key.
    internal const string AppsId = "apps";
    internal static List<AppInfo> Catalog { get; private set; } = [];
    internal static HashSet<string> Connected { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    internal static IEnumerable<string> ConnectedNames => Connected.Select(s => Catalog.FirstOrDefault(a => a.Slug.Equals(s, StringComparison.OrdinalIgnoreCase))?.Name ?? s);
    private static Task<JsonNode?> AppsCall(object body, CancellationToken ct) => Cloud.SendAsync(HttpMethod.Post, "functions/v1/composio", body, ct);

    public static async Task<List<AppInfo>> CatalogAsync(CancellationToken ct)
    {
        if (Catalog.Count > 0) return Catalog;
        var items = (await AppsCall(new { action = "catalog" }, ct))?["items"] as JsonArray ?? [];
        return Catalog = items.OfType<JsonObject>().Select(i => new AppInfo(i["slug"]?.ToString() ?? "", i["name"]?.ToString() ?? "", i["description"]?.ToString() ?? "",
            i["logo"]?.ToString() ?? "", i["url"]?.ToString() ?? "", (i["categories"] as JsonArray ?? []).Select(c => c?.ToString() ?? "").Where(c => c.Length > 0).ToArray()))
            .Where(a => a.Slug.Length > 0 && a.Name.Length > 0).ToList();
    }

    public static async Task<HashSet<string>> RefreshConnectedAsync(CancellationToken ct)
    {
        var slugs = (await AppsCall(new { action = "connections" }, ct))?["connected"] as JsonArray ?? [];
        return Connected = new(slugs.Select(s => s?.ToString() ?? "").Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<string> AppLinkAsync(string slug, CancellationToken ct) =>
        (await AppsCall(new { action = "link", toolkit = slug }, ct))?["url"]?.ToString() ?? throw new InvalidOperationException("No sign-in page came back. Try again.");

    public static async Task DisconnectAppAsync(string slug, CancellationToken ct)
    {
        await AppsCall(new { action = "disconnect", toolkit = slug }, ct);
        Connected.Remove(slug);
    }

    /// <summary>A device key for the backend's MCP proxy, so Codex and Claude reach this account's apps.</summary>
    public static async Task<(string Url, string Key)> AppsEnableAsync(CancellationToken ct)
    {
        var r = await AppsCall(new { action = "enable" }, ct);
        return (r?["mcp_url"]?.ToString() ?? throw new InvalidOperationException("The apps server did not answer."), r["key"]!.ToString());
    }

    // Composio Tool Router: one session per AgentDeck user gives an MCP URL plus the headers to send with it.
    public static async Task<(string Url, Dictionary<string, string> Headers)> ComposioSessionAsync(string apiKey, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://backend.composio.dev/api/v3.1/tool_router/session")
        {
            Content = new StringContent("""{"user_id":"agentdeck"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-api-key", apiKey);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Composio refused the key ({(int)response.StatusCode}). Check it at dashboard.composio.dev.");
        var mcp = JsonNode.Parse(body)?["mcp"] ?? JsonNode.Parse(body)?["session"]?["mcp"];
        var url = mcp?["url"]?.GetValue<string>() ?? throw new InvalidOperationException("Composio did not return an MCP URL.");
        var headers = (mcp["headers"] as JsonObject)?.ToDictionary(h => h.Key, h => h.Value?.ToString() ?? "") ?? [];
        if (headers.Count == 0) headers["x-api-key"] = apiKey;
        return (url, headers);
    }

    public static bool OnPath(string tool) => ToolPath.Find(tool) is not null;
}
