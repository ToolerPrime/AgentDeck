using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>AgentDeck's own connection to the person's Chrome, Brave or Edge, for the engines that cannot attach to it themselves. It speaks MCP over stdio to
/// BrowserProxy, so {{vault:...}} placeholders, scrubbing and the "remote debugging is off" message work as they do for Claude and Codex.
/// It works in one tab it opened itself and names that tab on every call; the person's other tabs are never read, shown to the model, selected or closed.
/// The tab stays open when the task ends, so music keeps playing and the person can go on from there.</summary>
// shortcut: each message in a chat starts a new tab, keep the connection per chat if people ask to go on in the same one.
internal sealed class OwnBrowserClient(OwnBrowser own, Func<ProviderProcess>? start = null) : IDisposable
{
    private sealed class Failure(string message) : Exception(message);
    internal sealed record Control(string Uid, string Role, string Name, string Url, string Value, bool Disabled, string Near)
    {
        public string Label => $"{Role} \"{(Name.Length > 80 ? Name[..80] : Name)}\"";
        public bool Field => Role is "textbox" or "searchbox" or "combobox" or "spinbutton";
    }
    private sealed record Snapshot(string Title, string Url, Control[] Controls);

    private static readonly string[] Roles = ["button", "link", "tab", "menuitem", "menuitemcheckbox", "menuitemradio", "checkbox", "radio", "option", "switch", "combobox", "textbox", "searchbox", "spinbutton", "slider"];
    // NonBacktracking: names come from the page and are not escaped.
    private static readonly Regex Node = new("""^ *uid=(?<uid>\S+)(?: (?<role>[^"\s]\S*))?(?: "(?<name>.*?)")?(?<attrs>(?: [A-Za-z]+(?:="[^"]*")?)*)$""", RegexOptions.NonBacktracking);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, int> refs = [];
    private readonly Dictionary<int, Control> listed = [];
    private ProviderProcess? process;
    private bool disposed;
    private int calls, nextRef = 1000;
    private int? page;
    /// <summary>The address of the task's tab as last seen, or empty.</summary>
    public string Address { get; private set; } = "";

    private static ProviderProcess Launch(OwnBrowser own) => new(BrowserTool.ProxyExe ?? throw new InvalidOperationException("this build has no browser helper"),
        AppContext.BaseDirectory, ["--browser-proxy", own.Id]);

    /// <summary>What a ref was listed as, for the approval card.</summary>
    public string? Describe(int? reference) => reference is { } r && listed.TryGetValue(r, out var c) ? c.Label : null;

    public Task<string> OpenAsync(Uri url, CancellationToken ct) => RunAsync(async () =>
    {
        if (url.Scheme is not ("http" or "https")) throw new Failure("only web addresses can be opened.");
        string reply;
        try { reply = page is null ? await NewTabAsync(url, ct) : await TextAsync("navigate_page", new() { ["pageId"] = page, ["type"] = "url", ["url"] = url.AbsoluteUri, ["timeout"] = 30000 }, ct); }
        catch (Failure) when (page is null && !disposed && process is not null && Address.Length > 0) { reply = await NewTabAsync(url, ct); } // the person closed the tab: open another
        var (title, address) = Own(reply);
        return $"{(reply.Contains("Unable to navigate in the selected page", StringComparison.Ordinal) ? "Still loading or failed" : "Loaded")}: {title}\n{address}";
    }, ct);

    private async Task<string> NewTabAsync(Uri url, CancellationToken ct)
    {
        var reply = await TextAsync("new_page", new() { ["url"] = url.AbsoluteUri, ["timeout"] = 30000 }, ct); // it opens and selects a tab of its own
        page = BrowserProxy.Pages(reply).Where(p => p.Selected).Select(p => (int?)p.Id).FirstOrDefault() ?? throw new Failure($"{own.Name} did not say which tab it opened.");
        return reply;
    }

    public Task<string> ReadAsync(int from, int max, CancellationToken ct) => RunAsync(async () =>
    {
        var text = await ScriptAsync<string>("() => (" + MainWindow.PageTextScript + $")({Math.Max(0, from)},{max})", null, ct) ?? throw new Failure("the page did not answer. It may still be loading; try again.");
        Address = text.Split('\n').ElementAtOrDefault(1) ?? Address;
        return text;
    }, ct);

    /// <summary>"password", "code" or empty: whether the page asks for a sign-in.</summary>
    public async Task<string> SignInKindAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return page is null ? "" : await ScriptAsync<string>("() => " + Vault.SignInProbe, null, ct) ?? ""; }
        catch (Failure) { return ""; } // only a hint
        finally { gate.Release(); }
    }

    public Task<string> ElementsAsync(string? query, int from, int waitSeconds, CancellationToken ct) => RunAsync(async () =>
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Snapshot seen; Control[] found; bool all;
        while (true)
        {
            seen = await SnapshotAsync(ct);
            int Hits(Control c) => words.Count(w => $"{c.Role} {c.Name} {c.Near} {c.Url}".Contains(w, StringComparison.OrdinalIgnoreCase));
            var best = seen.Controls.Select(Hits).DefaultIfEmpty().Max();
            all = best == words.Length;
            found = words.Length == 0 ? seen.Controls : best == 0 ? [] : seen.Controls.Where(c => Hits(c) == best).ToArray();
            if (found.Length > 0 && all || clock.Elapsed.TotalSeconds >= waitSeconds) break;
            await Task.Delay(500, ct);
        }
        var text = new StringBuilder($"{seen.Title}\n{seen.Url}\n" + (words.Length == 0 ? $"{found.Length} controls" : $"{found.Length} of {seen.Controls.Length} controls match {(all ? "all" : "some")} of \"{query}\"") + ". Use a ref to click or type.\n\n");
        var twins = seen.Controls.GroupBy(c => c.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var at = Math.Clamp(from, 0, found.Length);
        for (var first = at; at < found.Length; at++)
        {
            var c = found[at];
            // Chrome masks a password box itself; a code box is told by its name.
            var value = !c.Field ? "" : c.Value.Length > 0 && Regex.IsMatch(c.Name, @"\b(?:password|passcode|code|otp|pin)\b", RegexOptions.IgnoreCase) ? " (filled)" : $" = \"{Cut(c.Value, 40)}\"";
            var line = $"[{RefOf(c)}] {c.Label}{((words.Length > 0 || twins.Contains(c.Name)) && c.Near.Length > 0 ? $" in \"{c.Near}\"" : "")}{(c.Role == "link" && c.Url.StartsWith("http", StringComparison.Ordinal) ? " -> " + Cut(c.Url, 140) : "")}{value}{(c.Disabled ? " (disabled)" : "")}\n";
            if (at > first && text.Length + line.Length > MainWindow.ControlsBudget) break;
            text.Append(line);
        }
        if (at < found.Length) text.Append($"\nMore controls follow: call again with from: {at}, or narrow the list with query.");
        return text.ToString().TrimEnd();
    }, ct);

    public Task<string> ClickAsync(int? reference, string? text, CancellationToken ct) => RunAsync(async () =>
    {
        if (reference is null && string.IsNullOrWhiteSpace(text)) throw new Failure($"give a ref from browser_elements or the visible text. Clicking by x and y does not work in {own.Name}.");
        var target = Find(await SnapshotAsync(ct), reference, text, field: false);
        var reply = await TextAsync("click", new() { ["pageId"] = page, ["uid"] = target.Uid }, ct);
        return $"Clicked {target.Label}." + (reply.Contains("## Opened pages", StringComparison.Ordinal) ? " It opened a new tab, which this task does not use: to go there, open the link's address with browser_open." : "") + await WhereAsync(ct);
    }, ct);

    public Task<string> TypeAsync(int? reference, string? field, string text, bool submit, CancellationToken ct) => RunAsync(async () =>
    {
        var target = Find(await SnapshotAsync(ct), reference, field, field: true);
        var secretBox = await ScriptAsync<bool?>("""
            el => { const i = el.tagName === 'INPUT' ? el : null, auto = i ? (i.getAttribute('autocomplete') || '').toLowerCase() : '';
              return !!i && (i.type === 'password' || i.maxLength === 1 || auto.includes('password') || auto.includes('one-time-code') || i.style.getPropertyValue('-webkit-text-security') === 'disc'); }
            """, target.Uid, ct) ?? throw new Failure("AgentDeck could not check what kind of field that is, so nothing was typed.");
        var saved = Regex.IsMatch(text.Trim(), @"^\{\{vault:[^{}]+\.(?:password|code)\}\}$");
        if (secretBox && !saved) throw new Failure($"AgentDeck never types passwords or codes for an agent. Use a saved login as {{{{vault:label.password}}}}, call browser_ask_login with the site, or ask the person to sign in themselves in {own.Name}.");
        if (!secretBox && Regex.IsMatch(text, @"\{\{vault:[^{}]+\.password\}\}")) throw new Failure("that is not a password box, so the saved password was not typed.");
        await TextAsync("fill", new() { ["pageId"] = page, ["uid"] = target.Uid, ["value"] = saved ? text.Trim() : text }, ct);
        if (submit) await TextAsync("press_key", new() { ["pageId"] = page, ["key"] = "Enter" }, ct);
        return $"Typed into {target.Label}{(submit ? " and pressed Enter" : "")}." + await WhereAsync(ct);
    }, ct);

    /// <summary>The visible part of the task's tab as picture bytes, or the error.</summary>
    public async Task<(byte[]? Image, string Error)> ScreenshotAsync(CancellationToken ct)
    {
        byte[]? image = null;
        // A JPEG stays under the size at which the server would write a file instead of answering with the picture.
        var error = await RunAsync(async () => { image = (await CallAsync("take_screenshot", new() { ["pageId"] = Tab, ["format"] = "jpeg", ["quality"] = 80 }, ct)).Image ?? throw new Failure($"{own.Name} returned no picture."); return ""; }, ct);
        return (image, error);
    }

    private int Tab => page ?? throw new Failure(Address.Length == 0 ? "no page is open yet. Call browser_open first."
        : $"the tab this task was using in {own.Name} is gone. Open the page again with browser_open.");

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;

    private int RefOf(Control c)
    {
        if (!refs.TryGetValue(c.Uid, out var n)) refs[c.Uid] = n = nextRef++; // a number is never used twice
        listed[n] = c;
        return n;
    }

    private Control Find(Snapshot seen, int? reference, string? text, bool field)
    {
        Control target;
        if (reference is null && Regex.Match(text ?? "", @"^\s*\[?(\d{4,9})\]?\s*$") is { Success: true } loose && int.TryParse(loose.Groups[1].Value, out var number) && listed.ContainsKey(number)) reference = number; // small models put the ref in the text
        if (reference is { } r)
        {
            if (!listed.TryGetValue(r, out var was) || seen.Controls.FirstOrDefault(c => c.Uid == was.Uid) is not { } now) throw new Failure($"ref {r} is not on the page any more. Call browser_elements again.");
            if (now.Role != was.Role || now.Name != was.Name) throw new Failure($"ref {r} now says {now.Label}, not what it was listed as, so nothing was done. Call browser_elements again.");
            target = now;
        }
        else
        {
            var wanted = (text ?? "").Trim();
            if (wanted.Length == 0) throw new Failure("give ref (from browser_elements) or the field's label.");
            var able = seen.Controls.Where(c => !field || c.Field).ToArray();
            var hits = able.Where(c => c.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hits.Length == 0) hits = able.Where(c => c.Name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hits.Length == 0) hits = able.Where(c => c.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hits.Length == 0) throw new Failure($"nothing on the page is called \"{Cut(wanted, 80)}\". Call browser_elements to see what is there.");
            if (hits.Length > 1) throw new Failure($"{hits.Length} controls match \"{Cut(wanted, 80)}\". Use a ref: " + string.Join(", ", hits.Take(8).Select(c => $"[{RefOf(c)}] {c.Label}{(c.Near.Length > 0 ? $" in \"{c.Near}\"" : "")}")));
            target = hits[0];
        }
        return field && !target.Field ? throw new Failure($"{target.Label} is not a field to type in.") : target.Disabled ? throw new Failure($"{target.Label} is disabled, so nothing was done.") : target;
    }

    private async Task<Snapshot> SnapshotAsync(CancellationToken ct)
    {
        var seen = Parse(await TextAsync("take_snapshot", new() { ["pageId"] = Tab }, ct));
        Address = seen.Url;
        return seen;
    }

    private static Snapshot Parse(string text)
    {
        var (title, url, heading, before) = ("", "", "", "");
        var controls = new List<Control>();
        foreach (var line in text.Split('\n'))
        {
            if (Node.Match(line.TrimEnd('\r')) is not { Success: true } m) continue;
            var (role, name, attrs) = (m.Groups["role"].Value, m.Groups["name"].Value.Trim(), m.Groups["attrs"].Value);
            string Attr(string key) => Regex.Match(attrs, " " + key + "=\"([^\"]*)\"").Groups[1].Value;
            if (role == "RootWebArea") { if (url.Length == 0) (title, url) = (name, Attr("url")); }
            else if (role == "heading") (heading, before) = (Cut(name, 80), "");
            else if (Roles.Contains(role)) controls.Add(new(m.Groups["uid"].Value, role, name, Attr("url"), Attr("value"), Regex.IsMatch(attrs, @" disabled(?: |$)"), string.Join(" > ", new[] { heading, before }.Where(s => s.Length > 0))));
            else if (role.Length == 0 && name.Length > 0) before = Cut(name, 80);
        }
        return new(title, url, controls.ToArray());
    }

    private (string Title, string Url) Own(string reply)
    {
        if (BrowserProxy.Pages(reply).FirstOrDefault(p => p.Id == page) is not { } mine) { page = null; throw new Failure($"the tab this task was using in {own.Name} is gone. Open the page again with browser_open."); }
        Address = mine.Url;
        return (mine.Title, mine.Url);
    }

    private async Task<string> WhereAsync(CancellationToken ct)
    {
        await Task.Delay(300, ct); // a page a script loads a moment later
        var (title, url) = Own(await TextAsync("list_pages", [], ct)); // only the task's own line leaves this method
        return $"\nPage: {title}\n{url}\nCall browser_elements or browser_read to see the page now.";
    }

    private async Task<T?> ScriptAsync<T>(string function, string? uid, CancellationToken ct)
    {
        // Only AgentDeck's fixed scripts: a model cannot run one here.
        var args = new JsonObject { ["pageId"] = Tab, ["function"] = function, ["waitForStableDom"] = false };
        if (uid is not null) args["args"] = new JsonArray(uid);
        var reply = await TextAsync("evaluate_script", args, ct);
        var (from, to) = (reply.IndexOf("```json\n", StringComparison.Ordinal), reply.LastIndexOf("\n```", StringComparison.Ordinal));
        try { return from >= 0 && to >= from + 8 ? JsonSerializer.Deserialize<T>(reply[(from + 8)..to]) : default; } catch (JsonException) { return default; }
    }

    private async Task<string> TextAsync(string tool, JsonObject args, CancellationToken ct)
    {
        var (text, _, error) = await CallAsync(tool, args, ct);
        if (!error) return text;
        if (text.Contains("No page found", StringComparison.OrdinalIgnoreCase)) { page = null; throw new Failure($"the tab this task was using in {own.Name} is gone. Open the page again with browser_open."); }
        if (text.Contains("A dialog is open", StringComparison.Ordinal) && page is { } tab)
        {
            await CallAsync("handle_dialog", new() { ["pageId"] = tab, ["action"] = "dismiss" }, ct); // cancelling agrees to nothing
            throw new Failure($"the page showed a message box and it was cancelled: {Cut(text, 300)} Look at the page again before you go on.");
        }
        throw new Failure(Cut(text, 500));
    }

    private async Task<(string Text, byte[]? Image, bool Error)> CallAsync(string tool, JsonObject args, CancellationToken ct)
    {
        if (disposed) throw new Failure("this task has ended.");
        if (own.NotReady is { } off && BrowserProxy.TestUrl is null) throw new Failure(off);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(process is null ? 150 : 75)); // the first call may fetch the package, and Chrome asks the person to allow the connection
        try
        {
            if (process is null)
            {
                process = start?.Invoke() ?? Launch(own);
                if (disposed) throw new Failure("this task has ended."); // Stop came while it was starting
                await RequestAsync("initialize", new() { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "AgentDeck", ["version"] = "1" } }, limit.Token);
                await process.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, limit.Token);
            }
            var result = await RequestAsync("tools/call", new() { ["name"] = tool, ["arguments"] = args }, limit.Token);
            var content = result["content"] as JsonArray ?? [];
            var picture = content.FirstOrDefault(c => c?["type"]?.GetValue<string>() == "image")?["data"]?.GetValue<string>();
            return (string.Join("\n", content.Select(c => c?["text"]?.GetValue<string>()).OfType<string>()), picture is null ? null : Convert.FromBase64String(picture), result["isError"]?.GetValue<bool>() == true);
        }
        catch (Exception ex) when (ex is not Failure)
        {
            Reset(); // a half-read answer must not be taken for the next one
            ct.ThrowIfCancellationRequested();
            throw new Failure($"the connection to {own.Name} {(ex is OperationCanceledException ? "did not answer in time" : "ended")}. Open the page again with browser_open. If it keeps happening, ask the person to check that {own.Name} is open, that remote debugging is on at {own.InspectPage}, and that Node.js is installed.");
        }
    }

    private async Task<JsonNode> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = ++calls;
        await process!.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);
        while (await process.ReadLineAsync(ct) is { } line)
        {
            JsonNode? node;
            try { node = JsonNode.Parse(line); } catch (JsonException) { continue; }
            if (node?["id"]?.ToString() != id.ToString() || node["method"] is not null) continue; // a notification, or a request of the server's own
            return node["result"] ?? throw new IOException("The browser server refused the request.");
        }
        throw new IOException("The browser server ended.");
    }

    private async Task<string> RunAsync(Func<Task<string>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct); // one call at a time: a model may send several together
        try { return await work(); }
        catch (Failure ex) { return "Error: " + ex.Message; }
        finally { gate.Release(); }
    }

    private void Reset()
    {
        Interlocked.Exchange(ref process, null)?.Dispose();
        page = null; refs.Clear(); listed.Clear(); // the next connection numbers its tabs and controls afresh
    }

    /// <summary>Ends the connection. The browser and the tab stay as they are.</summary>
    public void Dispose() { disposed = true; Interlocked.Exchange(ref process, null)?.Dispose(); }
}
