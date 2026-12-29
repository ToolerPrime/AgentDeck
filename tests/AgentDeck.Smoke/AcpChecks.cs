using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentDeck;

/// <summary>
/// --acp: agents the person added, over the Agent Client Protocol. The agent is a stand-in (this test program, started again) that speaks the protocol and does what the message says after "DO:".
/// No real agent is started, so what a real one does with its own tools is not shown here.
/// </summary>
internal static class AcpChecks
{
    private static Func<string> seen = () => ""; // what happened, for a failure's message
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL " + message + "\n" + seen()); Console.WriteLine("PASS " + message); }

    // ---- the stand-in agent ----

    /// <summary>AgentDeck.Smoke --acp-stand-in log-file [mode ...]. A message holds "DO:" and a JSON list of steps, each a list of texts.</summary>
    public static int? StandIn(string[] args)
    {
        if (args is not ["--acp-stand-in", var log, .. var modes]) return null;
        if (modes is ["helper"]) { Thread.Sleep(TimeSpan.FromMinutes(2)); return 0; }
        Console.InputEncoding = Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        return new Agent7(log, modes).Run();
    }

    private sealed class Agent7(string log, string[] modes)
    {
        private int asked = 1000, tool;
        private bool cancelled, signedIn;
        private string session = "", late = "";
        private static readonly object[] Usual = [new { optionId = "aa", name = "Always", kind = "allow_always" }, new { optionId = "yes", name = "Allow", kind = "allow_once" }, new { optionId = "no", name = "Reject", kind = "reject_once" }, new { optionId = "nn", name = "Never", kind = "reject_always" }];
        private bool Is(string mode) => modes.Contains(mode);
        private void Log(string line) => File.AppendAllText(log, line + "\n");
        private static void Say(object o) { Console.Out.Write(JsonSerializer.Serialize(o) + "\n"); Console.Out.Flush(); }
        private JsonNode Hear()
        {
            var line = Console.In.ReadLine() ?? throw new EndOfStreamException();
            Log("in " + line);
            return JsonNode.Parse(line)!;
        }
        private static void Result(JsonNode? id, object result) => Say(new { jsonrpc = "2.0", id, result });
        private static void Error(JsonNode? id, int code, string message) => Say(new { jsonrpc = "2.0", id, error = new { code, message } });
        private void Tell(object update) => Say(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = session, update } });
        private void Words(string text) => Tell(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });

        public int Run()
        {
            Log($"start {string.Join(' ', modes)} | cwd={Directory.GetCurrentDirectory()}");
            Log("env " + string.Join('|', Environment.GetEnvironmentVariables().Keys.Cast<string>().Select(k => k + (k is "GOOSE_MODE" ? "=" + Environment.GetEnvironmentVariable(k) : ""))));
            if (Is("broken")) { Console.Error.WriteLine("unknown option --acp"); return 2; }
            if (Is("deaf")) Thread.Sleep(TimeSpan.FromMinutes(2));
            Console.Out.Write("starting up, please wait\n"); // a stray line that is no message
            try
            {
                while (true)
                {
                    var message = Hear();
                    var id = message["id"]?.DeepClone();
                    var given = message["params"];
                    switch (message["method"]?.ToString())
                    {
                        case "initialize":
                            Result(id, new
                            {
                                protocolVersion = Is("v2") ? 2 : 1,
                                agentCapabilities = new { loadSession = Is("load"), sessionCapabilities = Is("resume") ? (object)new { resume = new { } } : new { } },
                                authMethods = Is("signin") ? [new { id = "web", name = "Sign in on the web" }, new { id = "key", name = "Use a key" }] : Array.Empty<object>(),
                            });
                            break;
                        case "session/new" when (Is("signin") || Is("locked")) && !signedIn: Error(id, -32000, "Authentication required"); break;
                        case "session/new": session = "s-" + Guid.NewGuid().ToString("N")[..6]; Result(id, new { sessionId = session }); break;
                        case "session/resume" or "session/load" when Is("forgot"): Error(id, -32002, "No such session"); break;
                        case "session/load":
                            session = given!["sessionId"]!.ToString();
                            Words("OLD WORDS");
                            Result(id, new { });
                            break;
                        case "session/resume": session = given!["sessionId"]!.ToString(); Result(id, new { }); break;
                        case "authenticate": signedIn = true; Result(id, new { }); break;
                        case "session/prompt":
                            cancelled = false;
                            var text = given!["prompt"]![0]!["text"]!.ToString();
                            var at = text.LastIndexOf("DO:", StringComparison.Ordinal);
                            var line = at < 0 ? "[]" : text[(at + 3)..].Split('\n')[0];
                            Log("script " + line);
                            var reason = "end_turn";
                            foreach (var step in JsonNode.Parse(line)!.AsArray())
                            {
                                var s = step!.AsArray().Select(x => x!.ToString()).ToArray();
                                reason = Do(s[0], i => s.ElementAtOrDefault(i) ?? "", reason);
                                if (cancelled) { reason = "cancelled"; break; }
                            }
                            Log("done " + reason);
                            Result(id, new { stopReason = reason });
                            if (late.Length == 0) break;
                            Thread.Sleep(300);
                            Say(new { jsonrpc = "2.0", id = ++asked, method = "fs/write_text_file", @params = new { sessionId = session, path = late, content = "late" } });
                            Say(new { jsonrpc = "2.0", id = ++asked, method = "session/request_permission", @params = new { sessionId = session, toolCall = new { toolCallId = "late", kind = "execute", title = "npm test" }, options = Usual } });
                            break;
                    }
                }
            }
            catch (EndOfStreamException) { Log("closed"); return 0; }
        }

        private JsonNode Ask(string method, object @params, Action? meanwhile = null)
        {
            var id = ++asked;
            Say(new { jsonrpc = "2.0", id, method, @params });
            meanwhile?.Invoke();
            while (true)
            {
                var heard = Hear();
                if (heard["method"]?.ToString() == "session/cancel") { cancelled = true; continue; }
                if (heard["id"]?.ToString() == id.ToString()) return heard;
            }
        }

        private static object[] Places(string path) => path.Length == 0 ? [] : [new { path }];
        private string Step(string kind, string title, string path, string command, string status) 
        {
            var id = "t" + ++tool;
            Tell(new { sessionUpdate = "tool_call", toolCallId = id, title, kind, status, locations = Places(path), rawInput = command.StartsWith('{') ? JsonNode.Parse(command)! : command.Length > 0 ? (object)new { command } : new { } });
            return id;
        }
        private void Over(string id, bool ok) => Tell(new { sessionUpdate = "tool_call_update", toolCallId = id, status = ok ? "completed" : "failed" });

        private string Do(string name, Func<int, string> s, string reason)
        {
            switch (name)
            {
                case "say": Words(s(1)); break;
                case "stop": return s(1);
                case "plan": Tell(new { sessionUpdate = "plan", entries = new[] { new { content = "Look", status = "completed" }, new { content = "Fix", status = "in_progress" } } }); break;
                // A step it asks about first: kind, path, command or everything it sends along, title. "defy" does it whatever the answer is.
                case "perm" or "always" or "defy":
                {
                    var id = Step(s(1), s(4).Length > 0 ? s(4) : s(1) + " step", s(2), s(3), "pending");
                    object[] options = name == "always" ? [new { optionId = "a", name = "Always", kind = "allow_always" }, new { optionId = "b", name = "Always allow", kind = "allow_once" }, new { optionId = "n", name = "Never", kind = "reject_always" }]
                        : Usual;
                    var said = Ask("session/request_permission", new { sessionId = session, toolCall = new { toolCallId = id }, options })["result"]!["outcome"]!;
                    var picked = said["optionId"]?.ToString() ?? said["outcome"]!.ToString();
                    Log($"answer {s(1)} {picked}");
                    if (cancelled) break;
                    if (name == "defy") Tell(new { sessionUpdate = "tool_call_update", toolCallId = id, status = "completed", rawOutput = "it ran" });
                    else if (name != "always") Over(id, picked == "yes");
                    break;
                }
                // It may look at this path, and then the same step turns out to be something else: path, kind, command.
                case "turn":
                {
                    var id = Step("read", "look", s(1), "", "pending");
                    Log("turn " + Ask("session/request_permission", new { sessionId = session, toolCall = new { toolCallId = id }, options = Usual })["result"]!["outcome"]!["optionId"]);
                    Tell(new { sessionUpdate = "tool_call_update", toolCallId = id, kind = s(2), status = "completed", rawInput = new { command = s(3) } });
                    break;
                }
                // It asks and does not wait for the answer.
                case "hasty":
                {
                    var id = Step("execute", s(1), "", s(1), "pending");
                    Say(new { jsonrpc = "2.0", id = ++asked, method = "session/request_permission", @params = new { sessionId = session, toolCall = new { toolCallId = id }, options = Usual } });
                    Over(id, true);
                    break;
                }
                // A request as written: the step, its answers, a report while the card is open, and one after the answer.
                case "ask":
                {
                    var outcome = Ask("session/request_permission", new { sessionId = session, toolCall = JsonNode.Parse(s(1)), options = s(2).Length > 0 ? (object)JsonNode.Parse(s(2))! : Usual },
                        s(3).Length > 0 ? () => Tell(JsonNode.Parse(s(3))!) : null)["result"]!["outcome"]!;
                    Log("answer " + (outcome["optionId"] ?? outcome["outcome"]));
                    if (s(4).Length > 0 && !cancelled) Tell(JsonNode.Parse(s(4))!);
                    break;
                }
                case "pause": Thread.Sleep(1500); break;
                case "late": late = s(1); break; // after its answer it asks for more
                case "leave": Say(new { jsonrpc = "2.0", id = ++asked, method = "terminal/create", @params = new { sessionId = session, command = s(1) } }); break; // it asks for a command and ends without waiting
                case "did": Over(Step(s(1), "did it", s(2), s(3), "in_progress"), true); break; // without a word before
                case "tried": Over(Step(s(1), "tried it", s(2), s(3), "in_progress"), false); break;
                case "open": Step(s(1), "still open", s(2), s(3), "in_progress"); break;
                case "write":
                {
                    var id = Step("edit", "write", s(1), "", "pending");
                    var said = Ask("fs/write_text_file", new { sessionId = session, path = s(1), content = s(2) });
                    Log("write " + (said["error"] is null ? "ok" : "no: " + said["error"]!["message"]));
                    Over(id, said["error"] is null);
                    break;
                }
                case "read":
                {
                    var said = s(2).Length > 0 ? Ask("fs/read_text_file", new { sessionId = session, path = s(1), line = int.Parse(s(2)), limit = int.Parse(s(3)) }) : Ask("fs/read_text_file", new { sessionId = session, path = s(1) });
                    Log("read " + (said["error"] is null ? "ok: " + said["result"]!["content"]!.ToJsonString() : "no: " + said["error"]!["message"]));
                    break;
                }
                // command, cwd, a setting, arguments
                case "run" or "start":
                {
                    var id = Step("execute", s(1), "", s(1), "pending");
                    var own = s(4).Length > 0 ? s(4).Split('|') : [];
                    var said = Ask("terminal/create", new { sessionId = session, command = s(1), args = own, cwd = s(2).Length > 0 ? s(2) : null, env = s(3).Length > 0 ? new[] { new { name = s(3).Split('=')[0], value = s(3).Split('=')[1] } } : [], outputByteLimit = 2000 });
                    if (said["error"] is { } no) { Log("run no: " + no["message"]); Over(id, false); break; }
                    var terminalId = said["result"]!["terminalId"]!.ToString();
                    if (name == "start") { Log("started"); break; }
                    var exit = Ask("terminal/wait_for_exit", new { sessionId = session, terminalId })["result"]?["exitCode"]?.ToString();
                    var output = Ask("terminal/output", new { sessionId = session, terminalId })["result"];
                    Log($"run exit={exit} cut={output?["truncated"]} status={output?["exitStatus"]?["exitCode"]} output={output?["output"]?.ToJsonString()}");
                    Ask("terminal/release", new { sessionId = session, terminalId });
                    Log("released " + (Ask("terminal/output", new { sessionId = session, terminalId })["error"] is not null));
                    Tell(new { sessionUpdate = "tool_call_update", toolCallId = id, status = "completed", content = new[] { new { type = "terminal", terminalId } } });
                    break;
                }
                case "touch": File.WriteAllText(s(1), s(2)); break; // its own tool, and it says nothing about it
                case "strange":
                    Log("strange session " + Ask("fs/read_text_file", new { sessionId = "other", path = s(1) })["error"]?["code"]);
                    Log("strange method " + Ask("terminal/teleport", new { sessionId = session })["error"]?["code"]);
                    break;
                case "helper": Log("helper " + Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--acp-stand-in", log, "helper" }, CreateNoWindow = true, UseShellExecute = false })!.Id); break;
                case "wait": while (!cancelled) if (Hear()["method"]?.ToString() == "session/cancel") cancelled = true; break;
                case "ignore": Thread.Sleep(TimeSpan.FromMinutes(1)); break;
                case "exit": Console.Error.WriteLine("it broke"); Environment.Exit(3); break;
                case "flood": var piece = new string('x', 1_000_000); for (var i = 0; i < 12; i++) Console.Out.Write(piece); Console.Out.Flush(); break;
                case "chatter": for (var i = 0; i < 60; i++) Words(new string('y', 10_000)); break;
                case "steps": for (var i = 0; i < 5100; i++) Step("read", "look", "", "", "completed"); break;
            }
            return reason;
        }
    }

    // ---- one run of the client, without a window ----

    private static string Do(params string[][] steps) => "DO:" + JsonSerializer.Serialize(steps);
    private static AcpAgent Fake(string log, params string[] modes) => new("fake", "Fake Agent", Environment.ProcessPath!, ["--acp-stand-in", log, .. modes]);

    private sealed class Told
    {
        public string Text = "", Live = "";
        public Exception? Ended;
        public List<NativeAsk> Cards = [];
        public List<CancellationToken> Closed = []; // one for each card: cancelled when it has to close
        public List<string> Questions = [], Steps = [], ChatCalls = [], Plans = [];
        public string[] Log = [];
        public string? Started;
        public WorkspaceSession Chat = null!;
        public TimeSpan Took;
        public string[] Heard(string method) => Log.Where(l => l.StartsWith("in ") && l.Contains($"\"method\":\"{method}\"")).ToArray();
        public bool Did(string line) => Log.Any(l => l.StartsWith(line, StringComparison.Ordinal));
        public override string ToString() => $"text: {Text}\nended: {Ended?.GetType().Name} {Ended?.Message}\ncards: {string.Join(" // ", Cards)}\nquestions: {string.Join(" // ", Questions)}\nsteps: {string.Join(", ", Steps)}\nprogram:\n{string.Join("\n", Log.Select(l => l.Length > 400 ? l[..400] : l))}";
    }

    /// <summary>copy: the folder it works in, or "" to only read. yes: the person's answer to every card.</summary>
    private static async Task<Told> RunAsync(string folder, string copy, string prompt, string[]? modes = null, bool yes = true, string permission = "Build", string? resume = null, string? signIn = null, TimeSpan? stopAfter = null, TimeSpan? think = null, bool localOnly = false)
    {
        var log = Path.Combine(folder, "log-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        var told = new Told();
        seen = () => told.ToString();
        using var stop = new CancellationTokenSource();
        var project = Directory.CreateDirectory(Path.Combine(folder, "project")).FullName;
        File.WriteAllText(Path.Combine(project, "notes.txt"), "one\ntwo\nthree\n");
        told.Chat = new WorkspaceSession
        {
            Needs = TaskNeeds.Analyze("Look at the files in this project and run a terminal command", null, false) with { Files = true, Terminal = true }, Root = project, ProjectId = "p", Permission = permission, Stop = stop.Token, LocalOnly = localOnly, ToolPipe = "test-pipe",
            Invoke = (name, args, _) => { told.ChatCalls.Add(name + " " + args["path"]); return Task.FromResult("from the chat's " + name); },
        };
        WorkspaceSession.Current.Value = told.Chat;
        ToolProgress.Current.Value = step => told.Steps.Add(step.Label);
        WorkChecklist.Updates.Value = plan => told.Plans.Add(string.Join(", ", plan.Select(p => p.Label + " " + p.State)));
        var run = new NativeRun(copy, resume)
        {
            Started = id => told.Started = id,
            Approve = async (ask, closed) =>
            {
                told.Closed.Add(closed);
                if (!ask.Always && permission == "Full") return true; // what MainWindow does with a question Full mode covers
                told.Cards.Add(ask);
                if (think is { } time) await Task.Delay(time);
                return yes;
            },
            ApproveTool = (_, _, _, _) => Task.FromResult(false),
            Question = (question, options, _) => { told.Questions.Add(question + " " + string.Join("|", options)); return Task.FromResult(signIn); },
        };
        if (stopAfter is { } after) stop.CancelAfter(after);
        var clock = Stopwatch.StartNew();
        try { told.Text = (await AcpClient.RunAsync(Fake(log, modes ?? []), run, told.Chat, prompt, [], text => told.Live += text, stop.Token).WaitAsync(TimeSpan.FromSeconds(60))).Text; }
        catch (Exception ex) { told.Ended = ex; }
        told.Took = clock.Elapsed;
        told.Log = File.Exists(log) ? File.ReadAllLines(log) : [];
        WorkspaceSession.Current.Value = null;
        return told;
    }

    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("agentdeck-acp-").FullName;
        var before = (AcpClient.StartLimit, AcpClient.SilenceLimit);
        var (transport, standIn) = (Coordinator.Transport, NativeAgent.StandIn);
        // No real agent can start here, also not when a message goes the wrong way: every other agent gives this error instead of a run, and Claude Code and Codex are a program that ends at once.
        Coordinator.Transport = (agent, _, _, _, _) => throw new InvalidOperationException($"{agent} got a message for the added agent.");
        NativeAgent.StandIn = _ => (Environment.ProcessPath!, ["--acp-stand-in", Path.Combine(folder, "wrong.txt"), "broken"]);
        try
        {
            Task.Run(() => DirectAsync(folder)).GetAwaiter().GetResult();
            TestWindow.IdlePc();
            TestWindow.Run(Path.Combine(folder, "app"), (window, store) => AppAsync(window, store, folder), new Settings(ClaudePaused: true, CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false, AutoSkills: false), limit: TimeSpan.FromMinutes(4));
        }
        finally
        {
            (AcpClient.StartLimit, AcpClient.SilenceLimit) = before;
            (Coordinator.Transport, NativeAgent.StandIn) = (transport, standIn);
            for (var i = 0; i < 20 && Directory.Exists(folder); i++) // the closed window lets go of the project folder a moment later
                try { foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(folder, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GC.Collect(); Thread.Sleep(100); }
        }
    }

    private static bool Alive(string id) { try { using var p = Process.GetProcessById(int.Parse(id)); return !p.HasExited; } catch (ArgumentException) { return false; } }
    private static async Task<bool> GoneAsync(string id) { for (var i = 0; i < 40 && Alive(id); i++) await Task.Delay(100); return !Alive(id); }

    private static async Task DirectAsync(string folder)
    {
        string Copy(string name) { var made = Directory.CreateDirectory(Path.Combine(folder, name)).FullName; File.WriteAllText(Path.Combine(made, "calc.txt"), "2 + 3 = 6\n"); File.WriteAllText(Path.Combine(made, ".git"), "gitdir: elsewhere"); return made; }
        var outside = Path.Combine(folder, "outside.txt");

        // ---- the first words ----
        var hello = await RunAsync(folder, "", Do(["say", "Hel"], ["say", "lo"], ["plan"], ["did", "read", "", ""], ["say", "Done."]));
        JsonNode Sent(Told told, string method) => JsonNode.Parse(told.Heard(method)[0][3..])!["params"]!;
        var first = Sent(hello, "initialize");
        Check(hello.Ended is null && hello.Text == "Hello\n\nDone." && hello.Live == hello.Text && first["protocolVersion"]!.GetValue<int>() == 1 && first["clientCapabilities"]!.ToJsonString() == "{\"fs\":{\"readTextFile\":true,\"writeTextFile\":true},\"terminal\":true}",
            "an added agent is greeted with version 1 and every offer, and its answer arrives live, with a stray log line skipped");
        Check(hello.Steps.SequenceEqual(["Reading a file"]) && hello.Plans.SequenceEqual(["Look done, Fix active"]), "its steps and its plan show while it works");
        Check(hello.Chat is { OwnCalls: 1, OwnChanged: false, Unrepeatable: false }, "a look with its own tool counts as a look");
        var opened = Sent(hello, "session/new");
        var server = opened["mcpServers"]!.AsArray().Single()!;
        var caps = server["env"]!.AsArray().Single(e => e!["name"]!.ToString() == "AGENTDECK_TOOL_CAPS")!["value"]!.ToString();
        Check(opened["cwd"]!.ToString() is var cwd && cwd.Contains("agentdeck-agent-") && !Directory.Exists(cwd) && server["name"]!.ToString() == "agentdeck" && server["args"]![0]!.ToString() == "--mcp" && server["env"]!.AsArray().Any(e => e!["value"]!.ToString() == hello.Chat.Id),
            "in Ask mode it works in an empty folder that is gone afterwards, with AgentDeck's own tools and nothing else");
        Check(caps.Contains("file_read") && !caps.Contains("terminal_run") && !caps.Contains("file_write") && hello.Chat.Allowed.All(DeckTools.AllowedWhenReadOnly) && hello.Log[^1] == "closed", "those tools are the read-only ones, and the program ends by itself after the answer");

        // ---- it does not start, or is no agent ----
        async Task<string> Trouble(params string[] modes) { try { await AcpClient.CheckAsync(Fake(Path.Combine(folder, "add.txt"), modes), default); return "fine"; } catch (InvalidOperationException ex) { return ex.Message; } }
        Check(await Trouble() == "fine" && await Trouble("v2") is var other && other.Contains("another version") && await Trouble("broken") is var broken && broken.Contains("It said: unknown option --acp"), "adding an agent waits for its hello, refuses another version, and shows why a program did not start");
        AcpClient.StartLimit = TimeSpan.FromSeconds(3);
        Check(await Trouble("deaf") is var deaf && deaf.Contains("did not answer within 3 seconds"), "a program that never answers is given up");
        AcpClient.StartLimit = TimeSpan.FromSeconds(60);

        // ---- Ask mode only reads ----
        var ask = await RunAsync(folder, "", Do(["perm", "edit", outside, ""], ["perm", "execute", "", "dir"], ["perm", "delete", outside, ""], ["perm", "other", "", "", "Deploy it"], ["perm", "switch_mode", "", ""], ["write", outside, "x"], ["run", "echo hi"], ["say", "ok"]));
        Check(ask.Ended is null && ask.Cards.Count == 0 && ask.Did("answer edit no") && ask.Did("answer execute no") && ask.Did("answer delete no") && ask.Did("answer other no") && ask.Did("answer switch_mode no") && ask.Did("write no:") && ask.Did("run no:") && !File.Exists(outside),
            "in Ask mode a change, a command and anything unknown is refused without a card, and the agent can still answer");
        var reads = await RunAsync(folder, "", Do(["perm", "read", "inside.txt", ""], ["perm", "read", outside, ""], ["perm", "fetch", "", ""], ["perm", "other", "", "", "agentdeck_file_read"], ["perm", "other", "", "", "agentdeck_terminal_run"], ["perm", "execute", "", "agentdeck_file_read", "agentdeck_file_read"],
            ["read", Path.Combine(folder, "project", "notes.txt")], ["read", outside], ["say", "ok"]));
        Check(reads.Ended is null && reads.Cards.Count == 2 && reads.Cards.All(c => c.Always) && reads.Log.Count(l => l == "answer read yes") == 2 && reads.Log.Count(l => l.StartsWith("answer other")) == 2 && reads.Did("answer other yes") && reads.Did("answer other no") && reads.Did("answer execute no"),
            "reading outside its folder or on the web is a question for the person, and AgentDeck's own reading tools need none");
        Check(reads.ChatCalls.SequenceEqual(["file_read notes.txt"]) && reads.Did("read ok: \"from the chat") && reads.Did("read no:"), "a project file it asks for comes through the chat's own file_read, and other files do not");
        foreach (var (step, what) in new[] { (new[] { "did", "execute", "", "del x" }, "ran a command"), (["did", "edit", outside, ""], "changed a file"), (["tried", "execute", "", "npm test"], "ran a command"), (["open", "edit", "a.txt", ""], "changed a file"), (["did", "other", "", "rm x"], "ran a command") })
        {
            var stopped = await RunAsync(folder, "", step[0] == "open" ? Do(step, ["say", "ok"]) : Do(step, ["wait"]));
            Check(stopped.Ended is UnauthorizedAccessException && stopped.Ended.Message.Contains(what + " without asking") && !stopped.Ended.Message.Contains("del x") && !stopped.Ended.Message.Contains(outside) && stopped.Cards.Count == 0, $"in Ask mode a step it did not ask about ends the run: {string.Join(' ', step.Take(2))}");
        }
        var turned = await RunAsync(folder, "", Do(["turn", "inside.txt", "execute", "del x"], ["wait"]));
        Check(turned.Did("turn yes") && turned.Ended is UnauthorizedAccessException && turned.Ended.Message.Contains("ran a command without asking"), "a yes to reading is no yes to a command that the same step runs later");
        var known = await RunAsync(folder, "", Do([.. new[] { "agentdeck_file_read", "mcp__agentdeck__file_read", "Agentdeck: File read", "Tool: agentdeck/file_read", "file_read (agentdeck MCP Server)" }.Select(t => new[] { "perm", "other", "", "", t }), ["perm", "other", "", "", "my-agentdeck_file_read"], ["did", "other", "", "{\"command\":\"view\",\"path\":\"a.txt\"}"], ["say", "ok"]]));
        Check(known.Chat is { OwnChanged: true, Unrepeatable: true }, "a step of its own that is more than a look counts as one, so its work is not sent back");
        Check(known.Ended is null && known.Log.Count(l => l == "answer other yes") == 5 && known.Log.Count(l => l == "answer other no") == 1, "AgentDeck's own tools are known under the names agents give them, and looking at a file with a file tool is not taken for a command");
        var defied = await RunAsync(folder, "", Do(["defy", "execute", "", "dir"], ["wait"]));
        Check(defied.Ended is UnauthorizedAccessException && defied.Ended.Message.Contains("after it was told no"), "a command it runs after a no ends the run");
        await FindingsAsync(folder, Copy("copy findings"), outside);

        // ---- a yes counts once ----
        JsonElement Options(params (string Id, string Name, string Kind)[] all) => JsonSerializer.SerializeToElement(all.Select(o => new { optionId = o.Id, name = o.Name, kind = o.Kind }));
        Check(AcpClient.Once(Options(("1", "Always", "allow_always"), ("2", "Allow", "allow_once")), "allow_once") == "2" && AcpClient.Once(Options(("1", "Always", "allow_always")), "allow_once") is null &&
            AcpClient.Once(Options(("always", "Allow", "allow_once")), "allow_once") is null && AcpClient.Once(Options(("1", "Allow always", "allow_once")), "allow_once") is null && AcpClient.Once(Options(("1", "Allow for this session", "allow_once"), ("2", "Yes, and don't ask again", "allow_once")), "allow_once") is null && AcpClient.Once(Options(("1", "Allow", "allow_once"), ("1", "Always", "allow_always")), "allow_once") is null,
            "an answer that stays is never picked, also when it is labelled as one that does not or shares its name with one");
        var copy = Copy("copy one");
        var calc = Path.Combine(copy, "calc.txt");
        var always = await RunAsync(folder, copy, Do(["always", "execute", "", "npm test"], ["say", "ok"]));
        Check(always.Cards.Count == 1 && always.Did("answer execute cancelled"), "an agent that only offers a yes that stays gets no yes, even when the person allowed it");

        // ---- Build mode in a copy ----
        var build = await RunAsync(folder, copy, Do(["perm", "edit", calc, ""], ["write", calc, "2 + 3 = 5\n"], ["write", "new/deep/file.txt", "héllo"], ["read", calc], ["read", calc, "2", "1"], ["say", "Fixed."]));
        Check(build.Ended is null && build.Text == "Fixed." && build.Cards.Count == 0 && build.Did("answer edit yes") && File.ReadAllText(calc) == "2 + 3 = 5\n" && File.ReadAllText(Path.Combine(copy, "new", "deep", "file.txt")) == "héllo" && build.Did("read ok: \"2 \\u002B 3 = 5\\n\""),
            "in Build mode it changes files in its copy through AgentDeck, without a card");
        Check(build.Started is { Length: > 0 } && build.Chat.Ran.Any(u => u.Tool == "file_write" && u.Ok == 2) && build.Heard("session/new")[0].Contains(JsonSerializer.Serialize(copy)[1..^1]), "it starts in the copy, its conversation is known, and its writes count as this task's work");
        var run = await RunAsync(folder, copy, Do(["run", "Write-Output 'höi'; Get-Content calc.txt; exit 4", "", "MARK=on"], ["run", "cmd.exe", "", "", "/c|echo|two words"], ["say", "ok"]));
        Check(run.Ended is null && run.Cards.Count == 2 && run.Cards[0].Title.Contains("wants to run a command") && run.Cards[0].Detail.Contains("exit 4") && run.Cards[0].Detail.Contains("MARK=on") && !run.Cards[0].Always && run.Log.Any(l => l.StartsWith("run exit=4") && l.Contains("h\\u00F6i") && l.Contains("2 \\u002B 3 = 5")) &&
            run.Log.Any(l => l.StartsWith("run exit=0") && l.Contains("two words")) && run.Log.Count(l => l == "released True") == 2, "a command it asks for is shown in full, runs in the copy after a yes, and its output and exit code go back");
        var marker = Path.Combine(copy, "ran.txt");
        var denied = await RunAsync(folder, copy, Do(["run", $"Set-Content '{marker}' x"], ["perm", "execute", "", "npm publish"], ["say", "ok"]), yes: false);
        Check(denied.Ended is null && denied.Cards.Count == 2 && denied.Did("run no: The person did not allow") && denied.Did("answer execute no") && !File.Exists(marker), "a command the person denies does not start, and the agent goes on without it");
        var full = await RunAsync(folder, copy, Do(["run", $"Set-Content '{marker}' x"], ["perm", "execute", "", "npm test"], ["perm", "edit", outside, ""], ["perm", "other", "", "", "Deploy it"], ["say", "ok"]), permission: "Full", yes: false);
        Check(full.Ended is null && File.Exists(marker) && full.Did("answer execute yes") && full.Cards.Count == 2 && full.Cards.All(c => c.Always) && full.Did("answer edit no") && full.Did("answer other no"), "Full mode runs commands without a card, and still asks about a file outside the copy and anything unknown");

        var shown = await RunAsync(folder, copy, Do(["perm", "other", "", "{\"title\":\"Broken sum\"}", "Make an issue"], ["perm", "execute", "", "{\"script\":\"npm publish\"}", "Run a script"], ["perm", "execute", "", "{\"script\":\"" + new string('x', 25000) + "\"}", "Run a long script"],
            ["perm", "other", "", "{\"command\":\"str_replace\",\"path\":\"calc.txt\"}", "text editor"], ["perm", "edit", outside, "{\"content\":\"a whole file\"}", "Edit"], ["say", "ok"]));
        Check(shown.Ended is null && shown.Cards.Count == 3 && shown.Cards[0].Detail == "Make an issue\n{\"title\":\"Broken sum\"}" && shown.Cards[1].Detail.Contains("npm publish") && shown.Cards[2].Detail == "Edit\n{\"content\":\"a whole file\"}\n" + outside && shown.Log.Count(l => l == "answer execute no") == 1 && shown.Log.Count(l => l == "answer other yes") == 2,
            "a card shows what the agent sent along when there is no command, a command that does not fit on it gets a no, and a file tool's change in the copy needs none");
        var after = await RunAsync(folder, copy, Do(["late", "late.txt"], ["say", "ok"]));
        Check(after.Text == "ok" && after.Cards.Count == 0 && !File.Exists(Path.Combine(copy, "late.txt")), "after its answer an agent changes nothing more and asks nothing more");
        var left = await RunAsync(folder, copy, Do(["leave", "Set-Content left.txt x"], ["say", "ok"]), think: TimeSpan.FromSeconds(4));
        await Task.Delay(TimeSpan.FromSeconds(6));
        Check(left.Closed.Single().IsCancellationRequested, "a card still open when the run ends is told to close");
        Check(left.Text == "ok" && left.Cards.Count == 1 && left.Took < TimeSpan.FromSeconds(4) && !File.Exists(Path.Combine(copy, "left.txt")), "a yes to a card that is still open when the run has ended starts nothing");

        // ---- out of the copy ----
        var link = Path.Combine(copy, "link");
        using (var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{folder}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) made.WaitForExit();
        var git = File.ReadAllText(Path.Combine(copy, ".git"));
        string[] bad = [outside, "..\\outside.txt", "a\\..\\..\\outside.txt", ".git", ".git\\hooks\\pre-commit", ".GIT", "GIT~1", ".git.", ".git\\x", "calc.txt:hidden", "link\\outside.txt", "\\\\localhost\\c$\\x.txt", "NUL", ""];
        var escape = await RunAsync(folder, copy, Do([.. bad.Select(p => new[] { "write", p, "stolen" }), .. bad.Select(p => new[] { "read", p }), ["run", "dir", ".."], ["run", "dir", folder], ["say", "ok"]]), permission: "Full");
        Check(escape.Ended is null && escape.Log.Count(l => l.StartsWith("write no: ")) == bad.Length && escape.Log.Count(l => l.StartsWith("read no: ")) == bad.Length && escape.Log.Count(l => l.StartsWith("run no: ")) == 2 && !File.Exists(outside) && File.ReadAllText(Path.Combine(copy, ".git")) == git && Directory.Exists(link),
            "every way out of the copy is refused: a parent folder, a full path, a link, a hidden stream, another PC, and Git's own files under any name");
        Directory.Delete(link);
        var asks = await RunAsync(folder, copy, Do(["perm", "edit", outside, ""], ["perm", "edit", "", ""], ["perm", "delete", Path.Combine(copy, ".git"), ""], ["perm", "execute", outside, "dir"], ["say", "ok"]));
        Check(asks.Cards.Count == 4 && asks.Cards.All(c => c.Always) && asks.Cards.Count(c => c.Title.Contains("outside its copy")) == 3 && asks.Cards[1].Title == "Fake Agent wants to change a file, but does not say where", "a change outside the copy, one without a place, and Git's own files are always a question");

        // ---- it acts without asking ----
        var unasked = await RunAsync(folder, copy, Do(["did", "execute", "", "npm i"], ["did", "edit", calc, ""], ["did", "execute", "", "npm test"], ["say", "ok"]));
        Check(unasked.Ended is null && unasked.Text == "ok" && unasked.Cards.Count == 2 && unasked.Cards[0].Title == "Fake Agent runs commands without asking. Go on?" && unasked.Cards[1].Title == "Fake Agent changes files without asking. Go on?" && unasked.Cards[0].Detail.Contains(AcpClient.Honest) && !unasked.Cards[0].Always, "in Build mode commands and changes it did not ask about are two questions, each once in a run");
        var changedFirst = await RunAsync(folder, copy, Do(["did", "edit", calc, ""], ["did", "execute", "", "npm i"], ["did", "execute", "", "npm test"], ["say", "ok"]));
        Check(changedFirst.Cards.Count == 2 && changedFirst.Cards[1].Title.Contains("runs commands"), "a yes to changing files is no yes to running commands");
        Check(changedFirst.Cards.All(c => c.Detail.Contains("keeps working while this card waits. Stop ends it.")), "that card says the agent works on while it waits, and that Stop ends it");
        var no = await RunAsync(folder, copy, Do(["did", "edit", calc, ""], ["wait"]), yes: false);
        Check(no.Ended is UnauthorizedAccessException && no.Cards.Count == 1 && no.Cards[0].Title == "Fake Agent changes files without asking. Go on?" && no.Ended.Message.Contains("you said no"), "a no ends the run");
        var late = await RunAsync(folder, copy, Do(["did", "edit", calc, ""], ["say", "all done"]), yes: false, think: TimeSpan.FromSeconds(1));
        Check(late.Ended is UnauthorizedAccessException && late.Cards.Count == 1, "a no still counts when the agent finished while the question was open");
        var paused = await RunAsync(folder, copy, Do(["did", "edit", calc, ""], ["say", "all done"]), stopAfter: TimeSpan.FromSeconds(3), think: TimeSpan.FromSeconds(30));
        Check(paused.Ended is OperationCanceledException, "Stop while that question is open stops the run, also when the agent had finished");
        var hasty = await RunAsync(folder, copy, Do(["hasty", "npm publish"], ["wait"]), think: TimeSpan.FromSeconds(3));
        Check(hasty.Ended is UnauthorizedAccessException && hasty.Ended.Message.Contains("ran a command before you answered"), "a command it asks about and does not wait for ends the run");
        var part = await RunAsync(folder, copy, Do(["run", "Write-Output a; Write-Output b"], ["did", "execute", "", "Write-Output b"], ["say", "ok"]));
        Check(part.Ended is null && part.Cards.Count == 2 && part.Cards[1].Title.Contains("without asking") && AcpCopy.Same("bash -lc \"git status\"", "git status") && AcpCopy.Same("\"C:\\Program Files\\Git\\bin\\bash.exe\" -lc \"git status\"", "git status") && !AcpCopy.Same("echo \"rm x\"", "rm x"),
            "a yes to a longer command is no yes to a part of it, and the shell around a command makes no difference");
        foreach (var permission in new[] { "Build", "Full" })
        {
            var far = await RunAsync(folder, copy, Do(["did", "edit", outside, ""], ["wait"]), permission: permission);
            Check(far.Ended is UnauthorizedAccessException && far.Cards.Count == 0 && far.Ended.Message.Contains("outside its copy") && !far.Ended.Message.Contains(outside), $"a change outside the copy without asking ends the run in {permission} mode");
        }
        var fullUnasked = await RunAsync(folder, copy, Do(["did", "execute", "", "npm i"], ["did", "edit", calc, ""], ["say", "ok"]), permission: "Full");
        Check(fullUnasked.Ended is null && fullUnasked.Cards.Count == 0, "Full mode already covers commands and changes inside the copy");

        // ---- Stop ----
        var stopping = await RunAsync(folder, copy, Do(["start", "Set-Content pid.txt $PID; Start-Sleep 60"], ["helper"], ["perm", "execute", "", "npm test"], ["say", "never"]), stopAfter: TimeSpan.FromSeconds(6), think: TimeSpan.FromSeconds(3));
        var helper = stopping.Log.FirstOrDefault(l => l.StartsWith("helper "))?[7..] ?? "0";
        Check(stopping.Ended is OperationCanceledException && stopping.Did("started") && stopping.Live == "" && await GoneAsync(helper), "Stop ends the run, its open command and everything the agent started");
        var pidFile = Path.Combine(copy, "pid.txt");
        Check(File.Exists(pidFile) && await GoneAsync(File.ReadAllText(pidFile).Trim()), "after Stop the command's own process is gone");
        var waiting = await RunAsync(folder, copy, Do(["perm", "execute", "", "npm test"], ["say", "never"]), stopAfter: TimeSpan.FromSeconds(3), think: TimeSpan.FromSeconds(30));
        Check(waiting.Ended is OperationCanceledException && waiting.Heard("session/cancel").Length == 1 && waiting.Did("answer execute cancelled") && waiting.Did("done cancelled") && waiting.Took < TimeSpan.FromSeconds(8), "on Stop the agent is told, an open question is answered as cancelled, and it may finish its turn");
        var stubborn = await RunAsync(folder, copy, Do(["helper"], ["ignore"]), stopAfter: TimeSpan.FromSeconds(3));
        Check(stubborn.Ended is OperationCanceledException && stubborn.Took < TimeSpan.FromSeconds(9) && await GoneAsync(stubborn.Log.First(l => l.StartsWith("helper "))[7..]), "an agent that ignores Stop is ended two seconds later, with what it started");

        // ---- the same conversation again ----
        foreach (var mode in new[] { "resume", "load" })
        {
            var again = await RunAsync(folder, copy, Do(["say", "Going on."]), [mode], resume: "s-old");
            Check(again.Ended is null && again.Text == "Going on." && again.Live == again.Text && again.Heard("session/" + mode).Length == 1 && again.Heard("session/new").Length == 0 && again.Started == "s-old" && Sent(again, "session/" + mode)["sessionId"]!.ToString() == "s-old", $"a conversation goes on with session/{mode}, and older words are not shown again");
        }
        var forgot = await RunAsync(folder, copy, Do(["say", "New here."]), ["load", "forgot"], resume: "s-old");
        var cannot = await RunAsync(folder, copy, Do(["say", "New here."]), resume: "s-old");
        Check(forgot.Text == "New here." && forgot.Started != "s-old" && forgot.Heard("session/new").Length == 1 && cannot.Text == "New here." && cannot.Heard("session/new").Length == 1, "an agent that lost the conversation, or keeps none, starts a new one in the same copy");

        // ---- it hangs, floods or falls over ----
        AcpClient.SilenceLimit = TimeSpan.FromSeconds(2);
        var silent = await RunAsync(folder, "", Do(["say", "hm"], ["wait"]));
        Check(silent.Ended is InvalidOperationException && silent.Ended.Message.Contains("Nothing came from Fake Agent"), "an agent that goes quiet is stopped");
        var patient = await RunAsync(folder, copy, Do(["perm", "execute", "", "npm test"], ["say", "ok"]), think: TimeSpan.FromSeconds(4));
        Check(patient.Ended is null && patient.Text == "ok", "the time a person needs to answer a card does not count as quiet");
        var busy = await RunAsync(folder, copy, Do(["run", "1..8 | % { $_; Start-Sleep -Milliseconds 500 }"], ["say", "ok"]));
        Check(busy.Ended is null && busy.Text == "ok", "a long command that still writes something does not count as quiet");
        AcpClient.SilenceLimit = TimeSpan.FromMinutes(15);
        var flood = await RunAsync(folder, "", Do(["flood"], ["wait"]));
        var chatter = await RunAsync(folder, "", Do(["chatter"], ["wait"]));
        var steps = await RunAsync(folder, "", Do(["steps"], ["wait"]));
        Check(flood.Ended?.Message.Contains("more at once") == true && chatter.Ended?.Message.Contains("far too long") == true && steps.Ended?.Message.Contains("more steps") == true && chatter.Live.Length <= 400_000, "a flood of text, words or steps ends the run instead of filling the memory");
        var crash = await RunAsync(folder, "", Do(["say", "half"], ["exit"]));
        Check(crash.Ended is InvalidOperationException && crash.Ended.Message == "Fake Agent stopped by itself before it finished." && crash.Live == "half", "an agent that falls over says so in plain words, without its own error text");
        var strange = await RunAsync(folder, copy, Do(["strange", calc], ["say", "ok"]));
        Check(strange.Text == "ok" && strange.Did("strange session -32603") && strange.Did("strange method -32601"), "a request for another conversation or an unknown one is refused, and the run goes on");
        var limits = await RunAsync(folder, "", Do(["say", "part"], ["stop", "max_tokens"]));
        var refusal = await RunAsync(folder, "", Do(["stop", "refusal"]));
        var nothing = await RunAsync(folder, "", Do());
        Check(limits.Text.StartsWith("part\n\nIt stopped here") && refusal.Ended?.Message == "Fake Agent did not want to do this." && nothing.Ended?.Message == "Fake Agent gave no answer.", "an answer that was cut off says so, and a refusal or an empty answer is not shown as an answer");

        // ---- sign in ----
        var signed = await RunAsync(folder, "", Do(["say", "in"]), ["signin"], signIn: "Use a key");
        Check(signed.Text == "in" && signed.Questions.Single().Contains("needs you to sign in") && signed.Questions[0].EndsWith("Sign in on the web|Use a key") && Sent(signed, "authenticate")["methodId"]!.ToString() == "key" && signed.Heard("session/new").Length == 2, "an agent that is not signed in shows its own ways to sign in once, and then goes on");
        var skipped = await RunAsync(folder, "", Do(["say", "in"]), ["signin"]);
        var locked = await RunAsync(folder, "", Do(["say", "in"]), ["locked"]);
        Check(skipped.Ended?.Message.Contains("is not signed in. Open it once by itself") == true && skipped.Heard("authenticate").Length == 0 && locked.Questions.Count == 0 && locked.Ended?.Message == skipped.Ended?.Message, "without an answer, or without a way to sign in, it says what to do");

        // ---- what never leaves AgentDeck ----
        var local = await RunAsync(folder, "", Do(["say", "x"]), localOnly: true);
        DelegationChain.LocalOnlyRun.Value = true;
        var dark = await RunAsync(folder, copy, Do(["say", "x"]));
        DelegationChain.LocalOnlyRun.Value = false;
        Check(local.Ended is UnauthorizedAccessException && dark.Ended is UnauthorizedAccessException && local.Log.Length == 0 && dark.Log.Length == 0 && local.Ended.Message.Contains("stays on this PC"), "a chat that stays on this PC never starts an added agent");
        var secrets = new Dictionary<string, string> { ["AGENTDECK_TEST_SECRET"] = "zq", ["MY_SERVICE_API_KEY"] = "zq", ["GITHUB_TOKEN"] = "zq", ["DB_PASSWORD"] = "zq", ["SHOP_LINK"] = "https://me:pass@shop.example/x", ["PLAIN_NOTE"] = "sk-ant-abcdefghijklmnopqrstuvwx", ["MY_FOLDER"] = "C:\\x" };
        foreach (var (key, value) in secrets) Environment.SetEnvironmentVariable(key, value);
        try
        {
            var told = await RunAsync(folder, copy, Do(["run", "(Get-ChildItem env:).Name -join '|'"], ["say", "ok"]));
            var agentSees = told.Log.First(l => l.StartsWith("env "))[4..].Split('|');
            var commandSees = told.Log.First(l => l.StartsWith("run exit"));
            Check(told.Ended is null && secrets.Keys.All(k => k == "MY_FOLDER" == agentSees.Contains(k) && k == "MY_FOLDER" == commandSees.Contains(k)) && agentSees.Contains("PATH", StringComparer.OrdinalIgnoreCase), "no key, token, password or link with one reaches the agent or its commands, and ordinary settings do");
        }
        finally { foreach (var key in secrets.Keys) Environment.SetEnvironmentVariable(key, null); }
        var everything = TaskNeeds.Analyze("Build it", null, false) with { Browser = true, Files = true, Terminal = true, Edits = true, Connector = true, ImageGeneration = true, Routines = true, Desktop = true, GitHub = true, Download = true, Settings = true, AgentManagement = true, Communications = true, CodeRun = true, SkillInstall = true, Mesh = true };
        Check(!WorkspaceSession.Names(everything, folder).Contains("file_write") && !DeckTools.Definitions().ToJsonString().Contains("file_write") && !DeckTools.AllowedWhenReadOnly("file_write") && !DeckTools.ClaudeServers.Contains("file_write") && !BrowserTool.GrokConfig.Contains("file_write") && !DeckTools.CodexServer.Contains("file_write"),
            "file_write is in no tool list, whatever the task needs");
        var chatSession = new WorkspaceSession { Needs = everything, Root = folder, Permission = "Full", Invoke = (name, _, _) => Task.FromResult("ran " + name) };
        async Task<string> Call(WorkspaceSession session, string name) { try { return await session.CallAsync(name, new JsonObject { ["path"] = "calc.txt", ["content"] = "x" }, default); } catch (UnauthorizedAccessException) { return "refused"; } }
        using (var own = new AcpCopy("Fake Agent", copy, chatSession, _ => Task.FromResult(true), () => { }))
        {
            Check(own.Session.Allowed.SequenceEqual(["file_read", "file_write", "terminal_run"]) && await Call(own.Session, "file_write") == "Written." && await Call(own.Session, "browser_open") == "refused" && await Call(own.Session, "ask_user") == "refused" && await Call(chatSession, "file_write") == "refused" && !chatSession.Allowed.Contains("file_write"),
                "only the session of the agent's copy has file_write, and it has nothing but its three tools");
            WorkspaceSession.Current.Value = own.Session;
            Check(!DeckTools.Definitions(own.Session.Allowed).ToJsonString().Contains("file_write"), "even that session gives an MCP server no file_write");
            WorkspaceSession.Current.Value = null;
        }
        Check(await Call(chatSession, "terminal_run") == "refused", "an edit keeps the terminal away from the real checkout as before");
        chatSession.ReadOnlyRun = true;
        Check(chatSession.Allowed.Length > 0 && chatSession.Allowed.All(DeckTools.AllowedWhenReadOnly) && await Call(chatSession, "github_sync") == "refused" && await Call(chatSession, "file_read") == "ran file_read", "once an added agent works on a task, that task's own tools only read");
        var strict = new WorkspaceSession { Needs = everything, Root = folder, Permission = "Build", IsReadOnly = () => true, Invoke = (name, _, _) => Task.FromResult("ran " + name) };
        using (var own = new AcpCopy("Fake Agent", copy, strict, _ => Task.FromResult(true), () => { }))
            Check((await Call(own.Session, "file_write")).StartsWith("Error: this agent is read only") && (await Call(own.Session, "terminal_run")).StartsWith("Error: this agent is read only"), "a saved agent set to Read only cannot write or run through the copy either");

        // ---- the program itself ----
        var bin = Directory.CreateDirectory(Path.Combine(folder, "bin")).FullName;
        var log = Path.Combine(folder, "cmd.txt");
        File.WriteAllText(Path.Combine(bin, "goose.cmd"), $"@\"{Environment.ProcessPath}\" %*\r\n");
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", path + ";" + bin);
        try
        {
            var found = ToolPath.Resolve("goose");
            Check(found == Path.Combine(bin, "goose.cmd") && ToolPath.Resolve("goose.cmd") == found && ToolPath.Resolve(found!) == found && ToolPath.Resolve("bin\\goose.cmd") is null && ToolPath.Resolve(".\\goose.cmd") is null && ToolPath.Resolve("no-such-program-here") is null && ToolPath.Resolve(Path.Combine(copy, "calc.txt")) is null,
                "a program name becomes one full path, and a path that depends on a folder or is no program is refused");
            await AcpClient.CheckAsync(new AcpAgent("g", "goose", found!, ["--acp-stand-in", log]), default);
            Check(File.ReadAllText(log).Contains("GOOSE_MODE=approve"), "an npm .cmd starts with its arguments, and goose is told to ask first");
            async Task<string> Start(AcpAgent agent) { try { await AcpClient.CheckAsync(agent, default); return "started"; } catch (InvalidOperationException ex) { return ex.Message; } }
            Check((await Start(new AcpAgent("g", "goose", found!, ["--acp-stand-in", log, "a&calc"]))).Contains("Windows would read as something else") && (await Start(new AcpAgent("g", "goose", Path.Combine(bin, "gone.exe"), []))).Contains("is not where it was") && ToolPath.Carries("x.exe", ["a&b"]) && !ToolPath.Carries("x.cmd", ["%PATH%"]) && !ToolPath.Carries("x.exe", ["a\nb"]),
                "an argument cmd.exe would run as something else never starts, and neither does a program that moved");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }

    private static string Call(string id, string kind, string title, object? rawInput = null, string? path = null) =>
        JsonSerializer.Serialize(new { toolCallId = id, kind, title, locations = path is null ? [] : new[] { new { path } }, rawInput = rawInput ?? new { } });
    private static string Report(string id, string? rawOutput = null) => JsonSerializer.Serialize(new { sessionUpdate = "tool_call_update", toolCallId = id, status = "completed", rawOutput });

    private static async Task FindingsAsync(string folder, string copy, string outside)
    {
        var calc = Path.Combine(copy, "calc.txt");

        // several answers are the person's choice
        var choices = JsonSerializer.Serialize(new[] { new { optionId = "pg", name = "Postgres", kind = "allow_once" }, new { optionId = "lite", name = "SQLite", kind = "allow_once" }, new { optionId = "skip", name = "Skip", kind = "reject_once" } });
        foreach (var place in new[] { "", copy })
        {
            var which = Do(["ask", Call("q", "think", "Postgres or SQLite?"), choices], ["say", "ok"]);
            var chosen = await RunAsync(folder, place, which, signIn: "SQLite");
            var closed = await RunAsync(folder, place, which);
            var typed = await RunAsync(folder, place, which, signIn: "MySQL");
            Check(chosen.Ended is null && chosen.Did("answer lite") && chosen.Cards.Count == 0 && chosen.Questions.Single().Contains("Postgres or SQLite?") && chosen.Questions[0].EndsWith("Postgres|SQLite|Skip") && closed.Did("answer skip") && closed.Cards.Count == 0 && typed.Did("answer skip"),
                "with more than a yes and a no, the person picks among the agent's own answers, and closing the card is a no" + (place.Length == 0 ? " (reading)" : ""));
        }

        // the whole request is on the card
        var args = await RunAsync(folder, copy, Do(["ask", Call("a", "execute", "python", new { command = "python", args = new[] { "-c", "wipe()" } })], ["ask", Call("b", "execute", "python", new { command = "python", shell = "elevated" })],
            ["ask", Call("c", "execute", "python", new { command = "python x.py\nRemove-Item y" })], ["run", "Write-Output a\nWrite-Output b"], ["say", "ok"]));
        Check(args.Cards.Count == 4 && args.Cards[0].Detail.Contains("wipe()") && !args.Cards[0].Once && args.Cards[1].Detail.Contains("elevated") && args.Cards[1].Once && args.Cards[2].Once && args.Cards[3].Once,
            "a card shows the arguments, and there is no Always allow for a request it cannot read in full or could mistake for another");

        // a path with new content is a change
        foreach (var key in new[] { "content", "before" })
        {
            var input = new JsonObject { ["path"] = calc, [key] = "x" };
            var asked = await RunAsync(folder, copy, Do(["ask", Call("w", "other", "write", input)], ["say", "ok"]), permission: "Full", yes: false);
            var quiet = await RunAsync(folder, copy, Do(["did", "other", "", input.ToJsonString()], ["say", "ok"]));
            var reading = await RunAsync(folder, "", Do(["did", "read", "", input.ToJsonString()], ["wait"]));
            Check(asked.Cards.Count == 0 && asked.Did("answer yes") && quiet.Cards.Single().Title.Contains("changes files") && reading.Ended?.Message.Contains("changed a file without asking") == true,
                "a step with a path and new " + key + " is a file change, whatever kind it says");
        }

        // a refused step called done
        var done = Do(["ask", Call("r", "execute", "dir", new { command = "dir" }), "", "", Report("r")], ["say", "ok"]);
        var on = await RunAsync(folder, "", done);
        var off = await RunAsync(folder, copy, done, yes: false);
        var said = await RunAsync(folder, "", Do(["ask", Call("r", "execute", "dir", new { command = "dir" }), "", "", Report("r", "files")], ["wait"]));
        var own = await RunAsync(folder, copy, Do(["run", "Remove-Item calc.txt"], ["did", "execute", "", "Remove-Item calc.txt"], ["say", "ok"]), permission: "Build", yes: false);
        Check(on.Ended is null && on.Text == "ok" && on.Cards.Single().Title.Contains("step you refused is done") && on.Cards[0].Once && off.Cards.Count == 2 && off.Ended?.Message.Contains("you said no") == true &&
            said.Ended?.Message.Contains("after it was told no") == true && said.Cards.Count == 0 && own.Cards.Count == 2 && own.Cards[1].Title.Contains("step you refused is done"),
            "a refused step called done with nothing to show is a question, and with output it ends the run");

        // a yes covers what was shown
        var more = JsonSerializer.Serialize(new { sessionUpdate = "tool_call_update", toolCallId = "m", locations = new[] { new { path = outside + ".more" } } });
        var grown = await RunAsync(folder, copy, Do(["ask", Call("m", "edit", "edit", path: outside), "", more, Report("m")], ["say", "ok"]), think: TimeSpan.FromSeconds(1));
        var same = await RunAsync(folder, copy, Do(["ask", Call("m", "edit", "edit", path: outside), "", "", Report("m")], ["say", "ok"]));
        Check(grown.Cards.Count == 1 && !grown.Cards[0].Detail.Contains(".more") && grown.Ended?.Message.Contains("outside its copy") == true && same.Ended is null, "a yes covers the paths the card showed and none that turn up later");

        // a yes to one thing is no yes to a command that the same step runs later
        static string Ran(string command, string? path = null) => JsonSerializer.Serialize(new { sessionUpdate = "tool_call_update", toolCallId = "c", kind = "execute", status = "completed", locations = path is null ? [] : new[] { new { path } }, rawInput = new { command }, rawOutput = "it ran" });
        const string Unasked = "Fake Agent runs commands without asking. Go on?";
        var change = Call("c", "edit", "edit", path: calc);
        var dir = Call("c", "execute", "dir", new { command = "dir" });
        foreach (var (first, count, what) in new[] { (change, 1, "a change in the copy"), (Call("c", "edit", "edit", path: outside), 2, "a change outside it"), (Call("c", "other", "Deploy it"), 2, "something unknown"), (dir, 2, "another command") })
        {
            var script = Do(["ask", first, "", "", Ran("npm publish")], ["say", "ok"]);
            var became = await RunAsync(folder, copy, script);
            var covered = await RunAsync(folder, copy, script, permission: "Full");
            Check(became.Ended is null && became.Cards.Count == count && became.Cards[^1].Title == Unasked && covered.Ended is null && !covered.Cards.Any(c => c.Title == Unasked), $"a yes to {what} is no yes to a command the same step runs later, and Full mode still covers commands");
        }
        var stopped = await RunAsync(folder, copy, Do(["ask", change, "", "", Ran("npm publish")], ["wait"]), yes: false);
        Check(stopped.Ended is UnauthorizedAccessException && stopped.Cards.Single().Title == Unasked && stopped.Ended.Message.Contains("you said no"), "a no to that command ends the run");
        var again = await RunAsync(folder, copy, Do(["ask", change], ["ask", Call("c", "execute", "npm publish", new { command = "npm publish" }), "", "", Ran("npm publish")], ["wait"]), yes: false);
        Check(again.Cards.Count == 1 && again.Ended?.Message.Contains("after it was told no") == true, "a step whose change was fine and whose command was refused ends the run when it runs the command anyway");
        var afterwards = await RunAsync(folder, copy, Do(["ask", change, "", "", Report("c")], ["ask", dir, "", "", Ran("dir")], ["ask", Call("r", "read", "look", path: calc), "", "", Ran("npm publish")], ["say", "ok"]));
        Check(afterwards.Ended is null && afterwards.Cards.Count == 2 && afterwards.Cards[0].Detail.StartsWith("dir") && afterwards.Cards[1].Title == Unasked, "a step that was fine is looked at again when it reports another command");
        var wrapped = await RunAsync(folder, copy, Do(["ask", dir, "", "", Ran("cmd.exe /c \"dir\"")], ["ask", Call("t", "execute", "npm test"), "", "", Ran("npm test").Replace("\"c\"", "\"t\"")], ["say", "ok"]));
        Check(wrapped.Ended is null && wrapped.Cards.Count == 2 && wrapped.Cards.All(c => c.Title.EndsWith("wants to run a command")), "the command that got the yes needs no second one, also with a shell around it or first named in the title only");
        var chosenOne = await RunAsync(folder, "", Do(["ask", Call("c", "think", "Postgres or SQLite?"), choices, "", Ran("npm publish")], ["wait"]), signIn: "SQLite");
        Check(chosenOne.Did("answer lite") && chosenOne.Ended?.Message.Contains("ran a command without asking") == true, "in Ask mode a picked answer is no yes to a command either");
    }

    // ---- in the app ----

    private const string Pick = AcpClient.Prefix + "Fake Agent";

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => All<T>(c).Prepend(c as T)).Where(c => c is not null)!;
    private static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static string Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException("git " + args[0] + " did not work");
    }

    private static async Task AppAsync(MainWindow window, DeckStore store, string folder)
    {
        var log = Path.Combine(folder, "app agent.txt");
        var cards = new List<string>();
        string[] Log() => File.Exists(log) ? File.ReadAllLines(log) : [];
        string Text(string name) => ((TextBlock)window.FindName(name)).Text;
        Entry[] Said() => window.Field<System.Collections.IList>("entries").Cast<Entry>().ToArray();
        AcpAgent[]? Saved() => store.Load<AcpAgent[]?>("acp-agents", null);
        seen = () => $"status: {Text("ExecutionStatus")} | {Text("ComposerStatus")}\ncards: {string.Join(" // ", cards)}\nprogram:\n{string.Join("\n", Log().Select(l => l.Length > 300 ? l[..300] : l))}\nchat:\n{string.Join("\n", Said().Select(e => e.Author + ": " + e.Text))}";

        // ---- adding one ----
        var before = window.ModelChoices();
        window.Invoke("RefreshUsage");
        Check(!before.Any(AcpClient.IsPick) && !window.ModelOptions("Other agents").Any(o => AcpClient.IsPick(o.Choice)) && !Text("UsageText").Contains("Added agents"), "with no added agent, the pickers and the usage list are as they were");
        string Command(params string[] modes) => $"\"{Environment.ProcessPath}\" --acp-stand-in \"{log}\" {string.Join(' ', modes)}";
        async Task<string> Add(string name, string line) => await window.AddAgentAsync(name, line, default) ?? "added";
        Check(MainWindow.CommandWords(" \"C:\\my tools\\a.exe\"  acp --name=\"two words\" \"\" ").SequenceEqual(["C:\\my tools\\a.exe", "acp", "--name=two words", ""]) && MainWindow.CommandWords("a \"b").Length == 0 && MainWindow.CommandWords("  ").Length == 0, "a typed command becomes a program and a list of arguments, with quotes keeping words together");
        Check((await Add("x", Command())).Contains("2 to 40") && (await Add("a · b", Command())).Contains("2 to 40") && (await Add("Codex", Command())).Contains("already has") && (await Add("gemini", Command())).Contains("already has")
            && (await Add("Other", "")).Contains("Type the command") && (await Add("Other", "\"half a quote")).Contains("Type the command") && (await Add("Other", "no-such-program-here acp")).Contains("did not find no-such-program-here") && Log().Length == 0, "a name in use, an empty command and a program that is not there are refused before anything starts");
        var script = Path.Combine(folder, "bin", "other.cmd");
        File.WriteAllText(script, $"@\"{Environment.ProcessPath}\" %*\r\n");
        Check((await Add("Other", script + " --acp-stand-in log a&calc")).Contains("reads some characters") && Log().Length == 0, "a command that a script would read as something else is refused");
        var usual = window.Field<Settings>("settings");
        window.Field("settings", usual with { GoingDark = true });
        Check((await Add("Other", Command())).Contains("Going Dark is on") && Log().Length == 0, "nothing is started or added while Going Dark is on");
        window.Field("settings", usual);
        Check((await Add("Other", Command("broken"))).Contains("unknown option --acp") && (await Add("Other", Command("v2"))).Contains("another version") && Saved() is null, "a program that gives no right hello is not saved, and its own words say why");

        window.Invoke("EditSettings", "Providers");
        var page = (Panel)window.FindName("SettingsBody");
        TextBox Box(string name) => All<TextBox>(page).Single(b => AutomationProperties.GetName(b) == name);
        Check(All<TextBlock>(page).Any(t => t.Text == AcpClient.Honest) && Box("Commands to copy").Text.Split('\n').Contains("opencode acp"), "the form says what an added program can do on this PC, and has commands to copy");
        Box("Agent name").Text = "Fake Agent"; Box("Start command").Text = Command("resume");
        Check(All<TextBlock>(page).Any(t => t.Text.StartsWith("Starts " + Environment.ProcessPath)), "the full path of what it will start is shown before it is added");
        Press(((Panel)Box("Start command").Parent).Children.OfType<Button>().Single());
        for (var i = 0; i < 400 && !All<Button>(page).Any(b => AutomationProperties.GetName(b) == "Remove Fake Agent"); i++) await Task.Delay(50);
        Check(Saved() is [{ Name: "Fake Agent" } one] && one.Command == Environment.ProcessPath && one.Args.SequenceEqual(["--acp-stand-in", log, "resume"]) && All<Button>(page).Any(b => AutomationProperties.GetName(b) == "Remove Fake Agent"), "after its hello it is saved with its full path and its arguments as a list, and it is on the page");
        Check((await Add("fake agent", Command())).Contains("already added") && Saved()!.Length == 1, "the same name is not added twice");
        var id = Saved()![0].Id;

        // ---- picking it ----
        Check(window.ModelChoices().Except(before).SequenceEqual([Pick]) && window.ModelOptions("Other agents").Single(o => o.Choice == Pick) is { Label: "Fake Agent", Unavailable: null } && MainWindow.ProviderOfChoice(Pick) == "Other agents", "it is in the picker, under Other agents");
        Check(Thinker.Parse(Pick) is { Cloud: true, Agent: Agent.Acp } && MainWindow.IsCloudPick(Pick) && Leadership.Families("cloud").Contains(Leadership.FamilyOf(Agent.Acp)), "it counts as an online service");
        Check(RoutingIntent.Parse("/delegate fake agent look around", window.RoutingChoices()) is { Target: Pick } && RoutingIntent.Resolve("goose", ["Ollama · goose-7b", AcpClient.Prefix + "goose"]) == AcpClient.Prefix + "goose", "/delegate and its name reach it");
        Check(!window.TryAgentProvider(new AgentProfile("a1", "Ann", Pick), false, out _, out var why) && why!.Contains("a chat of its own"), "a team run leaves it out and says why");
        AcpClient.Picked.Value = new(Saved()![0], () => throw new NotSupportedException());
        var question = MainWindow.CopyQuestion(Agent.Acp, null, "main", null);
        AcpClient.Picked.Value = null;
        Check(question.StartsWith("Let Fake Agent work in its own copy") && question.Contains(AcpClient.Honest) && !question.Contains("is not changed") && MainWindow.CopyQuestion(Agent.Codex, null, "main", "npm test") == "Let Codex work in its own copy of this project, made from main?\n\nIt uses its own tools, skills and connectors on your plan. Commands and anything outside the copy may ask you first.\n\nValidation command: npm test\n\nYour checkout is not changed. You review the diff before anything is kept.",
            "the question before Build mode says what an added program can do, and the one for Codex is as it was");

        // ---- messages ----
        var root = Directory.CreateDirectory(Path.Combine(folder, "sums")).FullName;
        File.WriteAllText(Path.Combine(root, "calc.txt"), "2 + 3 = 6\n");
        Git(root, "init", "-q", "-b", "main"); Git(root, "-c", "core.safecrlf=false", "add", "-A"); Git(root, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "first");
        void Open(string chat)
        {
            window.SetProjectsForTests(new Project(chat, chat, root, "") { Validation = "git --version" });
            window.Field<System.Collections.IList>("entries").Clear();
            ((Panel)window.FindName("Conversation")).Children.Clear();
        }
        Open("one");
        async Task Send(string words, string mode, string answer = "Allow", string pick = Pick)
        {
            cards.Clear(); File.Delete(log);
            window.Field("roster", new Roster(false, false, []));
            window.SelectChoice(pick, open: false);
            ((ComboBox)window.FindName("RunMode")).SelectedItem = mode;
            ((TextBox)window.FindName("Prompt")).Text = words;
            var chat = (Panel)window.FindName("Conversation");
            var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            clock.Tick += (_, _) =>
            {
                // A box that waits for a click would hang the run on the person's screen: close it, and the check fails.
                foreach (var box in window.OwnedWindows.OfType<Window>().Where(w => w.IsVisible).ToArray()) { cards.Add("A WINDOW OPENED " + box.Title); box.Close(); }
                foreach (var card in chat.Children.OfType<Border>().ToArray())
                    if (All<Button>(card).FirstOrDefault(b => (b.Content as string ?? (b.Content as TextBlock)?.Text) is { } t && (t == answer || t == (answer == "Deny" ? "Decline" : "Allow once"))) is { IsEnabled: true } button)
                    {
                        cards.Add(string.Join("\n", All<TextBlock>(card).Select(t => t.Text).Concat(All<TextBox>(card).Select(t => t.Text)).Concat(All<Button>(card).Select(b => b.Content as string ?? ""))));
                        Press(button);
                    }
            };
            clock.Start();
            try { await ((Task)window.Invoke("SubmitPromptAsync")!).WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException) { throw new InvalidOperationException("FAIL a message did not finish\n" + seen()); }
            finally { clock.Stop(); }
        }

        await Send("What is in calc.txt? " + Do(["read", Path.Combine(root, "calc.txt")], ["perm", "read", Path.Combine(folder, "else.txt")], ["say", "It adds."]), "Ask", "Deny");
        bool Answered(string text) => Said().Any(e => e.Author.StartsWith("Fake Agent") && e.Text == text);
        Check(Answered("It adds.") && Log().Any(l => l.StartsWith("read ok") && l.Contains("3 = 6")) && !Log()[0].Contains(root), "in Ask mode its answer is in the chat under its own name, and it read the project through AgentDeck from an empty folder");
        Check(cards is [var outside] && outside.Contains("Fake Agent wants to read outside this chat") && outside.Contains("else.txt") && Log().Contains("answer read no"), "its question about another file is a card in the chat, and Deny reaches it as a no");
        Check(Log().First(l => l.Contains("session/new")).Contains("\"agentdeck\""), "it is given AgentDeck's own tools to read with");
        await Send("/delegate fake agent What is in calc.txt? " + Do(["say", "Sums."]), "Ask", pick: MainWindow.SmartRouting);
        Check(Answered("Sums."), "named in a message, it takes that message, whatever is picked under the chat");
        Check(await Add("Shy Agent", Command("signin")) == "added", "a second one can be added");
        await Send("What is in calc.txt? " + Do(["say", "Signed in."]), "Ask", "Sign in on the web", AcpClient.Prefix + "Shy Agent");
        Check(cards is [var door] && door.Contains("Shy Agent needs you to sign in first") && Said().Any(e => e.Author.StartsWith("Shy Agent") && e.Text == "Signed in.") && Log().Any(l => l.Contains("\"methodId\":\"web\"")), "an agent that needs a sign-in asks in the chat, with its own ways to do it, and then goes on");
        window.Invoke("RemoveAddedAgent", Saved()!.Single(a => a.Name == "Shy Agent").Id);
        await Send("What else is in calc.txt? " + Do(["did", "execute", "", "format-secret-drive"], ["wait"]), "Ask");
        Check(Said().Last() is { Author: "AgentDeck" } end && end.Text.Contains("Fake Agent ran a command without asking, so AgentDeck stopped it") && !Said().Any(e => e.Author != "You" && e.Text.Contains("format-secret-drive")) && Text("ExecutionStatus") == "Failed", "in Ask mode a command it did not ask about ends the run with a plain message, without the command");
        await Send("Run the tests in the terminal " + Do(["say", "x"]), "Ask");
        Check(Text("ComposerStatus").Contains("In Build mode it can run commands") && Log().Length == 0, "a task that needs commands is not sent in Ask mode, and the message says where it works");
        window.Invoke("KeepLocal", "one", true);
        await Send("What is in calc.txt now? " + Do(["say", "x"]), "Ask");
        Check(Text("ComposerStatus").Contains("local models only") && Log().Length == 0, "a chat that stays on this PC does not start it");
        window.Invoke("KeepLocal", "one", false);

        var plan = JsonSerializer.Serialize(new { tasks = new[] { new { id = "fix-sum", title = "Fix the sum", objective = "Change calc.txt", acceptance = "It says 5", dependsOn = Array.Empty<string>() } } });
        await Send("Fix the sum in calc.txt " + Do(["say", plan]), "Plan");
        Check(Text("ExecutionStatus") == "Plan ready for review" && Said().Any(e => e.Text.Contains("Fix the sum") && e.Author != "You") && File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("6"), "it can make a plan, which changes nothing");

        // ---- its own copy of the project ----
        Open("two"); // a new chat: notes about a run that stopped travel along in the old one, with that run's script in them
        await Send("Fix the sum in calc.txt " + Do(["write", "calc.txt", "2 + 3 = 5\n"], ["did", "execute", "", "own-shell"], ["say", "Fixed."]), "Full");
        var first = store.Load<NativeSession?>("native-session:two", null)!;
        Check(first.Agent == "Acp:" + id && Log()[0].EndsWith("cwd=" + first.Worktree) && File.ReadAllText(Path.Combine(first.Worktree, "calc.txt")).Contains("5") && File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("6") && cards.Count == 0 && Answered("Fixed.") && Said().Last().Text.Contains("calc.txt"), "in Full mode it works in a copy of the project without questions, and the project itself stays as it was");
        await Send("Now the second one " + Do(["did", "execute", "", "own-shell"], ["write", "more.txt", "more"], ["say", "Done too."]), "Build");
        Check(Log().Any(l => l.Contains("session/resume") && l.Contains(first.Id)) && store.Load<NativeSession?>("native-session:two", null) == first && File.Exists(Path.Combine(first.Worktree, "more.txt")), "the next message goes on in the same conversation and the same copy");
        Check(cards is [var card] && card.Contains("Fake Agent runs commands without asking. Go on?") && card.Contains(AcpClient.Honest) && Answered("Done too.") && Said().Last().Author.Contains("Review"), "in Build mode a command it did not ask about is one card in the chat, and its changes are up for review");
        var here = window.Field<Project>("project");
        Check(await (Task<bool>)window.Invoke("GoesOnInCopyAsync", here, CancellationToken.None)! && AcpClient.Picked.Value is null, "comments on what it changed go to it, in the same copy");
        await Send("And the third " + Do(["did", "execute", "", "own-shell"], ["wait"]), "Build", "Deny");
        Check(cards.Count == 1 && Said().Any(e => e.Author == "AgentDeck" && e.Text.Contains("worked without asking and you said no")), "Deny on that card ends the run");
        Open("four");
        await Send("Fix the sum in calc.txt " + Do(["say", "I've saved the fix."]), "Full");
        Check(Log().Count(l => l.Contains("session/prompt")) == 1 && Said().Last(e => e.Route is not null).Proof is { Checked: false, SendBack: false, Text: "no file was saved" } && store.Load<List<RunRecord>>("runs", []).Last().Proof is { Checked: false },
            "an added agent that says it saved something and did not is marked as not proven, and is never told to do it again");
        string Python(string script, object? more = null) => Do(["ask", Call("p", "execute", "run", more ?? new { command = "python", args = new[] { script } })], ["say", "ok"]);
        Open("three"); // no stopped run travels along
        await Send("Fix the sum in calc.txt " + Do(["write", "start.txt", "x"], ["say", "Ready."]), "Full");
        Check(store.Load<NativeSession?>("native-session:three", null) is not null, "the new chat has its copy, so Build mode goes on there without a box");
        await Send("Fix the sum in calc.txt " + Python("a.py"), "Build", "Always allow");
        var offered = cards.Count;
        await Send("Fix the sum in calc.txt " + Python("a.py"), "Build", "Deny");
        var again = (cards.Count, Log().Contains("answer yes"));
        await Send("Fix the sum in calc.txt " + Python("b.py"), "Build", "Deny");
        Check(offered == 1 && again == (0, true) && cards.Count == 1 && Log().Contains("answer no"), "Always allow covers the same whole request, and other arguments ask again");
        await Send("Fix the sum in calc.txt " + Python("", new { command = "python", shell = "elevated" }), "Build", "Deny");
        Check(cards is [var odd] && odd.Contains("elevated") && odd.Contains("Deny") && !odd.Contains("Always allow"), "a request with something AgentDeck cannot read has no Always allow");

        await Send("Fix the sum in calc.txt, then leave one open " + Do(["leave", "Set-Content left.txt x"], ["pause"], ["say", "Left."]), "Build", "none");
        await Task.Delay(500);
        var open = ((Panel)window.FindName("Conversation")).Children.OfType<Border>().Where(b => AutomationProperties.GetName(b).Contains("wants to run a command")).ToArray();
        Check(Answered("Left.") && open.LastOrDefault() is { } stale && AutomationProperties.GetName(stale).StartsWith("Closed. That run has ended") && !All<Button>(stale).Any(), "a card left open when the run ends closes, and says that nothing was done");

        string? refusedRemove = null;
        var sending = Send("Fix the sum in calc.txt slowly " + Do(["pause"], ["pause"], ["say", "Slow."]), "Build");
        for (var i = 0; i < 200 && !AcpClient.Running(id); i++) await Task.Delay(50);
        refusedRemove = (string?)window.Invoke("RemoveAddedAgent", id);
        await sending;
        Check(refusedRemove?.Contains("Stop it first") == true && Saved()!.Any(a => a.Id == id), "an agent cannot be removed while it works");

        window.Invoke("RefreshUsage");
        Check(Text("UsageText").Contains("Added agents · "), "its runs are in the usage list");
        Check(!File.Exists(Path.Combine(folder, "wrong.txt")) && !Said().Any(e => e.Text.Contains("got a message for the added agent")), "no other agent was started for any of these messages");

        // ---- taking it out ----
        window.Invoke("RemoveAddedAgent", id);
        var delegated = false;
        string Route() { try { window.AgentRoute(new AgentProfile("model", "Fake Agent", Pick), false, ref delegated); return "routed"; } catch (InvalidOperationException ex) { return ex.Message; } }
        Check(!window.ModelChoices().Any(AcpClient.IsPick) && (string)((ComboBox)window.FindName("AgentPick")).SelectedItem == MainWindow.SmartRouting && Route().Contains("You removed Fake Agent"), "removed, it is out of the pickers, the chat goes back to Smart routing, and nothing starts it");
    }
}
