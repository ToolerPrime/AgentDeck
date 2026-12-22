using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDeck;

// Sits between Claude Code or Codex and chrome-devtools-mcp. Same tools, same names. Two additions:
// {{vault:label.password}} in a tool call is replaced with the saved value if the selected Chrome page belongs to that login's site,
// and every reply has saved passwords scrubbed out, so the model never sees one.
internal static class BrowserProxy
{
    const string Package = "chrome-devtools-mcp@1.15.0";
    static readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> Waiting = new();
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
    internal static string Refusal(JsonNode? id, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
        ["result"] = new JsonObject { ["isError"] = true, ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = message } } }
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
                if (node?["id"]?.GetValue<object>()?.ToString() is string id && Waiting.TryRemove(id, out var waiter)) { waiter.TrySetResult(node); continue; }
                ToClient(node is null ? line : Scrub(node).ToJsonString());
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
            if (request is null || !call || !Vault.HasPlaceholder(input)) { ToChild(input); continue; }
            try
            {
                // A script or navigation tool could hand the real value straight back (or to another site), so only typing tools get one.
                var tool = request["params"]?["name"]?.GetValue<string>() ?? "";
                if (!FillTool(tool)) throw new InvalidOperationException($"Saved logins can only be typed into a page (fill, fill_form or type_text), not passed to '{tool}'.");
                var pageId = request["params"]?["arguments"]?["pageId"];
                var host = await HostAsync(ToChild, pageId);
                using var store = OpenStore();
                var entries = Vault.Load(store);
                void Audit(VaultAudit a) { try { store.Append("vault-audit", a); } catch (Exception) { } }
                Rewrite(request["params"]?["arguments"], text => Vault.Resolve(text, entries, host, Audit));
                ToChild(request.ToJsonString());
            }
            catch (InvalidOperationException ex)
            {
                // Refuse without touching the browser. The model sees why, never a secret.
                ToClient(Refusal(request?["id"], ex.Message));
            }
        }
        try { childIn.Close(); child.WaitForExit(3000); } catch (Exception) { }
        await Task.WhenAny(pump, Task.Delay(1000));
        return 0;
    }

    internal static bool FillTool(string name) => name is "fill" or "fill_form" || name.StartsWith("type", StringComparison.Ordinal);

    static DeckStore OpenStore()
    {
        var data = Environment.GetEnvironmentVariable("AGENTDECK_DATA") is { Length: > 0 } custom ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
        Directory.CreateDirectory(data);
        return new DeckStore(Path.Combine(data, "agentdeck.db"));
    }

    // The proxy asks Chrome itself which site the page is on, so the model cannot claim a site it is not on. Null when unsure: the caller then refuses.
    static async Task<string?> HostAsync(Action<string> toChild, JsonNode? pageId)
    {
        var id = "av-" + Interlocked.Increment(ref counter);
        var waiter = Waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        toChild(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "list_pages", ["arguments"] = new JsonObject() } }.ToJsonString());
        var done = await Task.WhenAny(waiter.Task, Task.Delay(8000));
        Waiting.TryRemove(id, out _);
        if (done != waiter.Task) return null;
        var text = string.Join("\n", (waiter.Task.Result?["result"]?["content"] as JsonArray ?? []).Select(c => c?["text"]?.GetValue<string>() ?? ""));
        return HostOf(text, pageId?.ToJsonString());
    }

    /// <summary>The site the text will land on: the page the call names, which need not be the selected one, or the selected page when it names none.</summary>
    internal static string? HostOf(string listPages, string? pageId)
    {
        var page = Pages(listPages).FirstOrDefault(p => pageId is null ? p.Selected : p.Id.ToString() == pageId);
        return Uri.TryCreate(page?.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null;
    }

    internal sealed record PageLine(int Id, string Title, string Url, bool Selected);

    // "3: Title (https://site/) [selected]". The address is the last bracket: a title is the page's own words and may itself look like an address or a mark.
    // ponytail: if the server changes this format nothing matches, and every fill is refused (fails closed).
    internal static PageLine[] Pages(string listPages) => listPages.Split('\n')
        .Select(l => Regex.Match(l.TrimEnd('\r'), @"^(\d{1,9}): (?:(.*) \((\S+)\)|(\S+))( \[selected\])?(?: isolatedContext=\S+)?(?: webauthn=\S+)?$")).Where(m => m.Success)
        .Select(m => new PageLine(int.Parse(m.Groups[1].Value), m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value, m.Groups[5].Success)).ToArray();

    static void Rewrite(JsonNode? node, Func<string, string> replace)
    {
        if (node is JsonObject o) foreach (var key in o.Select(p => p.Key).ToList()) o[key] = Walk(o[key], replace);
        else if (node is JsonArray a) for (var i = 0; i < a.Count; i++) a[i] = Walk(a[i], replace);
    }

    static JsonNode? Walk(JsonNode? node, Func<string, string> replace)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return JsonValue.Create(Vault.HasPlaceholder(s) ? replace(s) : s);
        Rewrite(node, replace);
        return node;
    }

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
        if (secrets.Length == 0) return node;
        void Go(JsonNode? n)
        {
            if (n is JsonObject o) foreach (var key in o.Select(p => p.Key).ToList())
            {
                if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) o[key] = Vault.Scrub(s, secrets); else Go(o[key]);
            }
            else if (n is JsonArray a) for (var i = 0; i < a.Count; i++)
            {
                if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) a[i] = Vault.Scrub(s, secrets); else Go(a[i]);
            }
        }
        Go(node);
        return node;
    }
}
