using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentDeck;

/// <summary>
/// --browser-find: the finder as a backup in the Browser tab, in a real page through the app's own tool calls and approval cards. The finder is a stand-in that
/// points where the check says. --browser-find-live asks the finder installed on this PC for the same things, and reports what it said.
/// </summary>
internal static class BrowserFindChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message); }

    private sealed class Pointer : IScreenFinder
    {
        public string Name => "stand-in";
        public bool Installed { get; set; } = true;
        public string? Problem => null;
        public int Looks;
        public (double X, double Y)? At; // in page pixels
        public double Scale = 1;
        public Func<Task>? During;
        public string? File;
        public byte[] Picture = [];
        public async Task<string> AskAsync(string png, string what, CancellationToken ct)
        {
            Looks++; File = png;
            var bytes = await System.IO.File.ReadAllBytesAsync(png, ct);
            Picture = bytes;
            if (bytes.Length < 500 || bytes[1] != 'P') throw new InvalidOperationException("not a picture");
            if (During is not null) await During();
            return "";
        }
        public (int X, int Y)[] Parse(string reply, int width, int height) => At is { } p ? [((int)(p.X * Scale), (int)(p.Y * Scale))] : [];
        public void Shutdown() { }
    }

    public static void Run(bool live)
    {
        TestWindow.IdlePc();
        var real = ScreenFinder.Provider;
        if (live && !real.Installed) { Console.WriteLine("SKIP: no finder is installed on this PC."); return; }
        var folder = Directory.CreateTempSubdirectory("agentdeck-find-").FullName;
        using var site = new ReleaseFixture();
        try
        {
            TestWindow.Run(folder, (window, _) => live ? LiveAsync(window, site) : ChecksAsync(window, site, folder),
                new Settings(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false, VerifyToolCalls: false), show: true, limit: TimeSpan.FromMinutes(2));
        }
        finally { ScreenFinder.Provider = real; try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } } // WebView2 may still hold its folder
    }

    private static WorkspaceSession Open(MainWindow window, CancellationTokenSource stop)
    {
        window.SetProjectsForTests(new Project("find", "Find", null, ""));
        const string ask = "Open the page in the browser and press the settings button";
        WorkspaceSession session = null!;
        session = new() { ProjectId = "find", Goal = ask, Permission = "Full", Stop = stop.Token, Needs = TaskNeeds.Analyze(ask, null, false), Invoke = (name, args, ct) => window.ToolForTests(name, args, session, ct) };
        var type = typeof(MainWindow).GetNestedType("LiveChat", BindingFlags.NonPublic)!;
        var chat = Activator.CreateInstance(type, stop, new List<Entry>(), false)!;
        type.GetProperty("Session")!.SetValue(chat, session);
        window.Field<IDictionary>("live")["find"] = chat; // so approvals are cards in the chat, as in a real run
        WorkspaceSession.Current.Value = session;
        return session;
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => All<T>(c).Prepend(c as T)).Where(c => c is not null)!;

    /// <summary>Makes the call and answers the card it brings up, if any. Asked says whether there was one; Text is the whole card.</summary>
    private static async Task<(string Reply, bool Asked, string Text, bool Picture)> Press(MainWindow window, WorkspaceSession session, string tool, JsonObject args, bool allow, Func<Task>? first = null)
    {
        var view = (StackPanel)window.FindName("Conversation");
        Button[] Buttons() => view.Children.OfType<Border>().SelectMany(All<Button>).ToArray();
        var reply = session.CallAsync(tool, args, default);
        for (var i = 0; i < 400 && !reply.IsCompleted && !Buttons().Any(b => b.Content is "Allow"); i++) await Task.Delay(50);
        if (reply.IsCompleted) return (await reply, false, "", false);
        var card = view.Children.OfType<Border>().Last(b => All<Button>(b).Any(x => x.Content is "Allow"));
        var text = string.Join("\n", All<TextBlock>(card).Select(t => t.Text).Concat(All<TextBox>(card).Select(t => t.Text)));
        if (All<Button>(card).Any(b => b.Content is "Always allow")) text += "\nALWAYS";
        var picture = All<Image>(card).Any(i => i.Source is { Width: 320, Height: 180 });
        if (first is not null) await first();
        if (Environment.GetEnvironmentVariable("AGENTDECK_AUDIT_IMAGES") is { Length: > 0 } output)
        {
            await Task.Delay(700); // the card fades in
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)card.ActualWidth + 1, (int)card.ActualHeight + 1, 96, 96, PixelFormats.Pbgra32);
            var paint = new DrawingVisual();
            using (var dc = paint.RenderOpen()) dc.DrawRectangle(card.Background, null, new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            shot.Render(paint);
            using (var dc = paint.RenderOpen()) dc.DrawRectangle(new VisualBrush(card), null, new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            shot.Render(paint);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
            using var file = File.Create(Path.Combine(output, "browser-guess-card.png"));
            encoder.Save(file);
        }
        All<Button>(card).First(b => b.Content is string s && s == (allow ? "Allow" : "Deny")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        return (await reply, true, text, picture);
    }

    private static async Task ChecksAsync(MainWindow window, ReleaseFixture site, string folder)
    {
        var finder = new Pointer();
        ScreenFinder.Provider = finder;
        using var stop = new CancellationTokenSource();
        using var session = Open(window, stop);
        Task<string> Call(string tool, JsonObject args) => session.CallAsync(tool, args, default);
        Task<string> Find(string what) => Call("browser_elements", new() { ["find"] = what });
        var core = (await BrowserDriver.Open!()).CoreWebView2;
        async Task<string> Js(string script) => System.Text.Json.JsonDocument.Parse(await core.ExecuteScriptAsync(script)).RootElement.ToString();
        async Task Load() { await Call("browser_open", new() { ["url"] = site.Site + "/icons" }); for (var i = 0; i < 60 && core.DocumentTitle != "Icons"; i++) await Task.Delay(50); }
        await Load();
        finder.Scale = double.Parse(await Js("devicePixelRatio"), System.Globalization.CultureInfo.InvariantCulture);
        JsonObject Spot(double x, double y) => new() { ["x"] = x * finder.Scale, ["y"] = y * finder.Scale };

        var tools = DeckTools.Definitions(["browser_elements", "browser_click"]);
        Check(tools[0]!["inputSchema"]!["properties"]!["find"] is not null && System.Text.Json.JsonSerializer.Serialize(BrowserDriver.Tools).Contains("\"find\""), "with a finder on the PC both browser tool sets offer find");
        finder.Installed = false;
        Check(DeckTools.Definitions(["browser_elements"])[0]!["inputSchema"]!["properties"]!["find"] is null && !System.Text.Json.JsonSerializer.Serialize(BrowserDriver.Tools).Contains("\"find\"") && !(await Find("gear icon")).Contains("Looked") && finder.Looks == 0, "without one neither does, and nothing is looked for");
        finder.Installed = true;

        var click = await Press(window, session, "browser_click", Spot(64, 44), allow: false);
        Check(!click.Asked && core.DocumentTitle == "gear", "a click by x and y in a page that was never looked at asks nothing, as before");

        finder.At = (264, 44);
        var named = await Find("the printer icon");
        Check(finder.Looks == 0 && Regex.IsMatch(named, @"\[\d+\] button ""Print"""), "a control the page itself names is given by ref and the picture is not looked at");
        var again = await Find("the printer icon");
        Check(finder.Looks == 1 && again.StartsWith("Looked for") && again.Contains("named \"Print\""), "asking for the same thing again does look");
        click = await Press(window, session, "browser_click", Spot(264, 44), allow: false);
        Check(!click.Asked && core.DocumentTitle == "print", "a guess the page's own name confirms is pressed without a question");

        finder.At = null;
        Check((await Find("a blue whale")).Contains("not found") && !File.Exists(finder.File), "a look that finds nothing says so, and the picture is gone afterwards");

        finder.At = (64, 44);
        var gear = await Find("the gear icon at the top left");
        var place = Regex.Match(gear, @"\((\d+), (\d+)\)");
        var number = Regex.Match(gear, @"the page has \[(\d+)\] a control with no name");
        Check(place.Success && number.Success && gear.Contains("browser_click") && gear.Contains("\"Print\"") && !File.Exists(finder.File) && !Directory.EnumerateFiles(Path.Combine(folder, "browser-shots"), "find-*").Any(),
            "an icon with no name is found in the picture, with its place, its ref and the page's list: " + gear.Split('\n')[0]);
        async Task Asks(string how, JsonObject args, string tool = "browser_click")
        {
            var count = await Js("document.body.dataset.count");
            var said = await Press(window, session, tool, args, allow: false);
            Check(said.Asked && said.Reply.Contains("declined") && await Js("document.body.dataset.count") == count, $"{how}: the person is asked, and nothing is pressed after a no ({said.Reply})");
            Check(said.Text.Contains("gear icon") && said.Text.Contains("127.0.0.1") && said.Text.Contains("The page says this is: nothing with a name") && said.Picture && !said.Text.Contains("ALWAYS"), $"{how}: the card shows what, where and a picture, and offers no \"always\"");
        }
        await Asks("a press on the guess", Spot(64, 44));
        await Asks("a press a little beside it", Spot(75, 55));
        await Asks("a press by the ref it came with", new() { ["ref"] = int.Parse(number.Groups[1].Value) });
        await Asks("a download by that ref", new() { ["ref"] = int.Parse(number.Groups[1].Value) }, "browser_download");
        await Asks("a press on another nameless place", Spot(300, 230));
        await Js("scrollTo(0,30),0");
        await Asks("a press after scrolling", Spot(64, 14));
        await Js("scrollTo(0,0),0");
        click = await Press(window, session, "browser_click", new() { ["text"] = "Print" }, allow: false);
        Check(!click.Asked && core.DocumentTitle == "print", "a named button elsewhere is pressed as before");
        click = await Press(window, session, "browser_click", Spot(64, 44), allow: true);
        Check(click.Asked && core.DocumentTitle == "gear" && click.Reply.StartsWith("Clicked"), "after a yes the real button gets the click");
        click = await Press(window, session, "browser_click", Spot(64, 44), allow: false);
        Check(click.Asked, "a yes counts for one press only");
        var pressed = await Js("document.body.dataset.count");
        click = await Press(window, session, "browser_click", Spot(64, 44), allow: true, first: () => Js("document.getElementById('gear').remove(),0"));
        Check(click.Reply.Contains("the page changed") && await Js("document.body.dataset.count") == pressed, "a page that changed while the card waited gets no click");

        await Load();
        finder.At = (264, 44);
        await Find("the delete button"); // points at Print
        click = await Press(window, session, "browser_click", Spot(264, 44), allow: false);
        Check(click.Asked && click.Text.Contains("can send, buy, delete"), "a risky thing asks also on a control with a name");
        finder.At = (300, 250);
        var drawn = await Find("the red triangle");
        click = await Press(window, session, "browser_click", Spot(300, 250), allow: true);
        Check(drawn.StartsWith("Looked for") && click.Asked && core.DocumentTitle == "triangle", "a button drawn in a picture is found and, after a yes, pressed");
        finder.During = () => Js("scrollTo(0,400),0");
        Check((await Find("the red triangle")).Contains("moved or changed"), "a page that moved during the look gives no place");
        finder.During = null;
        await Js("scrollTo(0,0),0");
        window.Invoke("AddBrowserTab", false, false, null, true); // the person looks at another tab, so the task's page is not in view
        var behind = await Find("the red triangle");
        using (var seen = new System.Drawing.Bitmap(new MemoryStream(finder.Picture)))
        {
            var colour = seen.GetPixel((int)(300 * finder.Scale), (int)(250 * finder.Scale));
            Check(behind.StartsWith("Looked for") && colour.R > 150 && colour.G < 110 && colour.B < 110, "a task's page behind another tab is still seen as it is, not as an empty picture: " + colour);
        }
        stop.Cancel();
        window.Field<IDictionary>("live").Remove("find");
    }

    /// <summary>The real finder on the same page: where it points and how long a look takes. What it says is a measurement, not a pass or a failure.</summary>
    private static async Task LiveAsync(MainWindow window, ReleaseFixture site)
    {
        using var stop = new CancellationTokenSource();
        using var session = Open(window, stop);
        var core = (await BrowserDriver.Open!()).CoreWebView2;
        foreach (var (what, id) in new[] { ("the gear icon", "gear"), ("the trash can icon", "bin"), ("the red triangle", "triangle"), ("the blue whale", "") })
        {
            await session.CallAsync("browser_open", new() { ["url"] = site.Site + "/icons" }, default);
            for (var i = 0; i < 60 && core.DocumentTitle != "Icons"; i++) await Task.Delay(50);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var said = await session.CallAsync("browser_elements", new() { ["find"] = what }, default);
            var took = clock.Elapsed.TotalSeconds;
            var spot = Regex.Match(said, @"\((\d+), (\d+)\)");
            var pressed = "nothing pressed";
            if (spot.Success)
            {
                var click = await Press(window, session, "browser_click", new() { ["x"] = double.Parse(spot.Groups[1].Value), ["y"] = double.Parse(spot.Groups[2].Value) }, allow: true);
                pressed = $"asked first: {click.Asked}, pressed: {core.DocumentTitle}";
            }
            Console.WriteLine($"MEASURED \"{what}\" (wanted {(id.Length == 0 ? "not there" : id)}) in {took:0.0} s: {said.Split('\n')[0]} -> {pressed}");
        }
        stop.Cancel();
        window.Field<IDictionary>("live").Remove("find");
    }
}
