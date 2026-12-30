using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentDeck;

/// <summary>
/// --native: Claude Code and Codex as themselves in Build and Full mode and in a team, through the composer, the real approval cards and a real Git project.
/// The two programs are stand-ins (this test program, started again) that speak the same protocol and do what the message says after "DO:".
/// --native-live starts the installed Claude Code and Codex once each on a throwaway project.
/// </summary>
internal static class NativeAgentChecks
{
    private static Func<string> seen = () => ""; // what the chat showed, for a failure's message
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL " + message + "\n" + seen()); Console.WriteLine("PASS " + message); }

    // ---- the stand-in programs ----

    private static string[] Steps(string prompt) => Regex.Matches(prompt, @"DO:([\w,-]+)") is { Count: > 0 } all ? all[^1].Groups[1].Value.Split(',') : [];

    /// <summary>AgentDeck.Smoke --native-stand-in claude|codex log-file [the program's own arguments]</summary>
    public static int? StandIn(string[] args)
    {
        if (args is not ["--native-stand-in", _, _, ..]) return null;
        var (who, log, own) = (args[1], args[2], args[3..]);
        void Log(string line) => File.AppendAllText(log, line + "\n");
        Console.InputEncoding = Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        void Say(object o) { Console.Out.WriteLine(JsonSerializer.Serialize(o)); Console.Out.Flush(); }
        JsonNode Hear() => JsonNode.Parse(Console.In.ReadLine() ?? throw new EndOfStreamException())!;
        Log($"start {who} | {string.Join(" ", own)} | cwd={Directory.GetCurrentDirectory()} | secret={Environment.GetEnvironmentVariable("AGENTDECK_TEST_SECRET") ?? "none"}");
        return who == "claude" ? Claude(own, Log, Say, Hear) : Codex(Log, Say, Hear);
    }

    /// <summary>The steps both programs share: what they do to the files by themselves.</summary>
    private static void Work(string step)
    {
        switch (step)
        {
            case "edit": File.WriteAllText("calc.txt", "2 + 3 = 5\n"); File.WriteAllText("new file.txt", "new\n"); break;
            case "wrong": File.WriteAllText("calc.txt", "2 + 3 = 7\n"); break;
            case "more": File.WriteAllText("more.txt", "more\n"); break;
            case "remove": File.Delete("old.txt"); break;
            case "output": Directory.CreateDirectory("bin"); File.WriteAllText("bin/out.txt", "x"); break;
            case "recipe": File.WriteAllText("package.json", "{}"); break;
            case "commit": Git(".", "add", "-A"); Git(".", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "mine"); break;
        }
    }

    private static int Claude(string[] own, Action<string> log, Action<object> say, Func<JsonNode> hear)
    {
        string After(string flag) => Array.IndexOf(own, flag) is var i and >= 0 ? own[i + 1] : "";
        var first = hear();
        if (first["request"]?["subtype"]?.ToString() != "initialize") throw new InvalidOperationException("work was sent before the account was checked");
        say(new { type = "control_response", response = new { subtype = "success", request_id = first["request_id"], response = new { account = File.Exists("paid.txt") ? (object)new { apiKeySource = "ANTHROPIC_API_KEY", apiProvider = "firstParty" } : new { subscriptionType = "Claude Pro", apiProvider = "firstParty" } } } });
        var message = hear();
        var steps = Steps(message["message"]!["content"]![0]!["text"]!.ToString());
        log("prompt " + message["message"]!["content"]![0]!["text"]!.ToString().ReplaceLineEndings(" "));
        if (After("--resume") is { Length: > 0 } && steps.Contains("forgotten"))
        {
            say(new { type = "result", subtype = "error_during_execution", is_error = true, errors = new[] { "No conversation found with session ID: x" } });
            return 1;
        }
        say(new { type = "system", subtype = "init", apiKeySource = "none" });
        var n = 0;
        bool Ask(string tool, object input, out JsonNode answer)
        {
            say(new { type = "control_request", request_id = "r" + ++n, request = new { subtype = "can_use_tool", tool_name = tool, input } });
            var reply = hear();
            if (reply["response"]!["request_id"]!.ToString() != "r" + n) throw new InvalidOperationException("wrong request answered");
            answer = reply["response"]!["response"]!;
            log($"answer {tool} {answer["behavior"]}");
            return answer["behavior"]!.ToString() == "allow";
        }
        void Speak(string text) { say(new { type = "stream_event", @event = new { type = "content_block_start", content_block = new { type = "text" } } }); say(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { text } } }); }
        Speak("Looking at it.");
        foreach (var step in steps)
        {
            Work(step);
            if (step == "command" && Ask("Bash", new { command = "echo native" }, out _)) File.WriteAllText("ran.txt", "ran");
            if (step == "outside") Ask("Write", new { file_path = Path.GetFullPath("../../outside.txt"), content = "x" }, out _);
            if (step == "connector") Ask("mcp__claude_ai_Gmail__send_message", new { to = "a@example.invalid" }, out _);
            if (step == "question" && Ask("AskUserQuestion", new { questions = new[] { new { question = "Which color?", options = new[] { new { label = "Red" }, new { label = "Blue" } } } } }, out var said))
                File.WriteAllText("answer.txt", said["updatedInput"]!["answers"]!["Which color?"]!.ToString());
            if (step == "fail") { Console.Error.Write("it broke"); return 1; }
        }
        if (steps.Contains("ran")) say(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", name = "Bash", input = new { command = "echo deploy" } } } } });
        var last = steps.Contains("claim") ? "Done." : "All set.";
        Speak(last);
        say(new { type = "result", subtype = "success", is_error = false, result = last, usage = new { input_tokens = 10, output_tokens = 5 } });
        if (Console.In.ReadLine() is not null) return 3; // AgentDeck closes the input after the answer
        return 0;
    }

    private static int Codex(Action<string> log, Action<object> say, Func<JsonNode> hear)
    {
        var asked = 100;
        while (true)
        {
            JsonNode message;
            try { message = hear(); } catch (EndOfStreamException) { return 0; }
            if (message["id"] is not { } id) continue;
            var p = message["params"]!;
            void Reply(object result) => say(new { id, result });
            switch (message["method"]!.ToString())
            {
                case "account/read": Reply(new { account = new { type = "chatgpt", planType = "plus" } }); break;
                case "account/rateLimits/read": Reply(new { rateLimits = new { primary = new { usedPercent = 1, windowDurationMins = 300 } } }); break;
                case "thread/resume" or "thread/start":
                    log($"{message["method"]} {p.ToJsonString()}");
                    Reply(new { thread = new { id = "thread-1" } });
                    break;
                case "turn/start":
                    log("turn " + p.ToJsonString());
                    Reply(new { turn = new { id = "turn-1" } });
                    void Item(string method, object item) => say(new { method, @params = new { threadId = "thread-1", turnId = "turn-1", item } });
                    bool Ask(string method, object ask)
                    {
                        say(new { id = ++asked, method, @params = ask });
                        var reply = hear();
                        var word = (reply["result"]!["decision"] ?? reply["result"]!["action"])!.ToString();
                        log($"answer {method} {word}");
                        return word == "accept";
                    }
                    var takesOver = p["input"]![0]!["text"]!.ToString().Contains("worked on this before you");
                    foreach (var step in takesOver ? ["edit"] : Steps(p["input"]![0]!["text"]!.ToString()))
                    {
                        Work(step);
                        if (step == "command" && Ask("item/commandExecution/requestApproval", new { threadId = "thread-1", itemId = "c1", command = "echo native", reason = "needs the network" })) File.WriteAllText("ran.txt", "ran");
                        if (step == "outside")
                        {
                            Item("item/started", new { type = "fileChange", id = "f1", changes = new[] { new { path = "C:\\elsewhere\\far.txt" } } });
                            Ask("item/fileChange/requestApproval", new { threadId = "thread-1", itemId = "f1" });
                        }
                        if (step == "connector") Ask("mcpServer/elicitation/request", new { threadId = "thread-1", serverName = "mail", mode = "form", _meta = new { codex_approval_kind = "mcp_tool_call", tool_name = "send_message", tool_params = new { to = "a@example.invalid" } } });
                    }
                    Item("item/completed", new { type = "agentMessage", id = "m1", text = takesOver ? "Fixed it.\n```model-lesson\nAdd the numbers up yourself before you write the sum.\n```" : "All set." });
                    Item("item/completed", new { type = "agentMessage", id = "m2", text = "" }); // the real one sometimes ends on an empty message
                    say(new { method = "turn/completed", @params = new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } } });
                    break;
                default: Reply(new { }); break;
            }
        }
    }

    // ---- the project and the window ----

    private static string Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var git = Process.Start(start)!;
        var error = git.StandardError.ReadToEndAsync();
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException("git " + args[0] + " failed: " + error.Result);
    }

    private static string Repo(string folder, string name)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
        File.WriteAllText(Path.Combine(root, "calc.txt"), "2 + 3 = 6\n"); File.WriteAllText(Path.Combine(root, "old.txt"), "old\n"); File.WriteAllText(Path.Combine(root, "CLAUDE.md"), "Keep sums right.\n");
        Git(root, "init", "-q", "-b", "main"); Commit(root, "first");
        return root;
    }
    private static void Commit(string root, string message) { Git(root, "add", "-A"); Git(root, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", message); }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => All<T>(c).Prepend(c as T)).Where(c => c is not null)!;
    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private sealed class Chat(MainWindow window, string log)
    {
        public List<string> Cards = [];
        public List<string> Dialogs = [];
        public Roster Roster = new(false, true, []); // set again before each message: the app looks for the real programs after a run
        public void Open(string id, string root, string? check = null)
        {
            window.SetProjectsForTests(new Project(id, id, root, "") { Validation = check });
            window.Field<System.Collections.IList>("entries").Clear();
            ((Panel)window.FindName("Conversation")).Children.Clear();
        }
        public string[] Log => File.Exists(log) ? File.ReadAllLines(log) : [];
        public Entry[] Said => window.Field<System.Collections.IList>("entries").Cast<Entry>().ToArray();
        public string Status => ((TextBlock)window.FindName("ExecutionStatus")).Text;

        /// <summary>Sends a message in a mode, answering every card with the button named, and says what was on the cards.</summary>
        public async Task Send(string words, string mode, string answer = "Allow", string dialog = "OK")
        {
            Cards.Clear(); Dialogs.Clear(); File.Delete(log);
            window.Field("healthGeneration", window.Field<int>("healthGeneration") + 1000); // a check of the real programs still running must not replace this roster
            window.Field("roster", Roster);
            ((ComboBox)window.FindName("RunMode")).SelectedItem = mode;
            ((TextBox)window.FindName("Prompt")).Text = words;
            var view = (Panel)window.FindName("Conversation");
            var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            clock.Tick += (_, _) =>
            {
                foreach (var box in Application.Current.Windows.OfType<Window>().Where(w => w != window && w.IsVisible).ToArray())
                {
                    Dialogs.Add(box.Title + "\n" + string.Join("\n", All<TextBlock>(box).Select(t => t.Text).Concat(All<TextBox>(box).Select(t => t.Text))));
                    var press = All<Button>(box).FirstOrDefault(b => (b.Content as string ?? (b.Content as TextBlock)?.Text) is { } t && t.StartsWith(dialog, StringComparison.OrdinalIgnoreCase)) ?? All<Button>(box).LastOrDefault();
                    if (press is not null) Click(press); else box.Close();
                }
                foreach (var card in view.Children.OfType<Border>().ToArray())
                    if (All<Button>(card).FirstOrDefault(b => (b.Content as string ?? (b.Content as TextBlock)?.Text) is { } t && (t == answer || t == "Blue" || t == (answer == "Deny" ? "Decline" : "Allow once"))) is { IsEnabled: true } button)
                    {
                        Cards.Add(string.Join("\n", All<TextBlock>(card).Select(t => t.Text).Concat(All<TextBox>(card).Select(t => t.Text))));
                        Click(button);
                    }
            };
            clock.Start();
            try { await ((Task)window.Invoke("SubmitPromptAsync")!).WaitAsync(TimeSpan.FromSeconds(40)); }
            finally { clock.Stop(); }
        }
        public async Task Press(string button, string dialog = "OK")
        {
            var found = All<Button>((Panel)window.FindName("Conversation")).Last(b => b.Content as string == button && b.IsEnabled);
            var before = Said.Length;
            var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            clock.Tick += (_, _) => { foreach (var box in Application.Current.Windows.OfType<Window>().Where(w => w != window && w.IsVisible).ToArray()) if (All<Button>(box).FirstOrDefault(b => b.Content as string == dialog) is { } ok) Click(ok); };
            clock.Start();
            Click(found);
            for (var i = 0; i < 300 && Said.Length == before; i++) await Task.Delay(30);
            clock.Stop();
        }
    }

    /// <summary>part: claude, codex or team alone, so the three can run side by side. Null: all.</summary>
    public static void Run(string? part = null)
    {
        TestWindow.IdlePc();
        if (part is null or "team") Parts();
        foreach (var (name, body) in new (string, Func<MainWindow, DeckStore, Chat, string, Task>)[] { ("claude", ClaudeAsync), ("codex", CodexAsync), ("team", TeamAsync), ("handover", HandoverAsync) })
            if (part is null || part == name) RunPart(body);
    }

    private static void RunPart(Func<MainWindow, DeckStore, Chat, string, Task> body)
    {
        var folder = Directory.CreateTempSubdirectory("agentdeck-native-").FullName;
        var log = Path.Combine(folder, "stand-in.log");
        NativeAgent.StandIn = agent => (Environment.ProcessPath!, ["--native-stand-in", agent == Agent.Claude ? "claude" : "codex", log]);
        Environment.SetEnvironmentVariable("AGENTDECK_TEST_SECRET", "zq-secret");
        var transport = Coordinator.Transport;
        Coordinator.Transport = (_, _, _, _, _) => Task.FromResult(new AgentResult("SCRIPTED plain chat", 1, 1)); // a message that is no code run never reaches a real program
        try
        {
            TestWindow.Run(folder, (window, store) =>
            {
                var chat = new Chat(window, log);
                seen = () => $"status: {chat.Status} | {((TextBlock)window.FindName("ComposerStatus")).Text}\ndialogs: {string.Join(" // ", chat.Dialogs)}\ncards: {string.Join(" // ", chat.Cards)}\nprogram: {string.Join("\n", chat.Log.Select(l => l.Length > 300 ? l[..300] : l))}\nchat: {string.Join("\n", chat.Said.Select(e => e.Author + ": " + e.Text))}";
                return body(window, store, chat, folder);
            },
                new Settings(ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, UpdateNotify: false, AutoSkills: false), show: true, limit: TimeSpan.FromMinutes(3));
        }
        finally
        {
            NativeAgent.StandIn = null; Coordinator.Transport = transport; Environment.SetEnvironmentVariable("AGENTDECK_TEST_SECRET", null);
            try { foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Parts()
    {
        var args = NativeAgent.ClaudeArgs("sonnet", null, "id-1", resume: true);
        var line = string.Join(" ", args);
        Check(line.Contains("--resume id-1") && line.Contains("--permission-mode acceptEdits") && line.Contains("--permission-prompt-tool stdio") && line.Contains("--setting-sources user") && !args.Contains("--tools") &&
            !args.Contains("--no-session-persistence") && !args.Contains("--strict-mcp-config") && !line.Contains("project") && args.Contains("--no-chrome"), "Claude Code keeps its own tools, skills, connectors and conversation, asks through AgentDeck, and a project's own hooks stay off");
        Check(string.Join(" ", NativeAgent.ClaudeArgs(null, null, "id-2", resume: false)) is var fresh && fresh.Contains("--session-id id-2") && !fresh.Contains("--model"), "a first message starts a conversation with an id AgentDeck knows, on the person's own model");
        var codex = string.Join(" ", NativeAgent.CodexArgs(["node_repl", "housecarl"], "C:\\no\\copy"));
        Check(codex.Contains("features.computer_use=false") && codex.Contains("node_repl = { enabled = false }") && !codex.Contains("housecarl") && codex.Contains("forced_login_method='chatgpt'") && !codex.Contains("shell_tool"),
            "Codex keeps its shell and the person's servers; its own screen and browser control stay off, and only the ChatGPT plan is used");
        Check(MainWindow.NamesCode("Fix the sum in calc.txt") && MainWindow.NamesCode("fix the login bug") && !MainWindow.NamesCode("add milk to my list") && !MainWindow.NamesCode("what does Cart.cs do?"), "Full mode knows a change to the project by its file or its bug, and leaves chat as chat");
        JsonElement In(object o) => JsonSerializer.SerializeToElement(o);
        var here = Path.GetTempPath();
        Check(NativeAgent.ClaudeAsk("Bash", In(new { command = "npm test" }), here) is { Detail: "npm test", Always: false } && NativeAgent.ClaudeAsk("Write", In(new { file_path = "C:\\x\\y.txt" }), here) is { Always: true } far && far.Title.Contains("outside") &&
            NativeAgent.ClaudeAsk("Write", In(new { file_path = Path.Combine(here, ".git") }), here) is { Always: true } near && near.Title.Contains("protected") && NativeAgent.ClaudeAsk("Skill", In(new { }), here) is null &&
            NativeAgent.ClaudeAsk("SomethingNew", In(new { a = 1 }), here) is { Always: true }, "a tool nobody has heard of, and any file outside the copy, is always asked about");
        Check(NativeAgent.Inside("C:\\a\\b", "C:\\a\\b\\c.txt") && !NativeAgent.Inside("C:\\a\\b", "C:\\a\\bc\\c.txt") && !NativeAgent.Inside("C:\\a\\b", "D:\\c.txt") && !NativeAgent.Inside("C:\\a\\b", "..\\c.txt"), "a folder whose name only starts the same is outside");
    }

    private static async Task ClaudeAsync(MainWindow window, DeckStore store, Chat chat, string folder)
    {
        string Copies() => Path.Combine(folder, "worktrees");
        string Copy(string id) => store.Load<NativeSession?>("native-session:" + id, null)!.Worktree;

        // Claude Code, Build mode, no local model on the PC at all.
        var root = Repo(folder, "one");
        chat.Open("one", root);
        await chat.Send("Fix the sum in calc.txt DO:edit,remove,output,command", "Build", dialog: "Cancel");
        Check(chat.Dialogs is [var first] && first.Contains("Claude Code work in its own copy") && chat.Log.Length == 0 && !Directory.Exists(Copies()), "Build mode asks once before the first copy is made; Cancel starts nothing");
        await chat.Send("Fix the sum in calc.txt DO:edit,remove,output,command", "Build");
        var copy = Copy("one");
        Check(chat.Log[0].Contains("cwd=" + copy) && chat.Log[0].Contains("secret=none") && !chat.Log[0].Contains("--resume"), "Claude Code starts in its own copy, and AgentDeck's connector keys are not in its environment");
        Check(chat.Cards is [var ran] && ran.Contains("Claude Code wants to run a command") && ran.Contains("echo native") && File.Exists(Path.Combine(copy, "ran.txt")), "a command waits for Allow in the chat, then runs");
        var prompt = chat.Log.First(l => l.StartsWith("prompt"));
        Check(prompt.Contains("Do this work yourself") && prompt.Contains("Keep sums right") && !prompt.Contains("give the finished content ready to use"), "it is told to do the work itself, with the project's CLAUDE.md, and not to only propose it");
        var review = chat.Said.Last();
        Check(review.Author.Contains("Review") && review.Text.Contains("calc.txt") && review.Text.Contains("new file.txt") && review.Text.Contains("+new") && review.Text.Contains("old.txt") && !review.Text.Split('\n')[0].Contains("bin") && chat.Said.Any(e => e.Text == "All set."),
            "its answer is in the chat, and every change, new and deleted files too, is up for review without build output");
        Check(File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("6") && File.Exists(Path.Combine(root, "old.txt")) && Git(root, "status", "--porcelain") == "", "the project itself is untouched");

        // The next message goes on in the same conversation and copy, also when routing would now pick the other program.
        chat.Roster = new Roster(true, true, []);
        await chat.Send("Also this DO:more,command,commit", "Build", "Deny");
        Check(chat.Dialogs.Count == 0 && Copy("one") == copy && chat.Log[0].Contains("--resume " + store.Load<NativeSession?>("native-session:one", null)!.Id), "the next message goes on in the same conversation and the same copy, without asking to start again");
        Check(chat.Log.Contains("answer Bash deny"), "Deny on the card reaches Claude Code as a no");
        review = chat.Said.Last();
        Check(review.Text.Contains("more.txt") && review.Text.Contains("calc.txt") && Git(copy, "log", "--format=%s") == "first", "a commit it made by itself is turned back into changes to review");
        await chat.Press("Keep changes (commit to worktree branch)");
        Check(Git(copy, "status", "--porcelain", "--", "calc.txt", "more.txt", "old.txt", "new file.txt") == "" && Git(copy, "rev-list", "--count", "HEAD") == "2", "Keep commits all of it, the deleted file too");
        await chat.Send("And one more DO:recipe", "Build");
        await chat.Press("Keep changes (commit to worktree branch)");
        await chat.Press("Merge reviewed commit");
        Check(File.Exists(Path.Combine(root, "package.json")) && File.Exists(Path.Combine(root, "more.txt")) && !File.Exists(Path.Combine(root, "old.txt")) && Git(root, "rev-list", "--count", "HEAD") == "3", "both kept steps merge into the project with one press: " + chat.Said.Last().Text);

        // The project moves on: a new copy from its new state, and the old one, fully merged, is cleaned up.
        File.WriteAllText(Path.Combine(root, "later.txt"), "later"); Commit(root, "later");
        File.Delete(Path.Combine(copy, "bin", "out.txt"));
        if (Git(copy, "status", "--porcelain") is { Length: > 0 }) Git(copy, "clean", "-fdq");
        await chat.Send("Fix again DO:edit", "Full");
        Check(Copy("one") != copy && File.Exists(Path.Combine(Copy("one"), "later.txt")) && !Directory.Exists(copy) && !chat.Log[0].Contains("--resume"), "when the project moved on it starts from there in a new copy, and the finished old copy is removed");

        // Full mode: commands do not ask; the person's accounts and files outside the copy still do.
        root = Repo(folder, "two");
        chat.Open("two", root, "git --version");
        chat.Roster = new Roster(false, true, []);
        await chat.Send("Fix the sum in calc.txt DO:edit,command,outside,connector,question", "Full", "Deny");
        Check(chat.Dialogs.All(d => !d.Contains("own copy")) && chat.Log.Contains("answer Bash allow") && chat.Log.Contains("answer Write deny") && chat.Log.Contains("answer mcp__claude_ai_Gmail__send_message deny"),
            "Full mode runs commands without asking, and still asks before a file outside the copy or one of its connectors: " + string.Join(" / ", chat.Log.Where(l => l.StartsWith("answer"))));
        Check(chat.Cards.Any(c => c.Contains("outside its copy of the project") && c.Contains("outside.txt")) && (chat.Cards.Concat(chat.Dialogs)).Any(c => c.Contains("send_message")) && !File.Exists(Path.Combine(folder, "worktrees", "..", "outside.txt")), "the cards name the file and the connector's tool");
        Check(File.ReadAllText(Path.Combine(Copy("two"), "answer.txt")) == "Blue", "a question from Claude Code is a card in the chat, and the choice goes back to it");
        Check(chat.Said.Last().Text.Contains("Validation passed") && Git(Copy("two"), "rev-list", "--count", "HEAD") == "2" && Git(root, "rev-list", "--count", "HEAD") == "1", "Full mode keeps the change on the copy's branch once the project's check passes");
        await chat.Send("Change the build DO:recipe", "Build");
        Check(chat.Said.Last().Text.Contains("was not run, because the agent changed package.json"), "in Build mode the check is not run on its own after the agent changed what it executes");
        await chat.Send("Again DO:forgotten,more", "Build");
        Check(chat.Log.Count(l => l.StartsWith("start")) == 2 && chat.Log.Last(l => l.StartsWith("start")).Contains("--session-id") && chat.Said.Last().Text.Contains("more.txt"), "when Claude Code no longer has the conversation, it starts a new one in the same copy");

        root = Repo(folder, "three");
        File.WriteAllText(Path.Combine(root, "paid.txt"), "x"); Commit(root, "paid");
        chat.Open("three", root);
        await chat.Send("Fix the sum in calc.txt DO:edit", "Full");
        Check(chat.Said.Last().Text.Contains("API key") && !chat.Log.Any(l => l.StartsWith("prompt")) && chat.Status == "Failed" && !Directory.EnumerateDirectories(Copies()).Any(d => File.Exists(Path.Combine(d, "calc.txt")) && Git(d, "rev-parse", "--git-common-dir").Contains("three")), "an API key in its settings stops the run before it is sent anything, and leaves no copy behind");
        File.Delete(Path.Combine(root, "paid.txt")); Commit(root, "plan");
        await chat.Send("Fix the sum in calc.txt DO:edit,fail", "Full");
        Check(chat.Status == "Failed" && chat.Said.Any(e => e.Text.Contains("it broke")) && chat.Said.Any(e => e.Author.Contains("Review") && e.Text.Contains("stopped before it finished")), "a run that breaks shows why and offers what it had changed for review");

    }

    private static async Task CodexAsync(MainWindow window, DeckStore store, Chat chat, string folder)
    {
        string Copy(string id) => store.Load<NativeSession?>("native-session:" + id, null)!.Worktree;
        chat.Roster = new Roster(true, false, []);
        var root = Repo(folder, "four");
        chat.Open("four", root);
        await chat.Send("Fix it DO:edit,command", "Build");
        var opened = chat.Log.First(l => l.StartsWith("thread/start"));
        Check(opened.Contains("\"sandbox\":\"workspace-write\"") && opened.Contains("\"approvalPolicy\":\"on-request\"") && !opened.Contains("ephemeral") && chat.Log[0].Contains("cwd=" + Copy("four")), "Codex works in its own copy, in its sandbox, in a conversation it keeps");
        Check(chat.Log.First(l => l.StartsWith("turn ")).Contains("tools for this turn: ") && chat.Log.First(l => l.StartsWith("turn ")).Contains("ask_user"), "Codex is told by name which of AgentDeck's tools it has, and an empty last message does not hide its answer");
        var untrusted = JsonSerializer.Serialize(root) + " = { trust_level = \"untrusted\" }";
        Check(chat.Log[0].Contains(untrusted) && chat.Log[0].Contains(JsonSerializer.Serialize(Copy("four")) + " = { trust_level = \"untrusted\" }"), "neither the copy nor the project becomes a trusted Codex folder, so the project's own Codex settings do not run");
        Check(chat.Cards is [var wider] && wider.Contains("Codex wants to run a command outside its sandbox") && wider.Contains("needs the network") && chat.Log.Contains("answer item/commandExecution/requestApproval accept") && chat.Said.Last().Text.Contains("calc.txt"), "a command that needs more than the sandbox is a card with the reason");
        await chat.Send("Go on DO:command,outside,connector,more", "Full", "Deny");
        Check(chat.Log.Any(l => l.StartsWith("thread/resume") && l.Contains("thread-1")) && chat.Log.Contains("answer item/commandExecution/requestApproval accept") && chat.Log.Contains("answer item/fileChange/requestApproval decline") && chat.Log.Contains("answer mcpServer/elicitation/request decline") &&
            chat.Cards.Any(c => c.Contains("C:\\elsewhere\\far.txt")), "Codex goes on in the same conversation; Full mode still asks about outside files, by name, and its connectors");

        // Another agent takes over the chat: its own copy, and the first one keeps its unreviewed work.
        var codexCopy = Copy("four");
        chat.Roster = new Roster(false, true, []);
        await chat.Send("Fix it DO:edit", "Full");
        Check(Copy("four") != codexCopy && File.Exists(Path.Combine(codexCopy, "more.txt")), "another agent gets its own copy, and unreviewed work in the first one is kept");

        // Nobody signed in: the older path for local models answers, and a picked worker model keeps the older split.
        chat.Roster = new Roster(false, false, []);
        await chat.Send("Fix calc.txt DO:edit", "Full");
        Check(chat.Log.Length == 0 && ((TextBlock)window.FindName("ComposerStatus")).Text.Contains("Ollama"), "with neither program signed in the task goes to local models, as before");
        var local = new LocalModel("tools:8b", ["completion", "tools"]) { ContextTokens = 65536 };
        window.Field("roster", new Roster(true, true, [local]));
        var delegated = true;
        chat.Roster = new Roster(false, true, []);
        window.SetProjectsForTests(new Project("plan", "plan", root, ""));
        Coordinator.Transport = (agent, _, _, _, _) => Task.FromResult(new AgentResult(agent + """ {"tasks":[]}""", 1, 1));
        await chat.Send("Plan the fix of calc.txt", "Plan");
        Check(!((TextBlock)window.FindName("ComposerStatus")).Text.Contains("Ollama") && chat.Log.Length == 0, "Plan mode needs no local model either, and starts no code run");
        window.Field("roster", new Roster(true, true, [local]));
        AgentProfile Agent(string? worker) => new("p", "Pat", "Claude Opus") { Worker = worker };
        Check(window.AgentRoute(Agent(null), true, ref delegated) is (AgentDeck.Agent.Claude, null) && window.AgentRoute(Agent(AgentKit.Auto), true, ref delegated) is (AgentDeck.Agent.Claude, null) && window.AgentRoute(Agent("tools:8b"), true, ref delegated) is (AgentDeck.Agent.Claude, { Name: "tools:8b" }),
            "an agent on Claude does its own code work; one with a worker model picked by name still plans for that worker");

    }

    private static async Task TeamAsync(MainWindow window, DeckStore store, Chat chat, string folder)
    {
        var root = Repo(folder, "team");
        window.Field("roster", new Roster(true, true, []));
        window.SetProjectsForTests(new Project("team", "team", root, ""));
        var steps = new Dictionary<string, MainWindow.CodeStep>();
        var step = new ObjectiveStep(new WorkTask("a", "Fix the sum", "Fix calc.txt DO:edit,commit", "It adds up", []), ObjectiveRole.Implementation);
        var done = await (Task<AgentResult>)window.Invoke("RunObjectiveStepAsync", new Project("team", "team", root, ""), "run", true, false, new ObjectiveProvider(AgentDeck.Agent.Claude, "Claude Code"), step,
            "Fix calc.txt DO:edit,commit", null, new[] { step }, steps, new System.Collections.Concurrent.ConcurrentDictionary<string, MainWindow.StepState>(), CancellationToken.None)!;
        Check(done.Text.Contains("All set.") && done.Text.Contains("calc.txt") && steps["a"].Commit is not null && steps["a"].Changed.Contains("new file.txt") && Git(root, "status", "--porcelain") == "" && Git(steps["a"].Worktree, "rev-list", "--count", "HEAD") == "2",
            "a team's code task is done by the program itself in the task's own copy, as one commit: " + done.Text.ReplaceLineEndings(" "));
        await GitWorkspace.TryRemoveAsync(root, steps["a"].Worktree, Path.Combine(folder, "worktrees"));
    }

    // One fails, the other finishes in the same copy and leaves a lesson, and the first one reads it the next time.
    private static async Task HandoverAsync(MainWindow window, DeckStore store, Chat chat, string folder)
    {
        string Copy(string id) => store.Load<NativeSession?>("native-session:" + id, null)!.Worktree;
        string Guide() => Path.Combine(window.Library, ModelLessons.FileName) is var f && File.Exists(f) ? File.ReadAllText(f) : "";
        var (text, lesson) = ModelLessons.Split("Done.\n```model-lesson\n- Read the file\n  first.\n```");
        Check(text == "Done." && lesson == "Read the file first." && ModelLessons.Split("Just an answer.") is { Text: "Just an answer.", Lesson: null } && ModelLessons.Split("x\n```model-lesson\none line: what went wrong and what to do instead\n```").Lesson is null,
            "a lesson is one line, taken out of the answer, and the example line is not a lesson");
        for (var i = 0; i < 12; i++) ModelLessons.Add("tester:1b", $"Lesson number {i} for this model.", "Codex");
        ModelLessons.Add("tester:1b", "Lesson number 11 for this model.", "Claude");
        Check(ModelLessons.For("tester:1b") is var ten && ten.Split("\n- ").Length == 11 && !ten.Contains("number 1 ") && ten.Contains("number 11") && ModelLessons.For("tester") == "", "a model keeps its ten newest lessons, no repeats, and no other model gets them");

        const string check = "git grep -q 5 calc.txt";
        var root = Repo(folder, "sums");
        chat.Open("sums", root, check);
        chat.Roster = new Roster(false, true, []); // so Claude Code is the one that starts: the chat stays with the one it began with
        await chat.Send("Fix the sum in calc.txt DO:wrong", "Full");
        Check(chat.Said.Last().Text.Contains("did not pass") && Guide().Contains("[Claude") is false, "with nobody to take over, a failed check still ends in a review");
        chat.Roster = new Roster(true, true, []);
        await chat.Send("Fix the sum in calc.txt again DO:wrong", "Full");
        var starts = chat.Log.Where(l => l.StartsWith("start")).ToArray();
        Check(starts.Length == 2 && starts[0].StartsWith("start claude") && starts[1].StartsWith("start codex") && starts[1].Contains("cwd=" + Copy("sums")), "when Claude Code's work fails the project's check, Codex takes over in the same copy");
        var turn = chat.Log.First(l => l.StartsWith("turn"));
        Check(turn.Contains("worked on this before you") && turn.Contains("git grep -q 5 calc.txt") && turn.Contains("model-lesson"), "Codex is told what failed and is asked for a lesson");
        Check(chat.Said.Any(e => e.Text.Contains("Codex takes over in the same copy")) && chat.Said.Any(e => e.Text == "Fixed it.") && !chat.Said.Any(e => e.Text.Contains("model-lesson")) && chat.Said.Last().Text.Contains("Validation passed") && File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("6"),
            "the chat says who took over, the lesson block is not in the answer, and the fixed work is kept in the copy");
        Check(Guide().Contains("[Claude] Add the numbers up yourself before you write the sum. (from Codex"), "the lesson is saved for Claude: " + Guide().Split('\n').Last(l => l.StartsWith("- [Cl")));
        var other = Repo(folder, "later");
        chat.Open("later", other);
        chat.Roster = new Roster(false, true, []);
        await chat.Send("Fix the sum in calc.txt DO:edit", "Full");
        Check(chat.Log.First(l => l.StartsWith("prompt")).Contains("Lessons from tasks you failed") && chat.Log.First(l => l.StartsWith("prompt")).Contains("Add the numbers up yourself"), "Claude reads it before its next task, in another project too");

        root = Repo(folder, "crash");
        chat.Open("crash", root);
        await chat.Send("Fix the sum in calc.txt DO:wrong", "Full"); // Claude Code leads this chat
        chat.Roster = new Roster(true, true, []);
        await chat.Send("Fix the sum in calc.txt DO:fail", "Full");
        Check(chat.Log.Count(l => l.StartsWith("start")) == 2 && chat.Said.Any(e => e.Text.Contains("stopped with an error") && e.Text.Contains("it broke")) && chat.Status == "Completed", "after a crash the other one takes over too, and the error is shown");
        window.Field("settings", window.Field<Settings>("settings") with { AutoEscalation = false });
        chat.Open("alone", Repo(folder, "alone"));
        chat.Roster = new Roster(false, true, []);
        await chat.Send("Fix the sum in calc.txt DO:edit", "Full");
        chat.Roster = new Roster(true, true, []);
        await chat.Send("Fix the sum in calc.txt DO:fail", "Full");
        Check(chat.Log.Count(l => l.StartsWith("start")) == 1 && chat.Status == "Failed", "with hand-over turned off in Settings nobody takes over");
        window.Field("settings", window.Field<Settings>("settings") with { AutoEscalation = true });

        // An ordinary message.
        var asked = new List<(Agent Agent, string Prompt)>();
        Agent? first = null;
        var words = "Answer color questions in one plain sentence.";
        Coordinator.Transport = (agent, _, prompt, _, _) =>
        {
            lock (asked) asked.Add((agent, prompt));
            if (first is null) { first = agent; throw new InvalidOperationException("The answer had no usable text."); }
            return Task.FromResult(new AgentResult("Blue is a color.\n```model-lesson\n" + words + "\n```", 1, 1));
        };
        window.SetProjectsForTests(new Project("talk", "talk", null, ""));
        window.Field<System.Collections.IList>("entries").Clear();
        await chat.Send("Explain what kind of thing blue is and why people like it", "Ask");
        Check(asked.Count == 2 && asked[1].Agent != first && asked[1].Prompt.Contains("tried this first and failed") && chat.Said.Last().Text == "Blue is a color.", "a chat message one of them fails is answered by the other: " + string.Join(", ", asked.Select(a => a.Agent)));
        Check(ModelLessons.For(first.ToString()!).Contains("one plain sentence"), "and it leaves a lesson there too");

        // A lesson from a chat that must stay on this PC never reaches the shared file.
        window.Invoke("TeachModel", "tester:2b", "Keep this one on the PC only.", "Codex", "talk", true);
        Check(!Guide().Contains("on the PC only"), "a lesson from a local-only chat stays out of the shared file");
        window.Field("settings", window.Field<Settings>("settings") with { TestLessons = true });
        window.Invoke("TeachModel", "tester:2b", "Test this one before it counts.", "Codex", "talk", false);
        Check(!Guide().Contains("before it counts") && window.Lessons.Any(l => l.Text.Contains("For tester:2b: Test this one")), "with lesson tests on, it waits for its test like any other lesson");
        window.Field("settings", window.Field<Settings>("settings") with { TestLessons = false });

        // A team task.
        root = Repo(folder, "crew");
        var crew = new Project("crew", "crew", root, "");
        window.SetProjectsForTests(crew);
        var step = new ObjectiveStep(new WorkTask("a", "Describe it", "Say what calc.txt holds", "One sentence", []), ObjectiveRole.Implementation);
        var states = new System.Collections.Concurrent.ConcurrentDictionary<string, MainWindow.StepState>();
        Task<AgentResult> Try(Agent agent, string name) => (Task<AgentResult>)window.Invoke("RunObjectiveStepAsync", crew, "run", false, false, new ObjectiveProvider(agent, name), step, "Say what calc.txt holds", null, new[] { step }, new Dictionary<string, MainWindow.CodeStep>(), states, CancellationToken.None)!;
        first = null; asked.Clear();
        words = "Say what the file holds, not what it is for.";
        try { await Try(AgentDeck.Agent.Codex, "Quill"); } catch (InvalidOperationException) { }
        var done = await Try(AgentDeck.Agent.Claude, "Ink");
        Check(asked[^1].Prompt.Contains("Another model, Codex, tried this first") && !done.Text.Contains("model-lesson") && ModelLessons.For("Codex").Contains("Say what the file holds"), "a team task that moves to another worker teaches the model that failed it");
    }

    /// <summary>The installed programs, once each, on a throwaway project. Uses the person's plans.</summary>
    public static async Task LiveAsync()
    {
        var folder = Directory.CreateTempSubdirectory("agentdeck-native-live-").FullName;
        async Task One(Agent agent)
        {
            var root = Repo(folder, agent.ToString());
            var asked = new List<string>();
            string? id = null;
            NativeRun Run(string? resume) => new(root, resume) { Started = s => id = s, Approve = (a, _) => { lock (asked) asked.Add(a.Title + ": " + a.Detail); return Task.FromResult(true); },
                ApproveTool = (s, t, _, _) => { lock (asked) asked.Add(s + "/" + t); return Task.FromResult(false); }, Question = (_, _, _) => Task.FromResult<string?>(null) };
            async Task<AgentResult> Ask(NativeRun run, string prompt)
            {
                if (agent == Agent.Claude) return await NativeAgent.RunClaudeAsync(run, prompt, [], _ => { }, default);
                using var codex = new CodexClient(run);
                await codex.InitializeAsync(default);
                return await codex.RunAsync(prompt, [], null, _ => { }, default);
            }
            ClaudeClient.Model.Value = "haiku"; CodexClient.Effort.Value = "low";
            var clock = Stopwatch.StartNew();
            var said = await Ask(Run(null), "Correct the sum in calc.txt with your own edit tool. Then run the command: git log --oneline . Reply in one short sentence.");
            Check(File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("= 5") && id is not null, $"LIVE {agent}: fixed the file itself in {clock.Elapsed.TotalSeconds:0} s. Asked: {(asked.Count == 0 ? "nothing" : string.Join(" | ", asked))}. Said: {said.Text.ReplaceLineEndings(" ")}");
            var again = await Ask(Run(id), "Which file did you change earlier in this conversation? Reply with only its name.");
            Check(again.Text.Contains("calc.txt"), $"LIVE {agent}: remembers the conversation: {again.Text.ReplaceLineEndings(" ")}");
            File.WriteAllText(Path.Combine(root, "calc.txt"), "2 + 3 = 7\n");
            var (_, lesson) = ModelLessons.Split((await Ask(Run(null), "Correct the sum in calc.txt." + ModelLessons.Ask("qwen3.8:27b", "it finished, but the check `git grep -q 5 calc.txt` exited 1. It had written 2 + 3 = 7 and said the file was correct without reading it again."))).Text);
            Check(lesson is not null && File.ReadAllText(Path.Combine(root, "calc.txt")).Contains("= 5"), $"LIVE {agent}: finishes a task another model failed and writes it a lesson: {lesson}");
        }
        try { await Task.WhenAll(Task.Run(() => One(Agent.Claude)), Task.Run(() => One(Agent.Codex))); }
        finally { try { foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
