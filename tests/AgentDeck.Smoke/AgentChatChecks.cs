using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentDeck;

internal static class AgentChatChecks
{
    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("agentdeck-chats-").FullName;
        TestWindow.Run(folder, async (w, store) =>
        {
            var drive = TaskNeeds.Analyze("can you sign into my drive and see the videos I uploaded for the vsl?", null, false);
            if (!drive.Connector || drive.App != "Google Drive" || !drive.Tools || HermesClient.Supports(drive)
                || TaskNeeds.Analyze("how full is my drive?", null, false).Connector)
                throw new Exception("Drive routing failed");
            Console.WriteLine("PASS Drive connector intent and local disk distinction");
            foreach (var (request, expected) in new[] {
                ("Count my unread Gmail threads", "Gmail"), ("Count events on my primary Google Calendar tomorrow", "Google Calendar"),
                ("Count my accessible Notion workspaces", "Notion"), ("Find VSL videos in Google Drive", "Google Drive"),
                ("Check the public homepage at https://thecompr.com", (string?)null) })
            {
                var intent = TaskNeeds.Analyze(request, null, false);
                if (intent.App != expected || (expected != null && !intent.Connector)) throw new Exception("App mismatch for " + request);
            }
            Console.WriteLine("PASS five connector and web intents");
            foreach (var outcome in new[] { "is connected.", "is already connected.", "declined", "cancelled" })
            {
                using var stop = new CancellationTokenSource();
                var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                using var session = new WorkspaceSession { Needs = drive, Invoke = (name, args, ct) =>
                {
                    if (name != "app_connect" || args["app"]?.ToString() != drive.App) throw new Exception("Wrong app");
                    calls++;
                    return gate.Task.WaitAsync(ct);
                }};
                var ready = MainWindow.EnsureTaskAppAsync(session, "Google Drive", stop.Token);
                if (ready.IsCompleted || calls != 1) throw new Exception("Did not wait for authorization");
                if (outcome == "cancelled") stop.Cancel();
                gate.TrySetResult("Google Drive " + outcome);
                try
                {
                    if (await ready != outcome.StartsWith("is ") || outcome == "cancelled") throw new Exception("Wrong continuation");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                if (calls != 1 || session.SuccessfulCalls != 0 || session.SuccessfulActions != 0) throw new Exception("Duplicate or false success");
            }
            Console.WriteLine("PASS connection wait, resume, active account, decline, cancellation and verification");
            if (!TaskNeeds.Analyze("Check Gmail, Google Drive and Slack, then Gmail again", null, false)
                    .RequiredApps.SequenceEqual(["Gmail", "Google Drive", "Slack"]) ||
                !TaskNeeds.AppNames("Check my HubSpot deals", false, false, [new AppInfo("hubspot", "HubSpot", "", "", "", [])]).SequenceEqual(["HubSpot"]))
                throw new Exception("Missing or repeated connector");
            Console.WriteLine("PASS multi-app and catalog lookup");
            foreach (var request in new[] { "Find my VSL videos using the Google Drive MCP", "Connect my Google Drive MCP, then check Gmail",
                "In Google Drive, find the videos and check Gmail", "Find my files in Google Drive" })
            {
                var task = TaskNeeds.Analyze(request, null, false);
                if (task.App != "Google Drive" || !task.Connector || task.Files || task.Terminal || task.SkillInstall ||
                    request.Contains("Gmail") && !task.RequiredApps.Contains("Gmail")) throw new Exception("Unexpected tools: " + request + " " + task.Describe());
            }
            Console.WriteLine("PASS explicit MCP, Drive-first and cloud file prompts");
            const string browse = "Browse https://example.com and check the public API https://api.github.com/repos/octocat/Hello-World";
            var web = TaskNeeds.Analyze(browse, null, false);
            var roster = new Roster(true, true, [new LocalModel("qwen4:35b", ["completion", "tools"])]);
            var balanced = new Settings(ClaudePaused: false, ClaudeCreditsOff: true);
            var saved = CapabilityRouter.ForSavedTools(balanced, roster, web, "Claude");
            if (!web.Browser || web.GitHub || MainWindow.RequestsProject(browse) ||
                CapabilityRouter.Select(saved, roster, web, new WorkspaceAccess(Browser: true), [], DateTimeOffset.Now).Agent != Agent.Claude ||
                CapabilityRouter.ForSavedTools(balanced, roster with { Claude = false }, web, "Claude") != balanced ||
                CapabilityRouter.ForSavedTools(balanced with { Mode = "Local-first" }, roster, web, "Claude").Mode != "Local-first")
                throw new Exception("Saved browser route or URL misclassification");
            Console.WriteLine("PASS browser API URL, saved provider, unavailability and local-first");
            var decision = new TaskCompletionSource<bool>();
            int probes = 0;
            if (!await MainWindow.WaitForAccountAsync(decision.Task, _ => ++probes == 1 ? throw new System.Net.Http.HttpRequestException() :
                Task.FromResult(probes == 3), TimeSpan.FromMilliseconds(1), CancellationToken.None) || probes != 3)
                throw new Exception("Delayed authorization failed");
            decision.SetResult(false);
            if (await MainWindow.WaitForAccountAsync(decision.Task, _ => throw new Exception("Unexpected poll"), TimeSpan.Zero, CancellationToken.None))
                throw new Exception("Declined card resumed");
            Console.WriteLine("PASS delayed activation, transient failure and decline");
            ConnectorChecks.Run();
            var events = new List<RunEvent>();
            var previous = Coordinator.Transport;
            try
            {
                Coordinator.Transport = (agent, model, prompt, schema, ct) => Task.FromResult(new AgentResult(
                    agent == Agent.Claude ? """{"objective":"Write a short answer","acceptance":"Complete","exactResponse":null}""" :
                    prompt.Contains("Write a short answer") ? "Worker response" : "Missing assignment", null, null));
                await Coordinator.RunAsync(folder, (Agent.Claude, new LocalModel("test", ["completion"])), "Test", [], true,
                    events.Add, _ => { }, CancellationToken.None);
                if (!events.Where(e => e.Output != null).Select(e => e.Output).SequenceEqual(["Worker response"]))
                    throw new Exception("Handoff leaked to chat or the worker did not receive it");
                Console.WriteLine("PASS only worker output appears in chat");
            }
            finally { Coordinator.Transport = previous; }
            var people = w.Field<List<AgentProfile>>("agentProfiles");
            people.Add(new AgentProfile("searchlight1", "Searchlight", "Hermes"));
            people.Add(new AgentProfile("victoria1", "Victoria", "Claude", "Auto"));
            w.Invoke("RefreshAgents", MainWindow.SmartRouting);
            var input = (TextBox)w.FindName("Prompt");
            Project Current() => w.Field<Project>("project");
            List<Entry> Chat() => w.Field<List<Entry>>("entries");
            void Click(string name) => ((StackPanel)w.FindName("AgentProfiles")).Children.OfType<Button>()
                .Single(b => (string)b.Tag == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task Greet(string text)
            {
                input.Text = text;
                var timer = Stopwatch.StartNew();
                await (Task)w.Invoke("SubmitAsync")!;
                if (Chat().Count != 2 || Chat()[0].Text != text || Chat()[1].Author != "AgentDeck" ||
                    w.Field<RouteTrace>("routeTrace").Task != text || !w.Field<RouteTrace>("routeTrace").ToString()!.Contains("Instant reply"))
                    throw new Exception("Expected an instant reply in a clean chat");
                Console.WriteLine($"PASS {text} {timer.ElapsedMilliseconds}ms");
            }
            Click("Searchlight");
            var first = Current().Id;
            await Greet("how are you buddy");
            input.Text = "unfinished";
            w.SelectChoice("Victoria");
            var second = Current().Id;
            if (first == second || input.Text != "" || Chat().Count != 0 || w.ActiveAgent?.Thinker != "Claude") throw new Exception("Composer did not change chats");
            await Greet("how are you girl");
            Click("Searchlight");
            if (Current().Id != first || Chat()[0].Text != "how are you buddy" || input.Text != "unfinished") throw new Exception("Lost original chat or draft");
            Click("Victoria");
            if (Current().Id != second || Chat()[0].Text != "how are you girl" || input.Text != "") throw new Exception("Sidebar did not restore Victoria");
            Console.WriteLine("PASS sidebar, composer, history and draft isolation");
            using (var source = new CancellationTokenSource())
            {
                var view = (StackPanel)w.FindName("Conversation");
                w.Invoke("BeginRun", Current(), Chat(), source, false);
                var connection = new Border();
                var approval = new Border();
                var release = w.AttachPendingCard(connection, second);
                Click("Searchlight");
                var finish = w.AttachPendingCard(approval, second);
                if (Current().Id != first || view.Children.Contains(connection) || view.Children.Contains(approval)) throw new Exception("Cross-chat approval");
                Click("Victoria");
                if (!view.Children.Contains(connection) || !view.Children.Contains(approval)) throw new Exception("Lost pending card");
                release();
                w.Invoke("RenderAll");
                if (view.Children.Contains(connection) || !view.Children.Contains(approval)) throw new Exception("Wrong card released");
                finish();
                w.Invoke("EndRun", second);
                Console.WriteLine("PASS concurrent cards survive agent switches in their own chat");
            }
            var files = new List<string>();
            foreach (var name in new[] { "sound-design", "copy-editing", "video-production" })
            {
                var file = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, name)).FullName, "SKILL.md");
                File.WriteAllText(file, $"---\nname: {name}\ndescription: Instructions for {name} tasks\n---\n" + new string('x', 42000));
                files.Add(file);
            }
            var loaded = w.ActiveAgent! with { Skills = files.ToArray() };
            var all = w.AgentPrelude(loaded);
            var fit = w.FitAgentSkills(loaded, all, "Use copy-editing for this paragraph", 200, []);
            if (all.Length < 120000 || fit.Length + 200 > CapabilityRegistry.ChatChars ||
                !fit.Contains("copy-editing") || loaded.Skills.Length != 3) throw new Exception($"Profile budgeting failed: {all.Length} -> {fit.Length}");
            Console.WriteLine($"PASS oversized profile {all.Length} -> {fit.Length} characters");
        }, new Settings(SetupComplete: true, UpdateNotify: false, LocalPaused: true, ClaudePaused: true, CodexPaused: true));
    }
}
