using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using AgentDeck;

/// <summary>
/// --desktopexecutor: the one desktop executor. Rules first; then real, disposable fixture windows (the --scope child window), only while the
/// person has been away from the PC for a minute and this run holds the foreground lock. Input is only ever meant for those fixtures.
/// </summary>
internal static class DesktopExecutorChecks
{
    private static void Check(bool ok, string sentence)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + sentence);
        Console.WriteLine("PASS " + sentence);
    }

    private static WorkspaceSession Session(CancellationToken stop = default) =>
        new() { Needs = TaskNeeds.Analyze("use the app on this PC", null, false) with { Desktop = true }, Stop = stop, Invoke = (_, _, _) => Task.FromResult("ok") };

    private static JsonObject Args(string action, params (string Key, JsonNode Value)[] more)
    {
        var o = new JsonObject { ["action"] = action };
        foreach (var (key, value) in more) o[key] = value;
        return o;
    }

    public static void Run(string[] args, [CallerFilePath] string here = "")
    {
        if (Array.IndexOf(args, "--list-window") is var w and >= 0) { ListWindow(args[w + 1]); return; }
        if (Array.IndexOf(args, "--draw-window") is var d and >= 0) { DrawWindow(args[d + 1]); return; }
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
        Rules(root);
        Real(root).GetAwaiter().GetResult();
        Console.WriteLine("Desktop executor checks finished.");
    }

    private static void Rules(string root)
    {
        Check(new[] { "cmd", "powershell.exe", "pwsh", "WindowsTerminal", "conhost", "regedit", "taskmgr", "consent.exe", "CredentialUIBroker", "AgentDeck", "claude" }.All(DesktopControl.Denied)
            && DesktopControl.Denied(null) && !new[] { "explorer", "code", "cursor", "devenv", "python", "pythonw", "node", "notepad", "AgentDeck.Smoke" }.Any(DesktopControl.Denied),
            "terminals, consent prompts, system tools and AgentDeck are never acted on, matched by process name");
        Check(new[] { "explorer", "code.exe", "cursor", "devenv", "python", "pythonw", "node", "warp" }.All(DesktopRisk.MustAsk) && !DesktopRisk.MustAsk("notepad") && !DesktopRisk.MustAsk("chrome"),
            "explorer, editors, interpreters and other terminals are always-ask apps");

        var asked = 0;
        Func<string, string, Task<(bool Allow, string Note)>> Judge(double? safe) => (_, _) => { asked++; return Task.FromResult(Jev.ApprovalVerdict(safe)); };
        string? Judged(string? risk, double? safe, string action = "click", bool password = false) =>
            DesktopControl.JudgedRisk(risk, action, "notepad", "Proceed", "Button", password, Judge(safe)).GetAwaiter().GetResult();
        Check(Judged("Click \"Delete\"", 1) == "Click \"Delete\"" && Judged("Click \"Delete\"", null) == "Click \"Delete\"" && asked == 0,
            "the judge is not asked about a click the rules already flag, so it cannot remove that card");
        Check(Judged(null, 0.99) is null && Judged(null, 0.5)?.Contains("\"Proceed\"") == true && Judged(null, null) is not null && asked == 3,
            "the judge adds a card when it is unsure or silent, and none when it is sure the click is safe");
        Check(Judged(null, 0, action: "scroll") is null && Judged(null, 0, password: true) is null && asked == 3
            && DesktopControl.JudgedRisk(null, "click", "notepad", "Proceed", "Button", false, null).GetAwaiter().GetResult() is null,
            "no judge, no change; only clicks are judged, never a password box");
        Check(Jev.ChecksPresses(true, ready: true, localOnly: false) && !Jev.ChecksPresses(false, true, false) && !Jev.ChecksPresses(true, ready: false, localOnly: false)
            && !Jev.ChecksPresses(true, true, localOnly: true) && !new Settings().JevPressCheck,
            "the click check is off by default, and skipped without its switch, without a Jev key and in local-only chats");

        string? Enter(string? type, string? name = "Search") => DesktopRisk.Assess(new("key", "enter", Name: name, Type: type, App: "chrome")).Kind;
        Check(Enter("Edit") is null && Enter("List", null) is null && Enter("TabItem") is null && Enter("Document", "") is null && Enter("Button", "OK") is null,
            "deviation from Opensky: Enter in a known edit field, list, tab or harmless button does not ask");
        Check(Enter(null) == "unknown" && Enter("Pane") == "unknown" && Enter("Button", null) == "unknown" && Enter("Edit", "Message body") == "send" && Enter("Button", "Delete") == "delete",
            "Enter still asks when the focused control is unknown, a message field or a button with a risky name");
        Check(DesktopRisk.Assess(new("key", "space", Name: "Buy now", Type: "Button", App: "chrome")).Kind == "pay" && DesktopRisk.Assess(new("type", Text: "a\n", Type: "Edit", Name: "Search", App: "chrome")).Kind is null,
            "Space on a risky button asks; a new line typed into a plain field does not");

        DesktopControl.Engine = false;
        var off = Session().Allowed;
        DesktopControl.Engine = true;
        var on = Session().Allowed;
        DesktopControl.Engine = false;
        Check(off.Where(n => n.StartsWith("computer_")).SequenceEqual(["computer_windows", "computer_screenshot", "computer_elements", "computer_action"])
            && on.Except(off).SequenceEqual(["computer_wait", "computer_workflow"]) && !new Settings().DesktopEngine && DeckTools.IsReadOnly("computer_wait"),
            "with the setting off (the default) the tool list is unchanged; on, it adds only computer_wait and computer_workflow");
        var ultron = Session();
        var host = File.ReadAllText(Path.Combine(root, "src", "AgentDeck", "Ultron", "host.py"));
        Check(UltronClient.DeckNames(ultron).Contains("computer_action") && !UltronClient.DeckNames(ultron, desktop: false).Any(n => n.StartsWith("computer_"))
            && !UltronClient.DeckNames(ultron).Any(n => n.StartsWith("desktop_")) && !new[] { "desktop_control", "guard_input", "DRIVES_APP", "desktop_click", "desktop_type" }.Any(host.Contains),
            "Ultron has no desktop_* path: it gets computer_* like every agent, only when the person allows it mouse and keyboard");

        var now = DateTime.UtcNow;
        DesktopLease.Now = () => now;
        var (one, two) = (Session(), Session());
        DesktopLease.Release();
        Check(DesktopLease.Enter(one) is null && DesktopLease.Enter(two) is not null && DesktopLease.HeldBy(one) && !DesktopLease.HeldBy(two), "two tasks cannot both hold the desktop");
        now += TimeSpan.FromMinutes(11);
        Check(DesktopLease.Enter(two) is not null, "with the setting off the lease is kept as before");
        DesktopControl.Engine = true;
        Check(DesktopLease.Enter(two) is null && DesktopLease.HeldBy(two), "with the setting on an idle lease frees itself after 10 minutes");
        DesktopControl.Engine = false;
        DesktopLease.Now = () => DateTime.UtcNow;
        var stopped = DesktopControl.StopAll();
        Check(stopped.Contains(two) && DesktopControl.Halted(two) && !DesktopControl.Halted(one) && !DesktopLease.HeldBy(two) && DesktopLease.Enter(one) is null,
            "the stop key halts the task holding the desktop and releases the lease");
        DesktopLease.Release();

        var built = new JsonObject { ["int"] = 20, ["long"] = 20L, ["double"] = 20.0, ["parsed"] = JsonNode.Parse("20") };
        Check(built.All(p => DesktopControl.Number(built, p.Key) == 20 && DesktopControl.Whole(built, p.Key) == 20) && DesktopControl.Number(built, "none") is null,
            "numeric arguments read the same whether built in code as int, long or double or parsed from JSON");

        var window = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 1, Height = 1, Left = -2000, WindowStyle = WindowStyle.None };
        var handle = new WindowInteropHelper(window).EnsureHandle();
        if (GlobalKeys.RegisterStop(handle))
        {
            Check(!GlobalKeys.RegisterStop(handle), "Ctrl+Alt+Backspace registers once, and a second registration reports failure");
            GlobalKeys.UnregisterStop(handle);
        }
        else Console.WriteLine("SKIP: stop key registration, another program holds Ctrl+Alt+Backspace");
        window.Close();

        var a = new DesktopControl.Observed(1, "a", "edit", 2, "x");
        Check(DesktopControl.Differences(a, a) == "" && DesktopControl.Differences(a, a with { Title = "b", Focus = "list" }) == "window title, focused control",
            "a receipt names what changed and nothing else");
        var onButton = a with { Focus = "ControlType.Button|Nothing|1" };
        Check(DesktopControl.Differences(a, onButton, clicked: true) == "" && DesktopControl.Differences(a, onButton) == "focused control",
            "a click that only moves the focus onto the button it pressed counts as nothing seen");
    }

    private static async Task Real(string root)
    {
        var lockDir = Path.Combine(root, "..", "opus56-logs");
        var held = Path.Combine(lockDir, "foreground.lock");
        var wait = Stopwatch.StartNew();
        var locked = false;
        while (!locked)
        {
            if (Idle() >= TimeSpan.FromSeconds(60))
            {
                if (!Directory.Exists(lockDir)) break;
                if (!Directory.Exists(held)) { Directory.CreateDirectory(held); locked = true; break; }
            }
            if (wait.Elapsed > TimeSpan.FromMinutes(3)) { Console.WriteLine("SKIP: real window checks, the PC is in use or the foreground lock is taken"); return; }
            await Task.Delay(5000);
        }
        var children = new List<Process>();
        var realForeground = DesktopControl.ForegroundWindow;
        var realWatching = DesktopControl.Watching;
        var previous = GetForegroundWindow();
        try { await Fixtures(children, realForeground, realWatching); }
        finally
        {
            (DesktopControl.ForegroundWindow, DesktopControl.Watching, DesktopControl.ExeName, DesktopControl.Engine) = (realForeground, realWatching, DesktopControl.RealExeName, false);
            foreach (var child in children) if (!child.HasExited) child.Kill();
            if (previous != 0) SetForegroundWindow(previous);
            if (locked) Directory.Delete(held);
        }
    }

    private static async Task Fixtures(List<Process> children, Func<nint> realForeground, Func<Func<DesktopSample>> realWatching)
    {
        var shots = Path.Combine(Path.GetTempPath(), "agentdeck-executor-" + Guid.NewGuid().ToString("N")[..8]);
        var title = "AgentDeck executor fixture " + Guid.NewGuid().ToString("N")[..6];
        async Task<long> Open(string name, int left, params string[] mode)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in mode.Length > 0 ? [.. mode, name] : new[] { "--scope", "--scope-window", name, left.ToString(), "160", "1" }) start.ArgumentList.Add(arg);
            var p = Process.Start(start)!; children.Add(p);
            for (var i = 0; i < 150; i++, await Task.Delay(100))
                if (DesktopControl.Windows().FirstOrDefault(w => w.Title == name && w.Pid == p.Id) is { } found) return found.Handle;
            throw new InvalidOperationException("The fixture window did not appear: " + name);
        }
        var a = await Open(title + " A", 160);
        var b = await Open(title + " B", 700);

        AutomationElement Control(long window, string name) => AutomationElement.FromHandle((nint)window).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
        string NameText(long window) => ((ValuePattern)Control(window, "Name").GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        DesktopControl.Frame Look(WorkspaceSession s, long window)
        {
            var (_, frame, _, _) = DesktopControl.Capture(shots, window);
            var (_, refs) = DesktopControl.ElementList(window, frame);
            return s.Frame = frame with { Elements = refs };
        }
        static int Number(WorkspaceSession s, string name) => s.Frame!.Elements!.First(e => e.Name == name).Number;
        var asked = new List<string>();
        Func<string, Task<string?>> yes = _ => Task.FromResult<string?>(null);
        Func<string, string, Task<string?>> Risk(string? answer = null, Action? meanwhile = null) => (_, what) => { asked.Add(what); meanwhile?.Invoke(); return Task.FromResult(answer); };
        Task<string> Act(WorkspaceSession s, JsonObject args, Func<string, string, Task<string?>>? risk = null, bool askRisky = false) =>
            DesktopControl.ActAsync(s, args, yes, risk ?? Risk(), askRisky);
        JsonObject Set(WorkspaceSession s, string field, string text) => Args("set_value", ("element", Number(s, field)), ("text", text));
        JsonObject Press(WorkspaceSession s) => Args("click", ("element", Number(s, "Press")));
        var quiet = () => (Func<DesktopSample>)(() => new(0, 0, Environment.TickCount64));
        DesktopControl.Watching = quiet;
        DesktopLease.Release();

        // ---- always on ----
        using (var s = Session())
        {
            Look(s, a);
            DesktopControl.ExeName = _ => "cmd";
            var refusedValue = await Act(s, Set(s, "Name", "no"));
            var refusedPoint = await Act(s, Args("click", ("x", 20), ("y", 60)));
            DesktopControl.ForegroundWindow = () => (nint)a;
            var refusedKey = await Act(s, Args("key", ("keys", "enter")));
            var refusedFocus = await Act(s, Args("focus", ("window", a)));
            // Refused here as well, so nothing is sent; only how the keys were read matters.
            var misplaced = Args("key", ("text", "Ctrl s"));
            var refusedLoose = await Act(s, misplaced);
            DesktopControl.ForegroundWindow = realForeground;
            Check(refusedLoose == refusedKey && (string?)misplaced["keys"] == "Ctrl+s" && misplaced["text"] is null
                && (await Act(s, Args("key"))).StartsWith("Error: action key needs keys") && asked.Count == 0, "a shortcut in the text field or without the plus is read as keys, and a missing one asks nobody");
            Check(new[] { refusedValue, refusedPoint, refusedKey, refusedFocus }.All(r => r.StartsWith("Error: AgentDeck does not let agents use cmd")) && NameText(a) == "" && asked.Count == 0,
                $"a denied process is refused for controls, clicks, keys and focus, before any approval ({string.Join(" / ", new[] { refusedValue, refusedPoint, refusedKey, refusedFocus }.Select(r => r[..Math.Min(r.Length, 90)]))}; field \"{NameText(a)}\", asked {asked.Count})");
            DesktopControl.ExeName = DesktopControl.RealExeName;
            var winKeys = new[] { "win", "win+r", "Windows+E", "meta+x", "super+d" };
            var win = new List<string>();
            foreach (var keys in winKeys) win.Add(await Act(s, Args("key", ("keys", keys))));
            win.Add(await Act(s, Args("key", ("text", "win r"))));
            Check(win.All(r => r == "Error: Windows-key shortcuts are not allowed."), "Windows-key combinations are refused");

            // A packaged app inside the shared frame: a child window of fixture A, from this process, poses as Settings.
            using (Child(a))
            {
                var hosted = "SystemSettings";
                DesktopControl.ExeName = pid => pid == Environment.ProcessId ? hosted : "ApplicationFrameHost";
                DesktopControl.ForegroundWindow = () => (nint)a;
                var inFrame = new[] { await Act(s, Set(s, "Name", "no")), await Act(s, Args("key", ("keys", "enter"))), await Act(s, Args("focus", ("window", a))) };
                DesktopControl.ForegroundWindow = realForeground;
                Check(inFrame.All(r => r.StartsWith("Error: AgentDeck does not let agents use SystemSettings")) && NameText(a) == "" && asked.Count == 0,
                    $"a denied app drawn inside ApplicationFrameHost is refused for controls, keys and focus ({inFrame[1]})");
                hosted = "CalculatorApp";
                Check(DesktopControl.DeniedWindow(a) is null, "another app inside ApplicationFrameHost is not refused");
                DesktopControl.ExeName = DesktopControl.RealExeName;
            }

            // Two windows of the same app: the window argument.
            DesktopControl.ForegroundWindow = () => (nint)b;
            var wrong = await Act(s, Args("type", ("text", "never"), ("window", a)));
            Check(wrong.Contains($"(window {a})") && wrong.Contains($"(window {b})") && wrong.Split("AgentDeck.Smoke").Length >= 3 && NameText(a) == "" && NameText(b) == "",
                $"type with window refuses when the other window of the same app is in front, naming both ({wrong})");
            DesktopControl.ForegroundWindow = () => (nint)a;
            var switched = await DesktopControl.ActAsync(s, Args("key", ("keys", "tab"), ("window", a)), _ => { DesktopControl.ForegroundWindow = () => (nint)b; return Task.FromResult<string?>(null); });
            Check(switched.StartsWith("Error:") && switched.Contains($"(window {b})"), $"the window argument is checked again after the approval returns ({switched})");
            DesktopControl.ForegroundWindow = realForeground;
        }

        // ---- approvals: off means as before, except for Ultron in the always-ask apps ----
        DesktopControl.ExeName = _ => "python";
        using (var s = Session())
        {
            Look(s, a); asked.Clear();
            var plain = await Act(s, Set(s, "Name", "one"));
            Check(plain.StartsWith("Done: set the text") && !plain.Contains("Changed:") && asked.Count == 0 && NameText(a) == "one", $"setting off: no extra question and no receipt ({plain})");
            DesktopControl.MarkUltron(s);
            var declined = await Act(s, Set(s, "Name", "two"), Risk("Error: the user declined."));
            Check(declined == "Error: the user declined." && asked.Count == 1 && NameText(a) == "one", "setting off: Ultron is still asked before acting in an always-ask app, even under \"always\"");
        }
        DesktopControl.Engine = true;
        using (var s = Session())
        {
            Look(s, a); asked.Clear();
            var declined = await Act(s, Set(s, "Name", "two"), Risk("Error: the user declined."));
            Check(declined == "Error: the user declined." && asked.Count == 1 && NameText(a) == "one", $"setting on: an always-ask app asks under \"always\" ({asked.FirstOrDefault()})");
            DesktopControl.ExeName = DesktopControl.RealExeName; asked.Clear();
            var secret = await Act(s, Set(s, "Secret", "hunter2"));
            Check(secret.StartsWith("Error: That is a password") && asked.Count == 0, "a password field is refused, never asked");

            // ---- receipts and blind repeats ----
            var changed = await Act(s, Set(s, "Name", "scope check"));
            Check(changed.StartsWith("Done:") && changed.Split('\n')[1].StartsWith("Changed: ") && changed.Contains("controls") && !changed.Contains("scope check\nChanged: nothing"), $"an action reports what changed ({changed.Split('\n')[1]})");
            var same = await Act(s, Set(s, "Name", "scope check"));
            Check(same.EndsWith("Changed: nothing seen"), $"an action with no visible effect says so ({same})");
            var again = await Act(s, Set(s, "Name", "scope check"));
            Check(again.StartsWith("Error: the last time"), "the same action on the same target after nothing seen is refused once, with advice");
            var second = await Act(s, Set(s, "Name", "scope check"));
            var third = await Act(s, Set(s, "Name", "scope check"));
            var after = await Act(s, Press(s));
            Check(second.EndsWith("nothing seen") && third.StartsWith("Error: three desktop actions") && after.StartsWith("Error: three desktop actions"),
                $"the third action in a row with no effect ends the desktop part of the task ({string.Join(" | ", new[] { second, third, after }).ReplaceLineEndings(" ")})");
        }

        // ---- a window that only draws: its picture is what shows a change ----
        var canvas = await Open(title + " draw", 0, "--desktopexecutor", "--draw-window");
        DesktopControl.Focus(canvas);
        for (var i = 0; i < 20 && GetForegroundWindow() != (nint)canvas; i++) await Task.Delay(50);
        if (GetForegroundWindow() != (nint)canvas) Console.WriteLine("SKIP: picture checks, the fixture did not get the foreground");
        else using (var s = Session())
        {
            DesktopLease.Release();
            await Task.Delay(300);
            Look(s, canvas);
            GetWindowRect((nint)canvas, out var at);
            Task<string> Click(int screenX)
            {
                var (x, y) = DesktopControl.ToShot(s.Frame!, screenX, (at.Top + at.Bottom) / 2);
                return Act(s, Args("click", ("x", x), ("y", y), ("frame", (int)s.Frame!.Id)));
            }
            var files = Directory.GetFiles(shots).Length;
            var good = new List<string>();
            for (var i = 0; i < 4; i++) good.Add(await Click(at.Left + 60));
            Check(good.All(r => r.StartsWith("Done:") && r.EndsWith("Changed: picture")), $"four working clicks on a drawing each count as changed, and the task goes on ({string.Join(" | ", good).ReplaceLineEndings(" ")})");
            var dead = await Click(at.Right - 60);
            Check(dead.EndsWith("Changed: nothing seen"), $"a dead click on a drawing is seen as nothing ({dead.ReplaceLineEndings(" ")})");
            Check(Directory.GetFiles(shots).Length == files, "the picture used for comparing is never written to disk");
        }

        // ---- wait ----
        using (var s = Session())
        {
            Task<string> Wait(string until, string value, int seconds = 3) => DesktopControl.WaitAsync(s, a, until, value, seconds);
            var found = new[] { await Wait("text", "scope check"), await Wait("control", "Agree"), await Wait("gone", "no such thing"), await Wait("idle", "") };
            Check(found.All(r => r.StartsWith("Done:")), "computer_wait sees text, a control, a thing gone and a settled window: " + string.Join(" ", found));
            Check((await Wait("control", "no such thing", 1)).StartsWith("Error: waited 1") && (await Wait("text", "x", 31)).StartsWith("Error: seconds"), "computer_wait gives up in time and refuses long waits");
            using var stop = new CancellationTokenSource(400);
            using var stopping = Session(stop.Token);
            var clock = Stopwatch.StartNew();
            Check((await DesktopControl.WaitAsync(stopping, a, "text", "no such thing", 30)).Contains("stopped") && clock.Elapsed < TimeSpan.FromSeconds(10), "computer_wait honours Stop");
        }

        // ---- takeover and the stop key ----
        DesktopLease.Release();
        using (var s = Session())
        {
            Look(s, a);
            var looks = 0;
            DesktopControl.Watching = () => () => new(looks++ == 0 ? 0 : 300, 0, Environment.TickCount64);
            var taken = await Act(s, Set(s, "Name", "not typed"));
            Check(taken.StartsWith("Error: the person took over") && NameText(a) == "scope check", $"a foreign mouse movement stops the input ({taken})");
            DesktopControl.Watching = quiet;
            DesktopControl.ExeName = _ => "python";
            var halted = await Act(s, Set(s, "Name", "not typed"), Risk(null, () => DesktopControl.StopAll()));
            DesktopControl.ExeName = DesktopControl.RealExeName;
            Check(halted.StartsWith("Error: this task was stopped") && NameText(a) == "scope check" && !DesktopLease.HeldBy(s) && DesktopControl.Halted(s),
                $"the stop key pressed while the card is open sends nothing and releases the desktop ({halted})");
        }
        // Our own input counts as recent input, so the idle rule was applied once, before the first fixture.
        // ---- the wheel and focus, in both setting states ----
        var rows = await Open(title + " list", 0, "--desktopexecutor", "--list-window");
        foreach (var engine in new[] { false, true })
        {
            DesktopControl.Engine = engine;
            DesktopLease.Release();
            var setting = engine ? "setting on" : "setting off";
            var list = (ScrollPattern)Control(rows, "Rows").GetCurrentPattern(ScrollPattern.Pattern);
            list.SetScrollPercent(ScrollPattern.NoScroll, 0);
            DesktopControl.Focus(rows);
            for (var i = 0; i < 20 && GetForegroundWindow() != (nint)rows; i++) await Task.Delay(50);
            if (GetForegroundWindow() != (nint)rows) { Console.WriteLine($"SKIP: wheel and focus checks ({setting}), the fixture did not get the foreground"); continue; }
            using (var s = Session())
            {
                Look(s, rows);
                GetWindowRect((nint)rows, out var at);
                SetCursorPos(at.Right + 150, at.Top + 100); // the pointer starts outside the window
                await Task.Delay(300);
                var (x, y) = DesktopControl.ToShot(s.Frame!, (at.Left + at.Right) / 2, (at.Top + at.Bottom) / 2);
                var scrolled = await Act(s, Args("scroll", ("x", x), ("y", y), ("clicks", 3), ("frame", (int)s.Frame!.Id)));
                await Task.Delay(400);
                Check(scrolled.StartsWith("Done: scroll") && list.Current.VerticalScrollPercent > 0, $"{setting}: scroll moves a list although the pointer started outside its window ({scrolled.ReplaceLineEndings(" ")})");
            }
            DesktopControl.Focus(rows);
            await Task.Delay(300);
            var onFront = InMenu(rows);
            DesktopControl.Focus(b);
            await Task.Delay(300);
            Check(!onFront && !InMenu(rows) && !InMenu(b), $"{setting}: focusing a window already in front, or another one, leaves no window in its menu");
        }

        // ---- real typing and dragging, only while the fixture really is in front ----
        DesktopControl.Watching = realWatching;
        DesktopControl.Engine = false;
        DesktopLease.Release();
        DesktopControl.Focus(a);
        Control(a, "Name").SetFocus();
        for (var i = 0; i < 20 && GetForegroundWindow() != (nint)a; i++) await Task.Delay(50);
        if (GetForegroundWindow() != (nint)a) { Console.WriteLine("SKIP: real typing and drag, the fixture did not get the foreground"); return; }
        ((ValuePattern)Control(a, "Name").GetCurrentPattern(ValuePattern.Pattern)).SetValue("");
        // The other window "comes to the front" once three characters have arrived.
        DesktopControl.ForegroundWindow = () => NameText(a).Length < 3 ? GetForegroundWindow() : (nint)b;
        using (var s = Session())
        {
            var partial = await Act(s, Args("type", ("text", "abcdefghij"), ("window", a)));
            await Task.Delay(300);
            var got = NameText(a);
            Check(partial.StartsWith("Error: these keys were meant for") && partial.Contains("Only the first") && got.Length is >= 3 and < 10 && "abcdefghij".StartsWith(got) && NameText(b) == "",
                $"real typing stops before the next character when another window comes to the front (\"{got}\": {partial})");
        }
        DesktopControl.ForegroundWindow = realForeground;
        GetWindowRect((nint)a, out var r);
        var steps = 0;
        var why = DesktopControl.Drag(r.Left + 100, r.Bottom - 40, r.Left + 250, r.Bottom - 40, () => ++steps > 3 ? "stop" : null);
        await Task.Delay(100);
        Check(why == "stop" && GetAsyncKeyState(1) >= 0, "a drag stopped part way leaves no button down");
    }

    /// <summary>A fixture list that only the wheel moves, away from the other fixtures. Closes itself after three minutes.</summary>
    private static void ListWindow(string title)
    {
        var list = new System.Windows.Controls.ListBox { ItemsSource = Enumerable.Range(1, 80).Select(i => "Row " + i).ToArray() };
        AutomationProperties.SetName(list, "Rows");
        var window = new Window { Title = title, Left = 160, Top = 520, Width = 360, Height = 260, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Content = list };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(3) }; timer.Tick += (_, _) => window.Close(); timer.Start();
        window.Closed += (_, _) => window.Dispatcher.InvokeShutdown();
        window.Show();
        System.Windows.Threading.Dispatcher.Run();
    }

    /// <summary>Only drawing, no controls: a click on the left half changes the colour, on the right half nothing happens.</summary>
    private static void DrawWindow(string title)
    {
        var paint = new System.Windows.Controls.Border { Background = System.Windows.Media.Brushes.SteelBlue };
        var window = new Window { Title = title, Left = 620, Top = 520, Width = 360, Height = 260, Topmost = true, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Content = paint };
        paint.MouseLeftButtonDown += (_, e) =>
        {
            if (e.GetPosition(paint).X < paint.ActualWidth / 2) paint.Background = paint.Background == System.Windows.Media.Brushes.SteelBlue ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.SteelBlue;
        };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(3) }; timer.Tick += (_, _) => window.Close(); timer.Start();
        window.Closed += (_, _) => window.Dispatcher.InvokeShutdown();
        window.Show();
        System.Windows.Threading.Dispatcher.Run();
    }

    /// <summary>A one-pixel child window of another process's window, owned by this process, on its own pumping thread.</summary>
    private static IDisposable Child(long parent)
    {
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>();
        var thread = new Thread(() =>
        {
            using var source = new HwndSource(new HwndSourceParameters("AgentDeck hosted child") { ParentWindow = (nint)parent, WindowStyle = 0x40000000 /* WS_CHILD */, Width = 1, Height = 1 });
            ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher);
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = ready.Task.GetAwaiter().GetResult();
        return new Closing(() => { dispatcher.InvokeShutdown(); thread.Join(); });
    }

    private sealed class Closing(Action close) : IDisposable { public void Dispose() => close(); }

    private static bool InMenu(long window)
    {
        var info = new GUITHREADINFO { Size = Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(GetWindowThreadProcessId((nint)window, out _), ref info) && (info.Flags & 4 /* GUI_INMENUMODE */) != 0;
    }

    private static TimeSpan Idle()
    {
        var info = new LASTINPUTINFO { Size = 8 };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint Size, Time; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO { public int Size, Flags; public nint Active, Focus, Capture, Menu, MoveSize, Caret; public RECT Rect; }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
}
