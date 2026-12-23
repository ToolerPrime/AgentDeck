using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using AgentDeck;

/// <summary>--desktopworkflows: parity with Opensky's commands and workflow grammar, then the replay runner over fake computer_ tools. No real input.</summary>
internal static class DesktopWorkflowChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDeck-desktopworkflows", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Parity(root);
            Local();
            await Replay(root);
            Learning();
            Window(Path.Combine(root, "app"));
            Real(Path.Combine(root, "real"));
        }
        finally
        {
            DesktopControl.Engine = false;
            try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- parity with the real upstream JavaScript ----

    private static string Shape(string action, string? text = null, int dy = 0, bool state = false) => $"{action}|{text}|{dy}|{state}";
    private static string Shape(JsonElement e) => e.ValueKind == JsonValueKind.Null ? "" :
        Shape(e.Str("action")!, e.Str("text"), e.TryGetProperty("dy", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 0, e.TryGetProperty("state", out var s) && s.GetBoolean());
    private static string Shape(DesktopCommand? command) => command switch
    {
        PressCommand p => Shape("press", p.Keys),
        ScrollCommand s => Shape("scroll", dy: s.Dy),
        ClickCommand { Name: null } c => Shape(c.Button),
        TypeCommand t => Shape("type", t.Text),
        ScreenshotCommand => Shape("copy_region"),
        OpenCommand o => Shape("open", o.Name),
        null => "",
        _ => "added:" + command.GetType().Name,
    };

    private static string? CommandRule(string input, JsonElement upstream, string ours)
    {
        var action = upstream.ValueKind == JsonValueKind.Null ? null : upstream.Str("action");
        if (action is null) return ours.StartsWith("added:", StringComparison.Ordinal) ? "AgentDeck adds stop, wait, switch window and click-by-name" : null;
        if (ours.Length > 0) return null;
        if (action is "label" or "record") return "AgentDeck has no screen labels or recording";
        if (action == "open" && upstream.Str("text") is "calendar" or "mail" or "browser" or "settings" or "music" or "camera" or "spotify" or "slack") return "no fixed program for this app, so the model handles it";
        return input.Any(c => c > 127) ? "non-English phrases are not ported" : null;
    }

    private static void Parity(string root)
    {
        var at = new DirectoryInfo(AppContext.BaseDirectory);
        while (at is not null && !File.Exists(Path.Combine(at.FullName, "tests", "opensky", "commands-golden.json"))) at = at.Parent;
        using var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(at!.FullName, "tests", "opensky", "commands-golden.json")));
        var top = golden.RootElement;
        var rules = new SortedDictionary<string, List<string>>();
        void Differ(string? rule, string input, string detail)
        {
            if (rule is null) throw new InvalidOperationException($"Parity: \"{input}\" {detail}");
            (rules.TryGetValue(rule, out var list) ? list : rules[rule] = []).Add(input);
        }
        var sentences = 0;
        foreach (var c in top.GetProperty("commands").EnumerateArray())
        {
            sentences++;
            var input = c.Str("input")!;
            var upstream = c.GetProperty("expected");
            var ours = Shape(DesktopCommands.Parse(input, exists: _ => true));
            if (ours != Shape(upstream)) Differ(CommandRule(input, upstream, ours), input, $"upstream [{Shape(upstream)}] ours [{ours}]");
        }
        Check(sentences >= 150, $"{sentences} sentences replayed against upstream's parse");
        foreach (var c in top.GetProperty("shortcuts").EnumerateArray())
            if (DesktopCommands.NormalizeShortcut(c.Str("input")!) != c.Str("expected")) throw new InvalidOperationException("Shortcut parity: " + c.Str("input"));
        foreach (var c in top.GetProperty("transcripts").EnumerateArray())
            if (DesktopCommands.CleanTranscript(c.Str("input")!) != c.Str("expected")) throw new InvalidOperationException("Transcript parity: " + c.Str("input"));
        foreach (var c in top.GetProperty("learning").EnumerateArray())
        {
            var e = c.GetProperty("expected");
            (string, string?)? want = e.ValueKind == JsonValueKind.Null ? null : (e.Str("action")!, e.Str("name"));
            if (DesktopWorkflows.LearningCommand(c.Str("input")!) != want) throw new InvalidOperationException("Learning parity: " + c.Str("input"));
        }
        Check(true, "shortcut normalisation, transcript cleaning and learning commands match upstream");

        using var store = new DeckStore(Path.Combine(root, "parity.db"));
        int flow = 0, commands = 0;
        foreach (var calls in top.GetProperty("workflows").EnumerateArray())
        {
            var project = "flow" + flow++;
            foreach (var c in calls.EnumerateArray())
            {
                commands++;
                var text = c.Str("text")!;
                string? error = null, message = null, steps = null;
                try
                {
                    var reply = DesktopWorkflows.Handle(store, project, text, c.GetProperty("voice").GetBoolean(), c.GetProperty("draft").GetBoolean());
                    if (reply.Run is null) message = reply.Message;
                    else steps = string.Join(";", DesktopWorkflows.Bind(reply.Run, reply.Inputs).Select(s => Shape(s.Action, s.Text, s.Dy, s.State is not null)));
                }
                catch (InvalidOperationException ex) { error = ex.Message; }
                if (c.GetProperty("ok").GetBoolean() != (error is null))
                {
                    var rule = error is null ? null
                        : text.Contains("open calendar") ? "no fixed program for this app, so the model handles it"
                        : text.Contains("label Here") || text.Contains("record 5") ? "AgentDeck has no screen labels or recording"
                        : text.Contains("{{password}}") ? "password-like fields are refused at save time" : null;
                    Differ(rule, text, $"upstream ok={c.GetProperty("ok")} ours {error ?? "ok"}");
                }
                else if (error is null)
                {
                    var want = c.TryGetProperty("steps", out var s) ? string.Join(";", s.EnumerateArray().Select(Shape)) : null;
                    if (want != steps || c.Str("result") != message) Differ(null, text, $"upstream [{want}{c.Str("result")}] ours [{steps}{message}]");
                }
            }
        }
        Check(commands >= 40, $"{commands} workflow grammar commands match upstream apart from the listed rules");
        foreach (var (rule, inputs) in rules) Console.WriteLine($"  deviation: {rule} ({inputs.Count}): {string.Join(" / ", inputs.Take(3))}");
    }

    private static void Local()
    {
        string? Env(string name) => name == "SystemRoot" ? @"C:\Windows" : name == "ProgramFiles" ? @"C:\Program Files" : name == "LOCALAPPDATA" ? @"..\evil" : null;
        OpenCommand? Open(string said) => DesktopCommands.Parse(said, Env, _ => true) as OpenCommand;
        Check(Open("open calculator")?.Path == @"C:\Windows\System32\calc.exe" && Open("open chrome")?.Path == @"C:\Program Files\Google\Chrome\Application\chrome.exe"
            && DesktopCommands.Parse("open chrome", _ => @"..\evil", _ => true) is OpenCommand { Path: null }, "apps resolve only to fixed absolute paths");
        Check(new[] { "open terminal", "open powershell", "open cmd", "open regedit", "open installer", @"open c:\tools\x.exe" }.All(s => DesktopCommands.Parse(s, Env, _ => true) is null),
            "terminals, the registry editor, installers and typed paths are not openable");
        Check(DesktopCommands.Parse("click Save As") is ClickCommand { Name: "Save As" } && DesktopCommands.Parse("click four") is null && DesktopCommands.Parse("click Save and close") is null
            && DesktopCommands.Parse("switch to the Untitled window") is SwitchWindowCommand { Title: "Untitled" } && DesktopCommands.Parse("switch to dark mode") is null
            && DesktopCommands.Parse("wait 3 seconds") is WaitCommand(3000) && DesktopCommands.Parse("Stop.") is StopCommand,
            "click by name, switch window, wait and stop parse; numbered clicks and compound requests do not");
    }

    // ---- replay over fake tools ----

    private sealed class Desk
    {
        public List<(long Handle, string App, string Title)> Windows = [(7, "Notepad", "notes.txt - Notepad")];
        public List<(string Type, string Name, string Flags)> Controls = [("Button", "Save", ""), ("Edit", "Body", ""), ("Edit", "Password", " [password field]")];
        public List<string> Actions = [];
        public Func<JsonObject, string>? Act;

        public Task<string> Call(string tool, JsonObject args, CancellationToken stop)
        {
            if (tool == "computer_windows") return Task.FromResult(JsonSerializer.Serialize(Windows.Select(w => new { handle = w.Handle, app = w.App, title = w.Title })));
            if (tool == "computer_elements")
                return Task.FromResult("Window screenshot 800x600 saved at C:\\shot.png (frame 3). Controls ([number], then x, y):\r\n"
                    + string.Join("\n", Controls.Select((c, i) => $"[{i + 1}] {c.Type} \"{c.Name}\" at ({10 * i}, 20){c.Flags}")));
            var action = (string)args["action"]!;
            Actions.Add(action + (args["element"] is { } e ? " " + e : "") + (args["keys"] is { } k ? " " + k : "") + (args["text"] is { } t ? " " + t : "") + (action is "type" or "key" ? " @" + args["window"] : ""));
            return Task.FromResult(Act?.Invoke(args) ?? (action == "set_value" ? "Done: set the text of Edit (UI Automation)." : $"Done: {action} in Notepad. Take a screenshot to check the result."));
        }
    }

    private static async Task Replay(string root)
    {
        var quick = TimeSpan.Zero;
        DesktopWorkflow W(params string[] lines) => DesktopWorkflows.Compile("w", ["window Notepad | Notepad", .. lines]);
        Task<DesktopRunResult> Run(Desk desk, DesktopWorkflow w, Dictionary<string, string>? inputs = null, CancellationToken stop = default) =>
            DesktopWorkflows.RunAsync(w, inputs, desk.Call, stop, patience: quick);

        var d = new Desk();
        var result = await Run(d, W("type {{text}} into Body", "click Save button", "select all", "scroll down", "done control Save"), new() { ["text"] = "hello" });
        Check(result is { Completed: true, Verified: true, StepsDone: 4 } && string.Join(",", d.Actions) == "set_value 2 hello,click 1,focus,key ctrl+a @7,scroll",
            "a workflow runs by control name and is verified by its postcondition");
        result = await Run(new Desk(), W("click Save"));
        Check(result is { Completed: true, Verified: false }, "completed without a done line is not called verified");
        result = await Run(new Desk(), W("click Save", "done text Saved successfully"));
        Check(result is { Completed: true, Verified: false }, "a missing final text leaves the run completed but unverified");

        d = new Desk { Controls = [("Button", "Save as", "")] };
        result = await Run(d, W("click Save"));
        Check(result is { Completed: false, StepsDone: 0 } && result.Message.Contains("drift") && d.Actions.Count == 0, "a renamed control stops with a drift message and nothing sent");
        d = new Desk { Controls = [("Button", "Save", ""), ("Button", "Save", "")] };
        result = await Run(d, W("click Save"));
        Check(!result.Completed && result.Message.Contains("found 2") && d.Actions.Count == 0, "two matching controls stop the run");
        d = new Desk { Controls = [("Button", "Save", " [disabled]")] };
        Check(!(await Run(d, W("click Save"))).Completed && d.Actions.Count == 0, "a disabled control is not clicked");
        d = new Desk(); d.Windows.Add((8, "Notepad", "other - Notepad"));
        Check(!(await Run(d, W("click Save"))).Completed && d.Actions.Count == 0, "two matching windows stop the run");

        d = new Desk { Act = _ => "Error: another window covers that point now. Nothing was clicked." };
        result = await Run(d, W("click Save", "click Save"));
        Check(!result.Completed && d.Actions.Count == 1 && !result.Message.Contains("may have had an effect"), "a tool refusal stops the run");
        d = new Desk { Act = _ => "The person declined." };
        result = await Run(d, W("click Save", "click Save"));
        Check(!result.Completed && d.Actions.Count == 1, "a declined approval, which is not an Error string, also stops the run");

        using var cancel = new CancellationTokenSource();
        d = new Desk(); d.Act = _ => { cancel.Cancel(); return "Done: click in Notepad."; };
        result = await Run(d, W("click Save", "click Save"), stop: cancel.Token);
        Check(result is { Completed: false, StepsDone: 1, Message: "Stopped." } && d.Actions.Count == 1, "cancel between steps sends nothing more");

        d = new Desk { Act = _ => throw new TimeoutException() };
        result = await Run(d, W("click Save", "wait"));
        Check(!result.Completed && d.Actions.Count == 1 && result.Message.Contains("not retried"), "a step that may have had an effect is never retried");
        d = new Desk();
        result = await Run(d, W("click Save", "then text Saved", "click Save"));
        Check(result is { StepsDone: 0 } && d.Actions.Count == 1 && result.Message.Contains("not retried"), "a failed step condition stops without repeating the click");
        d = new Desk { Act = a => (string)a["action"]! == "key" ? "Error: these keys were meant for Notepad (window 7), but Mail (window 9) is in front. Nothing more was sent." : "Done: focus in Notepad." };
        result = await Run(d, W("press enter", "click Save"));
        Check(!result.Completed && d.Actions.SequenceEqual(["focus", "key enter @7"]) && !result.Message.Contains("may have had"), "every key and type names its window, and the executor's refusal stops the run");
        d = new Desk();
        Check(!(await Run(d, W("type {{v}} into Body", "click Save"), new() { ["v"] = "sk-abcdefghijklmnopqrstuvwx" })).Completed && d.Actions.Count == 0, "a secret-looking value is never typed");
        d = new Desk();
        Check(!(await Run(d, W("click Save", "zoom in"))).Completed && d.Actions.Count == 0
            && !(await Run(d, W("click Save", "expect checked Body"))).Completed && d.Actions.Count == 0, "a step AgentDeck cannot do stops before the first action");

        var file = Path.Combine(root, "out.txt");
        File.WriteAllText(file, "report");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        Check((await Run(new Desk(), W("click Save", $"done file {file} sha256 {hash}"))).Verified, "a file postcondition with the right hash verifies");
        result = await Run(new Desk(), W("click Save", $"done file {file} sha256 {new string('0', 64)}"));
        Check(result is { Completed: true, Verified: false }, "a file postcondition with the wrong hash does not");

        static bool Refused(Action act) { try { act(); return false; } catch (InvalidOperationException) { return true; } }
        Check(Refused(() => W("type {{password}}")) && Refused(() => W("type {{a}} into Password")) && Refused(() => W("click password=hunter2hunter2"))
            && Refused(() => W("done file \\\\server\\share\\x", "wait")), "password-like fields and values, and network paths, are refused at save time");

        var db = Path.Combine(root, "store.db");
        var save = "save workflow tidy [\"window Notepad | Notepad\",\"click Save\"]";
        using (var store = new DeckStore(db))
        {
            DesktopWorkflows.Handle(store, "a", save);
            Check(Refused(() => DesktopWorkflows.Handle(store, "b", "run workflow tidy")) && DesktopWorkflows.Handle(store, "b", "list workflows").Message == "No saved workflows",
                "another project cannot see or run the workflow");
            var w = DesktopWorkflows.Handle(store, "a", "run workflow tidy").Run!;
            Check(!w.Approved && DesktopWorkflows.Approve(store, "a", "tidy", w.Hash), "a new workflow is unapproved until approved");
        }
        using (var store = new DeckStore(db))
        {
            var w = DesktopWorkflows.Handle(store, "a", "run workflow tidy").Run!;
            Check(w.Approved, "the workflow and its approval survive reopening the store");
            var changed = w with { Steps = [.. w.Steps, w.Steps[0] with { Text = "Delete" }] };
            Check(!changed.Approved && !DesktopWorkflows.Approve(store, "a", "tidy", changed.Hash), "changing a step loses the approval");
        }
    }

    private static void Learning()
    {
        ToolCallRecord R(string tool, string args, string result = "Done: ok in Notepad.") => new(tool, JsonNode.Parse(args)!.AsObject(), result);
        var windows = R("computer_windows", "{}", """[{"handle":7,"app":"Notepad","title":"private diary - Notepad"}]""");
        var elements = R("computer_elements", """{"window":7}""", "Window screenshot 8x6 saved at C:\\s.png (frame 1). Controls:\n[1] Button \"Save\" at (1, 2)\n[2] Edit \"Body\" at (3, 4)");
        var (lines, why) = DesktopWorkflows.Learn([windows, elements, R("computer_action", """{"action":"set_value","element":2,"text":"private words"}"""),
            R("computer_action", """{"action":"click","element":1}"""), R("computer_action", """{"action":"key","keys":"ctrl+a"}""")]);
        var draft = lines is null ? why! : DesktopWorkflows.Draft("diary", lines);
        Check(draft == "save workflow diary [\"window Notepad | Notepad\",\"type {{text}} into Body Edit\",\"click Save Button\",\"select all\"]", "learning keeps control names and turns typed text into fields");
        Check(!draft.Contains("private"), "typed text and document titles are not stored");
        foreach (var bad in new[] { """{"action":"click","x":5,"y":5}""", """{"action":"scroll","x":5,"y":5,"clicks":3}""", """{"action":"key","keys":"a"}""", """{"action":"drag","x":1,"y":1,"x2":2,"y2":2}""" })
            if (DesktopWorkflows.Learn([windows, elements, R("computer_action", """{"action":"click","element":1}"""), R("computer_action", bad)]).Lines is not null)
                throw new InvalidOperationException("Learned " + bad);
        Check(DesktopWorkflows.Learn([windows, elements, R("computer_action", """{"action":"click","element":1}""", "Error: no")]).Lines is null,
            "x,y steps, unknown keys and failed calls are not learned");
    }

    // ---- the app: the computer_workflow tool and the person's own commands, over the same fake tools ----

    private static readonly Project Here = new("p1", "Fixture", null, "General");

    private static void Window(string folder)
    {
        TestWindow.Run(folder, async (window, store) =>
        {
            window.SetProjectsForTests(Here);
            var asked = new List<string>();
            var answer = true;
            window.Field("askPerson", (Func<string, string, Task<bool>>)((title, detail) => { asked.Add(title + "\n" + detail); return Task.FromResult(answer); }));
            var desk = new Desk();
            var readOnly = false;
            WorkspaceSession Agent()
            {
                WorkspaceSession? made = null;
                return made = new WorkspaceSession
                {
                    ProjectId = Here.Id, Needs = TaskNeeds.Analyze("use the app on this PC", null, false) with { Desktop = true }, IsReadOnly = () => readOnly,
                    Invoke = async (name, args, stop) =>
                    {
                        if (name != "computer_workflow") return await desk.Call(name, args, stop);
                        WorkspaceSession.Current.Value = made;
                        return await (Task<string>)window.Invoke("ComputerToolAsync", name, args)!;
                    },
                };
            }
            window.Invoke("SyncDesktopEngine");
            Task<string> Tool(WorkspaceSession s, string what, string? name = null) =>
                s.CallAsync("computer_workflow", new() { ["do"] = what, ["name"] = name }, default);
            DesktopWorkflows.Handle(store, Here.Id, "save workflow tidy [\"window Notepad | Notepad\",\"click Save\",\"click Save\"]");

            using var session = Agent();
            var first = await Tool(session, "run", "tidy");
            var second = await Tool(session, "run", "tidy");
            Check(first.StartsWith("Done: ") && second.StartsWith("Done: ") && asked.Count == 1 && asked[0].Contains("1. Click \"Save\" in Notepad") && desk.Actions.Count == 4,
                "computer_workflow asks once, with the steps in plain words, and not again for the same steps");

            var w = DesktopWorkflows.All(store, Here.Id)[0];
            store.Save("desktop-workflows:" + Here.Id, new Dictionary<string, DesktopWorkflow> { ["tidy"] = w with { Steps = [w.Steps[0]] } });
            answer = false;
            desk.Actions.Clear();
            var denied = await Tool(session, "run", "tidy");
            Check(asked.Count == 2 && denied.StartsWith("Error:") && desk.Actions.Count == 0 && !DesktopWorkflows.All(store, Here.Id)[0].Approved, "an edited workflow asks again, and a no runs nothing");
            Check((await Tool(session, "delete", "tidy")).StartsWith("Error:") && DesktopWorkflows.All(store, Here.Id).Length == 1 && asked.Count == 3, "deleting asks the person first");
            Check((await Tool(session, "approve", "tidy")).StartsWith("Error:") && !DesktopWorkflows.All(store, Here.Id)[0].Approved, "an agent has no way to approve");

            answer = true;
            DesktopWorkflows.Handle(store, Here.Id, "save workflow twice [\"window Notepad | Notepad\",\"click Save\",\"click Save\",\"click Save\"]");
            desk.Actions.Clear();
            desk.Act = _ => desk.Actions.Count == 2 ? "Error: the user declined. Do not retry the same action." : "Done: click in Notepad.";
            var stopped = await Tool(session, "run", "twice");
            Check(stopped.StartsWith("Error:") && stopped.Contains("declined") && desk.Actions.Count == 2, "a denied risky step stops the run");
            desk.Act = null;

            readOnly = true;
            desk.Actions.Clear();
            Check((await Tool(session, "list")).Contains("\"tidy\"") && (await Tool(session, "run", "twice")).Contains("read only")
                && (await Tool(session, "delete", "twice")).Contains("read only") && desk.Actions.Count == 0, "a read-only agent can list workflows and nothing else");
            readOnly = false;

            using (var learner = Agent())
            {
                await learner.CallAsync("computer_windows", [], default);
                await learner.CallAsync("computer_elements", new() { ["window"] = 7 }, default);
                await learner.CallAsync("computer_action", new() { ["action"] = "set_value", ["element"] = 2, ["text"] = "private words" }, default);
                await learner.CallAsync("computer_action", new() { ["action"] = "click", ["element"] = 1 }, default);
                asked.Clear();
                var learned = await Tool(learner, "save_last", "learned");
                var made = DesktopWorkflows.All(store, Here.Id).FirstOrDefault(x => x.Name == "learned");
                Check(learned.StartsWith("Done: ") && asked.Count == 1 && made is { Approved: false, Steps.Length: 2 } && !JsonSerializer.Serialize(made).Contains("private") && !asked[0].Contains("private"),
                    "save_last proposes this session's steps, asks, and keeps no typed text");
                using var fresh = Agent();
                Check((await Tool(fresh, "save_last", "other")).StartsWith("Error:"), "another session's steps are not available to save_last");
            }

            // ---- a risk card cannot be remembered while the stricter engine is on ----
            const string Risky = "Send the message in Notepad.";
            using (var risk = Agent())
            {
                const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var chat = Activator.CreateInstance(typeof(MainWindow).GetNestedType("LiveChat", System.Reflection.BindingFlags.NonPublic)!, Any, null, [new CancellationTokenSource(), new List<Entry>(), false], null)!;
                window.Field<System.Collections.IDictionary>("live")[Here.Id] = chat;
                window.Field<Dictionary<string, HashSet<string>>>("alwaysAllowed")[Here.Id] = [Approvals.AlwaysKey(Risky, risk.Goal)];
                Task<string?> Ask()
                {
                    WorkspaceSession.Current.Value = risk;
                    try { return (Task<string?>)window.Invoke("ApproveRisk", risk, "Notepad", Risky)!; }
                    finally { WorkspaceSession.Current.Value = null; }
                }
                var pending = (List<System.Windows.UIElement>)chat.GetType().GetProperty("PendingCards")!.GetValue(chat)!;
                var waiting = Ask();
                var buttons = pending.Count == 1 ? ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)((System.Windows.Controls.Border)pending[0]).Child).Children[^1]).Children.OfType<System.Windows.Controls.Button>().ToList() : [];
                Check(!waiting.IsCompleted && buttons.Select(b => (string)b.Content).SequenceEqual(["Allow", "Deny"]),
                    "setting on: a saved rule does not skip a risk card, and the card offers no Always allow");
                buttons[1].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Check((await waiting)!.Contains("declined"), "setting on: Deny on a risk card stops the step");
                var on = window.Field<Settings>("settings");
                window.Field("settings", on with { DesktopEngine = false });
                Check(await Ask() is null && pending.Count == 0, "setting off: a saved rule still skips the card, as before");
                window.Field("settings", on);
                window.Field<System.Collections.IDictionary>("live").Remove(Here.Id);
            }

            // ---- the person's own commands ----
            window.Field("personTool", (Func<string, JsonObject, Task<string>>)((name, args) => desk.Call(name, args, default)));
            Task<string?> Say(string text, long target, bool voice = true) => (Task<string?>)window.Invoke("DesktopCommandAsync", text, voice, target)!;
            var entries = window.Field<System.Collections.ICollection>("entries").Count;
            desk.Actions.Clear();
            Check((await Say("press enter", 0))!.Contains("which window") && (await Say("press enter", 99))!.Contains("which window") && desk.Actions.Count == 0,
                "with no window in front before the bar, a command says so and sends nothing");
            Check(await Say("press enter", 7) == "Done." && desk.Actions.SequenceEqual(["focus", "key enter @7"]), "a spoken command goes to the window the person was in");
            desk.Actions.Clear();
            Check(await Say("run workflow tidy", 0) == "Done: Completed. This workflow has no done line, so the result was not verified." && desk.Actions.SequenceEqual(["click 1"])
                && (await Say("delete workflow tidy", 0))!.Contains("Type changes") && DesktopWorkflows.All(store, Here.Id).Any(x => x.Name == "tidy"),
                "voice can run a workflow after the card but cannot change one");
            ProcessStartInfo? started = null;
            window.Field("launchApp", (Action<ProcessStartInfo>)(start => started = start));
            var (reply, _) = await (Task<(string, bool)>)window.Invoke("QuickAskAsync", "open calculator", false)!;
            Check(reply == "Done: opened calculator." && started is { UseShellExecute: false } && started.FileName.EndsWith("System32\\calc.exe", StringComparison.OrdinalIgnoreCase)
                && window.Field<System.Collections.ICollection>("entries").Count == entries && window.Field<int>("runsStarted") == 0,
                "a typed or spoken command runs from the fixed path without any model call");
            Check(await Say("what is on my screen", 7) is null, "anything else goes to the model");

            window.Field("settings", window.Field<Settings>("settings") with { DesktopEngine = false });
            window.Invoke("SyncDesktopEngine");
            using var off = Agent();
            desk.Actions.Clear();
            Check(await Say("press enter", 7) is null && await Say("run workflow tidy", 0) is null && !off.Allowed.Contains("computer_workflow") && desk.Actions.Count == 0,
                "with the setting off there is no computer_workflow tool and no local parser");
        }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always", DesktopEngine: true));
    }

    // ---- one real, disposable window: the app's own tools, only while the person is away and this run holds the foreground lock ----

    private static void Real(string folder, [CallerFilePath] string here = "")
    {
        var logs = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "opus56-logs"));
        var held = Path.Combine(logs, "foreground.lock");
        var wait = Stopwatch.StartNew();
        while (Idle() < TimeSpan.FromSeconds(60) || Directory.Exists(held))
        {
            if (wait.Elapsed > TimeSpan.FromMinutes(3) || !Directory.Exists(logs)) { Console.WriteLine("SKIP real window check: the PC is in use or the foreground lock is taken"); return; }
            Thread.Sleep(5000);
        }
        Directory.CreateDirectory(held);
        var previous = GetForegroundWindow();
        var title = "AgentDeck workflow fixture " + Guid.NewGuid().ToString("N")[..6];
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "--scope", "--scope-window", title, "160", "160", "0" }) start.ArgumentList.Add(a);
        Process? child = null;
        try
        {
            child = Process.Start(start)!;
            long target = 0;
            for (var i = 0; i < 150 && target == 0; i++) { target = DesktopControl.Windows().FirstOrDefault(w => w.Title == title && w.Pid == child.Id)?.Handle ?? 0; Thread.Sleep(100); }
            Check(target != 0, "REAL the fixture window opened");
            AutomationElement Control(string name) => AutomationElement.FromHandle((nint)target).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
            ToggleState Agree() => ((TogglePattern)Control("Agree").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
            string Named() => ((ValuePattern)Control("Name").GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
            TestWindow.Run(folder, async (window, store) =>
            {
                window.SetProjectsForTests(Here);
                window.Field("askPerson", (Func<string, string, Task<bool>>)((_, _) => Task.FromResult(true)));
                Task<string?> Say(string text) => (Task<string?>)window.Invoke("DesktopCommandAsync", text, false, target)!;
                var before = Agree();
                var clicked = await Say("click Agree");
                Check(clicked == "Done." && Agree() != before, $"REAL a typed \"click Agree\" toggles the checkbox through computer_elements and computer_action ({clicked})");
                DesktopWorkflows.Handle(store, Here.Id, $"save workflow fill [\"window AgentDeck | {title}\",\"type {{{{text}}}} into Name\"]");
                var app = DesktopControl.Windows().First(w => w.Handle == target).App;
                store.Save("desktop-workflows:" + Here.Id, new Dictionary<string, DesktopWorkflow> { ["fill"] = DesktopWorkflows.Compile("fill", [$"window {app} | {title}", "type {{text}} into Name", $"done control Name"]) });
                var ran = await Say("run workflow fill with hello");
                Check(ran!.Contains("verified") && Named() == "hello", $"REAL a saved workflow fills the field by name and is verified ({ran})");
            }, new Settings(SetupComplete: true, UpdateNotify: false, ComputerUse: "always", DesktopEngine: true));
        }
        finally
        {
            try { child?.Kill(); } catch (InvalidOperationException) { }
            if (previous != 0) SetForegroundWindow(previous);
            Directory.Delete(held);
        }
    }

    private static TimeSpan Idle()
    {
        var info = new LASTINPUTINFO { Size = 8 };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint h);
}
