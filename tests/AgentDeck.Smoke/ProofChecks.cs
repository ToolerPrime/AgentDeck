using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;
using System.Windows.Controls;
using System.Windows.Threading;

// Proof of work: what AgentDeck saw, never the model's word. A false "Checked" is the worst outcome.
internal static class ProofChecks
{
    private static int _passed;
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL " + message); _passed++; Console.WriteLine("PASS: " + message); }

    private static void Check(bool ok, string message, Func<string> seen) => Check(ok, ok ? message : message + "\n" + seen());

    private static readonly TaskNeeds Act = new(false, false, false, true, false, false, false, Tier.Standard, ToolTarget.Embedded);
    private static readonly TaskNeeds Talk = new(false, false, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded);

    private static WorkspaceSession Session(TaskNeeds needs, string reply = "ok") => new() { Needs = needs, Invoke = (_, _, _) => Task.FromResult(reply) };
    private static async Task<WorkspaceSession> Used(TaskNeeds needs, string tool, string reply = "ok")
    {
        var session = Session(needs, reply);
        await session.CallAsync(tool, [], CancellationToken.None);
        return session;
    }
    private static async Task<Proof?> Judge(TaskNeeds needs, string answer, WorkspaceSession? session = null, string[]? changed = null, int? exit = null) =>
        await ProofOfWork.CheckAsync(new(needs, answer, session, changed, exit), CancellationToken.None);

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "agentdeck-proof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await Code(); await Chat(root); await Reviewed(root); Turns(root); await SendBack(); Saved(); await Team(root); Window(); }
        finally
        {
            try { foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(root, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // git keeps its objects read only
        }
        Console.WriteLine($"Proof checks passed: {_passed}");
    }

    private static async Task Code()
    {
        string[] three = ["a.cs", "b.cs", "c.cs"];
        var passed = await Judge(Act, "Done.", changed: three, exit: 0);
        Check(passed is { Checked: true, SendBack: false, Label: "Checked: 3 files changed, project check passed" }, "Changed files and a passing check are Checked");
        Check((await Judge(Act, "Done.", changed: ["a.cs", "FooTests.cs", "package.json"], exit: 0))!.Text.EndsWith("(the change also edits the check's own files: FooTests.cs, package.json)"), "Changed tests and build files are named");
        Check(await Judge(Act, "Done.", changed: three) is { Checked: false, SendBack: false, Label: "Not proven: 3 files changed, nothing tested them" }, "No check to run is only a label");
        Check(await Judge(Act, "Done.", changed: three, exit: -1) is { Checked: false, SendBack: false }, "A timed out check is never Checked and not sent back");
        Check(await Judge(Act, "Done.", changed: three, exit: 1) is { Checked: false, SendBack: true }, "A failed check is sent back");
        Check(await Judge(Act, "Done.", changed: [], exit: 0) is { Checked: false, SendBack: true, Text: "no file was saved" }, "A claim with no change is sent back");
        Check(await Judge(Act, "Here is how that works.", changed: []) is null && await Judge(Act, "Which file do you mean?", changed: three, exit: 0) is null, "No claim and no change, or a question back, has no label");
    }

    private static async Task Chat(string root)
    {
        Check(ProofOfWork.Claims("**Done.** I made it.") && ProofOfWork.Claims("I've sent the email.") && ProofOfWork.Claims("I saved it"), "Plain claims are seen");
        Check(!ProofOfWork.Claims("Here is a draft:\n\nI sent the files yesterday."), "A drafted email saying \"I sent\" is not a claim");
        Check(await Judge(Talk, "Done.", Session(Talk)) is null && await Judge(Talk, "Hello!", Session(Talk)) is null, "Plain talk gets no label");
        Check(await Judge(Act, "Done.", Session(Act)) is { Checked: false, SendBack: true, Text: "nothing was changed" }, "A claim with no action is sent back");
        Check(await Judge(Act, "Done.", await Used(Act, "terminal_run")) is { Checked: true, Text: "ran 1 command" }, "A command that worked is Checked");
        Check(await Judge(Act, "Done.", await Used(Act, "terminal_run", "Error: terminal command failed.")) is { Checked: false }, "A failed command is not Checked");
        var after = await Used(Act, "terminal_run");
        await after.CallAsync("terminal_read", [], CancellationToken.None);
        Check((await Judge(Act, "Done.", after))!.Checked, "A read after a command keeps it Checked");

        var declined = await Used(Act, "terminal_run", "Error: the user declined. Do not retry the same action.");
        Check(declined.Declined && await Judge(Act, "Done.", declined) is { Checked: false, SendBack: false, Text: "an action was refused" }, "A refused action is Not proven and never sent back");

        var browse = Act with { Terminal = false, Browser = true };
        Check(await Judge(browse, "Done.", await Used(browse, "browser_open")) is null, "Opening a page is all a browse task asks for");
        Check(await Judge(browse, "I've sent it.", await Used(browse, "browser_open")) is { Checked: false }, "Saying something was sent after only opening a page is Not proven");
        Check(await Judge(browse, "The page says hello.", await Used(browse, "browser_read")) is null, "Reading alone has no label");
        Check(await Judge(browse, "Done.", await Used(browse, "browser_click")) is { Checked: false, SendBack: false }, "A claim after clicks is Not proven");

        var own = Session(Act);
        WorkspaceSession.Current.Value = own;
        AgentActivity.FromClaude(JsonSerializer.SerializeToElement(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", name = "mcp__gmail__send" } } } }));
        Check(own is { OwnCalls: 1, Unrepeatable: true } && await Judge(Act, "Done.", own) is { Checked: false, SendBack: false }, "A connector of the agent's own is Not proven, not sent back");
        var ours = Session(Act);
        WorkspaceSession.Current.Value = ours;
        AgentActivity.FromCodex(JsonSerializer.SerializeToElement(new { type = "mcpToolCall", server = DeckTools.Server, tool = "terminal_run" }));
        Check(ours is { OwnCalls: 0, NativeCalls: 1 }, "AgentDeck's own tools are not counted as the agent's own");
        WorkspaceSession.Current.Value = null;

        var file = Path.Combine(root, "got.txt");
        File.WriteAllText(file, "hello");
        var get = Act with { Terminal = false, Download = true };
        Check(await Judge(get, "Done.", Session(get)) is { SendBack: true, Text: "no verified file was saved" }, "A missing download is sent back");
        var saved = await Used(get, "download_file");
        saved.RecordDownload(new VerifiedDownload(file, 5, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hello"u8)), "text/plain", 0));
        Check((await Judge(get, "Done.", saved))!.Checked, "A verified download is Checked");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(await Judge(get, "Done.", saved) is { Checked: false, SendBack: false }, "A locked file is never Checked");
        File.WriteAllText(file, "other");
        var edited = await Judge(get, "Done.", saved);
        Check(edited is { Checked: false, SendBack: false } && !edited.Text.Contains(root), "An edited file is never Checked, and the label holds no path");
        var document = Act with { Terminal = false, Document = true };
        Check(await Judge(document, "Done.", Session(document)) is { SendBack: true, Text: "the document was not saved" }, "A missing document is sent back");
        var picture = Act with { Terminal = false, ImageGeneration = true };
        Check(await Judge(picture, "Done.", Session(picture)) is { SendBack: true, Text: "no picture was attached" }, "A missing picture is sent back");
    }

    private static void Own(WorkspaceSession session, string tool, object input)
    {
        WorkspaceSession.Current.Value = session;
        AgentActivity.FromClaude(JsonSerializer.SerializeToElement(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", name = tool, input } } } }));
        WorkspaceSession.Current.Value = null;
    }

    private static async Task Reviewed(string root)
    {
        // Allow-list: only reads and writes inside the project leave work that may go back.
        var engine = Session(Act);
        engine.Began();
        Check(!ProofOfWork.MaySendBack(engine, Agent.Ultron), "A tool an engine ran by itself is never run again");
        var reads = new WorkspaceSession { Needs = Act, Root = root, Invoke = (_, _, _) => Task.FromResult("ok") };
        Own(reads, "Read", new { file_path = Path.Combine(root, "a.txt") });
        Own(reads, "Edit", new { file_path = Path.Combine(root, "a.txt") });
        Check(ProofOfWork.MaySendBack(reads, Agent.Claude), "Reads and file writes inside the project may go back");
        foreach (var (tool, input, what) in new (string, object, string)[] { ("Bash", new { command = "deploy" }, "A command"), ("SomethingNew", new { }, "A tool nobody knows"),
            ("Write", new { file_path = "C:\\elsewhere\\x.txt" }, "A write outside the project") })
        {
            var other = new WorkspaceSession { Needs = Act, Root = root, Invoke = (_, _, _) => Task.FromResult("ok") };
            Own(other, tool, input);
            Check(!ProofOfWork.MaySendBack(other, Agent.Claude) && await Judge(Act, "Done.", other, changed: []) is { Checked: false, SendBack: false }, what + " rules out sending back, with no file changed too");
        }
        var mixed = await Used(Act, "terminal_run");
        Own(mixed, "Bash", new { command = "rm out" });
        Check(await Judge(Act, "Done.", mixed) is { Checked: false }, "Not Checked when the agent changed things itself afterwards");

        var mail = Act with { Terminal = false, Communications = true };
        var refused = new WorkspaceSession { Needs = mail, Invoke = (_, a, _) => Task.FromResult(a["action"]!.ToString() == "send" ? "Error: the user declined. Do not retry the same action." : "1 message") };
        await refused.CallAsync("communications", new JsonObject { ["service"] = "email", ["action"] = "read" }, CancellationToken.None);
        Check(refused.Actions.Length == 0 && await Judge(mail, "Done.", refused) is { Checked: false }, "Reading the inbox is not an action");
        await refused.CallAsync("communications", new JsonObject { ["service"] = "email", ["action"] = "send" }, CancellationToken.None);
        await refused.CallAsync("terminal_run", [], CancellationToken.None).ContinueWith(_ => { });
        Check(await Judge(mail, "I've sent it.", refused) is { Checked: false, Text: "an action was refused" }, "A refused send is never Checked");
        var web = Act with { Terminal = false, Browser = true };
        Check(await Judge(web, "The form was submitted.", await Used(web, "browser_click")) is { Checked: false }, "A click is never Checked, whatever the answer says");
        var keys = Session(Act with { Connector = true });
        await keys.CallAsync("key_request", [], CancellationToken.None);
        Check(keys.Actions.Length == 0, "Asking for a key is not an action");

        Check((await Judge(Act, "Done.", changed: ["login.spec.ts"], exit: 0))!.Text.Contains("login.spec.ts") &&
            (await ProofOfWork.CheckAsync(new(Act, "Done.", Changed: ["tools/verify.ps1"], CheckExit: 0, Check: "powershell -File tools\\verify.ps1"), CancellationToken.None))!.Text.Contains("verify.ps1"),
            "Spec files and the check's own script are named");

        var get = Act with { Terminal = false, Download = true, Browser = true };
        var file = Path.Combine(root, "after-click.txt");
        File.WriteAllText(file, "hello");
        var clicked = new WorkspaceSession { Needs = get, Invoke = (name, _, _) => Task.FromResult(name == "download_file" ? "Error: that link is dead." : "ok") };
        await clicked.CallAsync("browser_click", [], CancellationToken.None);
        await clicked.CallAsync("download_file", [], CancellationToken.None);
        Check(await Judge(get, "I couldn't download it.", clicked) is { Checked: false, SendBack: false }, "An honest failure is not sent back");
        clicked.RecordDownload(new VerifiedDownload(file, 5, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hello"u8)), "text/plain", 0));
        Check(await Judge(get, "Done.", clicked) is { Checked: true, Text: "saved 1 download" }, "A verified file stays Checked after a click and a failed tool");
    }

    private static void Turns(string root)
    {
        var copy = Path.Combine(root, "copy");
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "earlier.txt"), "1");
        var before = ProofOfWork.Snapshot(copy, ["earlier.txt"]);
        Check(ProofOfWork.ChangedSince(before, copy, ["earlier.txt"]) is [], "A file an earlier turn changed does not count again");
        File.WriteAllText(Path.Combine(copy, "new.txt"), "2");
        Check(ProofOfWork.ChangedSince(before, copy, ["earlier.txt", "new.txt"]) is ["new.txt"], "Only this turn's file counts");
        File.Delete(Path.Combine(copy, "earlier.txt"));
        Check(ProofOfWork.ChangedSince(before, copy, []) is ["earlier.txt"], "Removing an earlier file counts");
        using (new FileStream(Path.Combine(copy, "new.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(ProofOfWork.Snapshot(copy, ["new.txt"]) is null && ProofOfWork.ChangedSince(before, copy, ["new.txt"]) is null && ProofOfWork.ChangedSince(null, copy, []) is null,
                "A file that cannot be read leaves the turn unknown");
    }

    private static async Task SendBack()
    {
        var idle = Session(Act);
        Check(ProofOfWork.MaySendBack(idle, Agent.Codex) && !ProofOfWork.MaySendBack(idle, Agent.Gemini), "Only agents that can act are sent back");
        idle.SentBack = true;
        Check(!ProofOfWork.MaySendBack(idle, Agent.Codex), "Work is sent back once at most");
        Check(!ProofOfWork.MaySendBack(await Used(Act, "terminal_run", "Error: terminal command failed."), Agent.Codex), "Never after a command, which might repeat");
        Check(!ProofOfWork.MaySendBack(Session(Act with { Connector = true }), Agent.Codex) && !ProofOfWork.MaySendBack(Session(Act with { Communications = true }), Agent.Codex)
            && !ProofOfWork.MaySendBack(Session(Act with { Desktop = true }), Agent.Codex), "Never for connectors, messages or the screen");
        var nudged = Session(Act);
        WorkspaceSession.Current.Value = nudged;
        var replies = 0;
        try
        {
            await LocalWorkspace.RunAsync(new LocalModel("scripted", ["completion", "tools"], Source: "test"), "run it", [], _ => { }, CancellationToken.None,
                (_, _, _, _) => { replies++; return Task.FromResult((JsonSerializer.SerializeToElement(new { content = "Done." }), (int?)0, (int?)0)); });
        }
        catch (UnexecutedToolTaskException) { }
        finally { WorkspaceSession.Current.Value = null; }
        Check(replies == 2 && nudged.SentBack, "A local model already nudged is not sent back a second time");
    }

    private static void Git(string root, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" }.Concat(args)) start.ArgumentList.Add(a);
        using var git = System.Diagnostics.Process.Start(start)!;
        git.WaitForExit();
        if (git.ExitCode != 0) throw new InvalidOperationException("git " + args[0] + " failed");
    }
    private static string Repo(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "calc.txt"), "2 + 3 = 6\n");
        Git(folder, "init", "-q", "-b", "main"); Git(folder, "add", "-A"); Git(folder, "commit", "-q", "-m", "first");
        return folder;
    }

    // A team job's retry, with a scripted model: nothing is started and nothing is asked of a real one.
    private static async Task Team(string root)
    {
        var project = Repo(Path.Combine(root, "team"));
        var head = await GitWorkspace.HeadCommitAsync(project, CancellationToken.None);
        async Task<(int Turns, TeamWorkResult? Result)> Job(string first, string second, Action<CancellationTokenSource>? during = null, int stopAt = 0)
        {
            var folder = Path.Combine(root, "team-jobs-" + Guid.NewGuid().ToString("N"));
            var request = TeamWorkers.Send(folder, "01020304", "02030405", "Fix calc.txt", MeshJobKind.Code, head);
            using var stop = new CancellationTokenSource();
            var turns = 0;
            try
            {
                await MeshCode.RunAsync(folder, request, "02030405", project, Path.Combine(folder, "trees"), "git grep -q good -- calc.txt",
                    new LocalModel("scripted", ["completion", "tools"], Source: "test"), _ => { }, stop.Token, (_, messages, _, _) =>
                    {
                        object message = new { content = "Summary " + turns };
                        if (messages.Count() == 2)
                        {
                            if (++turns == stopAt) during!(stop);
                            message = new { content = "", tool_calls = new[] { new { function = new { name = "write_file", arguments = new { path = "calc.txt", content = turns == 1 ? first : second } } } } };
                        }
                        return Task.FromResult((JsonSerializer.SerializeToElement(message), (int?)0, (int?)0));
                    });
            }
            catch (OperationCanceledException) { }
            return (turns, TeamWorkers.Result(folder, request));
        }
        var (turns, result) = await Job("bad", "good");
        Check(turns == 2 && result is { ValidationExit: 0, Edits: [{ Text: "good" }] }, "A team job whose check fails goes back exactly once, and a passing retry is kept");
        (turns, result) = await Job("good", "unused");
        Check(turns == 1 && result is { ValidationExit: 0 }, "A passing team job is not sent back");
        (turns, result) = await Job("bad", "worse");
        Check(turns == 2 && result is { State: MeshJobState.Completed, Edits: [{ Text: "bad" }] } && result.Text.Contains("Not proven here"), "A retry that still fails keeps the first result and edits");
        (turns, result) = await Job("bad", "worse", _ => throw new InvalidOperationException("model crashed"), 2);
        Check(turns == 2 && result is { State: MeshJobState.Completed, Edits: [{ Text: "bad" }] } && result.Text.Contains("Not proven here"), "A retry that errors keeps the first result and edits");
        (turns, result) = await Job("bad", "worse", stop => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }, 2);
        Check(turns == 2 && result is { Edits: [{ Text: "bad" }] } && result.Text.Contains("Not proven here"), "A retry that runs out of time keeps the first result and edits");
        (turns, result) = await Job("bad", "good", stop => stop.Cancel(), 1);
        Check(turns == 1 && result is null, "After Stop a team job is not sent back");
    }

    // The chat composer, a Build run and a project task, in a real window that is never shown, with stand-ins for every agent.
    private static void Window()
    {
        TestWindow.IdlePc();
        var folder = Directory.CreateTempSubdirectory("agentdeck-proof-window-").FullName;
        var log = Path.Combine(folder, "stand-in.log");
        var transport = Coordinator.Transport;
        var calls = 0;
        var during = "";
        MainWindow? shown = null;
        NativeAgent.StandIn = _ => (Environment.ProcessPath!, ["--native-stand-in", "claude", log]);
        Coordinator.Transport = (_, _, _, _, _) =>
        {
            calls++;
            if (during == "action") WorkspaceSession.Current.Value!.Began();
            if (during == "stop") shown!.Invoke("StopRun", "chat");
            return Task.FromResult(new AgentResult("Done.", 1, 1));
        };
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                shown = window;
                var said = () => window.Field<System.Collections.IList>("entries").Cast<Entry>().ToArray();
                void Open(string id, string root)
                {
                    window.SetProjectsForTests(new Project(id, id, root, ""));
                    window.Field<System.Collections.IList>("entries").Clear();
                    ((Panel)window.FindName("Conversation")).Children.Clear();
                }
                async Task Send(string words, string mode, bool stopAtCard = false)
                {
                    calls = 0; File.Delete(log);
                    window.Field("roster", mode == "Ask" ? new Roster(true, false, []) : new Roster(false, true, []));
                    ((ComboBox)window.FindName("RunMode")).SelectedItem = mode;
                    ((TextBox)window.FindName("Prompt")).Text = words;
                    var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                    clock.Tick += (_, _) => { if (stopAtCard && ((Panel)window.FindName("Conversation")).Children.OfType<Border>().Any()) window.Invoke("StopRun", window.Field<Project>("project").Id); };
                    clock.Start();
                    try { await ((Task)window.Invoke("SubmitPromptAsync")!).WaitAsync(TimeSpan.FromSeconds(40)); }
                    finally { clock.Stop(); }
                }
                string Shown() => ((TextBlock)window.FindName("ExecutionStatus")).Text + " | " + ((TextBlock)window.FindName("ComposerStatus")).Text + " | " + string.Join(" / ", said().Select(e => e.Author + ": " + e.Text));

                // A chat reply.
                Open("chat", Directory.CreateDirectory(Path.Combine(folder, "plain")).FullName);
                during = "";
                await Send("check git version", "Ask");
                Check(calls == 2 && said().Last(e => e.Route is not null).Proof is { Checked: false }, "A chat answer that did nothing is sent back exactly once", () => calls + ": " + Shown());
                Open("chat", Path.Combine(folder, "plain")); during = "action";
                await Send("check git version", "Ask");
                Check(calls == 1, "A chat run is not sent back after an action", () => calls + ": " + Shown());
                Open("chat", Path.Combine(folder, "plain")); during = "stop";
                await Send("check git version", "Ask");
                Check(calls == 1, "A chat run is not sent back after Stop", () => calls + ": " + Shown());
                during = "";

                // A Build run with a stand-in Claude Code.
                int Prompts() => File.Exists(log) ? File.ReadAllLines(log).Count(l => l.StartsWith("prompt ")) : 0;
                var repo = Repo(Path.Combine(folder, "build"));
                Open("build", repo);
                await Send("Fix the sum in calc.txt DO:claim", "Full");
                Check(Prompts() == 2, "A Build run that changed nothing is sent back exactly once", () => Prompts() + ": " + Shown());
                await Send("Fix the sum in calc.txt DO:claim,ran", "Full");
                Check(Prompts() == 1 && said().Last(e => e.Route is not null).Proof is { Checked: false, SendBack: false }, "A Build run is not sent back after a command", () => Prompts() + ": " + Shown());
                await Send("Fix the sum in calc.txt DO:question,claim", "Full", stopAtCard: true);
                Check(Prompts() == 1, "A stopped Build run is not sent back", () => Prompts() + ": " + Shown());
                Open("turns", Repo(Path.Combine(folder, "turns")));
                await Send("Fix the sum in calc.txt DO:edit", "Full");
                await Send("Now explain calc.txt DO:nothing", "Full");
                Check(said().Last(e => e.Route is not null).Proof is null, "A question in a Build chat with earlier changes gets no label", Shown);

                // A project task.
                var owner = new Project("team-step", "Step", Path.Combine(folder, "plain"), "");
                window.SetProjectsForTests(owner);
                async Task<(int Calls, bool SentBack)> Step(System.Collections.Concurrent.ConcurrentDictionary<string, MainWindow.StepState> states)
                {
                    calls = 0;
                    var step = new ObjectiveStep(new WorkTask("t1", "check git version", "check git version", "done", [], "Running"), ObjectiveRole.Routine, 1);
                    var method = typeof(MainWindow).GetMethod("RunObjectiveStepAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    using var stop = new CancellationTokenSource();
                    var sent = false;
                    if (during == "stop") Coordinator.Transport = (_, _, _, _, _) => { calls++; stop.Cancel(); return Task.FromResult(new AgentResult("Done.", 1, 1)); };
                    try
                    {
                        await (Task<AgentResult>)method.Invoke(window, [owner, "run1", false, false, new ObjectiveProvider(Agent.Codex, "Codex"), step, "check git version", null,
                            new[] { step }, Activator.CreateInstance(method.GetParameters()[9].ParameterType), states, stop.Token])!;
                    }
                    catch (UnexecutedToolTaskException) { sent = true; }
                    catch (OperationCanceledException) { }
                    return (calls, sent);
                }
                var states = new System.Collections.Concurrent.ConcurrentDictionary<string, MainWindow.StepState>();
                var one = await Step(states);
                var two = await Step(states);
                Check(one.SentBack && !two.SentBack && two.Calls == 1, "A project task that did nothing is sent back exactly once");
                during = "action";
                Check(!(await Step(new())).SentBack, "A project task is not sent back after an action");
                during = "stop";
                Check(!(await Step(new())).SentBack, "A stopped project task is not sent back");
            }, new Settings(ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, UpdateNotify: false, AutoSkills: false), limit: TimeSpan.FromMinutes(3));
        }
        finally
        {
            NativeAgent.StandIn = null; Coordinator.Transport = transport;
            try { foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Saved()
    {
        var run = JsonSerializer.Deserialize<RunRecord>("""{"Id":"1","Project":"p","Objective":"o","Status":"Completed","Updated":"2026-01-01T00:00:00Z"}""")!;
        var entry = JsonSerializer.Deserialize<Entry>("""{"Author":"Codex","Text":"Done","Attachments":[]}""")!;
        var step = JsonSerializer.Deserialize<ObjectiveStep>("""{"Task":{"Id":"a","Title":"t","Objective":"o","Acceptance":"c","DependsOn":[],"Status":"Done"},"Role":1}""")!;
        Check(run.Proof is null && entry.Proof is null && step.Proof is null, "Records saved before proof of work still load");
        var json = JsonSerializer.Serialize(entry with { Proof = new(true, "ran 1 command") });
        Check(!json.Contains("Label") && JsonSerializer.Deserialize<Entry>(json)!.Proof is { Checked: true, Label: "Checked: ran 1 command" }, "A saved proof loads again");
    }
}
