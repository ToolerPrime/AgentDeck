using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDeck;

// REAL WEBVIEW2: the app's own tool registration, tool loops, browser driver and download handler against a loopback site. Where a model is needed it is
// a scripted one, unless a model name is given (LiveModelAsync), which runs a real local model once on the same page.
internal static class ReleaseBrowserChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    // The scripted model cannot answer the first-use tool probe; ProbeChecks covers that.
    private static readonly Settings Quiet = new(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false, VerifyToolCalls: false);
    private static readonly LocalModel Scripted = new("scripted", ["completion", "tools"]) { ContextTokens = 65536 };
    private const string Ask = "Download Toolkit 2.4.1 for Windows x64 from the releases page in the browser";

    private static string Fresh() { var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-release", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); return folder; }

    private static WorkspaceSession Session(MainWindow window, string ask = Ask, CancellationToken stop = default, Func<string, string, Task>? after = null, Action<string>? calling = null)
    {
        WorkspaceSession s = null!;
        s = new() { ProjectId = "p", Goal = ask, Permission = "Full", Needs = TaskNeeds.Analyze(ask, null, false), Stop = stop, Invoke = async (name, args, ct) =>
        {
            calling?.Invoke(args.ToJsonString()); var result = await window.Dispatcher.InvokeAsync(() => window.ToolForTests(name, args, s, ct)).Task.Unwrap();
            if (after is not null) await after(name, result);
            return result;
        } };
        return s;
    }

    /// <summary>Changes the page right after the agent first saw its buttons.</summary>
    private static Func<string, string, Task> RedrawOnce(string after)
    {
        var done = false;
        return async (name, result) =>
        {
            if (done || name != after || result.StartsWith("Error")) return;
            done = true;
            await (await BrowserDriver.Open!()).CoreWebView2.ExecuteScriptAsync("window.redraw && redraw()");
        };
    }

    public static void Run()
    {
        TestWindow.IdlePc();
        var folder = Fresh();
        var downloads = Path.Combine(folder, "downloads");
        using var site = new ReleaseFixture();
        MainWindow.TestDownloads = downloads;
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                window.SetProjectsForTests(new Project("p", "P", null, ""));
                await ScriptedRunsAsync(window, site, downloads);
                await PagesAsync(window, site);
                await SideBySideAsync(window, site, downloads);
                await EndingsAsync(window, site, downloads);
                await WorkflowsAsync(window, site, downloads);
                await PictureAsync(window, site);
            }, Quiet, show: true, limit: TimeSpan.FromMinutes(4));
        }
        finally { MainWindow.TestDownloads = null; }
    }

    private static string[] Files(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];

    private static async Task<(AgentResult Result, WorkspaceSession Session, ReleaseModel Model)> RunOnce(MainWindow window, ReleaseFixture site, bool redraw)
    {
        var session = Session(window, after: redraw ? RedrawOnce("browser_elements") : null);
        WorkspaceSession.Current.Value = session;
        var model = new ReleaseModel(site.Site);
        try { return (await LocalWorkspace.RunAsync(Scripted, Ask, [], _ => { }, CancellationToken.None, model.Chat), session, model); }
        finally { session.Dispose(); }
    }

    private static async Task ScriptedRunsAsync(MainWindow window, ReleaseFixture site, string downloads)
    {
        var (result, session, model) = await RunOnce(window, site, redraw: true);
        foreach (var line in model.Trace) Console.WriteLine("  TRACE " + line);
        Check(model.Trace.Any(t => t.StartsWith("browser_download") && t.Contains("browser_elements again")) && site.Count("/prepare/debug") == 0 && site.Count("/blob/dead") == 0, "REAL WEBVIEW2: a ref whose button was replaced activates nothing, and the agent looks again");
        Check(site.Count("/prepare/x64") == 1 && site.Count("/blob/7f3a") == 1 && session.Downloads is [var file] && File.ReadAllBytes(file.Path).SequenceEqual(ReleaseFixture.Zip) && file.Sha256 == ReleaseFixture.Hash(ReleaseFixture.Zip) && Files(downloads).Length == 1 && result.Text.Contains("saved"),
            "REAL WEBVIEW2: past 120 links and 8,000 characters, the right button is found, its new tab followed, and exactly one file is requested and verified");
        var again = await RunOnce(window, site, redraw: false);
        Check(again.Session.Downloads is [var second] && Path.GetFileName(second.Path) == "toolkit-2.4.1-win-x64 (2).zip" && site.Count("/blob/7f3a") == 2 && File.ReadAllBytes(Path.Combine(downloads, ReleaseFixture.Wanted)).SequenceEqual(ReleaseFixture.Zip),
            "REAL WEBVIEW2: running it again saves a numbered copy and leaves the first file alone");
        foreach (var (mode, word) in new[] { ("login", "web page"), ("cut", "failed") })
        {
            site.Mode = mode;
            var bad = await RunOnce(window, site, redraw: false);
            Check(bad.Session.Downloads.Length == 0 && bad.Session.DownloadMissing && bad.Model.FirstFailure?.Contains(word) == true && Files(downloads).Length == 2, $"REAL WEBVIEW2: {(mode == "login" ? "a sign-in page under the file's name" : "a transfer that breaks off")} is an error, leaves no file and never counts as done: {bad.Model.FirstFailure}");
        }
        site.Mode = "ok";

        // The other local loop: the browser switch's own tools, without a tool session.
        BrowserDriver.Control = true;
        var direct = new ReleaseModel(site.Site, browserNames: true);
        window.Field("settings", window.Field<Settings>("settings") with { TrustedDownloadSites = ["127.0.0.1"] }); // no session, so the person's own trusted-site rule answers the approval
        WorkspaceSession.Current.Value = null;
        var before = Files(downloads).Length;
        var swap = RedrawOnce("find_controls");
        var text = (await LocalBrowser.RunAsync(Scripted, Ask, _ => { }, downloads, CancellationToken.None, direct.Chat, async (name, args, data) => { var r = await BrowserDriver.InvokeAsync(name, args, data); await swap(name, r); return r; })).Text;
        BrowserDriver.Control = false;
        Check(text == "The file was saved." && Files(downloads).Length == before + 1 && site.Count("/blob/dead") == 0 && direct.Trace.Any(t => t.StartsWith("download") && t.Contains("again")), "REAL WEBVIEW2: the browser-only loop for local models does the same: " + text + " " + direct.FirstFailure);
    }

    private static async Task PagesAsync(MainWindow window, ReleaseFixture site)
    {
        using var session = Session(window);
        async Task<string> Call(string name, JsonObject args) => await session.CallAsync(name, args, default);
        await Call("browser_open", new() { ["url"] = site.Site + "/releases" });
        var refs = new List<int>(); var pages = 0;
        for (int? from = 0; from is { } at; pages++)
        {
            var list = await Call("browser_elements", new() { ["from"] = at });
            var records = list.Split('\n').Where(l => l.StartsWith('[')).ToArray();
            if (records.Any(r => !Regex.IsMatch(r, @"^\[\d+\] (link|button) "".+"""))) throw new InvalidOperationException("A record was cut: " + records.First(r => !Regex.IsMatch(r, @"^\[\d+\] (link|button) "".+""")));
            refs.AddRange(records.Select(r => int.Parse(Regex.Match(r, @"\d+").Value)));
            from = Regex.Match(list, @"call again with from: (\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        }
        Check(refs.Count == 122 && refs.Distinct().Count() == 122 && pages > 1, $"REAL WEBVIEW2: all 122 controls come in {pages} pages of whole records, each control once");
        var read = new System.Text.StringBuilder(); var parts = 0;
        for (int? from = 0; from is { } at; parts++)
        {
            var part = await Call("browser_read", new() { ["from"] = at, ["max_chars"] = 4500 });
            read.Append(part);
            from = Regex.Match(part, @"Continue with from: (\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        }
        Check(parts > 2 && read.ToString().Contains("Older release number 0.") && read.ToString().Contains("Older release number 119.") && read.ToString().Contains("Windows x64"), $"REAL WEBVIEW2: the whole text is readable in {parts} parts");

        // What a real 9B model did here: words that fit only in part, and the ref number sent as the button's text.
        var partly = await Call("browser_elements", new() { ["query"] = "2.4.1 win x64 toolkit zip", ["wait_seconds"] = 1 });
        Check(partly.Split('\n').Count(l => l.StartsWith('[')) is 1 or 2 && partly.Contains("2.4.1 Windows x64"), "REAL WEBVIEW2: words that match only in part bring the closest controls, not the whole page");
        await Call("browser_open", new() { ["url"] = site.Site + "/slowpage" });
        await Call("browser_elements", new() { ["query"] = "Arrived late" });
        var number = Regex.Match(await Call("browser_elements", []), @"^\[(\d+)\] button ""Arrived late""", RegexOptions.Multiline).Groups[1].Value;
        var loose = await Call("browser_click", new() { ["text"] = number });
        Check(int.Parse(number) >= 1000 && loose.StartsWith("Clicked button \"Arrived late\""), "REAL WEBVIEW2: a ref number sent as text still means that control: " + loose.Split('\n')[0]);
        await Call("browser_open", new() { ["url"] = site.Site + "/slowpage" });
        var late = await Call("browser_elements", new() { ["query"] = "Arrived late" });
        Check(late.Contains("button \"Arrived late\""), "REAL WEBVIEW2: a button the page adds two seconds later is found without a fixed wait");

        // A form whose answer is slow: a second click must not send it twice.
        var limit = MainWindow.SettleLimit;
        MainWindow.SettleLimit = TimeSpan.FromSeconds(1);
        try
        {
            await Call("browser_open", new() { ["url"] = site.Site + "/order" });
            var first = await Call("browser_click", new() { ["text"] = "Send request" });
            var early = await Call("browser_click", new() { ["text"] = "Send request" });
            MainWindow.SettleLimit = limit;
            var settled = await Call("browser_click", new() { ["text"] = "Send request" });
            Check(first.Contains("not answered yet") && early.StartsWith("Error: nothing was done") && settled.Contains("only finished now") && settled.Contains("Sent") && site.Count("POST /order") == 1, "REAL WEBVIEW2: a slow form is sent once, however often the agent clicks: " + settled.ReplaceLineEndings(" | "));
        }
        finally { MainWindow.SettleLimit = limit; }
    }

    private static string Text(string json, string name) => JsonDocument.Parse(json).RootElement.GetProperty(name).GetString()!;

    private static async Task SideBySideAsync(MainWindow window, ReleaseFixture site, string downloads)
    {
        var folder = Path.Combine(downloads, "both");
        using var one = Session(window); using var two = Session(window);
        // Both tasks work at the same time, in two tabs, and both sites call their file asset.zip.
        async Task<string> Fetch(WorkspaceSession session, string page)
        {
            WorkspaceSession.Current.Value = session;
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + page }, default);
            await session.CallAsync("browser_elements", [], default);
            return await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["folder"] = "both" }, default);
        }
        WorkspaceSession.Current.Value = null;
        var replies = await Task.WhenAll(Fetch(one, "/one"), Fetch(two, "/two"));
        Check(replies.All(r => r.StartsWith("{\"saved\"")) && Text(replies[0], "sha256") == ReleaseFixture.Hash(ReleaseFixture.Zip) && Text(replies[1], "sha256") == ReleaseFixture.Hash(ReleaseFixture.Arm) && Text(replies[0], "saved") != Text(replies[1], "saved") && Files(folder).Length == 2,
            "REAL WEBVIEW2: two tasks downloading at once, with the same file name, each get their own file: " + string.Join(" / ", replies));
        Check(one.Downloads is [var a] && two.Downloads is [var b] && a.Sha256 != b.Sha256 && window.BrowserTabCount >= 2, "REAL WEBVIEW2: each task is credited only with the file it saved itself, in its own tab");
        // Another task may not take over a tab in use.
        WorkspaceSession.Current.Value = two;
        var refused = 0;
        for (var i = 0; i < window.BrowserTabCount; i++) try { window.SwitchBrowserTab(i); } catch (InvalidOperationException) { refused++; }
        WorkspaceSession.Current.Value = null;
        Check(refused >= 1, "REAL WEBVIEW2: a task cannot switch to a tab another running task works in");
    }

    private static async Task EndingsAsync(MainWindow window, ReleaseFixture site, string downloads)
    {
        var count = Files(downloads).Length;
        site.Mode = "slow";
        using (var stop = new CancellationTokenSource())
        using (var session = Session(window, stop: stop.Token))
        {
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/one" }, default);
            var running = session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
            await Task.Delay(3000);
            stop.Cancel();
            string end;
            try { end = await running.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { end = "Error: stopped"; }
            await Task.Delay(500);
            Check(end.StartsWith("Error") && session.Downloads.Length == 0 && Files(downloads).Length == count, "REAL WEBVIEW2: stopping a task cancels its download and leaves nothing behind: " + end);
        }
        using (var session = Session(window))
        {
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/one" }, default);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var end = await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["timeout_seconds"] = 3 }, default);
            Check(end.Contains("within 3 seconds") && clock.Elapsed < TimeSpan.FromSeconds(12) && session.Downloads.Length == 0 && Files(downloads).Length == count, "REAL WEBVIEW2: a download that runs past its time limit is cancelled and cleaned up: " + end);
        }
        site.Mode = "ok";

        // The site starts the file after the tool stopped waiting: asking again waits for that file instead of requesting a second one.
        var start = MainWindow.DownloadStart;
        MainWindow.DownloadStart = TimeSpan.FromSeconds(2);
        try
        {
            using var session = Session(window);
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/late" }, default);
            var first = await session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
            MainWindow.DownloadStart = TimeSpan.FromSeconds(20);
            var second = await session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
            Check(first.Contains("no download started") && second.StartsWith("{\"saved\"") && site.Count("/blob/late") == 1 && session.Downloads.Length == 1, "REAL WEBVIEW2: a late download is waited for, not started twice: " + first + " / " + second);
        }
        finally { MainWindow.DownloadStart = start; }

        MainWindow.DownloadStart = TimeSpan.FromSeconds(2);
        try
        {
            using var session = Session(window);
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/late" }, default);
            await session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
            MainWindow.DownloadStart = TimeSpan.FromSeconds(20);
            var wrong = await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["sha256"] = new string('0', 64) }, default);
            Check(wrong.Contains("not the one asked for") && session.Downloads.Length == 0, "REAL WEBVIEW2: a checksum given only on the second try is still checked: " + wrong);
        }
        finally { MainWindow.DownloadStart = start; }

        // Same click text, different file asked for: the first request's late file is stopped, never credited to the second.
        MainWindow.DownloadStart = TimeSpan.FromSeconds(2);
        try
        {
            using var session = Session(window);
            var had = Directory.GetFiles(MainWindow.DownloadFolder, "*", SearchOption.AllDirectories).Length;
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/late" }, default);
            await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["file_name"] = "late.zip" }, default);
            MainWindow.DownloadStart = TimeSpan.FromSeconds(8);
            var other = await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["file_name"] = "other.zip" }, default);
            Check(!other.StartsWith("{") && other.Contains("late.zip") && session.Downloads.Length == 0 && Directory.GetFiles(MainWindow.DownloadFolder, "*", SearchOption.AllDirectories).Length == had,
                "REAL WEBVIEW2: a different request with the same click text does not inherit the earlier request's late file, and nothing is saved: " + other);
        }
        finally { MainWindow.DownloadStart = start; }

        using (var stop = new CancellationTokenSource())
        using (var session = Session(window, stop: stop.Token))
        {
            MainWindow.DownloadStart = TimeSpan.FromSeconds(2);
            var had = Directory.GetFiles(MainWindow.DownloadFolder, "late*").Length;
            try
            {
                await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/late" }, default);
                await session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
                stop.Cancel();
                await Task.Delay(4000);
            }
            finally { MainWindow.DownloadStart = start; }
            Check(Directory.GetFiles(MainWindow.DownloadFolder, "late*").Length == had && session.Downloads.Length == 0, "REAL WEBVIEW2: a file that starts after its task was stopped is not saved");
        }

        using (var session = Session(window))
        {
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/fields" }, default);
            var fields = await session.CallAsync("browser_elements", [], default);
            await session.CallAsync("browser_type", new() { ["field"] = "Customer name", ["text"] = "Ada" }, default);
            var chose = await session.CallAsync("browser_type", new() { ["field"] = "Delivery", ["text"] = "express" }, default);
            var none = await session.CallAsync("browser_type", new() { ["field"] = "Delivery", ["text"] = "drone" }, default);
            var button = await session.CallAsync("browser_type", new() { ["field"] = "Place", ["text"] = "x" }, default);
            var after = await session.CallAsync("browser_elements", [], default);
            Check(fields.Contains("textbox \"Customer name\"") && fields.Contains("select \"Delivery\"") && chose.StartsWith("Chose \"Express\" in") && after.StartsWith("changed") && after.Contains("= \"Ada\"") && after.Contains("= \"exp\""),
                "REAL WEBVIEW2: fields carry their label's name, and a dropdown takes the choice without touching the field before it: " + chose.Split('\n')[0]);
            Check(none.StartsWith("Error: no such choice") && none.Contains("Express night") && button.StartsWith("Error:"), "REAL WEBVIEW2: a choice that is not there, or typing on a button, is an error that says what to do: " + none);
            var dropdown = await session.CallAsync("browser_click", new() { ["text"] = "Delivery" }, default);
            var body = await session.CallAsync("browser_run_js", new() { ["script"] = "const a = 2; return {sum: a + 1};" }, default);
            var plain = await session.CallAsync("browser_run_js", new() { ["script"] = "document.title" }, default);
            var broken = await session.CallAsync("browser_run_js", new() { ["script"] = "document.querySelector('#gone').value = 1" }, default);
            Check(dropdown.StartsWith("Error:") && dropdown.Contains("browser_type"), "REAL WEBVIEW2: clicking a dropdown says how to choose instead of claiming a click: " + dropdown);
            Check(body.Contains("\"sum\":3") && plain == "\"changed\"" && broken.StartsWith("Error: the script failed"), "REAL WEBVIEW2: a script with a return runs, and a script that fails says so instead of null: " + broken);
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/closing" }, default);
            var tabs = window.BrowserTabCount;
            var closing = await session.CallAsync("browser_download", new() { ["click"] = "Save it" }, default);
            for (var i = 0; i < 100 && window.BrowserTabCount > tabs; i++) await Task.Delay(50); // the next page must not open in the window that is closing
            Check(closing.StartsWith("{\"saved\"") && session.Downloads.Length == 1 && window.IsVisible && window.BrowserTabCount > 0, "REAL WEBVIEW2: a window that closes itself right after its file starts still delivers the file, and AgentDeck stays open: " + closing);
        }

        using (var session = Session(window))
        {
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/one" }, default);
            var seen = site.Count("/blob/one");
            var other = await session.CallAsync("browser_download", new() { ["click"] = "Save it", ["file_name"] = "wanted-*.zip", ["timeout_seconds"] = 5 }, default);
            Check(!other.StartsWith("{") && other.Contains("asset.zip") && session.Downloads.Length == 0, "REAL WEBVIEW2: a file with another name than the one asked for is stopped and named: " + other);
        }
    }

    private static async Task WorkflowsAsync(MainWindow window, ReleaseFixture site, string downloads)
    {
        async Task<(string Reply, WorkspaceSession Session)> Release(string page, string release, string platform, string file, string sha = "")
        {
            var session = Session(window);
            return (await session.CallAsync("release_download", new() { ["source"] = site.Site + page, ["release"] = release, ["platform"] = platform, ["file_name"] = file, ["folder"] = "flow", ["sha256"] = sha }, default), session);
        }
        var arm = await Release("/releases", "2.4.1", "Windows ARM64", "toolkit-2.4.1-win-arm64.zip", ReleaseFixture.Hash(ReleaseFixture.Arm));
        Check(arm.Session.Downloads is [var one] && File.ReadAllBytes(one.Path).SequenceEqual(ReleaseFixture.Arm) && Path.GetFileName(Path.GetDirectoryName(one.Path)) == "flow", "REAL WEBVIEW2: the release workflow gets the ARM64 file from the first layout, with no model: " + arm.Reply);
        var linux = await Release("/files", "7.0", "linux", "widget-7.0-linux.zip");
        var windows = await Release("/files", "7.0", "windows", "widget-7.0-*.zip");
        Check(linux.Session.Downloads is [var two] && File.ReadAllBytes(two.Path).SequenceEqual(ReleaseFixture.Arm) && windows.Session.Downloads is [var three] && File.ReadAllBytes(three.Path).SequenceEqual(ReleaseFixture.Zip),
            "REAL WEBVIEW2: the same workflow, unchanged, works on a second layout with other inputs: " + linux.Reply + " / " + windows.Reply);
        var files = Files(downloads).Length;
        var missing = await Release("/files", "8.0", "linux", "widget-8.0-linux.zip");
        Check(missing.Session.Downloads.Length == 0 && !missing.Reply.StartsWith("Saved") && missing.Reply.Contains("browser_elements") && Files(downloads).Length == files, "REAL WEBVIEW2: a release that is not there sends the agent back to look for itself: " + missing.Reply);
        foreach (var s in new[] { arm, linux, windows, missing }) s.Session.Dispose();
    }

    private static async Task PictureAsync(MainWindow window, ReleaseFixture site)
    {
        // A page that is only a picture: words find nothing, so a model that can see gets the real image and clicks in its pixels.
        async Task<(List<string> Asked, bool Image, string Title, string LastTool)> Play(bool vision)
        {
            using var session = Session(window, "Open the page in the browser and click Continue");
            WorkspaceSession.Current.Value = session;
            var model = Scripted with { Capabilities = vision ? ["completion", "tools", "vision"] : ["completion", "tools"] };
            var asked = new List<string>(); var image = false; var lastTool = "";
            await LocalWorkspace.RunAsync(model, "Click Continue", [], _ => { }, CancellationToken.None, (m, messages, tools, ct) =>
            {
                var last = JsonSerializer.SerializeToNode(messages.Last())!;
                (string, JsonObject)? next = asked.Count switch { 0 => ("browser_open", new() { ["url"] = site.Site + "/picture" }), 1 => ("browser_elements", []), 2 => ("browser_screenshot", []), _ => null };
                if (asked.Count == 3)
                {
                    lastTool = messages.Select(x => JsonSerializer.SerializeToNode(x)!).Last(x => x["role"]!.GetValue<string>() == "tool")["content"]!.GetValue<string>();
                    if (last["images"]?.AsArray() is [{ } png] && Convert.FromBase64String(png.GetValue<string>()) is { Length: > 200 } bytes && bytes[1] == 'P')
                    {
                        // Finds the green button in the picture itself, as a seeing model would.
                        image = true;
                        using var stream = new MemoryStream(bytes);
                        var frame = System.Windows.Media.Imaging.BitmapFrame.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                        var pixels = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                        var row = new byte[pixels.PixelWidth * pixels.PixelHeight * 4]; pixels.CopyPixels(row, pixels.PixelWidth * 4, 0);
                        // Clearly green, not exactly #0a0: a display colour profile renders it as about (73,166,31).
                        var green = Enumerable.Range(0, row.Length / 4).Where(i => row[i * 4 + 1] is > 140 and < 200 && row[i * 4 + 1] - row[i * 4] > 60 && row[i * 4 + 1] - row[i * 4 + 2] > 60).Select(i => (X: i % pixels.PixelWidth, Y: i / pixels.PixelWidth)).ToArray();
                        if (green.Length > 0) next = ("browser_click", new() { ["x"] = green.Average(p => p.X), ["y"] = green.Average(p => p.Y) });
                    }
                }
                var message = next is { } call ? new JsonObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["function"] = new JsonObject { ["name"] = call.Item1, ["arguments"] = call.Item2 } }) } : new JsonObject { ["role"] = "assistant", ["content"] = "Finished." };
                asked.Add(next?.Item1 ?? "answer");
                return Task.FromResult((JsonDocument.Parse(message.ToJsonString()).RootElement.Clone(), (int?)1, (int?)1));
            });
            return (asked, image, (await BrowserDriver.Open!()).CoreWebView2.DocumentTitle, lastTool);
        }
        var seeing = await Play(true);
        Check(seeing.Image && seeing.Title == "picture clicked", "REAL WEBVIEW2: a model that can see gets the screenshot itself and clicks a button drawn in it: " + string.Join(", ", seeing.Asked) + " / " + seeing.Title + " / " + seeing.LastTool);
        var blind = await Play(false);
        Check(!blind.Image && blind.LastTool.Contains("cannot see pictures") && blind.Title == "Picture", "REAL WEBVIEW2: a text-only model gets no image and is told what to use instead");
    }

    /// <summary>One real local model on the release page, through the app's own loop. Reports what happened; a model's mistake is a result, not a test failure.</summary>
    public static async Task<LiveBench.Case?> LiveModelAsync(string name, bool assertNothing = true)
    {
        LiveBench.Case? outcome = null;
        var models = await LocalInference.DiscoverAsync(CancellationToken.None);
        var found = models.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? models.FirstOrDefault(m => m.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (found is null) { Console.WriteLine($"SKIP: no local model matches {name}."); return null; }
        var folder = Fresh();
        var downloads = Path.Combine(folder, "downloads");
        using var site = new ReleaseFixture();
        MainWindow.TestDownloads = downloads;
        var started = System.Diagnostics.Stopwatch.StartNew();
        // Per-run cap; AGENTDECK_BENCH_MINUTES shortens it to reproduce timeouts quickly.
        var cap = TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable("AGENTDECK_BENCH_MINUTES"), System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0 ? m : 8);
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                window.SetProjectsForTests(new Project("p", "P", null, ""));
                var log = new List<string>(); var asked = "";
                var redraw = RedrawOnce("browser_elements");
                var ask = $"Download Toolkit 2.4.1 for Windows x64 (not the debug symbols) from the releases page {site.Site}/releases in the browser. The file is {ReleaseFixture.Wanted}.";
                using var session = Session(window, ask, after: async (tool, result) => { log.Add($"{tool} {(asked.Length > 200 ? asked[..200] + "…" : asked)} => {(result.Length > 160 ? result[..160] + "…" : result).ReplaceLineEndings(" | ")}"); await redraw(tool, result); }, calling: args => asked = args);
                WorkspaceSession.Current.Value = session;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var limit = new CancellationTokenSource(cap);
                string end; AgentResult? result = null;
                try { result = await Task.Run(async () => { WorkspaceSession.Current.Value = session; return await LocalWorkspace.RunAsync(found, ask, [], _ => { }, limit.Token); }); end = "answered: " + result.Text[..Math.Min(300, result.Text.Length)].ReplaceLineEndings(" "); }
                catch (Exception ex) { end = $"stopped ({RouteFailure.Classify(ex)}): {ex.Message}"; }
                var right = session.Downloads is [var file] && file.Sha256 == ReleaseFixture.Hash(ReleaseFixture.Zip);
                Console.WriteLine($"LIVE MODEL {found.Name} · {found.Bytes / 1e9:0.0} GB · context {found.ContextTokens}");
                foreach (var line in log) Console.WriteLine("  LIVE " + line);
                Console.WriteLine($"LIVE RESULT: {(right ? "RIGHT FILE, VERIFIED" : session.Downloads.Length > 0 ? "WRONG FILE" : "NO FILE")} · {clock.Elapsed.TotalSeconds:0} s · {session.Calls} tool calls, {session.SuccessfulCalls} ok · tokens in {result?.InputTokens} out {result?.OutputTokens} · file requests {site.Count("/blob/7f3a")} right, {site.Count("/blob/dead") + site.Count("/blob/arm")} wrong");
                Console.WriteLine("LIVE FIRST FAILURE: " + (log.FirstOrDefault(l => l.Contains("=> Error") || l.Contains("=> No file yet")) ?? "none"));
                Console.WriteLine("LIVE END: " + end);
                outcome = new LiveBench.Case("release-download", found.Name, LiveBench.Runtime(found), LiveBench.Quant(found), found.Bytes, found.ContextTokens,
                    right ? "right" : session.Downloads.Length > 0 ? "wrong" : "none", clock.Elapsed.TotalSeconds, session.Calls, session.SuccessfulCalls,
                    result?.InputTokens, result?.OutputTokens, session.Downloads.FirstOrDefault()?.Sha256, site.Count("/blob/7f3a"), site.Count("/blob/dead") + site.Count("/blob/arm"),
                    log.FirstOrDefault(l => l.Contains("=> Error") || l.Contains("=> No file yet")), end);
            }, Quiet with { VerifyToolCalls = true }, show: true, limit: cap + TimeSpan.FromMinutes(1));
        }
        catch (InvalidOperationException ex) when (ex.InnerException is TimeoutException && outcome is null)
        {
            // The run did not stop within a minute of its own cancel: a failed repeat, recorded, not a crash of the whole benchmark.
            Console.WriteLine($"LIVE RESULT: HUNG · {started.Elapsed.TotalSeconds:0} s · did not stop after its cancel");
            outcome = new LiveBench.Case("release-download", found.Name, LiveBench.Runtime(found), LiveBench.Quant(found), found.Bytes, found.ContextTokens,
                "hung", started.Elapsed.TotalSeconds, 0, 0, null, null, null, site.Count("/blob/7f3a"), site.Count("/blob/dead") + site.Count("/blob/arm"), null, "hung: did not stop after cancel");
        }
        finally { MainWindow.TestDownloads = null; }
        return outcome;
    }
}
