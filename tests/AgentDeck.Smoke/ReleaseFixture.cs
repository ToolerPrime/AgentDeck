using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDeck;

/// <summary>A loopback release site with the things that break an agent: a long page, many links, two look-alike buttons, a button that turns into
/// another one, a file whose address is never on the page, and servers that answer badly. Counts every request.</summary>
internal sealed class ReleaseFixture : IDisposable
{
    public const string Wanted = "toolkit-2.4.1-win-x64.zip";
    private readonly HttpListener server = new();
    public int Port { get; }
    public string Site => $"http://127.0.0.1:{Port}";
    public ConcurrentQueue<string> Asked { get; } = new();
    /// <summary>How the file server behaves: ok, login (a sign-in page under the file's name), cut (the line drops half way), slow (dribbles for 60 seconds).</summary>
    public volatile string Mode = "ok";
    public volatile int PostDelay = 4000;
    public static readonly byte[] Zip = Archive("x64"), Decoy = Archive("debug"), Arm = Archive("arm64");
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public int Count(string path) => Asked.Count(a => a == path);

    // A real, tiny zip archive, the same bytes every run.
    private static byte[] Archive(string text)
    {
        using var memory = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("readme.txt", System.IO.Compression.CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var body = entry.Open();
            body.Write(Encoding.UTF8.GetBytes("Toolkit fixture " + text));
        }
        return memory.ToArray();
    }

    public ReleaseFixture()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        server.Prefixes.Add($"http://127.0.0.1:{Port}/");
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

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var path = context.Request.HttpMethod == "POST" ? "POST " + context.Request.Url!.AbsolutePath : context.Request.Url!.AbsolutePath;
        Asked.Enqueue(path);
        try
        {
            (byte[] Bytes, string Name)? file = path switch
            {
                "/blob/7f3a" => (Zip, Wanted), "/blob/dead" => (Decoy, "toolkit-2.4.1-win-x64-debug.zip"), "/blob/arm" => (Arm, "toolkit-2.4.1-win-arm64.zip"),
                "/blob/one" => (Zip, "asset.zip"), "/blob/two" => (Arm, "asset.zip"), "/blob/late" => (Zip, "late.zip"), "/cdn/9/widget-7.0-linux.zip" => (Arm, "widget-7.0-linux.zip"), "/cdn/9/widget-7.0-windows.zip" => (Zip, "widget-7.0-windows.zip"), _ => null,
            };
            var response = context.Response;
            if (file is not { } f)
            {
                if (path == "POST /order") await Task.Delay(PostDelay);
                response.ContentType = "text/html; charset=utf-8";
                await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Page(path)));
            }
            else
            {
                response.ContentType = Mode == "login" ? "text/html" : "application/zip";
                response.AddHeader("Content-Disposition", $"attachment; filename=\"{f.Name}\"");
                switch (Mode)
                {
                    case "login": await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("<!doctype html><title>Log in</title><form>Log in to download<input type=password></form>")); break;
                    case "cut":
                        response.ContentLength64 = 500_000;
                        await response.OutputStream.WriteAsync(new byte[100_000]);
                        await response.OutputStream.FlushAsync();
                        await Task.Delay(400);
                        response.Abort();
                        return;
                    case "slow":
                        response.ContentLength64 = 600_000;
                        for (var i = 0; i < 60; i++) { await response.OutputStream.WriteAsync(new byte[10_000]); await response.OutputStream.FlushAsync(); await Task.Delay(1000); }
                        break;
                    default: response.ContentLength64 = f.Bytes.Length; await Task.Delay(150); await response.OutputStream.WriteAsync(f.Bytes); break;
                }
            }
            response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { } // the browser went away
    }

    private static string Page(string path) => path switch
    {
        "/releases" => ReleasePage(),
        // Opened in a new tab by the button. The file starts by itself after a moment, from a script; no link holds its address.
        "/prepare/x64" => "<!doctype html><title>Preparing</title><p>Your file is being prepared</p><script>setTimeout(()=>location.href='/blob/'+['7f','3a'].join(''),1500)</script>",
        "/prepare/debug" => "<!doctype html><title>Preparing</title><p>Your file is being prepared</p><script>setTimeout(()=>location.href='/blob/'+['de','ad'].join(''),500)</script>",
        "/prepare/arm" => "<!doctype html><title>Preparing</title><p>Your file is being prepared</p><script>setTimeout(()=>location.href='/blob/'+['a','rm'].join(''),500)</script>",
        // A second site with another layout: a table, links instead of buttons, other words, no new tab.
        "/files" => "<!doctype html><title>Widget files</title><h1>Widget</h1><table>" + string.Concat(new[] { "6.9", "7.0" }.SelectMany(v => new[] { "linux", "windows" }.Select(os =>
            $"<tr><td>widget-{v}-{os}.zip</td><td>{v}</td><td>{os}</td><td><a href=\"/cdn/{(v == "7.0" ? 9 : 8)}/widget-{v}-{os}.zip\">Get</a></td></tr>"))) + "</table>",
        "/one" => "<!doctype html><title>One</title><button onclick=\"setTimeout(()=>location.href='/blob/one',700)\">Save it</button>",
        "/two" => "<!doctype html><title>Two</title><button onclick=\"setTimeout(()=>location.href='/blob/two',700)\">Save it</button>",
        "/fields" => "<!doctype html><title>Fields</title><form><label>Customer name <input name=customer></label><label>Delivery <select name=delivery onchange=\"document.title='changed'\"><option value=std>Standard<option value=exp>Express<option value=exp2>Express night</select></label><button type=button>Place</button></form>",
        "/closing" => "<!doctype html><title>Closing</title><button onclick=\"window.open('/closer')\">Save it</button>",
        "/closer" => "<!doctype html><title>Closer</title><script>setTimeout(()=>{location.href='/blob/one';setTimeout(()=>window.close(),300)},300)</script>",
        "/late" => "<!doctype html><title>Late</title><button onclick=\"setTimeout(()=>location.href='/blob/late',4000)\">Save it</button>",
        "/slowpage" => "<!doctype html><title>Slow page</title><p>Wait</p><script>setTimeout(()=>{const b=document.createElement('button');b.textContent='Arrived late';b.onclick=()=>document.title='late clicked';document.body.append(b)},2000)</script>",
        "/order" => "<!doctype html><title>Order</title><form method=post action=/order><input name=note aria-label=Note><button>Send request</button></form>",
        "POST /order" => "<!doctype html><title>Sent</title><p>Request received</p>",
        "/picture" => "<!doctype html><title>Picture</title><body style=\"margin:0\"><canvas id=c width=600 height=400></canvas><script>const c=document.getElementById('c'),x=c.getContext('2d');x.fillStyle='#fff';x.fillRect(0,0,600,400);" +
            "x.fillStyle='#0a0';x.fillRect(200,150,200,80);x.fillStyle='#fff';x.font='28px sans-serif';x.fillText('Continue',245,200);c.addEventListener('mousedown',e=>{document.title=e.offsetX>200&&e.offsetX<400&&e.offsetY>150&&e.offsetY<230?'picture clicked':'missed'})</script>",
        "/icons" => IconsPage,
        _ => "<!doctype html><title>Page</title><p>Nothing here",
    };

    // Icons with no name, a named button, and a button drawn in a canvas further down. The title says what was pressed last, and data-count how often anything was.
    private const string IconsPage = """
        <!doctype html><title>Icons</title><style>body{margin:0;background:#fff;font:16px sans-serif;height:3000px}#bar{height:90px;background:#eef}button{position:absolute;top:20px;width:48px;height:48px;background:#fff;border:1px solid #99a}</style>
        <div id=bar><button id=gear style="left:40px"><svg viewBox="0 0 24 24" width=30 height=30><path fill="#333" d="M19.4 13a7.5 7.5 0 0 0 0-2l2.1-1.6-2-3.5-2.5 1a7.6 7.6 0 0 0-1.7-1L15 3.3h-4l-.4 2.6a7.6 7.6 0 0 0-1.7 1l-2.5-1-2 3.5L6.600 11a7.500 7.500 0 0 0 0 2l-2.200 1.600 2 3.500 2.500-1a7.600 7.600 0 0 0 1.700 1l.4 2.600h4l.4-2.600a7.600 7.600 0 0 0 1.700-1l2.500 1 2-3.500zM13 15.500a3.500 3.500 0 1 1 0-7 3.500 3.500 0 0 1 0 7z"/></svg></button>
        <button id=print aria-label="Print" style="left:240px">P</button><button id=bin style="left:440px"><svg viewBox="0 0 24 24" width=30 height=30><path fill="#333" d="M6 19a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V7H6zM19 4h-3.500l-1-1h-5l-1 1H5v2h14z"/></svg></button></div>
        <canvas id=c width=600 height=300 style="display:block"></canvas>
        <script>let n=0;const say=t=>{document.title=t;document.body.dataset.count=++n};for(const b of document.querySelectorAll('button'))b.addEventListener('click',()=>say(b.id));
        const c=document.getElementById('c'),x=c.getContext('2d');x.fillStyle='#d22';x.beginPath();x.moveTo(300,60);x.lineTo(380,200);x.lineTo(220,200);x.fill();c.addEventListener('mousedown',e=>say(e.offsetX>220&&e.offsetX<380&&e.offsetY>60&&e.offsetY<200?'triangle':'missed'))</script>
        """;

    private static string ReleasePage()
    {
        var page = new StringBuilder("<!doctype html><title>Toolkit releases</title><h1>Toolkit releases</h1>");
        for (var i = 0; i < 120; i++) page.Append($"<p><a href=\"/old/{i}\">Toolkit 1.{i} notes</a> Older release number {i}. It stays listed for people who still need it and is no longer supported.</p>");
        page.Append("<h2>Toolkit 2.4.1</h2><div id=rows>");
        foreach (var (name, kind) in new[] { ("Windows ARM64", "arm"), ("Windows x64", "x64") })
            page.Append($"<div class=row><span>2.4.1</span> <span>{name}</span> <button onclick=\"window.open('/prepare/{kind}')\">Download</button></div>");
        // The page redraws its list: another build takes the place and the look of the one that was there, and the right one moves down.
        page.Append("</div><script>window.redraw=()=>{const rows=document.getElementById('rows');rows.querySelectorAll('.row')[1].outerHTML=" +
            "'<div class=row><span>2.4.1</span> <span>Windows x64 debug symbols</span> <button onclick=\"window.open(\\'/prepare/debug\\')\">Download</button></div>'+" +
            "'<div class=row><span>2.4.1</span> <span>Windows x64</span> <button onclick=\"window.open(\\'/prepare/x64\\')\">Download</button></div>'}</script>");
        return page.ToString();
    }

    public void Dispose() { try { server.Close(); } catch (ObjectDisposedException) { } }
}

/// <summary>A scripted model: it can only act on what the tools told it, through the same messages a real model gets. It searches for the version and
/// platform, picks the record whose surroundings fit, downloads it by ref, and looks again when told a ref is out of date.</summary>
internal sealed class ReleaseModel(string site, bool browserNames = false)
{
    public List<string> Trace { get; } = [];
    public string? FirstFailure { get; private set; }
    public string[] Offered { get; private set; } = [];
    private int step;
    private string last = "";

    public Task<(JsonElement, int?, int?)> Chat(LocalModel model, IEnumerable<object> messages, object[] tools, CancellationToken ct)
    {
        Offered = tools.Select(t => JsonSerializer.SerializeToNode(t)!["function"]!["name"]!.GetValue<string>()).ToArray();
        var seen = JsonSerializer.SerializeToNode(messages.Last())!["content"]!.GetValue<string>();
        if (step > 0) Trace.Add($"{last} => {(seen.Length > 400 ? seen[..400] + "…" : seen).ReplaceLineEndings(" | ")}");
        if (step > 0 && FirstFailure is null && (seen.StartsWith("Error") || seen.StartsWith("No file yet"))) FirstFailure = Trace[^1];
        step++;
        if (step > 14) return Say("I could not finish.");
        if (step == 1) return Call(browserNames ? "navigate" : "browser_open", new() { ["url"] = site + "/releases" });
        if (step == 2) return Call(browserNames ? "read_page" : "browser_read", []);
        if (seen.Contains("\"saved\"")) return Say("The file was saved.");
        if (last.StartsWith("browser_download") || last.StartsWith("download"))
            return seen.Contains("browser_elements again") || seen.Contains("not on the page") ? Look() : Say("Nothing was downloaded: " + seen[..Math.Min(120, seen.Length)]);
        if (last.StartsWith("browser_elements") || last.StartsWith("find_controls"))
        {
            var fits = seen.Split('\n').Select(l => Regex.Match(l, @"^\[(\d+)\] button ""Download"" in ""(.*)""")).Where(m => m.Success && m.Groups[2].Value.Contains("2.4.1 Windows x64") && !m.Groups[2].Value.Contains("debug")).ToArray();
            if (fits.Length == 1)
            {
                var args = new JsonObject { [browserNames ? "ref_" : "ref"] = int.Parse(fits[0].Groups[1].Value), ["file_name"] = "toolkit-2.4.1-win-x64.zip" };
                return Call(browserNames ? "download" : "browser_download", args);
            }
            FirstFailure ??= $"{last} => no record tells the Windows x64 button from the other one ({seen.Length} characters)";
            return Say("I cannot tell which button is right.");
        }
        return Look();
    }

    private Task<(JsonElement, int?, int?)> Look() => Call(browserNames ? "find_controls" : "browser_elements", new() { ["query"] = "Download 2.4.1 Windows x64" });
    private Task<(JsonElement, int?, int?)> Call(string name, JsonObject args)
    {
        last = name + " " + args.ToJsonString();
        return Reply(new JsonObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["function"] = new JsonObject { ["name"] = name, ["arguments"] = args } }) });
    }
    private static Task<(JsonElement, int?, int?)> Say(string text) => Reply(new JsonObject { ["role"] = "assistant", ["content"] = text });
    private static Task<(JsonElement, int?, int?)> Reply(JsonObject message) => Task.FromResult((JsonDocument.Parse(message.ToJsonString()).RootElement.Clone(), (int?)10, (int?)5));
}
