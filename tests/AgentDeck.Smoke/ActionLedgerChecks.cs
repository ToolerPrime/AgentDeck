using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;
using AgentDeck.Playwright;

// At-most-once page actions (brief A4) and the browser backend seam (C2). SCRIPTED UNIT for the ledger rules. LOCAL FIXTURE + REAL WEBVIEW2 for the
// production tab, and the same scenarios on LOCAL FIXTURE + REAL EDGE through the optional Playwright backend when it can start on this PC.
// Every scenario counts what the loopback server received: exactly one POST, or a reply that says the outcome is unknown.
internal static class ActionLedgerChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    private static readonly Settings Quiet = new(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false);
    private const string Ask = "Download Toolkit 2.4.1 for Windows x64 from the releases page in the browser"; // a browser task whose tools include click, type and download

    public static async Task RunAsync()
    {
        Unit();
        using var site = new ActionFixture(); // one fixture per backend, so each one's request counts start at zero
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-actions", Guid.NewGuid().ToString("N"));
        var downloads = Path.Combine(folder, "downloads");
        MainWindow.TestDownloads = downloads;
        var limit = MainWindow.SettleLimit;
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                window.SetProjectsForTests(new Project("p", "P", null, ""));
                await ScenariosAsync("REAL WEBVIEW2", () => Task.FromResult<IBrowserBackend>(new SessionBackend(window)), (_, t) => MainWindow.SettleLimit = t, limit, site);
            }, Quiet, show: true, limit: TimeSpan.FromMinutes(4));
        }
        finally { MainWindow.TestDownloads = null; MainWindow.SettleLimit = limit; }
        using var edgeSite = new ActionFixture();
        await PlaywrightAsync(edgeSite, Path.Combine(folder, "edge"));
    }

    private static void Unit()
    {
        var ledger = new ActionLedger();
        var key = ActionLedger.Key("https://shop.example/cart?session=secret", "button|Place order");
        Check(key.StartsWith("https://shop.example/cart|") && !key.Contains("secret") && !ActionLedger.Key("https://a/x", "f", "my private text").Contains("private"),
            "SCRIPTED UNIT: an action key keeps the page without its query and only a hash of typed text");
        var first = ledger.Begin(key, "the click on button \"Place order\"", consequential: true);
        Check(ledger.Blocking(key) == first && first.Status == "in progress", "SCRIPTED UNIT: an identical submit is refused while the first one's input is still being given");
        first.Acting = false;
        Check(ledger.Blocking(key) is null && first.Status == "no request seen", "SCRIPTED UNIT: a submit that sent nothing does not block a retry");
        first.Sent("r1", "GET", "https://shop.example/cart.js");
        Check(first.Requests.Length == 0 && ledger.Blocking(key) is null, "SCRIPTED UNIT: a GET is a safe read and is not counted as sending");
        first.Sent("r2", "POST", "https://shop.example/api/order?token=abc");
        Check(ledger.Blocking(key) == first && first.Status == "pending-unknown" && first.Describe().Contains("outcome unknown") && !first.Describe().Contains("token"),
            "SCRIPTED UNIT: an unanswered POST is pending, outcome unknown, and blocks the same submit: " + first.Describe());
        first.Answered("r2", 201);
        Check(first.Status == "acknowledged" && first.Describe().Contains("response status 201") && ledger.Blocking(key) == first, "SCRIPTED UNIT: an answered POST is acknowledged and still blocks sending it again");
        var broke = ledger.Begin("k2", "pressing Enter in textbox \"Message\"", true); broke.Acting = false;
        broke.Sent("r3", "PUT", "https://a.example/x"); broke.Broke("r3", "net::ERR_TIMED_OUT");
        Check(broke.Status == "pending-unknown" && broke.Describe().Contains("broke off") && ActionLedger.Refusal(broke).StartsWith("Error: not done again. Pressing Enter"),
            "SCRIPTED UNIT: a request that broke off is outcome unknown, never success: " + broke.Describe());
        var plain = ledger.Begin("k3", "the click on button \"Show more\"", false); plain.Acting = false; plain.Sent("r4", "POST", "https://a.example/graphql");
        Check(ledger.Blocking("k3") is null, "SCRIPTED UNIT: a click that is not a submit is reported but never refused");
    }

    /// <summary>The production tab through a task's own tool session; disposing it ends that task, so the next scenario is a new task with its own ledger.</summary>
    private sealed class SessionBackend(MainWindow window) : IBrowserBackend
    {
        private readonly WorkspaceSession session = Open(window);
        public string Name => "webview2";
        public Task<string> CallAsync(string tool, JsonObject args, CancellationToken ct) => new EmbeddedBrowserBackend(session).CallAsync(tool, args, ct);
        public ValueTask DisposeAsync() { session.Dispose(); return ValueTask.CompletedTask; }
        private static WorkspaceSession Open(MainWindow window)
        {
            WorkspaceSession s = null!;
            s = new() { ProjectId = "p", Goal = Ask, Permission = "Full", Needs = TaskNeeds.Analyze(Ask, null, false),
                Invoke = (name, args, ct) => window.Dispatcher.InvokeAsync(() => window.ToolForTests(name, args, s, ct)).Task.Unwrap() };
            return s;
        }
    }

    private static async Task ScenariosAsync(string level, Func<Task<IBrowserBackend>> start, Action<IBrowserBackend, TimeSpan> settle, TimeSpan normal, ActionFixture site, bool mime = true)
    {
        string Text(string reply) => reply.ReplaceLineEndings(" | ");
        async Task<IBrowserBackend> Fresh(string page) { var b = await start(); settle(b, normal); await b.CallAsync("browser_open", new() { ["url"] = site.Site + page }, default); return b; }
        Task<string> Click(IBrowserBackend b, string text) => b.CallAsync("browser_click", new() { ["text"] = text }, default);

        // Delayed XHR: the form sends with fetch and never loads a new page; the server answers after 3 seconds.
        await using (var b = await Fresh("/xhr"))
        {
            settle(b, TimeSpan.FromSeconds(1));
            var first = await Click(b, "Send message");
            var early = await Click(b, "Send message");
            // What a careful agent does next: look at the page until it shows the answer, then try again.
            var read = "";
            for (var i = 0; i < 50 && !read.Contains("Message sent"); i++) { await Task.Delay(200); read = await b.CallAsync("browser_read", new() { ["max_chars"] = 2000 }, default); }
            var late = await Click(b, "Send message");
            Check(first.StartsWith("Clicked") && first.Contains("1 request observed (POST") && first.Contains("outcome unknown") && !first.StartsWith("Error"),
                $"{level}: a fetch-only submit with a slow answer says outcome unknown, not done: {Text(first)}");
            Check(early.StartsWith("Error: not done again") && late.StartsWith("Error: not done again") && late.Contains("response status 200") && read.Contains("Message sent 200") && site.Count("POST /api/send") == 1,
                $"{level}: clicking it again before and after the answer is refused and the site got exactly one POST: {Text(late)}");
            // Reopen the page: the same form, a new document, the same task.
            await b.CallAsync("browser_open", new() { ["url"] = site.Site + "/xhr" }, default);
            var again = await Click(b, "Send message");
            Check(again.StartsWith("Error: not done again") && site.Count("POST /api/send") == 1, $"{level}: after reopening the page the same submit is still refused: {Text(again)}");
        }

        // Double click: two clicks at once on a slow submit.
        await using (var b = await Fresh("/double"))
        {
            var both = await Task.WhenAll(Click(b, "Send note"), Click(b, "Send note"));
            await site.WaitAsync("POST /api/double", answered: true);
            Check(both.Count(r => r.StartsWith("Clicked")) == 1 && both.Count(r => r.StartsWith("Error: not done again")) == 1 && site.Count("POST /api/double") == 1,
                $"{level}: two clicks at the same moment send one POST: {Text(both[0])} / {Text(both[1])}");
        }

        // A button that disables itself while the page works.
        await using (var b = await Fresh("/disable"))
        {
            var first = await Click(b, "Place order");
            var second = await Click(b, "Place order");
            Check(first.Contains("response status 200") && second.StartsWith("Error:") && second.Contains("disabled") && site.Count("POST /api/order") == 1,
                $"{level}: a control the page disabled is not clicked, and the reply says what the site answered: {Text(first)} / {Text(second)}");
        }

        // Network timeout: the page gives up after 1 second, the server already accepted the POST.
        await using (var b = await Fresh("/timeout"))
        {
            var first = await Click(b, "Submit payment");
            var retry = await Click(b, "Submit payment");
            var read = await b.CallAsync("browser_read", new() { ["max_chars"] = 2000 }, default);
            Check(first.Contains("broke off") && first.Contains("outcome unknown") && read.Contains("Network error") && retry.StartsWith("Error: not done again") && site.Count("POST /api/pay") == 1,
                $"{level}: a request the page timed out after the server took it is outcome unknown, and the page's 'try again' is refused: {Text(first)}");
        }

        // Enter in a field: the same text again is the same submit; other text is a new one.
        await using (var b = await Fresh("/enter"))
        {
            Task<string> Type(string text) => b.CallAsync("browser_type", new() { ["field"] = "Message", ["text"] = text, ["submit"] = true }, default);
            var first = await Type("hello");
            var same = await Type("hello");
            var other = await Type("hello again");
            Check(first.Contains("pressed Enter") && first.Contains("response status 200") && same.StartsWith("Error: not done again") && !other.StartsWith("Error") && site.Count("POST /api/enter") == 2,
                $"{level}: Enter with the same text is sent once; different text is a new message: {Text(first)} / {Text(same)}");
        }

        // Safe repeatable reads: a GET search and a button that only loads more stay repeatable.
        await using (var b = await Fresh("/search"))
        {
            async Task Searched(int times) { for (var i = 0; i < 100 && site.Count("GET /results") < times; i++) await Task.Delay(50); } // leaving at once would cancel the search
            var one = await b.CallAsync("browser_type", new() { ["field"] = "Search", ["text"] = "abc", ["submit"] = true }, default);
            await Searched(1);
            await b.CallAsync("browser_open", new() { ["url"] = site.Site + "/search" }, default);
            var two = await b.CallAsync("browser_type", new() { ["field"] = "Search", ["text"] = "abc", ["submit"] = true }, default);
            await Searched(2);
            await b.CallAsync("browser_open", new() { ["url"] = site.Site + "/more" }, default);
            var more = new[] { await Click(b, "Show more"), await Click(b, "Show more") };
            var lists = new[] { await b.CallAsync("browser_elements", [], default), await b.CallAsync("browser_elements", [], default) };
            Check(!one.StartsWith("Error") && !two.StartsWith("Error") && site.Count("GET /results") == 2 && more.All(m => m.StartsWith("Clicked") && !m.Contains("operation")) && site.Count("GET /api/more") == 2 && lists.All(l => l.Contains("Show more")),
                $"{level}: searches, show-more buttons and reads repeat freely ({site.Count("GET /results")} searches, {site.Count("GET /api/more")} loads): {Text(one)} / {Text(two)} / {Text(more[1])}");
        }

        // Download receipt: same shape from every backend, the source without its signed query.
        await using (var b = await Fresh("/file"))
        {
            var receipt = await b.CallAsync("browser_download", new() { ["click"] = "Get report" }, default);
            var node = JsonNode.Parse(receipt)!.AsObject();
            var keys = string.Join(",", node.Select(p => p.Key).Order());
            Check(keys == "bytes,identity,mime,operation,saved,sha256,source" && node["identity"]!.GetValue<string>() == "transport-only" && node["sha256"]!.GetValue<string>() == ActionFixture.ReportHash && File.Exists(node["saved"]!.GetValue<string>())
                && node["mime"]!.GetValue<string>() == (mime ? "text/csv" : "") && !node["source"]!.GetValue<string>().Contains('?'),
                $"{level}: a download returns the common receipt (path, bytes, sha256, mime, source without query): {receipt}");
        }
    }

    private static async Task PlaywrightAsync(ActionFixture site, string folder)
    {
        var before = Environment.GetEnvironmentVariable(PlaywrightBackend.Flag);
        try
        {
            Environment.SetEnvironmentVariable(PlaywrightBackend.Flag, null);
            Check(await PlaywrightBackend.StartAsync(folder) is null, "SCRIPTED UNIT: the Playwright backend is off unless AGENTDECK_PLAYWRIGHT=1, and starts no browser");
            Environment.SetEnvironmentVariable(PlaywrightBackend.Flag, "1");
            var times = new List<double>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    await using var b = await PlaywrightBackend.StartAsync(folder);
                    await b!.CallAsync("browser_open", new() { ["url"] = site.Site + "/more" }, default);
                    times.Add(clock.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex) when (ex is Microsoft.Playwright.PlaywrightException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Console.WriteLine("SKIP: the Playwright backend could not start Edge on this PC: " + ex.Message.Split('\n')[0]);
                return;
            }
            Console.WriteLine($"BENCH: Playwright msedge start to first page loaded, {times.Count} runs: {string.Join(", ", times.Select(t => $"{t:0} ms"))} (first is cold)");
            var receipts = new ConcurrentQueue<string>();
            await ScenariosAsync("REAL EDGE (PLAYWRIGHT)", async () => { var b = (await PlaywrightBackend.StartAsync(folder))!; b.Saved = r => { receipts.Enqueue(r); return Task.CompletedTask; }; return b; },
                (b, t) => ((PlaywrightBackend)b).SettleLimit = t, TimeSpan.FromSeconds(15), site, mime: false);
            using var session = new WorkspaceSession { ProjectId = "p", Goal = Ask, Needs = TaskNeeds.Analyze(Ask, null, false), Invoke = (_, _, _) => Task.FromResult("") };
            foreach (var r in receipts) session.RecordDownload(r);
            Check(receipts.Count == 1 && session.Downloads is [var file] && file.Sha256 == ActionFixture.ReportHash, "REAL EDGE (PLAYWRIGHT): the download hook hands over the receipt the task's file ledger already reads");
        }
        finally { Environment.SetEnvironmentVariable(PlaywrightBackend.Flag, before); }
    }
}

/// <summary>A loopback site of single-page forms that send with fetch, with slow, hanging and disabling variants. Counts every request and its answer.</summary>
internal sealed class ActionFixture : IDisposable
{
    private readonly HttpListener server = new();
    public string Site { get; }
    public ConcurrentQueue<string> Asked { get; } = new();
    private readonly ConcurrentQueue<string> answered = new();
    public int Count(string what) => Asked.Count(a => a == what);
    public static readonly byte[] Report = Encoding.UTF8.GetBytes("a,b\n1,2\n");
    public static string ReportHash => Convert.ToHexString(SHA256.HashData(Report)).ToLowerInvariant();

    public async Task WaitAsync(string what, bool answered)
    {
        for (var i = 0; i < 100 && !(answered ? this.answered : Asked).Contains(what); i++) await Task.Delay(100);
    }

    public ActionFixture()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        Site = $"http://127.0.0.1:{port}";
        server.Prefixes.Add(Site + "/");
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => AnswerAsync(context));
            }
        });
    }

    private const string Form = "<form id=f><label>Note <input name=note></label><button>{0}</button></form><p id=s></p><script>f.onsubmit=e=>{{e.preventDefault();s.textContent='Sending';fetch('{1}',{{method:'POST',body:new FormData(f)}}).then(r=>{{s.textContent='Message sent '+r.status}}).catch(()=>{{s.textContent='Network error. Try again.'}})}}</script>";

    private static string? Page(string path) => path switch
    {
        "/xhr" => "<!doctype html><title>Message</title>" + string.Format(Form, "Send message", "/api/send"),
        "/double" => "<!doctype html><title>Note</title>" + string.Format(Form, "Send note", "/api/double"),
        "/disable" => "<!doctype html><title>Order</title><button id=b>Place order</button><p id=s></p><script>b.onclick=()=>{b.disabled=true;fetch('/api/order',{method:'POST',body:'1'}).then(()=>{s.textContent='Order placed'})}</script>",
        "/timeout" => "<!doctype html><title>Pay</title><button id=b>Submit payment</button><p id=s></p><script>b.onclick=()=>{fetch('/api/pay',{method:'POST',body:'1',signal:AbortSignal.timeout(1000)}).then(()=>{s.textContent='Paid'}).catch(()=>{s.textContent='Network error. Try again.'})}</script>",
        "/enter" => "<!doctype html><title>Chat</title><form id=f><input name=m aria-label=Message></form><p id=s></p><script>f.onsubmit=e=>{e.preventDefault();fetch('/api/enter',{method:'POST',body:new FormData(f)}).then(r=>{s.textContent='Got '+r.status})}</script>",
        "/search" or "/results" => "<!doctype html><title>Search</title><form action=/results method=get><input name=q aria-label=Search></form><p>Results</p>",
        "/more" => "<!doctype html><title>List</title><ul id=l><li>One</li></ul><button id=b>Show more</button><script>b.onclick=()=>fetch('/api/more').then(r=>r.text()).then(t=>{const i=document.createElement('li');i.textContent=t;l.append(i)})</script>",
        "/file" => "<!doctype html><title>File</title><a href='/files/report.csv?sig=secret-key' download>Get report</a>",
        _ => null,
    };

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var path = context.Request.Url!.AbsolutePath;
        var what = context.Request.HttpMethod + " " + path;
        Asked.Enqueue(what);
        var response = context.Response;
        response.Headers["Cache-Control"] = "no-store"; // or the browser answers a repeated search itself, and the count here is one short
        try
        {
            // The server has the request now; when it answers is up to the page under test.
            await Task.Delay(what switch { "POST /api/send" => 3000, "POST /api/double" => 1500, "POST /api/pay" => 3000, "POST /api/order" or "POST /api/enter" => 300, _ => 0 });
            byte[] body;
            if (path == "/files/report.csv")
            {
                response.ContentType = "text/csv";
                response.AddHeader("Content-Disposition", "attachment; filename=\"report.csv\"");
                body = Report;
            }
            else if (path.StartsWith("/api/", StringComparison.Ordinal)) { response.ContentType = "text/plain"; body = Encoding.UTF8.GetBytes("item " + Asked.Count); }
            else if (Page(path) is { } html) { response.ContentType = "text/html; charset=utf-8"; body = Encoding.UTF8.GetBytes(html); }
            else { response.StatusCode = 404; body = []; }
            await response.OutputStream.WriteAsync(body);
            response.Close();
            answered.Enqueue(what);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { } // the page gave up on it
    }

    public void Dispose() { try { server.Stop(); server.Close(); } catch (ObjectDisposedException) { } }
}
