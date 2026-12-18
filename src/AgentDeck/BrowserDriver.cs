using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

// Lets agents drive the in-app browser tab. Local models call these tools directly (LocalBrowser); Codex and Claude Code reach the same
// tab through chrome-devtools-mcp on the WebView2 debugging port (BrowserTool). Off unless Settings turns on "Let agents control the browser".
internal static class BrowserDriver
{
    public static bool Control { get; set; }
    public const int Port = 9333;
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
    public static string Url => $"http://127.0.0.1:{Port}";

    // Set by the main window: returns the live in-app browser, opening the tab and starting WebView2 if needed.
    public static Func<Task<WebView2>>? Open { get; set; }
    public static Func<string>? ListTabs { get; set; }
    public static Func<int, bool>? SwitchTab { get; set; }

    private static object Tool(string name, string description, object? properties = null, string[]? required = null) => new
    {
        type = "function",
        function = new { name, description, parameters = new { type = "object", properties = properties ?? new { }, required = required ?? [] } }
    };

    public static readonly object[] Tools =
    [
        Tool("navigate", "Open a URL in the browser tab.", new { url = new { type = "string" } }, ["url"]),
        Tool("read_page", "Read the current page: title, visible text and a numbered list of clickable or typeable elements (use the ref numbers with click and type)."),
        Tool("click", "Click an element by ref number from read_page, by CSS selector, or by its visible text.",
            new { ref_ = new { type = "integer", description = "ref number from read_page" }, selector = new { type = "string" }, text = new { type = "string", description = "visible text of the link or button" } }),
        Tool("type", "Type into an input by ref or selector. Set submit true to press Enter afterwards.",
            new { ref_ = new { type = "integer" }, selector = new { type = "string" }, text = new { type = "string" }, submit = new { type = "boolean" } }, ["text"]),
        Tool("scroll", "Scroll the page.", new { direction = new { type = "string", @enum = new[] { "down", "up", "top", "bottom" } } }, ["direction"]),
        Tool("back", "Go back one page."),
        Tool("forward", "Go forward one page."),
        Tool("list_tabs", "List open browser tabs and the active tab."),
        Tool("switch_tab", "Switch to an open browser tab by its index from list_tabs.", new { index = new { type = "integer" } }, ["index"]),
        Tool("screenshot", "Save a screenshot of the page and return its file path.")
    ];

    public static async Task<string> InvokeAsync(string name, JsonElement args, string dataFolder)
    {
        if (Open is null) throw new InvalidOperationException("The in-app browser is not available.");
        var dispatcher = Application.Current.Dispatcher;
        return await await dispatcher.InvokeAsync(async () =>
        {
            if (name == "list_tabs") return ListTabs?.Invoke() ?? "No browser tabs are open.";
            if (name == "switch_tab")
            {
                var index = args.Int("index") ?? throw new InvalidOperationException("A tab index is required.");
                if (SwitchTab?.Invoke(index) != true) throw new InvalidOperationException("That browser tab is no longer open.");
                return $"Tab {index} is active.";
            }
            var web = await Open();
            var core = web.CoreWebView2 ?? throw new InvalidOperationException("The browser did not start.");
            switch (name)
            {
                case "navigate":
                    var url = args.Str("url") ?? throw new InvalidOperationException("url is required.");
                    if (!Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                        throw new InvalidOperationException("Only http and https URLs can be opened.");
                    core.Navigate(uri.AbsoluteUri);
                    await Settle(core);
                    return $"Opened {core.Source}. Title: {core.DocumentTitle}";
                case "read_page": return await Script(core, Read);
                case "click":
                    var clicked = await Script(core, $"({Act})({Quote(args, "click")})");
                    await Settle(core);
                    return clicked;
                case "type": return await Script(core, $"({Act})({Quote(args, "type")})");
                case "scroll":
                    return await Script(core, "(d=>{const h=document.documentElement.scrollHeight;" +
                        "if(d=='top')scrollTo(0,0);else if(d=='bottom')scrollTo(0,h);else scrollBy(0,(d=='up'?-1:1)*innerHeight*0.8);return 'Scrolled to '+Math.round(scrollY)+' of '+h})(" +
                        JsonSerializer.Serialize(args.Str("direction") ?? "down") + ")");
                case "back": if (core.CanGoBack) { core.GoBack(); await Settle(core); } return $"At {core.Source}";
                case "forward": if (core.CanGoForward) { core.GoForward(); await Settle(core); } return $"At {core.Source}";
                case "screenshot":
                    var folder = Path.Combine(dataFolder, "browser-shots");
                    Directory.CreateDirectory(folder);
                    var path = Path.Combine(folder, $"shot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
                    await using (var file = File.Create(path)) await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                    return "Saved " + path;
                default: throw new InvalidOperationException($"Unknown browser tool '{name}'.");
            }
        });
    }

    // The tool schema uses ref_ (ref is awkward as a JSON key in some templates); scripts get {ref, selector, text, submit}.
    private static string Quote(JsonElement args, string kind) => JsonSerializer.Serialize(new
    {
        kind, @ref = args.Int("ref_") ?? args.Int("ref"), selector = args.Str("selector"), text = args.Str("text"), submit = args.True("submit")
    });

    private static async Task<string> Script(CoreWebView2 core, string js)
    {
        var raw = await core.ExecuteScriptAsync(js);
        var value = JsonSerializer.Deserialize<string>(raw) ?? "";
        return value.Length > 12000 ? value[..12000] + "\n[truncated]" : value;
    }

    private static async Task Settle(CoreWebView2 core)
    {
        await Task.Delay(500);
        for (var i = 0; i < 40; i++)
        {
            if (await core.ExecuteScriptAsync("document.readyState") == "\"complete\"") return;
            await Task.Delay(200);
        }
    }

    private const string Read = """
        (()=>{const els=[...document.querySelectorAll('a[href],button,input,textarea,select,[role=button],[role=link],[onclick]')]
          .filter(e=>e.getClientRects().length).slice(0,80);
        return JSON.stringify({url:location.href,title:document.title,text:document.body.innerText.slice(0,5000),
          elements:els.map((e,i)=>{e.setAttribute('data-deck-ref',i);return{ref:i,tag:e.tagName.toLowerCase(),
            text:(e.innerText||e.value||e.placeholder||e.getAttribute('aria-label')||'').trim().slice(0,80),href:e.href||undefined}})})})()
        """;

    private const string Act = """
        (a=>{let e=null;
        if(a.ref!=null)e=document.querySelector('[data-deck-ref="'+a.ref+'"]');
        else if(a.selector)e=document.querySelector(a.selector);
        else if(a.kind=='click'&&a.text){const t=a.text.toLowerCase();
          e=[...document.querySelectorAll('a,button,[role=button],[role=link],input[type=submit],[onclick]')].find(x=>x.getClientRects().length&&(x.innerText||x.value||'').toLowerCase().includes(t));}
        if(!e)return 'No matching element. Call read_page for current refs.';
        e.scrollIntoView({block:'center'});
        if(a.kind=='click'){e.click();return 'Clicked '+e.tagName.toLowerCase()+' '+(e.innerText||e.value||'').trim().slice(0,60);}
        e.focus();const proto=e.tagName=='TEXTAREA'?HTMLTextAreaElement.prototype:HTMLInputElement.prototype;
        Object.getOwnPropertyDescriptor(proto,'value').set.call(e,a.text);
        e.dispatchEvent(new Event('input',{bubbles:true}));e.dispatchEvent(new Event('change',{bubbles:true}));
        if(a.submit){for(const t of['keydown','keypress','keyup'])e.dispatchEvent(new KeyboardEvent(t,{key:'Enter',code:'Enter',keyCode:13,bubbles:true}));if(e.form)e.form.requestSubmit?e.form.requestSubmit():e.form.submit();}
        return 'Typed into '+e.tagName.toLowerCase();})
        """;
}

// Tool-calling loop for local models: they read and act on the in-app browser, capped per turn, each call shown in the chat.
internal static class LocalBrowser
{
    public const int MaxSteps = 12;

    public static bool Applies(LocalModel model) => BrowserDriver.Control && BrowserDriver.Open is not null && model.Completion && model.Capabilities.Contains("tools");

    public static async Task<AgentResult> RunAsync(LocalModel model, string prompt, Action<string> delta, string dataFolder, CancellationToken ct,
        Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>>? chat = null,
        Func<string, JsonElement, string, Task<string>>? invoke = null)
    {
        chat ??= LocalInference.ChatFor(model);
        invoke ??= BrowserDriver.InvokeAsync;
        var messages = new List<object>
        {
            new { role = "system", content = "You control a web browser through tools. Call read_page after navigating or clicking to see what is on the page and which ref numbers to use. " +
                "Act step by step, then reply with a short plain answer when the task is done. Never invent page content you have not read." },
            new { role = "user", content = LocalSkills.Augment(prompt) }
        };
        int input = 0, output = 0;
        var repeats = new Dictionary<string, int>(); // the same call returning the same result, to break a stuck model early
        for (var step = 0; step < MaxSteps; step++)
        {
            var (message, inTokens, outTokens) = await chat(model, messages, BrowserDriver.Tools, ct);
            input += inTokens ?? 0;
            output += outTokens ?? 0;
            var calls = message.Get("tool_calls").Items().ToArray();
            if (calls.Length == 0)
            {
                var text = message.Str("content")?.Trim();
                if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("The local model stopped without an answer.");
                return new AgentResult(TextSafety.Clean(text), input, output);
            }
            messages.Add(new { role = "assistant", content = message.Str("content") ?? "", tool_calls = message.Get("tool_calls") });
            foreach (var call in calls.Take(3))
            {
                var name = call.Get("function").Str("name") ?? "";
                var args = call.Get("function").Get("arguments");
                string result;
                try
                {
                    // Small models sometimes send arguments as broken JSON text; tell the model instead of ending the run.
                    if (args.ValueKind == JsonValueKind.String) args = JsonDocument.Parse(args.GetString()!).RootElement;
                    result = await invoke(name, args, dataFolder);
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException) { result = "Error: " + TextSafety.Clean(ex.Message); }
                delta($"\n[browser] {name} {Brief(args)}\n");
                // Break a loop: the same call returning the same result makes no progress. Nudge once, then stop instead of using every step.
                var key = $"{name}|{(args.ValueKind == JsonValueKind.Object ? args.GetRawText() : "")}|{result.GetHashCode()}";
                var times = repeats[key] = repeats.GetValueOrDefault(key) + 1;
                if (times >= 3)
                    return new AgentResult(TextSafety.Clean((message.Str("content")?.Trim() is { Length: > 0 } sofar ? sofar + "\n\n" : "") +
                        "(Stopped: the browser repeated the same step with no new result. Try a different approach or a stronger model.)"), input, output);
                var nudge = times == 2 ? "\n[note] Same action and same result as a previous step. Call read_page, try a different ref or action, or give your final plain answer now." : "";
                messages.Add(new { role = "tool", tool_name = name, content = (result.Length > 9000 ? result[..9000] : result) + nudge });
            }
        }
        throw new InvalidOperationException($"The local model used all {MaxSteps} browser steps without finishing.");
    }

    private static string Brief(JsonElement args)
    {
        var text = args.ValueKind == JsonValueKind.Object ? args.GetRawText() : "";
        return text.Length > 120 ? text[..120] + "..." : text;
    }
}
