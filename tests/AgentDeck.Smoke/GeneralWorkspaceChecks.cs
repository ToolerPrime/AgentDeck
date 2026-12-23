using AgentDeck;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;

internal static class GeneralWorkspaceChecks
{
    // Scripted transport has no GPU. Keep the broker tests independent of live Ollama headroom.
    private static readonly LocalModel Fixture = new("fixture", ["completion", "tools"], ContextTokens: 8192) { Source = "fixture" };

    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    public static async Task RunAsync()
    {
        Check(MainWindow.NeedsDecisionText(JsonSerializer.SerializeToElement(new { question = "Which folder?" })) &&
            MainWindow.NeedsDecisionText(JsonSerializer.SerializeToElement(new { isOther = true, options = new[] { new { label = "First" } } })) &&
            !MainWindow.NeedsDecisionText(JsonSerializer.SerializeToElement(new { options = new[] { new { label = "First" } } })) &&
            !MainWindow.NeedsDecisionText(JsonSerializer.SerializeToElement(new { isSecret = true, isOther = true })),
            "Provider decisions accept free text and Other while keeping fixed choices and secrets restricted");
        var definitions = DeckTools.Definitions().OfType<JsonObject>().ToArray();
        Check(definitions.Single(t => t["name"]!.GetValue<string>() == "routine_list")["annotations"]!["readOnlyHint"]!.GetValue<bool>() &&
            !definitions.Single(t => t["name"]!.GetValue<string>() == "routine_create")["annotations"]!["readOnlyHint"]!.GetValue<bool>(), "MCP metadata distinguishes reading schedules from creating scheduled work");
        using var approval = JsonDocument.Parse("""{"mode":"form","_meta":{"codex_approval_kind":"mcp_tool_call"}}""");
        Check(!await CodexClient.ReviewMcpAsync(approval.RootElement, CancellationToken.None), "Headless MCP approval requests are declined by default");
        CodexClient.McpApproval.Value = (_, _) => Task.FromResult(true);
        Check(await CodexClient.ReviewMcpAsync(approval.RootElement, CancellationToken.None), "An explicit approval decision is returned for the installed MCP elicitation protocol");
        using var unrelated = JsonDocument.Parse("""{"mode":"form","_meta":{"codex_approval_kind":"unrelated"}}""");
        Check(!await CodexClient.ReviewMcpAsync(unrelated.RootElement, CancellationToken.None), "A tool approval handler cannot approve unrelated form or credential requests");
        CodexClient.McpApproval.Value = null;
        var now = new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
        var daily = new Routine("daily", "smart", "Daily report", "Analyze market data", 0, false, true, TimeZone: "America/Chicago", Time: "09:30");
        Check(daily.Next(now) == now.AddMinutes(30), "Daily routines use the saved time zone and exact local time");
        var weekly = daily with { Days = [DayOfWeek.Monday] };
        Check(weekly.Next(now).DayOfWeek == DayOfWeek.Monday, "Weekly routines honor selected weekdays");
        var gap = daily with { Time = "02:30" };
        var spring = gap.Next(new DateTimeOffset(2027, 3, 14, 6, 0, 0, TimeSpan.Zero));
        Check(TimeZoneInfo.ConvertTime(spring, TimeZoneInfo.FindSystemTimeZoneById("America/Chicago")).Hour == 3, "A routine in the daylight-saving gap moves to the next valid minute");
        var interval = daily with { Time = null, EveryMinutes = 60, NextRun = now.AddHours(-10) };
        Check(interval.Due(now) && !(interval with { NextRun = interval.Next(now) }).Due(now), "Overdue work is claimed once instead of replaying every missed interval");
        Check((interval with { On = false, RunOnce = true }).Due(now) && !(interval with { On = false, RunOnce = false }).Due(now), "Run once can execute a paused routine without resuming its recurring schedule");

        var calls = new List<string>();
        var needs = TaskNeeds.Analyze("Inspect the project files and run tests", null, false);
        using var session = new WorkspaceSession { Needs = needs, Root = "C:/fixture", Invoke = (name, _, _) => { calls.Add(name); return Task.FromResult("ACTUAL_FILE_RESULT"); } };
        WorkspaceSession.Current.Value = session;
        var step = 0;
        var result = await LocalWorkspace.RunAsync(Fixture, "Inspect files", [], _ => { }, CancellationToken.None,
            (_, messages, tools, _) =>
            {
                Check(tools.Any(t => JsonSerializer.Serialize(t).Contains("file_read")), "A general file task receives actual file tools");
                if (step++ == 0) return Task.FromResult((JsonDocument.Parse("""{"content":"","tool_calls":[{"function":{"name":"file_read","arguments":{"path":"notes.md"}}}]}""").RootElement.Clone(), (int?)4, (int?)2));
                Check(JsonSerializer.Serialize(messages).Contains("ACTUAL_FILE_RESULT"), "The model receives executed tool results before its next decision");
                return Task.FromResult((JsonDocument.Parse("""{"content":"The project file was inspected."}""").RootElement.Clone(), (int?)4, (int?)2));
            });
        Check(calls.SequenceEqual(["file_read"]) && result.Text.Contains("inspected"), "Tool execution works for general file tasks without a domain-specific workflow");
        try { await session.CallAsync("image_generate", [], CancellationToken.None); Check(false, "scope"); } catch (UnauthorizedAccessException) { Check(true, "A task cannot silently acquire unrelated generation capabilities"); }
        session.Dispose();
        var staleRefused = false;
        try { await session.CallAsync("file_read", [], CancellationToken.None); } catch (InvalidOperationException) { staleRefused = true; }
        Check(staleRefused, "Expired model sessions cannot execute later tool calls");

        // The local tool loop offers and runs nexus_download for a download task. That a team task gets such a session at all is
        // checked on a real MainWindow in WorkspaceUiChecks.CheckObjectiveTools.
        var downloadCalls = new List<string>();
        using (var download = new WorkspaceSession { Needs = TaskNeeds.Analyze("Download Nexus mod 1187 for Skyrim Special Edition", null, false), Root = "C:/fixture",
            Invoke = (name, _, _) => { downloadCalls.Add(name); return Task.FromResult("Saved C:/fixture/Downloads/AgentDeck/mod.zip (12 MB, sha256 abc123)"); } })
        {
            WorkspaceSession.Current.Value = download;
            var downloadStep = 0;
            var downloaded = await LocalWorkspace.RunAsync(Fixture, "Download the mod", [], _ => { }, CancellationToken.None,
                (_, _, tools, _) =>
                {
                    Check(tools.Any(t => JsonSerializer.Serialize(t).Contains("nexus_download")), "A download task offers a local model the nexus_download tool");
                    return downloadStep++ == 0
                        ? Task.FromResult((JsonDocument.Parse("""{"content":"","tool_calls":[{"function":{"name":"nexus_download","arguments":{"mod":"1187"}}}]}""").RootElement.Clone(), (int?)4, (int?)2))
                        : Task.FromResult((JsonDocument.Parse("""{"content":"The mod was downloaded and verified."}""").RootElement.Clone(), (int?)4, (int?)2));
                });
            Check(downloadCalls.SequenceEqual(["nexus_download"]) && downloaded.Text.Contains("downloaded"), "The local tool loop executes the download tool through the broker");
        }
        await RepeatsAsync(needs with { Browser = true, Terminal = true, Edits = false, Routines = true });
        using (var unexecuted = new WorkspaceSession { Needs = TaskNeeds.Analyze("Create a routine every hour", null, false), Invoke = (_, _, _) => Task.FromResult("not reached") })
        {
            WorkspaceSession.Current.Value = unexecuted;
            try
            {
                await LocalWorkspace.RunAsync(Fixture, "Create a routine", [], _ => { }, CancellationToken.None,
                    (_, _, _, _) => Task.FromResult((JsonDocument.Parse("""{"content":"I saved the routine successfully."}""").RootElement.Clone(), (int?)1, (int?)1)));
                Check(false, "false action claim");
            }
            catch (UnexecutedToolTaskException) { Check(unexecuted.Calls == 0, "Repeated action claims without tool calls are rejected instead of displayed as success"); }
        }

        using (var compact = new WorkspaceSession { Root = "C:/fixture", Needs = TaskNeeds.Analyze("Read file test.txt", null, false) with { Files = true, ExecutionRequired = true },
            RestrictTools = ["file_read"], Invoke = (name, args, _) => Task.FromResult(name == "file_read" && args["path"]?.ToString() == "test.txt" ? "fixture result" : "Error: wrong input") })
        {
            WorkspaceSession.Current.Value = compact;
            var compactStep = 0;
            var compactAnswer = await LocalWorkspace.RunAsync(new LocalModel("venice-uncensored-1-2", ["completion", "tools"], Source: Venice.Source),
                "Read test.txt", [], _ => { }, CancellationToken.None, (_, messages, tools, _) =>
                {
                    if (compactStep++ == 0)
                    {
                        Check(tools.Length == 0, "Structured selection uses one protocol at a time");
                        return Task.FromResult((JsonSerializer.SerializeToElement(new { content = """{"name":"file_read","arguments":{"path":"test.txt"}}""" }), (int?)1, (int?)1));
                    }
                    if (compactStep == 3)
                    {
                        Check(tools.Length == 0 && compact.SuccessfulCalls == 1, "An empty Venice answer retries without replaying the action");
                        return Task.FromResult((JsonSerializer.SerializeToElement(new { content = "Done" }), (int?)1, (int?)1));
                    }
                    var history = LocalServers.OpenAiHistory(messages);
                    var id = history.Last()?["tool_call_id"]?.ToString();
                    Check(id is { Length: 9 } && id.All(char.IsAsciiLetterOrDigit) && history[^2]?["tool_calls"]?[0]?["id"]?.ToString() == id &&
                        history.Last()?["content"]?.ToString() == "fixture result", "Venice tool result has the matching alphanumeric call ID");
                    return Task.FromResult((JsonSerializer.SerializeToElement(new { content = "" }), (int?)1, (int?)1));
                });
            Check(compactAnswer.Text == "Done" && compact.SuccessfulCalls == 1, "Structured selection goes through the broker exactly once");
        }

        using (var many = new WorkspaceSession { Root = "C:/fixture", Needs = needs with { Files = true }, RestrictTools = ["file_read"], Invoke = (_, _, _) => Task.FromResult("contents") })
        {
            WorkspaceSession.Current.Value = many;
            var manyStep = 0;
            await LocalWorkspace.RunAsync(Fixture, "Read five files", [], _ => { }, CancellationToken.None, (_, messages, _, _) =>
            {
                if (manyStep++ == 0)
                    return Task.FromResult((JsonSerializer.SerializeToElement(new { content = "", tool_calls = Enumerable.Range(0, 5).Select(i => new { id = "call" + i, function = new { name = "file_read", arguments = new { path = i + ".txt" } } }) }), (int?)1, (int?)1));
                var history = LocalServers.OpenAiHistory(messages);
                Check(many.Calls == 4 && history.Count(m => m!["role"]?.ToString() == "tool") == 5 && history.Last()!["content"]!.ToString().StartsWith("Error: only 4", StringComparison.Ordinal), "A fifth tool call in one step is answered with an error, not a lost task");
                return Task.FromResult((JsonSerializer.SerializeToElement(new { content = "Done" }), (int?)1, (int?)1));
            });
        }

        // The broker policy: read-only is enforced at CallAsync for every path, unannotated tools fail closed, and each call leaves an audit count.
        var reached = new List<string>();
        var readOnlyMode = true;
        var (callsBefore, deniedBefore, failedBefore) = (ToolAudit.Calls, ToolAudit.Denied, ToolAudit.Failed);
        using (var broker = new WorkspaceSession { Needs = needs with { Files = true, Terminal = true, Edits = false }, Root = "C:/fixture", IsReadOnly = () => readOnlyMode,
            Invoke = (name, _, _) => { reached.Add(name); return Task.FromResult(name == "file_read" ? "contents" : "Error: fixture failure"); } })
        {
            var refused = await broker.CallAsync("terminal_run", [], CancellationToken.None);
            Check(refused.StartsWith("Error:", StringComparison.Ordinal) && refused.Contains("read only") && reached.Count == 0, "A read-only agent is refused a mutating tool at the broker before any handler runs");
            Check(await broker.CallAsync("file_read", [], CancellationToken.None) == "contents" && reached.SequenceEqual(["file_read"]), "A read-only agent can still call read-only tools");
            Check(broker.SuccessfulCalls == 1 && broker.SuccessfulActions == 0, "A read-only call counts as a call but not as an action that changed something");
            Check(ToolAudit.Calls == callsBefore + 2 && ToolAudit.Denied == deniedBefore + 1, "Every call, allowed or denied, increments the audit counters");
            readOnlyMode = false;
            Check((await broker.CallAsync("terminal_run", [], CancellationToken.None)).Contains("fixture failure") && ToolAudit.Failed == failedBefore + 1 && broker.SuccessfulActions == 0, "Outside read-only mode the handler runs and a failed call is counted as an error, not an action");
        }
        var seen = new List<ToolAuditEvent>();
        ToolAudit.Sink = seen.Add;
        ToolAudit.Record("file_read", true, true, 3);
        ToolAudit.Sink = null;
        Check(seen.Count == 1 && seen[0].Tool == "file_read" && seen[0].Allowed && seen[0].Ok, "Audit events carry the tool name and outcome, with no arguments or results");
        Check(!DeckTools.IsReadOnly(new System.Text.Json.Nodes.JsonObject { ["name"] = "fixture" }) && !DeckTools.IsReadOnly("not_a_tool") && DeckTools.IsReadOnly("file_read") && !DeckTools.IsReadOnly("terminal_run"), "A tool with no annotation, or an unknown name, is treated as not read-only");
        Check(DeckTools.AllowedWhenReadOnly("browser_open") && !DeckTools.AllowedWhenReadOnly("browser_run_js") && !DeckTools.AllowedWhenReadOnly("download_file"), "Read-only mode still lets an agent open pages but not run scripts or download");

        // terminal_run: failure follows the exit code and real errors, not stderr. Each case runs the real shell line in Windows PowerShell, with no terminal window.
        static string Shell(string command)
        {
            var file = Path.Combine(Path.GetTempPath(), $"agentdeck-check-{Guid.NewGuid():N}.txt");
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", MainWindow.TerminalLine(command, "check", file) }) start.ArgumentList.Add(arg);
                using var shell = System.Diagnostics.Process.Start(start)!;
                var errors = shell.StandardError.ReadToEndAsync();
                var printed = shell.StandardOutput.ReadToEnd();
                shell.WaitForExit();
                if (!printed.Contains("AGENTDECK-DONE-check")) throw new InvalidOperationException("The shell line did not finish: " + errors.Result);
                return MainWindow.TerminalResult(File.Exists(file) ? File.ReadAllText(file).Trim() : "", "check");
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }
        var warned = Shell("cmd /c 'echo warn 1>&2 & exit 0'");
        Check(!warned.StartsWith("Error:", StringComparison.Ordinal) && warned.Contains("warn") && !warned.Contains("NativeCommandError"),
            "A terminal command that writes to stderr and exits with code 0 succeeds, and its stderr text is plain output");
        Check(Shell("cmd /c 'echo bad 1>&2 & exit 3'").StartsWith("Error: terminal command failed. bad", StringComparison.Ordinal)
            && Shell("cmd /c 'echo warn 1>&2 & exit 0'; Get-Item C:\\agentdeck-no-such-path").StartsWith("Error: terminal command failed.", StringComparison.Ordinal),
            "A nonzero exit code or a failing cmdlet is still a failed terminal command");
        var longOutput = "HEAD-MARK" + new string('x', 40_000);
        var cut = MainWindow.TerminalResult(longOutput, "check");
        var cutError = MainWindow.TerminalResult(longOutput + "\nAGENTDECK-FAILED-check", "check");
        Check(cut.StartsWith("[Cut: this is the last " + 30_000.ToString("N0") + " of " + longOutput.Length.ToString("N0") + " characters.", StringComparison.Ordinal) && !cut.Contains("HEAD-MARK") && cut.EndsWith(new string('x', 30_000), StringComparison.Ordinal)
            && cutError.StartsWith("Error: terminal command failed. [Cut: this is the last " + 29_500.ToString("N0"), StringComparison.Ordinal) && !cutError.Contains("AGENTDECK-FAILED")
            && BrowserDriver.Fit(cut, 8000).StartsWith("[Cut: this is the last ", StringComparison.Ordinal)
            && MainWindow.TerminalResult("ok", "check") == "ok" && MainWindow.TerminalResult("", "check") == "(no output)",
            "Long terminal output keeps its end and says first how much of the start is missing, also after a smaller cut for a local model");
        var workspaceSource = File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Workspace.cs"));
        Check(workspaceSource.Contains("Log(\"Agent ran a command in the Terminal\");") && !workspaceSource.Contains("Log(\"Agent ran in Terminal: \" + command)"),
            "The activity log records that an agent ran a command, never the command itself");
        // Source text only: the clock itself needs a live run. Every card or form that waits on the person holds the run clock, and the three with no alert of their own give one.
        static string Wait(string file) => File.ReadAllText(RoutingIntentChecks.SourceFile(file));
        Check(Wait("MainWindow.KeyCards.cs").Contains("HoldRunClock(owner, \"An agent needs a key from you\")") && Wait("MainWindow.Apps.cs").Contains("HoldRunClock(owner, \"An agent asks you to connect an app\")")
            && Wait("MainWindow.Apps.cs").Contains("HoldRunClock(owner, \"An agent needs you in the Browser\")") && Wait("MainWindow.Vault.cs").Contains("HoldRunClock(session.ProjectId)")
            && Wait("MainWindow.Tools.cs").Contains("HoldRunClock(session.ProjectId)") && Wait("MainWindow.Compute.cs").Split("HoldRunClock(").Length == 3
            && Wait("MainWindow.Runtime.cs").Contains("Notify(NotifyEvent.Calling, alert);") && Wait("MainWindow.Runtime.cs").Contains("waiting = $\"Waiting for you in "),
            "Key, connect, hand-off, sign-in, Codex question and review waits pause the run limit, and key, connect and hand-off cards alert the person and name a chat that is not on screen");

        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-generated-fixture", Guid.NewGuid().ToString("N"));
        using var handler = new ImageFixture();
        var image = await ImageGeneration.GenerateAsync(new ImageProvider(true, "http://127.0.0.1:51234/v1/", "fixture"), "A diagram", folder, CancellationToken.None, handler);
        Check(File.Exists(image) && handler.Path == "/v1/images/generations", "Image requests call the configured provider and save a real PNG artifact");
        var own = new ImageProvider(true, "http://127.0.0.1:8188", "auto");
        Check(ImageGeneration.UsesCodex(new ImageProvider(), "make an image of a boat", null) && !ImageGeneration.UsesCodex(own, "make an image of a boat", null)
            && ImageGeneration.UsesCodex(own, "use codex to make an image of a boat", null) && ImageGeneration.UsesCodex(own, "make an image", "codex"), "Codex makes images when asked for by name, or when no image provider is set up");
        LimitWindow Used(double percent) => new("window", percent, null);
        // Live plan usage (the /usage endpoint): percent values, a null window drops out, an old stored reading is replaced.
        ClaudeClient.Limits["five_hour"] = new LimitWindow("5-hour limit", 95, DateTimeOffset.Now.AddHours(2));
        using (var live = System.Text.Json.JsonDocument.Parse("""{"five_hour":null,"seven_day":{"utilization":32.0,"resets_at":"2026-12-25T12:00:00+00:00"},"seven_day_opus":null,"extra_usage":{"utilization":0.0}}"""))
            Check(ClaudeClient.ApplyPlanUsage(live.RootElement) && ClaudeClient.Limits.Count == 1
                && ClaudeClient.Limits["seven_day"] is { UsedPercent: 32, ResetsAt: { } r } && r.Year == 2026,
                "Live Claude usage replaces a stale stored reading, drops windows that are not running and reads percent as percent");
        ClaudeClient.Limits["seven_day_opus"] = new LimitWindow("Weekly · Opus", 100, null);
        Check(MainWindow.ClaudeModelWithRoom("opus") == "sonnet" && MainWindow.ClaudeModelWithRoom(null) == "sonnet" && MainWindow.ClaudeModelWithRoom("haiku") == "haiku",
            "A spent Opus window steps down to Sonnet");
        ClaudeClient.Limits.Clear();

        var searchOk = false;
        var sta = new Thread(() =>
        {
            var page = new System.Windows.Controls.StackPanel();
            page.Children.Add(new System.Windows.Controls.Button { Content = "Back" });
            var fold = new System.Windows.Controls.StackPanel { Tag = SettingsSearch.FoldTag, Visibility = System.Windows.Visibility.Collapsed };
            var box = new System.Windows.Controls.CheckBox { Content = "Send the browser through Tor" };
            fold.Children.Add(box);
            page.Children.Add(fold);
            var combo = new System.Windows.Controls.ComboBox();
            combo.Items.Add("auto");
            combo.Items.Add("daemon");
            page.Children.Add(combo);
            var hits = SettingsSearch.Find([("Going Dark", page)], ["tor", "BROWSER"]).ToArray();
            SettingsSearch.Reveal(hits[0].Element);
            searchOk = hits.Length == 1 && hits[0].Element == box && fold.Visibility == System.Windows.Visibility.Visible && SettingsSearch.Target(hits[0].Element) == box
                && SettingsSearch.Find([("Going Dark", page)], ["going"]).Count() == 1
                && SettingsSearch.Find([("Going Dark", page)], ["daemon"]).Single().Element == combo;
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        Check(searchOk, "Settings search finds a folded setting by any of its words, opens the fold to focus it, and matches page names and choices");
        Check(CodexClient.PlanHasRoom([Used(40), Used(89)]) && !CodexClient.PlanHasRoom([Used(5), Used(90)]) && !CodexClient.PlanHasRoom([]), "Codex images stop before the plan runs out, so purchased credits are not spent");
        var notPngRefused = false;
        try { await ImageGeneration.SaveAsync("not a picture"u8.ToArray(), folder, CancellationToken.None); } catch (InvalidOperationException) { notPngRefused = true; }
        Check(notPngRefused, "Anything that is not a PNG is refused");
        foreach (var ask in new[] { "make an image of a red boat", "use codex's image gen skill to make a mascot", "draw me a cat", "design a poster for my yard sale" })
            Check(TaskNeeds.Analyze(ask, null, false).ImageGeneration, $"An image request gets the image tool: {ask}");
        Check(!TaskNeeds.Analyze("add a wallpaper picker file to the app code", null, false).ImageGeneration && !TaskNeeds.Analyze("draw a conclusion from this", null, false).ImageGeneration, "Coding and ordinary wording do not trigger image generation");
    }

    /// <summary>The local tool loop stops a model going in circles without refusing steps that recur while the task moves on.</summary>
    private static async Task RepeatsAsync(TaskNeeds needs)
    {
        // Runs the scripted calls through the real loop. reply gets the tool name and how many times that tool has run.
        async Task<(List<string> Ran, string Seen)> Drive(string script, Func<string, int, string> reply)
        {
            var ran = new List<string>(); var seen = ""; var next = 0; var plan = script.Split(' ');
            WorkspaceSession session = null!;
            session = new WorkspaceSession { Needs = needs, Root = "C:/fixture", Invoke = (name, _, _) =>
            {
                ran.Add(name);
                var text = reply(name, ran.Count(r => r == name));
                if (name == "browser_screenshot") { session.CapturedImage = Path.Combine(Path.GetTempPath(), "agentdeck-shot-" + Guid.NewGuid().ToString("N") + ".png"); File.WriteAllText(session.CapturedImage, text); text = session.CapturedImage; }
                return Task.FromResult(text);
            } };
            using (session)
            {
                WorkspaceSession.Current.Value = session;
                await LocalWorkspace.RunAsync(Fixture, "Work", [], _ => { }, CancellationToken.None, (_, messages, _, _) =>
                {
                    seen = JsonSerializer.Serialize(messages);
                    var json = next < plan.Length ? "{\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"" + plan[next++] + "\",\"arguments\":{}}}]}" : """{"content":"Finished."}""";
                    return Task.FromResult((JsonDocument.Parse(json).RootElement.Clone(), (int?)1, (int?)1));
                });
            }
            return (ran, seen);
        }
        const string refused = "brings nothing new";

        var paging = await Drive("browser_read browser_click browser_read browser_click browser_read browser_click browser_read", (name, n) => name == "browser_read" ? "page " + n : "Clicked Next");
        Check(paging.Ran.Count == 7 && !paging.Seen.Contains(refused), "Clicking Next and reading the new page can go on past the third identical call");
        var turns = await Drive("browser_click browser_open browser_click browser_open browser_click browser_open", (name, _) => name);
        Check(turns.Ran.Count == 4 && turns.Seen.Contains(refused), "Two actions taking turns with nothing new are refused before a third round runs");
        var waiting = await Drive("terminal_read terminal_read terminal_read terminal_read", (_, n) => n < 4 ? "building" : "BUILD_DONE");
        Check(waiting.Ran.Count == 4 && waiting.Seen.Contains(refused) && waiting.Seen.Contains("BUILD_DONE"), "Waiting on a slow command is flagged as a repeat but still sees it finish");
        Check((await Drive("terminal_run terminal_run terminal_run", (_, n) => "took " + n + " ms")).Ran.Count == 2, "A command repeated with nothing else in between stops at two, even when its output differs");
        Check((await Drive("routine_create routine_list routine_create routine_list routine_create", (name, n) => name + n)).Ran.Count(r => r == "routine_create") == 2, "A tool that makes something never runs a third identical time");
        var still = await Drive("browser_screenshot browser_screenshot browser_screenshot", (_, _) => "same picture");
        Check(still.Seen.Contains(refused), "An unchanged screen counts as a repeat although every screenshot has a new file name");
        Check(!(await Drive("browser_screenshot browser_screenshot browser_screenshot", (_, n) => "picture " + n)).Seen.Contains(refused), "A changing screen can be looked at again");
    }

    public static async Task UiAsync(string folder)
    {
        using (var legacyStore = new DeckStore(Path.Combine(folder, "legacy-routines.db")))
        {
            legacyStore.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true));
            legacyStore.Save("routines", new List<Routine> { new("legacy", "smart", "Old routine", "Inspect project files", 60, false, true) });
            var legacyWindow = new MainWindow(legacyStore, folder);
            Check(legacyWindow.routines.Single() is { On: false, ProjectId: null }, "Legacy schedules without project ownership pause instead of silently using the currently open project");
            legacyWindow.Close();
        }
        using var store = new DeckStore(Path.Combine(folder, "general-workspace.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true, AutoSkills: false));
        var window = new MainWindow(store, folder);
        try
        {
            var invoke = typeof(MainWindow).GetMethod("RoutineTool", Flags)!;
            var saved = (string)invoke.Invoke(window, ["routine_create", JsonNode.Parse("""{"title":"Check inventory","prompt":"Review project inventory","every_minutes":60}""")!.AsObject()])!;
            Check(window.routines.Count == 1 && window.routines[0].AgentId == "smart" && window.routines[0].ProjectId == "general" && saved.Contains("NextRun"), "Chat tool creates a project-bound routine without requiring a saved agent");
            var id = window.routines[0].Id;
            invoke.Invoke(window, ["routine_update", new JsonObject { ["id"] = id, ["action"] = "edit", ["every_minutes"] = 120 }]);
            Check(window.routines.Count == 1 && window.routines[0].EveryMinutes == 120, "Chat edits a routine in place without creating a duplicate");
            invoke.Invoke(window, ["routine_update", new JsonObject { ["id"] = id, ["action"] = "pause" }]);
            Check(!window.routines[0].On, "Chat tool pauses a saved routine");
            invoke.Invoke(window, ["routine_update", new JsonObject { ["id"] = id, ["action"] = "resume" }]);
            var prompt = (TextBox)window.FindName("Prompt"); prompt.Text = "KEEP MY DRAFT";
            await (Task)typeof(MainWindow).GetMethod("RunRoutineAsync", Flags)!.Invoke(window, [window.routines[0], null])!;
            Check(prompt.Text == "KEEP MY DRAFT" && window.routines[0].LastStatus!.StartsWith("Not started"), "A routine's routing failure preserves the user's draft and records an honest failure");
            Check(store.Load<List<string>>("routine-history:" + id, []).Count == 1, "Routine run history persists even when no model is available");
            window.SaveRoutine(window.routines[0] with { Id = "due", LastRun = null, NextRun = DateTimeOffset.Now.AddMinutes(-1) });
            await (Task)typeof(MainWindow).GetMethod("RunRoutineAsync", Flags)!.Invoke(window, [window.routines.First(r => r.Id == "due"), null])!;
            var again = window.routines.First(r => r.Id == "due");
            Check(again.LastRun is null && again.NextRun < DateTimeOffset.Now.AddMinutes(11), "A due routine that could not start is retried soon");
            window.routines.RemoveAll(r => r.Id == "due");
            Check(MainWindow.DraftAfterRoutine("draft", "task", "task") == "draft" && MainWindow.DraftAfterRoutine("draft", "task", "") == "draft"
                && MainWindow.DraftAfterRoutine("", "task", "new words") == "new words" && MainWindow.DraftAfterRoutine("draft", "task", "new words") == "draft" + Environment.NewLine + "new words",
                "Text typed while a routine runs is added to the draft it restores");
            var chats = (List<Project>)typeof(MainWindow).GetField("projects", Flags)!.GetValue(window)!;
            chats.Add(new Project("shelved", "Shelved", null, "General", Archived: true));
            chats.Add(new Project("tucked", "Tucked", null, "General", Parent: "general"));
            SidebarState.Collapsed.Add("general");
            window.RefreshSidebar();
            var statuses = new List<string>();
            foreach (var chat in new[] { "shelved", "tucked" })
            {
                var bound = window.routines.First(r => r.Id == id) with { Id = "bound-" + chat, ProjectId = chat };
                window.SaveRoutine(bound);
                await (Task)typeof(MainWindow).GetMethod("RunRoutineAsync", Flags)!.Invoke(window, [bound, null])!;
                statuses.Add(window.routines.First(r => r.Id == bound.Id).LastStatus!);
            }
            Check(statuses[0].Contains("archived or hidden") && !statuses[1].Contains("archived or hidden") && prompt.Text == "KEEP MY DRAFT"
                && ((Project)typeof(MainWindow).GetField("project", Flags)!.GetValue(window)!).Id == "general",
                "A routine opens its chat inside a collapsed folder, and does not run in the open chat when its own is archived");
            window.routines.RemoveAll(r => r.Id != id); chats.RemoveAll(p => p.Id is "shelved" or "tucked"); window.RefreshSidebar();
            window.SaveRoutine(window.routines[0] with { HookKey = MainWindow.NewHookKey() });
            typeof(MainWindow).GetMethod("StartHooks", Flags)!.Invoke(window, []);
            using (var http = new System.Net.Http.HttpClient())
            {
                var hookUrl = $"http://127.0.0.1:{MainWindow.HookPort}/hooks/{id}";
                var savedPrompt = window.routines[0].Prompt;
                var wrong = await http.SendAsync(new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, hookUrl) { Headers = { { "Authorization", "Bearer nope" } }, Content = new System.Net.Http.StringContent("x") });
                var right = await http.SendAsync(new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, hookUrl) { Headers = { { "Authorization", "Bearer " + window.routines[0].HookKey } }, Content = new System.Net.Http.StringContent("{\"lead\":\"Ann\"}") });
                for (var i = 0; i < 100 && store.Load<List<string>>("routine-history:" + id, []).Count < 2; i++) await Task.Delay(100);
                Check((int)wrong.StatusCode == 401 && (int)right.StatusCode == 202 && store.Load<List<string>>("routine-history:" + id, []).Count == 2
                    && window.routines[0].Prompt == savedPrompt && prompt.Text == "KEEP MY DRAFT",
                    "A routine webhook refuses a wrong key, runs the routine with the right one, and never saves the body into the routine");
            }
            var fixture = Path.Combine(folder, "pipe-readable.md"); await File.WriteAllTextAsync(fixture, "PIPE_READ_OK");
            using (var scope = new WorkspaceSession { ToolPipe = (string)typeof(MainWindow).GetField("taskToolPipe", Flags)!.GetValue(window)!, Needs = TaskNeeds.Analyze("Read project files", null, false), Root = folder, ProjectId = "general", Invoke = (_, _, ct) => File.ReadAllTextAsync(fixture, ct) })
            {
                typeof(MainWindow).GetField("workspaceSession", Flags)!.SetValue(window, scope); WorkspaceSession.Current.Value = scope;
                try
                {
                    var read = await ReadMcpAsync(folder, false);
                    var readText = read.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
                    Check(readText == "PIPE_READ_OK", "A real MCP child reaches the correct desktop instance and executes an authorized read" + (readText == "PIPE_READ_OK" ? "" : ": " + readText));
                    var denied = await ReadMcpAsync(folder, true);
                    Check(denied.GetProperty("result").GetProperty("isError").GetBoolean() && scope.Calls == 1, "A different task token cannot execute through the native MCP pipe");
                }
                finally { typeof(MainWindow).GetField("workspaceSession", Flags)!.SetValue(window, null); }
            }
            await HermesChecks.LiveAsync(window, folder);
            if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_WORKSPACE") is { Length: > 0 } modelName)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var model = (await OllamaClient.DiscoverAsync(timeout.Token)).First(m => m.Name == modelName);
                using var session = new WorkspaceSession { Needs = TaskNeeds.Analyze("Create a routine", null, false), ProjectId = "general", Goal = "Create a daily greeting in this temporary test database only.", Stop = timeout.Token,
                    Invoke = (name, args, _) => Task.FromResult((string)invoke.Invoke(window, [name, args])!) };
                WorkspaceSession.Current.Value = session;
                var liveResult = await LocalWorkspace.RunAsync(model, "Create a real routine using routine_create. Title: Daily fixture greeting. Prompt: Translate hello into Spanish. Interval: 1440 minutes. Agent: Smart routing. You must call the tool and then confirm its saved schedule. This is a test database, not the user's real schedules.", [], _ => { }, timeout.Token);
                Console.WriteLine("Live fixture: calls=" + session.Calls + " answer=" + liveResult.Text);
                Check(window.routines.Any(r => r.Title == "Daily fixture greeting" && r.EveryMinutes == 1440 && r.AgentId == "smart"), "A real local model creates an actual Smart-routed routine through the tool bridge");
            }
            if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_CODEX_WORKSPACE") is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(Environment.GetEnvironmentVariable("AGENTDECK_LIVE_CODEX_APPROVAL") == "1" ? 10 : 3));
                using var session = new WorkspaceSession { Needs = TaskNeeds.Analyze("Create a routine", null, false), ProjectId = "general", Goal = "Create a daily greeting in this temporary test database only.", Stop = timeout.Token,
                    Invoke = (name, args, _) => Task.FromResult((string)invoke.Invoke(window, [name, args])!) };
                typeof(MainWindow).GetField("workspaceSession", Flags)!.SetValue(window, session);
                WorkspaceSession.Current.Value = session;
                var interactive = Environment.GetEnvironmentVariable("AGENTDECK_LIVE_CODEX_APPROVAL") == "1";
                if (interactive)
                {
                    window.Title = "AgentDeck approval test (temporary database)"; window.Show();
                    CodexClient.UserInput.Value = (question, ct) => window.Dispatcher.InvokeAsync(() => (JsonElement)typeof(MainWindow).GetMethod("CodexUserInput", Flags)!.Invoke(window, [session, question, ct])!).Task;
                    CodexClient.McpApproval.Value = (request, ct) => window.Dispatcher.InvokeAsync(() => (Task<bool>)typeof(MainWindow).GetMethod("CodexMcpApproval", Flags)!.Invoke(window, [session, request, ct])!).Task.Unwrap();
                }
                try
                {
                    using var codex = new CodexClient(Path.Combine(folder, "codex-routine-fixture"))
                    {
                        Observe = message =>
                        {
                            var method = message.TryGetProperty("method", out var m) ? m.GetString() : null;
                            if (method?.Contains("request", StringComparison.OrdinalIgnoreCase) == true || method == "item/completed" && message.GetProperty("params").GetProperty("item").GetProperty("type").GetString() == "mcpToolCall")
                                Console.WriteLine("Codex fixture protocol: " + message.GetRawText());
                        }
                    };
                    await codex.InitializeAsync(timeout.Token);
                    var cloudResult = await codex.RunAsync("Use AgentDeck's routine_create tool to save a real routine. Title: Codex fixture greeting. Prompt: Translate hello into Spanish. Interval: 1440 minutes. Agent: Smart routing. This is a disposable fixture database. Do not browse or write files; call the routine tool and confirm its saved schedule.", [], null, _ => { }, timeout.Token);
                    Console.WriteLine("Codex fixture: calls=" + session.Calls + " answer=" + cloudResult.Text);
                    Check(window.routines.Any(r => r.Title == "Codex fixture greeting" && r.AgentId == "smart") && session.SuccessfulCalls > 0, "A live Codex app-server invokes the authenticated MCP bridge and saves a real router routine");
                }
                finally { CodexClient.UserInput.Value = null; CodexClient.McpApproval.Value = null; if (interactive) window.Hide(); typeof(MainWindow).GetField("workspaceSession", Flags)!.SetValue(window, null); }
            }
            typeof(MainWindow).GetMethod("EditCompute", Flags)!.Invoke(window, []);
            Check(((StackPanel)window.FindName("SettingsBody")).Children.Count > 4, "Device and generation settings render in the existing native settings panel");
            Capture(window, "devices-960", 960);
            var scroll = Descendants((System.Windows.DependencyObject)window.FindName("SettingsPanel")).OfType<ScrollViewer>().First();
            scroll.ScrollToBottom();
            Capture(window, "generation-960", 960);
            typeof(MainWindow).GetMethod("AddRoutine", Flags)!.Invoke(window, [null, window.routines[0]]);
            scroll.ScrollToTop();
            Capture(window, "routine-editor-1320", 1320);
            var edited = window.routines[0];
            ((StackPanel)window.FindName("SettingsBody")).Children.OfType<Button>().Single(b => b.Content as string == "Save routine").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check(edited.HookKey is not null && window.routines.First(r => r.Id == edited.Id).HookKey == edited.HookKey, "Saving the routine editor keeps the webhook key");
            ((System.Windows.FrameworkElement)window.FindName("SettingsPanel")).Visibility = System.Windows.Visibility.Collapsed;
            window.RefreshOverview();
            Capture(window, "routines-1320", 1320);
        }
        finally { window.Close(); }
    }

    private static async Task<JsonElement> ReadMcpAsync(string folder, bool wrongToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var config = JsonDocument.Parse("{" + DeckTools.ClaudeServers + "}");
        var server = config.RootElement.GetProperty("agentdeck");
        var start = new System.Diagnostics.ProcessStartInfo(server.GetProperty("command").GetString()!) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--mcp");
        foreach (var env in server.GetProperty("env").EnumerateObject()) start.Environment[env.Name] = env.Value.GetString();
        if (wrongToken) start.Environment["AGENTDECK_TOOL_SESSION"] = "wrong-task";
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            await process.StandardInput.FlushAsync();
            using var list = JsonDocument.Parse((await process.StandardOutput.ReadLineAsync(timeout.Token))!);
            Check(list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().All(t => t.GetProperty("name").GetString() is "files_list" or "file_read" or "ask_user"), "MCP discovery exposes only the active task's allowed tools");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"file_read","arguments":{"path":"pipe-readable.md"}}}""");
            await process.StandardInput.FlushAsync();
            return JsonDocument.Parse((await process.StandardOutput.ReadLineAsync(timeout.Token))!).RootElement.Clone();
        }
        finally { process.StandardInput.Close(); if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
    private static void Capture(MainWindow window, string name, int width)
    {
        var root = (System.Windows.FrameworkElement)window.Content;
        root.Measure(new System.Windows.Size(width, 900)); root.Arrange(new System.Windows.Rect(0, 0, width, 900)); root.UpdateLayout();
        var panel = (System.Windows.FrameworkElement)window.FindName("SettingsPanel");
        if (panel.Visibility == System.Windows.Visibility.Visible)
            Check(panel.TranslatePoint(new System.Windows.Point(panel.ActualWidth, 0), root).X <= width + 1, "Settings panel stays inside the window at " + width + " DIP");
        if (Environment.GetEnvironmentVariable("AGENTDECK_AUDIT_IMAGES") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 900, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var background = new System.Windows.Media.DrawingVisual();
        using (var drawing = background.RenderOpen()) drawing.DrawRectangle((System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("Canvas"), null, new System.Windows.Rect(0, 0, width, 900));
        bitmap.Render(background);
        bitmap.Render(root);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(file);
    }

    private sealed class ImageFixture : HttpMessageHandler
    {
        public string? Path;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"b64_json":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aT1sAAAAASUVORK5CYII="}]}""", Encoding.UTF8, "application/json") });
        }
    }
}
