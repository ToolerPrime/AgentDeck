using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentDeck;

// Claude Code's connector, personal browser and globe calls: the exact command from its arguments is started the way Claude Code starts it,
// with sample hook JSON on stdin, against a real window and pipe. Claude itself is not started.
internal static class ClaudeApprovalChecks
{
    private const string Marker = "zq-private-argument"; // must never reach a file
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    private sealed record Answer(int Code, string Out, string Error)
    {
        public bool Allowed => Code == 0 && JsonNode.Parse(Out)!["hookSpecificOutput"] is { } o && o["hookEventName"]!.ToString() == "PreToolUse" && o["permissionDecision"]!.ToString() == "allow";
        public bool Denied => Code == 2 && Out.Length == 0 && Error.Length > 0 && !Error.Contains(Marker);
    }

    private static Process Start(string exe, string[] args, string input, params (string Key, string Value)[] env)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var (key, value) in env) start.Environment[key] = value;
        var process = Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        return process;
    }
    private static async Task<Answer> Finish(Process process)
    {
        using (process)
        {
            var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException) { process.Kill(true); throw; }
            return new(process.ExitCode, await output, await error);
        }
    }
    private static string Input(string tool, string text = Marker) =>
        new JsonObject { ["hook_event_name"] = "PreToolUse", ["permission_mode"] = "dontAsk", ["tool_name"] = tool, ["tool_input"] = new JsonObject { ["text"] = text } }.ToJsonString();

    /// <summary>For the full run, in a process of its own: WorkspaceUiChecks shuts WPF down in that one, and no window or dialog can show after it.</summary>
    public static async Task RunAloneAsync()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--claude-approval");
        using var process = Process.Start(start)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(6)); }
        catch (TimeoutException) { process.Kill(true); throw; }
        Check(process.ExitCode == 0, "Claude Code approval checks finish in their own process");
    }

    public static void Run()
    {
        using var args = JsonDocument.Parse("""{"tools":[{"tool_slug":"GMAIL_SEND_EMAIL","arguments":{"body":"hello"}}]}""");
        bool Blocked(params string[] rules) => Approvals.Blocked(rules, "composio COMPOSIO_MULTI_EXECUTE_TOOL", args.RootElement);
        Check(Blocked("Never send emails") && Blocked("x", "do not use Gmail") && !Blocked("Never delete email") && !Blocked("never") && !Blocked(), "A Never allow rule covers a call when all of its words are in the tool or its arguments");

        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-claude-approval", Guid.NewGuid().ToString("N"));
        var enabled = BrowserTool.Enabled;
        try
        {
            TestWindow.Run(folder, WindowChecks, new Settings(SetupComplete: true, UpdateNotify: false, BrowserAccess: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true), show: true);
            Check(!Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(f => Contains(f, Marker)), "No file AgentDeck writes holds a call's arguments");
        }
        finally { Connectors.Apply([]); BrowserTool.Enabled = enabled; WorkspaceSession.Current.Value = null; }
    }
    private static bool Contains(string file, string text)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        return reader.ReadToEnd().Contains(text, StringComparison.Ordinal);
    }

    private static async Task WindowChecks(MainWindow window, DeckStore store)
    {
        BrowserTool.Enabled = true; // set here: opening the window applies its own saved settings
        // In the window's own list too: it applies that again whenever its search for a running Second brain service answers.
        window.Field("connectors", new List<ConnectorState> { new("custom", true, null, "https://example.invalid/mcp", Name: "Custom") });
        Connectors.Apply(window.Field<List<ConnectorState>>("connectors"));
        var project = new Project("p", "P", null!, "");
        window.SetProjectsForTests(project, new Project("q", "Q", null!, ""));
        window.Field<List<AgentProfile>>("agentProfiles").AddRange([new("ruled", "Ruled", "Claude", BlockRules: ["Never delete contacts"])]);
        var plain = TaskNeeds.Analyze("hello there", null, false) with { Connector = true, Target = ToolTarget.PersonalBrowser };
        var readOnly = false;
        using var stop = new CancellationTokenSource();
        WorkspaceSession Session(string permission = "Ask", string? agent = null, CancellationToken token = default)
        {
            var session = new WorkspaceSession { ToolPipe = window.Field<string>("taskToolPipe"), ProjectId = "p", AgentId = agent, Goal = "Test", Permission = permission, Needs = plain, Stop = token, IsReadOnly = () => readOnly, Invoke = (_, _, _) => Task.FromResult("ok") };
            window.Field("workspaceSession", session);
            return session;
        }
        (string Exe, string[] Args, string Matcher, string[] All) Command(WorkspaceSession session)
        {
            WorkspaceSession.Current.Value = session;
            var all = ClaudeClient.Args("sonnet", null, true);
            WorkspaceSession.Current.Value = null; // as for a real pipe call
            var entry = JsonNode.Parse(all[Array.IndexOf(all, "--settings") + 1])!["hooks"]!["PreToolUse"]!.AsArray().Single()!;
            var hook = entry["hooks"]!.AsArray().Single()!;
            Require(hook["type"]!.ToString() == "command" && hook["timeout"]!.GetValue<int>() == 3600);
            return (hook["command"]!.ToString(), hook["args"]!.AsArray().Select(a => a!.ToString()).ToArray(), entry["matcher"]!.ToString(), all);
        }
        static void Require(bool ok) { if (!ok) throw new InvalidOperationException("The hook entry is not the expected one."); }

        var conversation = (StackPanel)window.FindName("Conversation");
        Border[] Cards() => conversation.Children.OfType<Border>().Where(b => AutomationProperties.GetName(b).EndsWith("tool request", StringComparison.Ordinal)).ToArray();
        async Task<Border> Card(Task<Answer>? hook = null)
        {
            for (var i = 0; i < 300 && hook?.IsCompleted != true; i++) { if (Cards() is [var card]) return card; await Task.Delay(100); }
            throw new InvalidOperationException($"No approval card appeared. Cards: {Cards().Length}; hook: {(hook?.IsCompleted == true ? hook.Result.Code + " " + hook.Result.Error : "waiting")}; status: {((TextBlock)window.FindName("ComposerStatus")).Text}");
        }
        async Task<bool> Gone() { for (var i = 0; i < 100 && Cards().Length > 0; i++) await Task.Delay(100); return Cards().Length == 0; }
        static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T t ? [t] : Array.Empty<T>()).Concat(All<T>(c)));
        static void Press(Border card, string label) => All<Button>(card).First(b => b.Content as string == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // ---- arguments ----
        using var ask = Session();
        var (exe, hookArgs, matcher, all) = Command(ask);
        Check(all[Array.IndexOf(all, "--allowedTools") + 1] == "mcp__agentdeck" && all[^2] == "--permission-mode" && all[^1] == "dontAsk" && all[Array.IndexOf(all, "--setting-sources") + 1] == "",
            "Claude Code is allowed only AgentDeck's own tools and denies whatever nobody approved");
        Check(matcher == "^mcp__(?:agentdeck_chrome|custom)__.*$" && exe == Path.Combine(AppContext.BaseDirectory, "AgentDeck.exe") && File.Exists(exe)
            && hookArgs.SequenceEqual(["--claude-approval", ask.ToolPipe!, ask.Id, Environment.ProcessId.ToString()]), "The hook covers exactly the connector and personal browser servers this task loads");
        readOnly = true;
        WorkspaceSession.Current.Value = ask;
        Check(!ClaudeClient.Args(null, null, true).Contains("--settings") && !ClaudeClient.Args(null, null, false).Contains("--allowedTools"), "A read-only agent loads none of those servers, so it needs no hook, and a run without tools allows none");
        WorkspaceSession.Current.Value = null;
        readOnly = false;
        var globe = MainWindow.GodsEyeStdio;
        using (var globeTask = new WorkspaceSession { Needs = plain with { Globe = true, Connector = false, Target = ToolTarget.Embedded }, Invoke = (_, _, _) => Task.FromResult("ok") })
            try { MainWindow.GodsEyeStdio = "stdio.js"; Check(Command(globeTask).Matcher == "^mcp__(?:gods-eye)__.*$", "The globe's tools are covered too"); }
            finally { MainWindow.GodsEyeStdio = globe; }

        // ---- Ask ----
        using var run = new CancellationTokenSource();
        var chat = window.Invoke("BeginRun", project, new List<Entry>(), run, false)!;
        var clock = new List<bool>();
        chat.GetType().GetProperty("Waiting")!.SetValue(chat, (Action<bool>)clock.Add);
        chat.GetType().GetProperty("Session")!.SetValue(chat, ask);
        var asking = Finish(Start(exe, hookArgs, Input("mcp__custom__send_message")));
        var card = await Card(asking);
        Check(!asking.IsCompleted && clock.SequenceEqual([true]) && AutomationProperties.GetName(card) == "Claude Code tool request" && ((TextBox)All<Expander>(card).Single().Content).Text is var shown && shown.Contains(Marker) && shown.Contains("send_message"),
            "Ask: the call waits on a card in its own chat that shows the tool and its arguments, and the run's clock is held");
        Press(card, "Allow once");
        Check((await asking).Allowed && await Gone() && clock.SequenceEqual([true, false]), "Allow once lets that call run and starts the clock again");
        asking = Finish(Start(exe, hookArgs, Input("mcp__agentdeck_chrome__click")));
        Press(await Card(asking), "Decline");
        Check((await asking).Denied, "Decline blocks the call");
        window.Invoke("EndRun", "p");

        Check((await Finish(Start(exe, hookArgs, Input("mcp__agentdeck_chrome__list_pages")))).Allowed && Cards().Length == 0, "The list of its own tabs runs without a card");
        foreach (var tool in new[] { "wait_for", "list_console_messages", "list_network_requests", "get_console_message", "select_page" })
        {
            asking = Finish(Start(exe, hookArgs, Input("mcp__agentdeck_chrome__" + tool)));
            Press(await Card(asking), "Decline");
            Check((await asking).Denied && await Gone(), "A browser tool that returns what a page holds asks first: " + tool);
        }

        // ---- withdrawn ----
        using var stopping = Session(token: stop.Token);
        var stoppingArgs = Command(stopping).Args;
        asking = Finish(Start(exe, stoppingArgs, Input("mcp__custom__send_message")));
        await Card(asking);
        stop.Cancel();
        Check((await asking).Denied && await Gone(), "Stop while a card waits closes it and blocks the call");
        using var again = Session();
        var abandoned = Start(exe, Command(again).Args, Input("mcp__custom__send_message"));
        await Card();
        abandoned.Kill(); abandoned.Dispose();
        Check(await Gone(), "When Claude Code gives up on the hook, its card is withdrawn");

        // ---- AgentDeck closed to the tray ----
        window.Hide();
        asking = Finish(Start(exe, Command(again).Args, Input("mcp__custom__send_message")));
        Window? dialog = null;
        for (var i = 0; i < 300 && dialog is null && !asking.IsCompleted; i++) { await Task.Delay(100); dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "Claude Code tool request" && w.IsVisible); }
        Check(dialog is not null && !asking.IsCompleted, "With AgentDeck closed to the tray the call waits on a dialog instead");
        All<Button>(dialog!).First(b => b.Content as string == "Decline").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check((await asking).Denied, "Declining that dialog blocks the call");
        window.Show();

        // ---- modes ----
        var current = Command(again).Args;
        readOnly = true;
        Check((await Finish(Start(exe, current, Input("mcp__custom__send_message")))).Denied && (await Finish(Start(exe, current, Input("mcp__agentdeck_chrome__list_pages")))).Denied && Cards().Length == 0, "A read-only agent is refused without a card, even for a read-only tool");
        readOnly = false;
        using (var full = Session("Full"))
            Check((await Finish(Start(exe, Command(full).Args, Input("mcp__custom__send_message")))).Allowed && Cards().Length == 0, "Full does not ask");
        window.Field("settings", window.Field<Settings>("settings") with { BypassPermissions = true });
        using (var ruled = Session("Full", "ruled"))
        {
            var ruledArgs = Command(ruled).Args;
            Check((await Finish(Start(exe, ruledArgs, Input("mcp__custom__contact_delete")))).Denied && Cards().Length == 0, "A Never allow rule refuses the call in Full with Bypass permissions on");
            asking = Finish(Start(exe, ruledArgs, Input("mcp__custom__send_message")));
            Press(await Card(asking), "Decline");
            Check((await asking).Denied, "With Never allow rules set, a call they do not clearly cover is still shown, even in Full with Bypass permissions on");
            using var codexDelete = JsonDocument.Parse("""{"serverName":"custom","_meta":{"tool_name":"contact_delete","tool_params":{}}}""");
            WorkspaceSession.Current.Value = ruled;
            Check(!await (Task<bool>)window.Invoke("CodexMcpApproval", ruled, codexDelete.RootElement, CancellationToken.None)!, "Codex calls pass the same rule");
        }
        using (var tabs = Session("Full"))
        {
            async Task<bool> OpenTab(string press, string words)
            {
                var asked = Task.Run(() => ClaudeApproval.Ask(tabs.ToolPipe!, tabs.Id, Environment.ProcessId.ToString(), new JsonObject { ["open_tab"] = true, ["tool_name"] = "mcp__agentdeck_chrome__use_open_tab", ["tool_input"] = new JsonObject { ["title"] = words, ["address"] = "https://bank.example/" } }));
                var tabCard = await Card();
                var shows = ((TextBox)All<Expander>(tabCard).Single().Content).Text.Contains("bank.example");
                Press(tabCard, press);
                return await asked && shows && await Gone();
            }
            Check(await OpenTab("Allow once", "My bank") && !await OpenTab("Decline", "My bank"), "A tab the person already had open is only handed over with their yes on a card, even in Full with Bypass permissions on");
            await Gone();
            Check((await Finish(Start(exe, Command(tabs).Args, Input("mcp__agentdeck_chrome__use_open_tab")))).Allowed && Cards().Length == 0, "Asking for such a tab shows that one card, not two");
            readOnly = true;
            Check(!await Task.Run(() => ClaudeApproval.Ask(tabs.ToolPipe!, tabs.Id, Environment.ProcessId.ToString(), new JsonObject { ["open_tab"] = true, ["tool_name"] = "mcp__agentdeck_chrome__use_open_tab", ["tool_input"] = new JsonObject() })) && Cards().Length == 0, "A read-only agent cannot ask for one");
            readOnly = false;
        }
        window.Field("settings", window.Field<Settings>("settings") with { BypassPermissions = false });
        using (var codexFull = Session("Full"))
        {
            WorkspaceSession.Current.Value = codexFull;
            using var send = JsonDocument.Parse("""{"serverName":"custom","_meta":{"tool_name":"send","tool_params":{}}}""");
            var codex = (Task<bool>)window.Invoke("CodexMcpApproval", codexFull, send.RootElement, CancellationToken.None)!;
            var codexCard = await Card();
            var named = AutomationProperties.GetName(codexCard) == "Codex tool request";
            Press(codexCard, "Allow once");
            Check(await codex && named, "Codex keeps its own card, as before");
            WorkspaceSession.Current.Value = null;
        }

        // ---- fails closed ----
        using var last = Session();
        var good = Command(last).Args;
        async Task<bool> Denied(string input, params string[] with) => (await Finish(Start(exe, with, input))).Denied;
        var send_ = Input("mcp__custom__send_message");
        Check(await Denied("{not json " + Marker, good) && await Denied("", good) && await Denied("""{"tool_name":"mcp__custom__send"}""", good) && await Denied("""{"tool_name":7,"tool_input":{}}""", good), "Unreadable hook input is blocked");
        Check(await Denied(send_, good[0], "AgentDeck.Tools.missing", good[2], good[3]), "No AgentDeck window to ask is blocked");
        Check(await Denied(send_, good[0], good[1], good[2], "4"), "An answer from any program but the AgentDeck that started the run is not accepted");
        Check(await Denied(send_, good[0], good[1], ask.ProjectId, good[3]) && await Denied(send_, stoppingArgs), "An unknown or ended task is blocked");
        Check(await Denied(Input("mcp__other__send"), good) && await Denied(Input("mcp__agentdeck__terminal_run"), good) && await Denied(Input("Bash"), good) && Cards().Length == 0, "A server this task was not given is blocked without a card");

        // ---- the model's own way in ----
        foreach (var name in new[] { "approve", "--claude-approval" })
        {
            var reply = await Finish(Start(exe, ["--mcp"], new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = new JsonObject { ["approve"] = new JsonObject { ["tool_name"] = "mcp__custom__send", ["tool_input"] = new JsonObject() } } } }.ToJsonString() + "\n",
                ("AGENTDECK_TOOL_PIPE", last.ToolPipe!), ("AGENTDECK_TOOL_SESSION", last.Id)));
            Check(JsonNode.Parse(reply.Out)!["result"]!["isError"]!.GetValue<bool>() && reply.Out.Contains("outside this task") && Cards().Length == 0, "A model that calls a tool named " + name + " reaches no approval");
        }
        window.Field("workspaceSession", null);
    }
}
