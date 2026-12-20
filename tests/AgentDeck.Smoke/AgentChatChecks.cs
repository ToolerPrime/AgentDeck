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
