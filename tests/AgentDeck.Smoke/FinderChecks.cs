using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using AgentDeck;

/// <summary>
/// --finder: presses that come from a guess, and the finder's short-lived server. The server here is this program posing as one (--fake-finder), so nothing
/// needs the graphics card; the window is a disposable fixture and every press in it is declined, so no input is sent.
/// </summary>
internal static class FinderChecks
{
    private static int passed;
    private static void Check(bool ok, string sentence)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + sentence);
        passed++;
        Console.WriteLine("PASS " + sentence);
    }

    private static WorkspaceSession Session(string chat = "", CancellationToken stop = default) =>
        new() { ProjectId = chat, Needs = TaskNeeds.Analyze("use the app on this PC", null, false) with { Desktop = true }, Stop = stop, Invoke = (_, _, _) => Task.FromResult("ok") };

    public static async Task<int> RunAsync(string[] args)
    {
        if (Array.IndexOf(args, "--fake-finder") is var at and >= 0) { await PoseAsync(int.Parse(args[at + 1]), args[at + 2]); return 0; }
        Guesses();
        Answers();
        await Presses();
        await Server();
        Console.WriteLine($"Finder checks finished: {passed} passed.");
        return 0;
    }

    /// <summary>--finder-live picture.png "the gear icon": one real look with the finder installed on this PC, and whether the graphics memory comes back.</summary>
    public static async Task LiveAsync(string picture, string what)
    {

        using var image = new System.Drawing.Bitmap(picture);
        var before = OllamaClient.FreeVram();
        var lowest = before;
        using var done = new CancellationTokenSource();
        var watch = Task.Run(async () => { while (!done.IsCancellationRequested) { lowest = Math.Min(lowest, OllamaClient.FreeVram()); await Task.Delay(100); } });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var reply = await ScreenFinder.FindAsync(picture, what, image.Width, image.Height, default);
        var took = clock.Elapsed.TotalSeconds;
        clock.Restart();
        while (OllamaClient.FreeVram() < before - 0.3 && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(100);
        done.Cancel(); await watch;
        Console.WriteLine($"MEASURED {reply.Status} {string.Join(" ", reply.Points)} in {took:0.0} s with start and stop; free graphics memory {before:0.00} GB before, {lowest:0.00} at the lowest, {OllamaClient.FreeVram():0.00} after ({clock.Elapsed.TotalSeconds:0.0} s later); servers left: {System.Diagnostics.Process.GetProcessesByName("llama-server").Count(p => { try { return p.MainModule?.FileName.Contains("locate-anything") == true; } catch (Exception) { return false; } })}");
    }

    private static void Guesses()
    {
        var window = new DesktopControl.Target(77, 5, DateTime.UnixEpoch, new Int32Rect(100, 100, 800, 600), 96);
        var frame = new DesktopControl.Frame(100, 100, 0.5, 77, 400, 300, 1, window);
        using var s = Session("chat-guess");
        Check(DesktopGuesses.Check(s, window, "click", (300, 300), null) is null, "without a look, a press at an unnamed place is not a guess");
        DesktopGuesses.Add(s, "gear icon at the top right", frame, []);
        Check(DesktopGuesses.Of(s).Length == 0, "a look that found nothing records nothing");
        DesktopGuesses.Add(s, "gear icon at the top right", frame, [(100, 100)]); // screen 300,300
        var first = DesktopGuesses.Check(s, window, "click", (300, 300), null);
        Check(first is { Phrase: "gear icon at the top right", X: 300, Y: 300, Action: "click" }, "the guess is kept in screen coordinates and an unnamed press on it needs the person");
        DesktopGuesses.Add(s, "printer", frame, []);
        Check(DesktopGuesses.Check(s, window, "click", (300, 300), null)?.Phrase == first!.Phrase, "a later failed look does not remove the protection");
        Check(DesktopGuesses.Check(s, window, "click", (320, 285), null) is not null && DesktopGuesses.Check(s, window, "click", (320, 285), "Delete history") is not null, "slightly different coordinates are the same guess");
        Check(DesktopGuesses.Check(s, window, "right_click", (300, 300), null) is not null && DesktopGuesses.Check(s, window, "double_click", (300, 300), "Bold") is not null, "right-click and double-click are covered");
        Check(DesktopGuesses.Check(s, window, "click", (300, 300), "Close tab") is not null, "a control with an unrelated name does not confirm a guess");
        Check(DesktopGuesses.Check(s, window, "click", (300, 300), "Settings") is null, "a control whose name means the same thing does");
        Check(DesktopGuesses.Check(s, window, "click", (700, 600), null) is { Why: var far } && far.Contains("no name"), "another unnamed place in that window is uncertain, so it asks");
        Check(DesktopGuesses.Check(s, window, "click", (700, 600), "Bold") is null, "another place with a real name is not a guess");
        var moved = window with { Bounds = new Int32Rect(500, 250, 800, 600) };
        Check(DesktopGuesses.Check(s, moved, "click", (700, 450), "Bold") is not null, "a guess moves along with its window");
        var other = new DesktopControl.Target(88, 9, DateTime.UnixEpoch, new Int32Rect(1500, 0, 300, 300), 96);
        Check(DesktopGuesses.Check(s, other, "click", (1600, 100), null) is null, "another app far from the guess is not affected");
        Check(DesktopGuesses.Check(s, window with { Handle = 78 }, "click", (900, 100), null) is not null, "another window of the same program counts as the same surface");
        using (var next = Session("chat-guess")) Check(DesktopGuesses.Check(next, window, "click", (300, 300), null) is not null, "the next message in the same chat still knows it was a guess");
        using (var stranger = Session("chat-other")) Check(DesktopGuesses.Of(stranger).Length == 0, "another chat does not");
        DesktopGuesses.Add(s, "send button", frame, [(300, 200)]);
        Check(DesktopGuesses.Check(s, window, "click", (700, 500), "Send") is not null, "a risky thing asks even when the name matches");

        foreach (var (phrase, name, same) in new[] { ("the printer icon", "Print", true), ("search box", "Search", true), ("gear", "Preferences", true), ("three-line menu button", "Menu", false), ("menu button", "Menu", true),
            ("close tab settings", "Settings", false), ("the blue circle", "OK", false), ("save as", "Save as", true), ("play", "Display settings", false), ("settings", "Settings for all users of this shared computer", false), ("", "OK", false) })
            Check(DesktopGuesses.Matches(phrase, name) == same, $"\"{phrase}\" and \"{name}\" {(same ? "are the same thing" : "are not taken for the same thing")}");
    }

    private static void Answers()
    {
        var all = new[] { Approvals.Ask, Approvals.AutoReview, Approvals.JevReview };
        Check(all.All(m => Approvals.Before(m, true, false, saved: true, personOnly: true) == Approvals.First.Person), "a saved rule and a reviewer model cannot answer for a guess in any approval mode");
        Check(Approvals.Before(Approvals.Ask, true, false, saved: true) == Approvals.First.Allow && Approvals.Before(Approvals.Ask, true, false, saved: true, once: true) == Approvals.First.Person
            && Approvals.Before(Approvals.AutoReview, true, false, false) == Approvals.First.Review && Approvals.Before(Approvals.JevReview, true, false, false, once: true) == Approvals.First.Review, "other actions are answered as before");
        Check(Approvals.Before(Approvals.ReadOnly, false, true, true, personOnly: true) == Approvals.First.Deny && Approvals.Before(Approvals.RunEverything, true, false, false, personOnly: true) == Approvals.First.Allow
            && Approvals.Before(Approvals.Ask, true, switchedOff: true, false, personOnly: true) == Approvals.First.Allow, "read only still refuses, and the person's own no-approval switches still count");
        var press = new GuessedPress("gear", "right_click", 12, 34, null, "why");
        Check(press.Title("Paint") == "Right-click what looks like \"gear\" in Paint?" && press.Detail("Paint") is var d && d.Contains("App: Paint") && d.Contains("gear") && d.Contains("right click at (12, 34)"), "the card names the app, the target, the action and the place");
    }

    private static async Task Presses()
    {
        var title = "AgentDeck finder fixture " + Guid.NewGuid().ToString("N")[..6];
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--scope", "--scope-window", title, "200", "160", "1" }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        var shots = Path.Combine(Path.GetTempPath(), "agentdeck-finder-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            long window = 0;
            for (var i = 0; i < 150 && window == 0; i++, await Task.Delay(100)) window = DesktopControl.Windows().FirstOrDefault(w => w.Title == title && w.Pid == child.Id)?.Handle ?? 0;
            Check(window != 0, "the fixture window opened");
            DesktopLease.Release();
            using var s = Session("chat-press");
            void Look(long of = 0) => s.Frame = DesktopControl.Capture(shots, of).Frame;
            Look(window);
            var origin = s.Frame!.Target!.Bounds;
            var (px, py) = (origin.X + origin.Width - 24, origin.Y + origin.Height - 24); // an empty corner of the window
            DesktopGuesses.Add(s, "gear icon", s.Frame, [DesktopControl.ToShot(s.Frame, px, py)]);
            var cards = new List<GuessedPress>();
            Task<string> Act(string action, int x, int y, Func<string, GuessedPress, Task<string?>>? guess, bool askRisky = true, (int X, int Y)? end = null)
            {
                var (sx, sy) = DesktopControl.ToShot(s.Frame!, x, y);
                var a = new JsonObject { ["action"] = action, ["x"] = sx, ["y"] = sy };
                if (end is { } e) (a["x2"], a["y2"]) = DesktopControl.ToShot(s.Frame!, e.X, e.Y);
                return DesktopControl.ActAsync(s, a, _ => Task.FromResult<string?>(null), (_, what) => Task.FromResult<string?>("Error: plain card " + what), askRisky, guess);
            }
            Task<string?> Decline(string app, GuessedPress press) { cards.Add(press); return Task.FromResult<string?>("Error: the user declined."); }
            async Task Asks(string how, string action, (int X, int Y)? end = null, (int X, int Y)? from = null)
            {
                var before = cards.Count;
                var said = await Act(action, from?.X ?? px, from?.Y ?? py, Decline, end: end);
                if (said.Contains("covers that point")) { Console.WriteLine($"SKIP {how}: another window is over the fixture"); return; }
                Check(said == "Error: the user declined." && cards.Count == before + 1, $"{how}: the person is asked and nothing is sent ({said})");
            }
            await Asks("find, then click", "click");
            if (cards.Count > 0) Check(cards[^1].Preview is { PixelWidth: 320, PixelHeight: 180 }, "the card carries a small picture of the place");
            Look(window); await Asks("find, new screenshot, click", "click");
            var (_, refs) = DesktopControl.ElementList(window, s.Frame!); s.Frame = s.Frame! with { Elements = refs }; await Asks("find, new list of controls, click", "click");
            var marked = await DesktopSight.MarkedAsync(s, window, shots); s.Frame = marked.Item3; await Asks("find, marked screenshot, click", "click");
            Look(); await Asks("find, picture of the whole screen, click", "click");
            await Asks("find, right-click", "right_click");
            await Asks("find, double-click", "double_click");
            await Asks("find, drag that ends on the guess", "drag", end: (px, py), from: (px - 200, py));
            await Asks("find, drag that starts on the guess", "drag", end: (px - 200, py));
            var none = await Act("click", px, py, null);
            Check(none.StartsWith("Error: this place is a guess") || none.Contains("covers that point"), "a task that cannot ask the person is refused, and the plain card is not used instead: " + none);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            DesktopLease.Release();
            if (Directory.Exists(shots)) Directory.Delete(shots, true);
        }
    }

    private static LocateAnythingFinder Finder(Func<int, string> mode, Action? cleaning = null, List<int>? ports = null) => new()
    {
        Cleaning = cleaning,
        Launch = (port, _) =>
        {
            ports?.Add(port);
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "--finder", "--fake-finder", port.ToString(), mode(ports?.Count ?? 1) }) start.ArgumentList.Add(arg);
            return start;
        },
    };

    private static bool Gone(int? pid) { try { using var p = Process.GetProcessById(pid ?? -1); return p.HasExited; } catch (ArgumentException) { return true; } }

    private static async Task Server()
    {
        var png = Path.Combine(Path.GetTempPath(), "agentdeck-finder-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        await File.WriteAllBytesAsync(png, [1, 2, 3]);
        var real = ScreenFinder.Provider;
        try
        {
            var throws = Finder(_ => "ok", () => throw new InvalidOperationException("cleanup"));
            var pids = new List<int?>();
            for (var i = 0; i < 3; i++)
            {
                var ask = throws.AskAsync(png, "gear", default);
                while (!ask.IsCompleted && throws.RunningPid is null) await Task.Delay(20);
                pids.Add(throws.RunningPid);
                Check(throws.Parse(await ask, 1000, 1000) is [(250, 500)], $"look {i + 1} answers although cleaning up after the last one threw");
            }
            Check(pids.All(Gone) && throws.RunningPid is null, "each look's server is gone when the look returns");

            var ports = new List<int>();
            var collides = Finder(n => n < 3 ? "exit" : "ok", ports: ports);
            Check(collides.Parse(await collides.AskAsync(png, "gear", default), 1000, 1000).Length == 1 && ports.Count == 3 && ports.Distinct().Count() > 1, "a server that exits at once is started again on another port");

            var strangers = new List<TcpListener>();
            var impostor = new LocateAnythingFinder
            {
                Launch = (port, key) =>
                {
                    var stranger = new TcpListener(IPAddress.Loopback, port); stranger.Start(); strangers.Add(stranger);
                    _ = ServeAsync(stranger, "ok");
                    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                    foreach (var arg in new[] { "--finder", "--fake-finder", port.ToString(), "silent" }) start.ArgumentList.Add(arg);
                    return start;
                },
            };
            var refused = await Failure(() => impostor.AskAsync(png, "gear", default));
            foreach (var stranger in strangers) stranger.Stop();
            Check(refused is InvalidOperationException && refused.Message.Contains("another program") && pictures == 0, "a stranger on the port gets no picture");

            foreach (var mode in new[] { "slow", "hang" })
            {
                var waits = Finder(_ => mode);
                using var stop = new CancellationTokenSource();
                var ask = waits.AskAsync(png, "gear", stop.Token);
                while (waits.RunningPid is null) await Task.Delay(20);
                var pid = waits.RunningPid;
                await Task.Delay(700);
                stop.Cancel();
                Check(await Failure(() => ask) is OperationCanceledException && Gone(pid), $"Stop during {(mode == "slow" ? "startup" : "the answer")} ends the look and its server");
                Check(await Failure(() => waits.AskAsync(Path.Combine(Path.GetTempPath(), "no such picture.png"), "gear", default)) is IOException && waits.RunningPid is null, "a missing picture fails before anything is started");
            }

            var closing = Finder(_ => "slow");
            var late = closing.AskAsync(png, "gear", default);
            while (closing.RunningPid is null) await Task.Delay(20);
            var last = closing.RunningPid;
            closing.Shutdown();
            Check(await Failure(() => late) is OperationCanceledException && Gone(last), "closing AgentDeck during startup ends the server");
            Check(await Failure(() => closing.AskAsync(png, "gear", default)) is OperationCanceledException && closing.RunningPid is null, "and none is started after that");

            // Emergency stop: the look is known to the desktop before any action or lease.
            using (var s = Session("chat-stop"))
            {
                DesktopLease.Release();
                ScreenFinder.Provider = new Posing(Finder(_ => "slow"));
                using var here = new DesktopControl.Presence(s);
                var look = ScreenFinder.FindAsync(png, "gear", 100, 100, here.Stop);
                await Task.Delay(400);
                Check(DesktopControl.StopAll().Contains(s) && await look is { Status: FinderStatus.Stopped, Points.Length: 0 } && here.Over && DesktopControl.Halted(s), "the stop key reaches a look that is still starting, and its result is not used");
            }
            ScreenFinder.Provider = new Posing(Finder(_ => "none"));
            Check(await ScreenFinder.FindAsync(png, "gear", 100, 100, default) is { Status: FinderStatus.NotFound, Points.Length: 0, Text: var no } && no.Contains("not found"), "not found is its own answer");
            ScreenFinder.Provider = new Posing(Finder(_ => "broken"));
            Check(await ScreenFinder.FindAsync(png, "gear", 100, 100, default) is { Status: FinderStatus.Failed, Points.Length: 0 }, "a server error is a failure, not a place");

            var folder = Directory.CreateTempSubdirectory("agentdeck-finder-").FullName;
            try
            {
                var files = new LocateAnythingFinder(folder);
                Check(!files.Installed && files.Problem is not null, "no files: not offered");
                foreach (var f in new[] { "llama-server.exe", "model.gguf" }) File.WriteAllText(Path.Combine(folder, f), "x");
                File.WriteAllText(Path.Combine(folder, "mmproj.gguf"), "clip.projector_type locateanything");
                Check(files.Installed && files.Problem!.Contains("mtmd.dll"), "a missing mtmd.dll is named");
                File.WriteAllText(Path.Combine(folder, "mtmd.dll"), "stock");
                Check(files.Problem!.Contains("does not support LocateAnything"), "a stock mtmd.dll is refused before anything is loaded");
                ScreenFinder.Provider = files;
                Check(await ScreenFinder.FindAsync(png, "gear", 100, 100, default) is { Status: FinderStatus.Unavailable, Points.Length: 0 }, "the list of controls still arrives, with the reason");
                File.WriteAllText(Path.Combine(folder, "mtmd.dll"), "PROJECTOR locateanything");
                Check(files.Problem is null, "the rebuilt one is accepted, also after it was replaced while AgentDeck runs");
            }
            finally { Directory.Delete(folder, true); }
        }
        finally { ScreenFinder.Provider = real; File.Delete(png); }
    }

    private static async Task<Exception?> Failure(Func<Task> work) { try { await work(); return null; } catch (Exception ex) { return ex; } }

    // The stand-in server behind the same front as the real one, without its file check.
    private sealed class Posing(LocateAnythingFinder inner) : IScreenFinder
    {
        public string Name => "stand-in";
        public bool Installed => true;
        public string? Problem => null;
        public Task<string> AskAsync(string png, string what, CancellationToken ct) => inner.AskAsync(png, what, ct);
        public (int X, int Y)[] Parse(string reply, int width, int height) => inner.Parse(reply, width, height);
        public void Shutdown() => inner.Shutdown();
    }

    private static int pictures; // completions a listener in this process was sent

    private static async Task PoseAsync(int port, string mode)
    {
        if (mode == "exit") Environment.Exit(3);
        if (mode is "slow" or "silent") { await Task.Delay(TimeSpan.FromMinutes(2)); return; }
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        await ServeAsync(listener, mode);
    }

    private static async Task ServeAsync(TcpListener listener, string mode)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    while (true)
                    {
                        var head = new StringBuilder();
                        var one = new byte[1];
                        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) { if (await stream.ReadAsync(one) == 0) return; head.Append((char)one[0]); }
                        var text = head.ToString();
                        var body = System.Text.RegularExpressions.Regex.Match(text, @"Content-Length: (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
                        await stream.ReadExactlyAsync(new byte[body]);
                        var health = text.StartsWith("GET /health", StringComparison.Ordinal);
                        if (!health)
                        {
                            Interlocked.Increment(ref pictures);
                            if (mode == "hang") await Task.Delay(TimeSpan.FromMinutes(2));
                        }
                        var said = health ? "{}" : mode == "none" ? """{"choices":[{"message":{"content":"<box>None</box>"}}]}""" : """{"choices":[{"message":{"content":"<box><250><500></box>"}}]}""";
                        var status = !health && mode == "broken" ? "500 Broken" : "200 OK";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {said.Length}\r\nConnection: close\r\n\r\n{said}"));
                        return;
                    }
                }
            });
        }
    }
}
