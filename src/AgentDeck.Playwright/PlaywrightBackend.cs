using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace AgentDeck.Playwright;

/// <summary>Optional browser backend, off unless AGENTDECK_PLAYWRIGHT=1: AgentDeck's own browser tools in the installed Microsoft Edge, driven by
/// Playwright .NET, in a fresh isolated browser and context per task (temporary profile, never the person's own). It never downloads a browser.
/// Controls are found through the accessibility tree (role and name), clicks and Enter go through the same action ledger as the in-app tab,
/// and a saved file comes back as the same receipt. Approvals stay with the caller: route calls through the task's tool session.</summary>
public sealed class PlaywrightBackend : IBrowserBackend
{
    public const string Flag = "AGENTDECK_PLAYWRIGHT";
    public static bool Enabled => Environment.GetEnvironmentVariable(Flag) == "1";

    private readonly IPlaywright playwright;
    private readonly IBrowser browser;
    private readonly IBrowserContext context;
    private readonly IPage page;
    private readonly string folder;
    private readonly object gate = new();
    private readonly Dictionary<IRequest, BrowserAction> byRequest = [];
    private readonly Dictionary<int, (AriaRole Role, string Name, int Nth)> refs = [];
    private BrowserAction? current;
    private int nextRef = 1000;

    public string Name => "playwright-msedge";
    public ActionLedger Ledger { get; } = new();
    public TimeSpan SettleLimit { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Called with each download receipt, the same JSON browser_download returns.</summary>
    public Func<string, Task>? Saved { get; set; }

    private PlaywrightBackend(IPlaywright playwright, IBrowser browser, IBrowserContext context, IPage page, string folder)
    {
        (this.playwright, this.browser, this.context, this.page, this.folder) = (playwright, browser, context, page, folder);
        context.Request += (_, r) =>
        {
            BrowserAction? action;
            lock (gate) action = current;
            if (action is null || r.ResourceType is "ping" or "cspreport") return; // beacons and reports are not the action
            if (action.Sent(r, r.Method, r.Url)) lock (gate) byRequest[r] = action;
        };
        context.Response += (_, r) => Of(r.Request)?.Answered(r.Request, r.Status);
        context.RequestFailed += (_, r) => Of(r)?.Broke(r, r.Failure ?? "");
    }

    private BrowserAction? Of(IRequest r) { lock (gate) return byRequest.GetValueOrDefault(r); }

    /// <summary>Starts Edge for one task, or null when the flag is off. Throws PlaywrightException when Edge or the driver cannot start.</summary>
    public static async Task<PlaywrightBackend?> StartAsync(string downloadFolder, bool headless = true)
    {
        if (!Enabled) return null;
        var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        try
        {
            // Channel msedge is the Edge Windows already has; Launch (not a persistent context) uses a new temporary profile that is deleted on close.
            var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "msedge", Headless = headless });
            var context = await browser.NewContextAsync(new() { AcceptDownloads = true });
            return new PlaywrightBackend(playwright, browser, context, await context.NewPageAsync(), downloadFolder);
        }
        catch { playwright.Dispose(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await context.CloseAsync(); await browser.CloseAsync(); }
        catch (PlaywrightException) { } // already gone
        playwright.Dispose();
    }

    public async Task<string> CallAsync(string tool, JsonObject args, CancellationToken ct)
    {
        string? Str(string name) => args[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        int? Ref() => args["ref"] is JsonValue v ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<string>(out var s) && int.TryParse(s.Trim('[', ']'), out var p) ? p : null : null;
        int Int(string name, int fallback) => args[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;
        ct.ThrowIfCancellationRequested();
        try
        {
            return tool switch
            {
                "browser_open" => await OpenAsync(Str("url") ?? ""),
                "browser_read" => await ReadAsync(Int("from", 0), Int("max_chars", 12_000)),
                "browser_elements" => await ElementsAsync(Str("query")),
                "browser_click" => await ClickAsync(Ref(), Str("text")),
                "browser_type" => await TypeAsync(Ref(), Str("field"), Str("text") ?? "", args["submit"] is JsonValue s && s.TryGetValue<bool>(out var b) && b),
                "browser_download" => await DownloadAsync(Ref(), Str("click"), Str("url"), Str("file_name"), TimeSpan.FromSeconds(Int("timeout_seconds", 300)), ct),
                _ => $"Error: {tool} is not available in the Playwright browser.",
            };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { return "Error: " + ex.Message.Split('\n')[0]; }
    }

    private async Task<string> Here() => $"{await page.TitleAsync()}\n{page.Url}";

    private async Task<string> OpenAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "Error: only http and https addresses can be opened.";
        var response = await page.GotoAsync(uri.AbsoluteUri, new() { Timeout = 30_000 });
        return $"{(response?.Ok == true ? "Loaded" : "Still loading or failed")}: {await Here()}";
    }

    private async Task<string> ReadAsync(int from, int max)
    {
        var text = await page.InnerTextAsync("body");
        var end = Math.Min(text.Length, Math.Max(0, from) + max);
        return $"{await Here()}\n\n{text[Math.Min(from, text.Length)..end]}" + (end < text.Length ? $"\n\n[Characters {from} to {end} of {text.Length}. Continue with from: {end}]" : "");
    }

    private static readonly Regex Line = new(@"^\s*- (button|link|textbox|searchbox|combobox|checkbox|radio|tab|menuitem|option|switch)(?: ""((?:[^""\\]|\\.)*)"")?(.*)$", RegexOptions.Multiline);

    /// <summary>The accessibility tree of the page (Playwright's ARIA snapshot) as numbered controls. A ref stands for role, name and which of the same.</summary>
    private async Task<string> ElementsAsync(string? query)
    {
        var tree = await page.Locator("body").AriaSnapshotAsync();
        var words = (query ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var seen = new Dictionary<(AriaRole, string), int>();
        var lines = new List<string>();
        lock (gate) refs.Clear();
        foreach (Match m in Line.Matches(tree))
        {
            var role = Enum.Parse<AriaRole>(m.Groups[1].Value, ignoreCase: true);
            var name = Regex.Unescape(m.Groups[2].Value);
            var nth = seen[(role, name)] = seen.GetValueOrDefault((role, name), -1) + 1;
            var line = $"{m.Groups[1].Value} \"{name}\"" + (m.Groups[3].Value.Contains("[disabled]") ? " (disabled)" : "");
            if (words.Any(w => !line.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            int n;
            lock (gate) refs[n = nextRef++] = (role, name, nth);
            lines.Add($"[{n}] {line}");
        }
        return $"{await Here()}\n{lines.Count} controls. Use a ref to click, type or download.\n\n" + string.Join("\n", lines);
    }

    private static readonly AriaRole[] Clickable = [AriaRole.Button, AriaRole.Link, AriaRole.Menuitem, AriaRole.Tab, AriaRole.Checkbox, AriaRole.Radio];

    /// <summary>A control by ref, or by its accessible name: a role with that exact name first, then a field's label or placeholder, then visible text.</summary>
    private async Task<(ILocator? Locator, string Label)> FindAsync(int? reference, string? text, bool field)
    {
        if (reference is { } r)
        {
            (AriaRole Role, string Name, int Nth) at;
            lock (gate) if (!refs.TryGetValue(r, out at)) return (null, $"Error: ref {r} is not on the page any more. Call browser_elements again.");
            var byRef = page.GetByRole(at.Role, new() { Name = at.Name, Exact = true }).Nth(at.Nth);
            return await byRef.CountAsync() > 0 ? (byRef, $"{at.Role.ToString().ToLowerInvariant()} \"{at.Name}\"") : (null, $"Error: ref {r} is not on the page any more. Call browser_elements again.");
        }
        if (string.IsNullOrWhiteSpace(text)) return (null, "Error: give ref (from browser_elements) or the visible text of what to use.");
        var tries = field
            ? new (ILocator, string)[] { (page.GetByLabel(text, new() { Exact = true }), "textbox"), (page.GetByRole(AriaRole.Textbox, new() { Name = text, Exact = true }), "textbox"), (page.GetByPlaceholder(text, new() { Exact = true }), "textbox") }
            : [.. Clickable.Select(role => (page.GetByRole(role, new() { Name = text, Exact = true }), role.ToString().ToLowerInvariant())), (page.GetByText(text, new() { Exact = true }), "clickable")];
        foreach (var (locator, kind) in tries)
            if (await locator.CountAsync() > 0) return (locator.First, $"{kind} \"{text}\"");
        return (null, $"Error: no visible button, link or field matching \"{text}\". Call browser_elements to see what is on the page.");
    }

    /// <summary>Same rule as the in-app tab: an action the ledger already holds is refused, else it is recorded before any input is given.</summary>
    private BrowserAction? Begin(string key, string what, bool consequential, out string refused)
    {
        lock (gate)
        {
            refused = Ledger.Blocking(key) is { } earlier ? ActionLedger.Refusal(earlier) : "";
            if (refused.Length > 0) return null;
            return current = Ledger.Begin(key, what, consequential);
        }
    }

    /// <summary>Waits on the page's own events: the requests the action sent get their answers, or the settle limit passes.</summary>
    private async Task SettleAsync(BrowserAction action)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(800);
        while (action.Open && clock.Elapsed < SettleLimit) await Task.Delay(100);
        await Task.Delay(400); // a request a script sends a moment later still belongs to this action
        while (action.Open && clock.Elapsed < SettleLimit) await Task.Delay(100);
    }

    private static string Outcome(BrowserAction action) => action.Requests.Length > 0 ? $"; {action.Describe()} (operation {action.Id})"
        : action.Consequential ? "; no request to the site was seen, so nothing appears to have been sent" : "";
    private const string MayStill = " It may still go through, so do not do it again. Check with browser_read or browser_elements in a moment.";

    private const string FormSubmit = "el => el.tagName === 'INPUT' ? ['submit', 'image'].includes(el.type) : el.tagName === 'BUTTON' && !!el.form && !['button', 'reset'].includes((el.getAttribute('type') || '').toLowerCase())";

    private async Task<string> ClickAsync(int? reference, string? text)
    {
        var (locator, label) = await FindAsync(reference, text, field: false);
        if (locator is null) return label;
        if (await locator.IsDisabledAsync()) return $"Error: {label} is disabled, so it was not clicked. The page may still be working on an earlier action, or something else must be done first. Look with browser_read or browser_elements.";
        var submit = !label.StartsWith("link", StringComparison.Ordinal) && Regex.IsMatch(label, ActionLedger.SubmitWords, RegexOptions.IgnoreCase) || await locator.EvaluateAsync<bool>(FormSubmit);
        if (Begin(ActionLedger.Key(page.Url, label), "the click on " + label, submit, out var refused) is not { } action) return refused;
        try { await locator.ClickAsync(new() { Timeout = 10_000 }); }
        finally { action.Acting = false; }
        await SettleAsync(action);
        return $"Clicked {label}{Outcome(action)}." + (action.Open ? MayStill : "") + $"\nPage: {await Here()}";
    }

    private async Task<string> TypeAsync(int? reference, string? field, string text, bool submit)
    {
        var (locator, label) = await FindAsync(reference, field, field: true);
        if (locator is null) return label;
        if (await locator.GetAttributeAsync("type") == "password") return "Error: AgentDeck never types passwords for an agent. Use browser_sign_in for a saved login, or browser_ask_login to have the person sign in.";
        await locator.FillAsync(text);
        if (!submit) return $"Typed into {label}.\nPage: {await Here()}";
        if (Begin(ActionLedger.Key(page.Url, label, text), "pressing Enter in " + label, true, out var refused) is not { } action) return refused;
        try { await locator.PressAsync("Enter"); }
        finally { action.Acting = false; }
        await SettleAsync(action);
        return $"Typed into {label} and pressed Enter{Outcome(action)}." + (action.Open ? MayStill : "") + $"\nPage: {await Here()}";
    }

    /// <summary>Saves the file a click or address starts into the task's folder, hashes it on disk and hands the receipt to <see cref="Saved"/>.</summary>
    private async Task<string> DownloadAsync(int? reference, string? click, string? url, string? name, TimeSpan timeout, CancellationToken ct)
    {
        ILocator? locator = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            (locator, var label) = await FindAsync(reference, click, field: false);
            if (locator is null) return label;
        }
        var download = await page.RunAndWaitForDownloadAsync(async () =>
        {
            if (locator is not null) await locator.ClickAsync();
            else try { await page.GotoAsync(url!); } catch (PlaywrightException) { } // a file address ends the navigation with "Download is starting"
        }, new() { Timeout = (float)timeout.TotalMilliseconds });
        Directory.CreateDirectory(folder);
        var file = Path.GetFileName(download.SuggestedFilename);
        if (name is { Length: > 0 } && !Regex.IsMatch(file, "^" + Regex.Escape(name).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase))
        {
            await download.CancelAsync();
            return $"Error: the page started {file}, not {name}, so it was stopped and nothing was saved.";
        }
        // Saved under a private name first, then given its real name without ever replacing a file that is already there.
        var staging = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".part");
        await download.SaveAsAsync(staging);
        if (await download.FailureAsync() is { } failed) { File.Delete(staging); return "Error: the download failed: " + failed; }
        var path = Path.Combine(folder, file);
        for (var i = 2; ; i++)
        {
            try { File.Move(staging, path, overwrite: false); break; }
            catch (IOException) when (File.Exists(path) && i < 1000) { path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)} ({i}){Path.GetExtension(file)}"); }
        }
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var receipt = JsonSerializer.Serialize(new
        {
            saved = path, bytes = (long)bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), mime = "", // Playwright reports no response for a download, so its content type is unknown here, not guessed
            source = Uri.TryCreate(download.Url, UriKind.Absolute, out var from) ? from.GetLeftPart(UriPartial.Path) : "", // a signed link's key is in its query
            operation = Guid.NewGuid().ToString("N"), identity = "transport-only", // same fields as the WebView2 receipt (VerifiedDownload.TransportOnly)
        });
        if (Saved is { } saved) await saved(receipt);
        return receipt;
    }
}
