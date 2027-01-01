using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
            "Composio key (starts with ck_)", ConnectUrl, "x-consumer-api-key", "", "https://dashboard.composio.dev", "Free tier; paid plans from $29/mo", ConnectUrl),
        new("agentmail", "AgentMail", "Real email inboxes for agents: send, receive and read mail.",
            "AgentMail API key", "https://mcp.agentmail.to/mcp", "x-api-key", "", "https://console.agentmail.to", "Free: 3 inboxes, 3,000 emails a month", "https://mcp.agentmail.to/mcp"),
        new("obsidian", "Obsidian", "Optional. Live edits through Obsidian's Local REST API plugin, which needs its own key and Obsidian open. Agents already read and write your second brain folder without it.",
            "Local REST API key", "http://127.0.0.1:27123/mcp/", "Authorization", "Bearer ", "https://github.com/coddingtonbear/obsidian-local-rest-api", "Free"),
        new("brain", "Second brain search", "Searches your second brain (wiki and projects) with qmd on this PC. Free, local, no key.",
            "", SecondBrainServices.SearchUrl, null, null, "https://github.com/tobi/qmd", "Free, runs on this PC"),
        new("agentphone", "AgentPhone", "Phone numbers, SMS and voice calls for agents (US and Canada). Every call and text asks you to confirm first.",
            "AgentPhone API key", "https://mcp.agentphone.ai/mcp", "Authorization", "Bearer ", "https://agentphone.ai", "Paid after $5 credit: $3/mo a number, 13c/min, 2c/SMS", "https://mcp.agentphone.ai/mcp"),
        new("orgo", "Orgo", "Cloud computers for agents: start a desktop in the cloud, then click, type, run shell commands and read the screen.",
            "Orgo API key", "https://www.orgo.ai/mcp", "Authorization", "Bearer ", "https://www.orgo.ai", "Paid per cloud computer (see orgo.ai pricing)", "https://www.orgo.ai/mcp"),
    ];

    public const string PhoneHarness = "phone-harness";

    public static string Env(string id, int index) => $"AGENTDECK_MCP_{id.ToUpperInvariant()}_{index}";

    public static string Protect(string text) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    public static string Unprotect(string text) => Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser));

    /// <summary>The saved states agents get as MCP servers. AgentMail and AgentPhone keys belong to the built-in email and phone tool,
    /// so those two reach agents here only through a browser sign-in (no key), like Orgo.</summary>
    public static IEnumerable<ConnectorState> ForAgents(IEnumerable<ConnectorState> states) =>
        states.Where(s => s.Id is not ("agentmail" or "agentphone") || s.SignedIn && s.Secret is null);

    // The servers in use, with each header value already exported to an environment variable.
    public static List<(string Id, string Url, (string Name, string Env)[] Headers)> Active { get; private set; } = [];

    public static void Apply(IEnumerable<ConnectorState> states)
    {
        ComposioKey = null;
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
                // A pasted key wins over an agent sign-in: signing in after saving a key used to hide the key (Connect apps and the Jarvis calendar asked for it again).
                if (state.SignedIn && state.Secret is null && state.Headers is not { Count: > 0 })
                {
                    (headers, url) = ([], def?.SignIn ?? state.Url);
                    // Older saves stored "Claude (finish in the window that opened)": only the first word names the agent.
                    if (state.OAuthProviders is { } providers) OAuth[state.Id] = [.. providers.Select(p => p.Split(' ')[0])];
                }
                else if (state.Headers is { Count: > 0 } saved)
                    (headers, url) = (saved.Select(h => (h.Key, Unprotect(h.Value))).ToArray(), state.Url ?? def?.Url);
                else if (state.Secret is not null && def?.Header is { } header)
                {
                    (headers, url) = ([(header, def.Prefix + Unprotect(state.Secret))], state.Url ?? def.Url);
                    if (state.Id == "composio" && headers[0].Item2.StartsWith("ck_", StringComparison.Ordinal)) ComposioKey = headers[0].Item2;
                }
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

    /// <summary>The header values of the servers in use (API keys), whole and without a scheme word such as "Bearer", for scrubbing text a model will read.
    /// Under eight characters is a version or flag header, not a key, and scrubbing it would blank ordinary words.</summary>
    public static IEnumerable<string> Secrets() => Active.SelectMany(a => a.Headers).Select(h => Environment.GetEnvironmentVariable(h.Env)).OfType<string>()
        .SelectMany(v => new[] { v, v[(v.IndexOf(' ') + 1)..] }).Where(v => v.Length >= 8).Distinct();

    /// <summary>True once qmd answers on 127.0.0.1:8181. Set by second brain setup, or by the probe at startup.</summary>
    internal static bool BrainUp { get; set; }

    /// <summary>False until the startup probe or setup has asked qmd, so the state reads Checking rather than not running.</summary>
    internal static bool BrainChecked { get; set; }

    /// <summary>qmd often already runs (a logon task starts it): ask it at startup instead of waiting for second brain setup.</summary>
    internal static async Task<bool> ProbeBrainAsync(System.Net.Http.HttpMessageHandler? handler = null)
    {
        BrainUp = await SecondBrainServices.SearchUp(handler);
        BrainChecked = true;
        return BrainUp;
    }

    private static readonly Dictionary<string, string> Custom = [];
    private static readonly Dictionary<string, string[]> OAuth = [];

    private static bool Available(string id, string provider) => !OAuth.TryGetValue(id, out var providers) || providers.Contains(provider);
    internal static bool AvailableTo(string provider, string[]? ids = null, string? app = null) =>
        Active.Any(a => (ids is null || ids.Contains(a.Id)) && Available(a.Id, provider) &&
            (app is null || a.Id == AppsServer || (a.Id == "composio" && !Personal && Cloud.Session is null)
                || MatchesApp(a.Id, a.Url, app)));
    private static IEnumerable<(string Id, string Url, (string Name, string Env)[] Headers)> ForTask => Active.Where(a => WorkspaceSession.Current.Value?.ConnectionIds is not { } ids || ids.Contains(a.Id));

    // An MCP gateway is not proof of a live account for any particular app.
    internal static bool Dedicated(string app, string[]? ids, string? provider = null) => Active.Any(a =>
        (ids is null || ids.Contains(a.Id)) && (provider is null || Available(a.Id, provider)) && MatchesApp(a.Id, a.Url, app));
    private static bool MatchesApp(string id, string url, string app)
    {
        if (id is "composio" or AppsId || string.IsNullOrWhiteSpace(app)) return false;
        // Match "Google Drive" to google-drive, google_drive, or googledrive. Ignore query strings and partial words.
        var pattern = @"(?<![\p{L}\p{N}])" + string.Join(@"[\s._-]*", app.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + @"(?![\p{L}\p{N}])";
        bool Matches(string text) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Matches(NameOf(id)) || Matches(id) || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && Matches(uri.Host + uri.AbsolutePath));
    }
    // CLI-only Composio manages account selection itself. With Connect apps, check the account for the requested app.
    public static bool Covers(string app) => Dedicated(app, null) || ConnectedNames.Any(n => n.Equals(app, StringComparison.OrdinalIgnoreCase))
        || (!Personal && Cloud.Session is null && Active.Any(a => a.Id == "composio"));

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
            // Claude's OAuth login only runs in a real terminal, so it opens its own small window; it counts as connected only once that login succeeds.
            var claude = ToolPath.Find("claude") ?? throw new InvalidOperationException("Claude Code is not installed.");
            using var login = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c title Sign in to {id} for Claude Code & \"{claude}\" mcp login {id} || (pause & exit /b 1)")
                { WorkingDirectory = dataFolder, UseShellExecute = true }) ?? throw new InvalidOperationException("Could not open the Claude sign-in window.");
            await login.WaitForExitAsync(ct);
            if (login.ExitCode != 0) throw new InvalidOperationException("Claude sign-in did not finish. Press Connect Claude to try again.");
            return "Claude";
        }
        else throw new InvalidOperationException("Choose Codex or Claude for MCP sign-in.");
        return provider;
    }

    // Connect apps. The catalog is Composio's public toolkits page. Connections run on the person's own Composio key (ck_, Composio
    // Connect) when one is saved, else through AgentDeck's backend and its house project key.
    internal const string AppsId = "apps";
    internal const string ConnectUrl = "https://connect.composio.dev/mcp";
    /// <summary>The person's Composio Connect key, set by Apply; null when none is saved.</summary>
    internal static string? ComposioKey { get; private set; }
    internal static bool Personal => ComposioKey is not null;
    /// <summary>The MCP server agents use for connected apps.</summary>
    internal static string AppsServer => Personal ? "composio" : AppsId;
    internal static List<AppInfo> Catalog { get; private set; } = [];
    internal static HashSet<string> Connected { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    internal static IEnumerable<string> ConnectedNames => Connected.Select(s => Catalog.FirstOrDefault(a => a.Slug.Equals(s, StringComparison.OrdinalIgnoreCase))?.Name ?? s);
    private static Task<JsonNode?> AppsCall(object body, CancellationToken ct) => Cloud.SendAsync(HttpMethod.Post, "functions/v1/composio", body, ct);

    // One Composio Connect meta-tool call; returns its "data". The server answers in SSE ("data: {...}") or plain JSON.
    internal static async Task<JsonNode?> ConnectCallAsync(string key, string tool, object args, CancellationToken ct, HttpClient? client = null, bool whole = false)
    {
        using var own = client is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(90) } : null;
        var http = client ?? own!;
        using var request = new HttpRequestMessage(HttpMethod.Post, ConnectUrl) { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args } }), Encoding.UTF8, "application/json") };
        request.Headers.Add("x-consumer-api-key", key);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? text;
        var envelope = JsonNode.Parse(line);
        if (!response.IsSuccessStatusCode || envelope?["error"] is not null)
            throw new InvalidOperationException((int)response.StatusCode is 401 or 403 ? "Composio did not accept that key. Copy it again from dashboard.composio.dev." : "Composio: " + ((envelope?["error"] as JsonObject)?["message"] ?? envelope?["error"] ?? (int)response.StatusCode));
        var body = envelope?["result"]?["content"]?[0]?["text"]?.ToString() ?? "{}";
        if (!body.TrimStart().StartsWith('{')) throw new InvalidOperationException("Composio: " + body); // plain-text MCP errors, e.g. an unknown tool
        var inner = JsonNode.Parse(body);
        if (whole) return inner; // the caller reads each result's own error
        if (inner?["successful"]?.GetValue<bool>() == false) throw new InvalidOperationException("Composio: " + inner["error"]);
        return inner?["data"];
    }

    private static Task<JsonNode?> Connections(IEnumerable<object> toolkits, CancellationToken ct) =>
        ConnectCallAsync(ComposioKey!, "COMPOSIO_MANAGE_CONNECTIONS", new { toolkits = toolkits.ToArray() }, ct);

    private static bool IsActive(JsonNode? result) => result?["status"]?.ToString() is "active" or "ACTIVE"
        || (result?["accounts"] as JsonArray ?? []).Any(a => string.Equals(a?["status"]?.ToString(), "active", StringComparison.OrdinalIgnoreCase));

    // shortcut: parses the page's embedded Next.js data and re-downloads it (about 3 MB) once per app start; move to a cached file if it gets slow.
    public static async Task<List<AppInfo>> CatalogAsync(CancellationToken ct)
    {
        if (Catalog.Count > 0) return Catalog;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        Catalog = ParseCatalog(await http.GetStringAsync("https://composio.dev/toolkits", ct));
        return Catalog.Count > 0 ? Catalog : throw new InvalidOperationException("Composio's app list did not load. Try again in a minute.");
    }

    internal static List<AppInfo> ParseCatalog(string html)
    {
        static string Str(string escaped) => JsonSerializer.Deserialize<string>("\"" + escaped + "\"") ?? "";
        var flat = string.Concat(System.Text.RegularExpressions.Regex.Matches(html, @"self\.__next_f\.push\(\[1,""((?:[^""\\]|\\.)*)""\]\)").Select(m => Str(m.Groups[1].Value)));
        const string text = @"((?:[^""\\]|\\.)*)";
        var rank = System.Text.RegularExpressions.Regex.Matches(flat, @"""slug"":""([a-z0-9_-]+)"",""name"":""" + text + @""",""description"":""" + text + @""",""logo"":""[^""]*"",""rank"":(\d+)")
            .GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => int.Parse(g.First().Groups[4].Value));
        return System.Text.RegularExpressions.Regex.Matches(flat, @"""name"":""" + text + @""",""slug"":""([a-z0-9_-]+)"",""short_description"":""" + text + @""".{0,4000}?""logo_url"":""([^""]*)"",""categories"":\[([^\]]*)\]")
            .Select(m => new AppInfo(m.Groups[2].Value, Str(m.Groups[1].Value), Str(m.Groups[3].Value).Split('\n')[0], m.Groups[4].Value, "",
                System.Text.RegularExpressions.Regex.Matches(m.Groups[5].Value, @"""([^""]+)""").Select(c => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(c.Groups[1].Value)).ToArray()))
            .DistinctBy(a => a.Slug).OrderBy(a => rank.GetValueOrDefault(a.Slug, int.MaxValue)).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static async Task<HashSet<string>> RefreshConnectedAsync(CancellationToken ct)
    {
        if (Personal)
        {
            var catalog = await CatalogAsync(ct);
            var results = (await Connections(catalog.Select(a => (object)new { name = a.Slug, action = "list" }), ct))?["results"] as JsonObject;
            return Connected = new((results ?? []).Where(r => IsActive(r.Value)).Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
        }
        var slugs = (await AppsCall(new { action = "connections" }, ct))?["connected"] as JsonArray ?? [];
        return Connected = new(slugs.Select(s => s?.ToString() ?? "").Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Signed-in accounts for one app (Composio allows several per app), and whether its last sign-in failed.</summary>
    public static async Task<(int Active, bool Failed)> AccountsAsync(string slug, CancellationToken ct)
    {
        if (!Personal) return ((await RefreshConnectedAsync(ct)).Contains(slug) ? 1 : 0, false);
        var r = (await Connections([new { name = slug, action = "list" }], ct))?["results"]?[slug];
        var accounts = (r?["accounts"] as JsonArray ?? []).Select(a => a?["status"]?.ToString() ?? "").ToArray();
        var active = accounts.Count(s => s.Equals("active", StringComparison.OrdinalIgnoreCase));
        if (active == 0 && IsActive(r)) active = 1;
        if (active > 0) Connected.Add(slug); else Connected.Remove(slug);
        return (active, accounts.Any(s => s.Equals("failed", StringComparison.OrdinalIgnoreCase)) || string.Equals(r?["status"]?.ToString(), "failed", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Ids of the signed-in accounts for one app, through the person's own Composio key.</summary>
    internal static async Task<string[]> AccountIdsAsync(string slug, CancellationToken ct) =>
        ((await Connections([new { name = slug, action = "list" }], ct))?["results"]?[slug]?["accounts"] as JsonArray ?? [])
            .Where(a => string.Equals(a?["status"]?.ToString(), "active", StringComparison.OrdinalIgnoreCase)).Select(a => a?["id"]?.ToString()).OfType<string>().ToArray();

    public static async Task<string> AppLinkAsync(string slug, CancellationToken ct) =>
        (Personal ? (await Connections([new { name = slug, action = "add" }], ct))?["results"]?[slug]?["redirect_url"]?.ToString()
            : (await AppsCall(new { action = "link", toolkit = slug }, ct))?["url"]?.ToString()) ?? throw new InvalidOperationException("No sign-in page came back. Try again.");

    public static async Task DisconnectAppAsync(string slug, CancellationToken ct)
    {
        if (Personal)
        {
            var accounts = (await Connections([new { name = slug, action = "list" }], ct))?["results"]?[slug]?["accounts"] as JsonArray ?? [];
            var ids = accounts.Select(a => a?["id"]?.ToString()).OfType<string>().ToArray();
            if (ids.Length > 0) await Connections(ids.Select(id => (object)new { name = slug, action = "remove", account_id = id }), ct);
        }
        else await AppsCall(new { action = "disconnect", toolkit = slug }, ct);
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
