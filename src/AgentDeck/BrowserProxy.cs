using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDeck;

// Sits between Claude Code, Codex or OwnBrowserClient and chrome-devtools-mcp. Same tools, same names. Three additions, in every run mode:
// calls work only on tabs this run opened with new_page, and the person's other tabs are not even listed; use_open_tab asks them for one;
// {{vault:label.password}} in a fill is replaced with the saved value if the page and the box's own frame belong to that login's site;
// and every reply has saved passwords and the codes made here scrubbed out, so the model never sees one.
internal static class BrowserProxy
{
    const string Package = "chrome-devtools-mcp@1.15.0";
    internal const string OpenTab = "use_open_tab";
    const string NotYours = "That is not a tab this task opened, so nothing was done. Open a page with new_page and use its pageId. Only if the person asked about a tab they already have open, call " + OpenTab + " with words from its title or address: they are asked first.";
    static readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> Waiting = new();
    static readonly ConcurrentDictionary<int, bool> Tabs = new(); // opened by this run, or handed over by the person
    static readonly ConcurrentDictionary<string, bool> Opening = new(); // new_page requests still running
    static readonly ConcurrentBag<string> Codes = []; // one-time codes made here
    static int counter;

    // Default attaches to the user's own browser. AGENTDECK_BROWSER_URL points it at any Chrome started with a debugging port instead (a separate test profile; AgentDeck never sets it for its own Browser tab).
    internal static string? TestUrl => Environment.GetEnvironmentVariable("AGENTDECK_BROWSER_URL") is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback
        ? u.GetLeftPart(UriPartial.Authority) : null;

    /// <summary>The browser named after --browser-proxy: none means Chrome, and anything but one known id is refused (null).</summary>
    internal static OwnBrowser? Pick(string[] args) => args is [] ? OwnBrowser.All[0] : args is [var id] ? OwnBrowser.Find(id) : null;

    internal static ProcessStartInfo Command(OwnBrowser own)
    {
        var start = new ProcessStartInfo("cmd")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        };
        // ArgumentList quotes the profile folder, which has a space in it.
        foreach (var arg in (string[])["/c", "npx", "-y", Package, .. TestUrl is { } url ? ["--browserUrl", url] : own.Args]) start.ArgumentList.Add(arg);
        return start;
    }

    /// <summary>A tool result that says why the call was not made.</summary>
    internal static string Refusal(JsonNode? id, string message, bool error = true) => new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
        ["result"] = new JsonObject { ["isError"] = error, ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = message } } }
    }.ToJsonString();

    /// <param name="args">What followed --browser-proxy on the command line.</param>
    public static async Task<int> RunAsync(string[] args)
    {
        if (Pick(args) is not { } own) return 2; // never guess a browser
        // Raw streams, not Console encodings: the desktop exe has no console, and setting an encoding on one throws.
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var child = Process.Start(Command(own)) ?? throw new InvalidOperationException("Could not start chrome-devtools-mcp.");
        var childIn = child.StandardInput;
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        var writeLock = new object();
        void ToChild(string line) { lock (childIn) { childIn.WriteLine(line); childIn.Flush(); } }
        void ToClient(string line) { lock (writeLock) { stdout.WriteLine(line); stdout.Flush(); } }

        // Child to client: route our own page lookups to their waiters, scrub everything else.
        var pump = Task.Run(async () =>
        {
            while (await child.StandardOutput.ReadLineAsync() is string line)
            {
                JsonNode? node = null;
                try { node = JsonNode.Parse(line); } catch (System.Text.Json.JsonException) { }
                if (node is null) continue; // not a message, and it could not be checked
                if (node["id"]?.GetValue<object>()?.ToString() is string id && Waiting.TryRemove(id, out var waiter)) { waiter.TrySetResult(node); continue; }
                if (node["id"] is { } answered && Opening.TryRemove(answered.ToJsonString(), out _)) Remember(node["result"]);
                if (node["result"]?["tools"] is JsonArray tools && Environment.GetEnvironmentVariable(BrowserTool.OwnerVariable) is not null) tools.Add(JsonNode.Parse(OpenTabTool));
                HideOtherTabs(node["result"], Tabs.ContainsKey);
                ToClient(Scrub(node).ToJsonString());
            }
        });

        while (stdin.ReadLine() is string input)
        {
            if (string.IsNullOrWhiteSpace(input)) continue;
            JsonNode? request = null;
            try { request = JsonNode.Parse(input); } catch (System.Text.Json.JsonException) { }
            var call = request?["method"]?.GetValue<string>() == "tools/call";
            // Checked on every call, so it works as soon as the person turns remote debugging on.
            if (call && TestUrl is null && own.NotReady is { } why) { ToClient(Refusal(request?["id"], why)); continue; }
            if (request is null) continue; // what cannot be read here cannot be checked
            if (!call) { ToChild(input); continue; }
            try
            {
                var tool = request["params"]?["name"]?.GetValue<string>() ?? "";
                var arguments = request["params"]?["arguments"];
                if (tool == OpenTab) { ToClient(Scrub(JsonNode.Parse(Refusal(request["id"], await OpenTabAsync(ToChild, arguments?["words"]?.GetValue<string>() ?? "", own), error: false))!).ToJsonString()); continue; }
                if (tool == "new_page") Opening[request["id"]?.ToJsonString() ?? ""] = true;
                else if (tool != "list_pages" && !(arguments?["pageId"] is JsonValue named && named.TryGetValue<int>(out var page) && Tabs.ContainsKey(page))) throw new InvalidOperationException(NotYours);
                if (Vault.HasPlaceholder(input)) await FillInAsync(ToChild, tool, arguments);
                ToChild(request.ToJsonString()); // as read here, so the server cannot read the same line another way
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // Refuse without touching the browser. The model sees why, never a secret.
                ToClient(Refusal(request?["id"], ex.Message));
            }
        }
        try { childIn.Close(); child.WaitForExit(3000); } catch (Exception) { }
        await Task.WhenAny(pump, Task.Delay(1000));
        return 0;
    }

    // A script or navigation tool could hand the real value straight back (or to another site), and type_text types wherever the focus is.
    internal static bool FillTool(string name) => name is "fill" or "fill_form";

    /// <summary>Which frame a box is in and what it is for: "password", "code", "maybe" (a code box by its name) or empty.</summary>
    // shortcut: the box's own frame answers this, so a hostile frame that replaces JSON.stringify could lie; ask the browser for the frame's address if the server ever offers it.
    internal const string BoxScript = """
        el => { const i = el.tagName === 'INPUT' ? el : null, has = (a, w) => (i.getAttribute(a) || '').toLowerCase().includes(w);
          return [location.hostname, !i ? '' : i.type === 'password' || has('autocomplete', 'password') || i.style.getPropertyValue('-webkit-text-security') === 'disc' ? 'password'
            : i.maxLength === 1 || has('autocomplete', 'one-time-code') ? 'code' : ['name', 'id'].some(a => has(a, 'otp') || has(a, 'code')) || i.inputMode === 'numeric' ? 'maybe' : '']; }
        """;

    /// <summary>Swaps the placeholders of a fill for their values, or throws with the reason. The tab and the frame the box is in must both be the login's site.</summary>
    static async Task FillInAsync(Action<string> toChild, string tool, JsonNode? arguments)
    {
        if (!FillTool(tool)) throw new InvalidOperationException($"Saved logins can only be typed into a box with fill or fill_form, not passed to '{tool}'.");
        var pageId = arguments!["pageId"]!;
        var host = HostOf(await AskAsync(toChild, "list_pages", []) ?? "", pageId.ToJsonString());
        using var store = OpenStore();
        var entries = Vault.Load(store);
        void Audit(VaultAudit a) { try { store.Append("vault-audit", a); } catch (Exception) { } }
        foreach (var box in tool == "fill" ? [arguments] : (arguments["elements"] as JsonArray)?.ToArray() ?? [])
        {
            if (box?["value"]?.GetValue<string>() is not { } text || !Vault.HasPlaceholder(text)) continue;
            var about = ScriptValue<string[]>(await AskAsync(toChild, "evaluate_script", new() { ["pageId"] = pageId.DeepClone(), ["function"] = BoxScript, ["args"] = new JsonArray(box["uid"]?.DeepClone()), ["waitForStableDom"] = false }) ?? "");
            if (about is not [var frame, var kind]) throw new InvalidOperationException("AgentDeck could not check what kind of field that is, so nothing was typed.");
            if (text.Contains(".password}}", StringComparison.Ordinal) && kind != "password") throw new InvalidOperationException("That is not a password box, so the saved password was not typed.");
            if (text.Contains(".code}}", StringComparison.Ordinal) && kind.Length == 0) throw new InvalidOperationException("That is not a box for a code, so the code was not typed. Ask the person to enter it themselves.");
            box["value"] = Vault.Resolve(text, entries, host, Audit, Codes.Add);
            if (frame != host) box["value"] = Vault.Resolve(text, entries, frame, Audit, Codes.Add);
        }
    }

    /// <summary>What a script returned, out of evaluate_script's reply.</summary>
    internal static T? ScriptValue<T>(string reply)
    {
        var (from, to) = (reply.IndexOf("```json\n", StringComparison.Ordinal), reply.LastIndexOf("\n```", StringComparison.Ordinal));
        try { return from >= 0 && to >= from + 8 ? System.Text.Json.JsonSerializer.Deserialize<T>(reply[(from + 8)..to]) : default; } catch (System.Text.Json.JsonException) { return default; }
    }

    const string OpenTabTool = """
        {"name":"use_open_tab","description":"Ask the person to let you work in one tab they already have open. Use it only when they asked about such a tab. They see its title and address and decide; you then get its pageId.","inputSchema":{"type":"object","properties":{"words":{"type":"string","description":"Part of the tab's title or address."}},"required":["words"]}}
        """;

    /// <summary>One of the person's own tabs, after they said yes on a card. No match, several and a no all read the same, so asking around tells nothing about their tabs.</summary>
    static async Task<string> OpenTabAsync(Action<string> toChild, string words, OwnBrowser own)
    {
        async Task<PageLine[]> Others() => Pages(await AskAsync(toChild, "list_pages", []) ?? "").Where(p => !Tabs.ContainsKey(p.Id)).ToArray();
        words = words.Trim();
        var match = words.Length == 0 ? [] : (await Others()).Where(p => p.Title.Contains(words, StringComparison.OrdinalIgnoreCase) || p.Url.Contains(words, StringComparison.OrdinalIgnoreCase)).ToArray();
        string? Get(string name) => Environment.GetEnvironmentVariable(name);
        if (match is [var tab] && ClaudeApproval.Ask(Get(BrowserTool.PipeVariable) ?? "", Get(BrowserTool.SessionVariable) ?? "", Get(BrowserTool.OwnerVariable) ?? "", new JsonObject
            { ["open_tab"] = true, ["tool_name"] = $"mcp__{BrowserTool.Server}__{OpenTab}", ["tool_input"] = Scrub(new JsonObject { ["title"] = tab.Title, ["address"] = tab.Url }) })
            && (await Others()).FirstOrDefault(p => p.Id == tab.Id) is { } now && SameHost(now.Url, tab.Url)) // the tab the person saw on the card
        {
            Tabs[now.Id] = true;
            return $"The person lets you use this tab. pageId {now.Id}: {now.Title} ({now.Url})";
        }
        return $"No tab was handed over: none or several of the open tabs in {own.Name} match, or the person said no. Do not try again unless they tell you which tab they mean.";
    }

    internal static bool SameHost(string a, string b) => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y) && x.Host == y.Host;

    /// <summary>Notes the tab a new_page opened. After a failure the server may have gone back to the person's tab, so only the newest one counts then.</summary>
    static void Remember(JsonNode? result)
    {
        var pages = Pages(TextOf(result));
        if (pages.FirstOrDefault(p => p.Selected) is { } mine && (result?["isError"]?.GetValue<bool>() != true || mine.Id == pages.Max(p => p.Id))) Tabs[mine.Id] = true;
    }

    /// <summary>Takes every tab that is not the run's out of the page lists that many replies carry.</summary>
    internal static void HideOtherTabs(JsonNode? result, Func<int, bool> mine)
    {
        foreach (var item in result?["content"] as JsonArray ?? [])
        {
            if (item?["text"]?.GetValue<string>() is not { } text || !text.Contains("ages\n", StringComparison.Ordinal)) continue;
            var (kept, inList, hidden) = (new List<string>(), false, false);
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith('#')) inList = line.TrimEnd('\r') is "## Pages" or "## Opened pages" or "## Extension Pages";
                else if (inList && !(Pages(line) is [var page] && mine(page.Id))) { hidden = true; continue; }
                kept.Add(line);
            }
            if (hidden) item["text"] = string.Join("\n", kept) + "\nOther open tabs are the person's and are not listed. " + NotYours[(NotYours.IndexOf("Open a page", StringComparison.Ordinal))..];
        }
    }

    static DeckStore OpenStore()
    {
        var data = Environment.GetEnvironmentVariable("AGENTDECK_DATA") is { Length: > 0 } custom ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
        Directory.CreateDirectory(data);
        return new DeckStore(Path.Combine(data, "agentdeck.db"));
    }

    // The proxy asks the browser itself, so the model cannot claim a site it is not on. Null when unsure: the caller then refuses.
    static async Task<string?> AskAsync(Action<string> toChild, string tool, JsonObject arguments)
    {
        var id = "av-" + Interlocked.Increment(ref counter);
        var waiter = Waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        toChild(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments } }.ToJsonString());
        var done = await Task.WhenAny(waiter.Task, Task.Delay(8000));
        Waiting.TryRemove(id, out _);
        return done == waiter.Task && waiter.Task.Result?["result"] is { } result && result["isError"]?.GetValue<bool>() != true ? TextOf(result) : null;
    }

    static string TextOf(JsonNode? result) => string.Join("\n", (result?["content"] as JsonArray ?? []).Select(c => c?["text"]?.GetValue<string>() ?? ""));

    /// <summary>The site the text will land on: the page the call names, which need not be the selected one, or the selected page when it names none.</summary>
    internal static string? HostOf(string listPages, string? pageId)
    {
        var page = Pages(listPages).FirstOrDefault(p => pageId is null ? p.Selected : p.Id.ToString() == pageId);
        return Uri.TryCreate(page?.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null;
    }

    internal sealed record PageLine(int Id, string Title, string Url, bool Selected);

    // "3: Title (https://site/) [selected]". The address is the last bracket: a title is the page's own words and may itself look like an address or a mark.
    // ponytail: if the server changes this format nothing matches, and every fill is refused (fails closed).
    internal static PageLine[] Pages(string listPages) => listPages[Math.Max(0, listPages.LastIndexOf("## Pages\n", StringComparison.Ordinal))..].Split('\n') // the server's own list comes last, after a message box whose words are the page's
        .Select(l => Regex.Match(l.TrimEnd('\r'), @"^(\d{1,9}): (?:(.*) \((\S+)\)|(\S+))( \[selected\])?(?: isolatedContext=\S+)?(?: webauthn=\S+)?$")).Where(m => m.Success)
        .Select(m => new PageLine(int.Parse(m.Groups[1].Value), m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value, m.Groups[5].Success)).ToArray();

    // The last list that loaded: a vault that cannot be read must not send pages out unscrubbed.
    static string[]? lastSecrets;

    /// <summary>With nothing to scrub with, a tool result's content is replaced; other messages carry no page and pass.</summary>
    internal static JsonNode Withhold(JsonNode node)
    {
        if (node is JsonObject o && o["result"] is JsonObject result && result["content"] is not null)
            o["result"] = new JsonObject { ["isError"] = true, ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "AgentDeck could not read the vault, so this page was withheld." } } };
        return node;
    }

    static JsonNode Scrub(JsonNode node)
    {
        string[] secrets;
        try
        {
            using var store = OpenStore();
            // One key saved under another Windows user must not switch scrubbing off for every other secret.
            secrets = lastSecrets = [.. Vault.Secrets(store), .. Vault.LoadKeys(store).Select(k => { try { return Vault.Unprotect(k.Secret); } catch (System.Security.Cryptography.CryptographicException) { return ""; } }).Where(k => k.Length > 0)];
        }
        catch (Exception)
        {
            if (lastSecrets is null) return Withhold(node);
            secrets = lastSecrets;
        }
        secrets = [.. secrets, .. Codes];
        if (secrets.Length == 0) return node;
        string Clean(string text) => Vault.Scrub(Codes.Aggregate(text, SplitCode), secrets);
        void Go(JsonNode? n)
        {
            if (n is JsonObject o) foreach (var key in o.Select(p => p.Key).ToList())
            {
                if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) o[key] = Clean(s); else Go(o[key]);
            }
            else if (n is JsonArray a) for (var i = 0; i < a.Count; i++)
            {
                if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) a[i] = Clean(s); else Go(a[i]);
            }
        }
        Go(node);
        return node;
    }

    /// <summary>A code spread over one box per digit, as a snapshot shows it: value="1" ... value="2" ...</summary>
    internal static string SplitCode(string text, string code) => Regex.Replace(text, string.Join("""(?:(?!value=")[\s\S])*""", code.Select(c => $"value=\"{c}\"")), m => Regex.Replace(m.Value, "value=\"\\d\"", "value=\"[vault secret]\""));
}
