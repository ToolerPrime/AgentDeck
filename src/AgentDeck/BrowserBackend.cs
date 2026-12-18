using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>A browser that runs AgentDeck's own browser tools for one task: browser_open, browser_read, browser_elements, browser_click,
/// browser_type and browser_download, with the same arguments and the same reply shapes, so a model never learns a second catalog.
/// One instance belongs to one task (its tab or its isolated context). A saved file comes back as the usual receipt
/// {saved, bytes, sha256, mime, source}, which <see cref="WorkspaceSession.RecordDownload(string)"/> reads.
/// The in-app WebView2 tab is the production backend; another one (Playwright, optional) plugs in here.</summary>
public interface IBrowserBackend : IAsyncDisposable
{
    string Name { get; }
    Task<string> CallAsync(string tool, JsonObject args, CancellationToken ct);
}

/// <summary>The production backend: the task's own WebView2 tab, reached through the task's tool session, so approvals, the read-only floor and audit apply.</summary>
internal sealed class EmbeddedBrowserBackend(WorkspaceSession session) : IBrowserBackend
{
    public string Name => "webview2";
    public Task<string> CallAsync(string tool, JsonObject args, CancellationToken ct) => session.CallAsync(tool, args, ct);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>One request a browser action started that can change something on a server (anything but GET, HEAD and OPTIONS).
/// The address is kept without its query: a signed link's key is in it.</summary>
public sealed class SentRequest(string method, string url)
{
    public string Method { get; } = method;
    public string Url { get; } = url;
    public int? Status { get; set; }
    public string? Failed { get; set; }
    public bool Open => Status is null && Failed is null;
}

/// <summary>A click or Enter in a page and what it sent. "Clicked" only says the input was given; what the site did is in its requests:
/// answered (acknowledged), still open or broken off (pending, outcome unknown), or none seen.</summary>
public sealed class BrowserAction
{
    private readonly Dictionary<object, SentRequest> requests = [];
    public string Id { get; } = "op-" + Guid.NewGuid().ToString("N")[..8];
    public required string Key { get; init; }
    public required string What { get; init; }
    /// <summary>A submit: a form's button, a button named like one, or Enter in a field. Only these are refused when repeated.</summary>
    public bool Consequential { get; init; }
    /// <summary>The input is still being given. A second identical action now would race it.</summary>
    public bool Acting { get; set; } = true;
    public DateTimeOffset At { get; } = DateTimeOffset.Now;

    public SentRequest[] Requests { get { lock (requests) return [.. requests.Values]; } }
    public bool Open { get { lock (requests) return requests.Values.Any(r => r.Open); } }

    /// <summary>Records a request this action started; false for one that cannot change anything (GET, HEAD, OPTIONS, not http).</summary>
    public bool Sent(object id, string method, string url)
    {
        if (method is "GET" or "HEAD" or "OPTIONS" || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        lock (requests) return requests.TryAdd(id, new SentRequest(method, u.GetLeftPart(UriPartial.Path)));
    }
    public void Answered(object id, int status) { lock (requests) if (requests.TryGetValue(id, out var r) && r.Open) r.Status = status; }
    public void Broke(object id, string why) { lock (requests) if (requests.TryGetValue(id, out var r) && r.Open) r.Failed = why.Length == 0 ? "failed" : why; }

    public string Status
    {
        get
        {
            var all = Requests;
            return Acting ? "in progress" : all.Length == 0 ? "no request seen" : all.All(r => r.Status is not null) ? "acknowledged" : "pending-unknown";
        }
    }

    /// <summary>What the site was sent and what it answered, in words for the model. Never claims the transaction itself went through.</summary>
    public string Describe()
    {
        var all = Requests;
        if (all.Length == 0) return "no request to the site was seen";
        var list = string.Join(", ", all.Take(3).Select(r => $"{r.Method} {r.Url}")) + (all.Length > 3 ? $" and {all.Length - 3} more" : "");
        var head = $"{all.Length} request{(all.Length == 1 ? "" : "s")} observed ({list})";
        if (all.FirstOrDefault(r => r.Failed is not null) is { } broke) return $"{head}, it broke off ({broke.Failed}): outcome unknown, the site may still have received it";
        if (all.Any(r => r.Open)) return $"{head}, no answer yet: outcome unknown";
        var codes = string.Join(", ", all.Select(r => r.Status).Distinct());
        return $"{head}, response status {codes}";
    }
}

/// <summary>The consequential page actions one task took, with an operation id each. A second identical submit is refused while the first one's
/// requests are open, broke off or were answered: repeating it could send it twice. This is at most once for what this browser sent, not exactly once
/// on the site: a site may still act on a request whose answer never came.</summary>
public sealed class ActionLedger
{
    private readonly List<BrowserAction> actions = [];
    public BrowserAction[] Actions { get { lock (actions) return [.. actions]; } }

    /// <summary>Words that name a button which changes something on a site. With a form's own submit button and Enter in a field, these are the
    /// consequential actions. Shared by every backend (as a JavaScript RegExp source too).</summary>
    public const string SubmitWords = @"\b(submit|send|post|pay|buy|order|purchase|check ?out|confirm|place|delete|remove|sign ?up|register|subscribe|apply|book|reserve|transfer|publish|donate|add to (cart|basket|bag))\b";

    /// <summary>What makes two actions the same: the page (without its query), the control, and for typing a hash of the text, never the text.</summary>
    public static string Key(string? page, string target, string? text = null)
    {
        var where = Uri.TryCreate(page, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : page ?? "";
        return where + "|" + target + (text is null ? "" : "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16]);
    }

    /// <summary>The earlier identical submit that blocks this one, or null.</summary>
    public BrowserAction? Blocking(string key)
    {
        lock (actions) return actions.LastOrDefault(a => a.Key == key && a.Consequential && (a.Acting || a.Requests.Length > 0));
    }

    public BrowserAction Begin(string key, string what, bool consequential)
    {
        var action = new BrowserAction { Key = key, What = what, Consequential = consequential };
        lock (actions) actions.Add(action);
        return action;
    }

    public static string Refusal(BrowserAction earlier) =>
        $"Error: not done again. {char.ToUpperInvariant(earlier.What[0])}{earlier.What[1..]} " + (earlier.Acting ? $"is being done right now (operation {earlier.Id}). " : $"was already done in this task (operation {earlier.Id}): {earlier.Describe()}. ") +
        "Doing it again could send it twice. Look at the page with browser_read or browser_elements to see whether it went through, instead of retrying. If it truly must be sent again, ask the person.";
}
