using AgentDeck;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

/// <summary>One assistant: what is said to Watts runs on his tools, and settings from when Jarvis and Ultron were two carry over. The worker's own half is in tests/ultron/host_test.py.</summary>
internal static class VoicesChecks
{
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-voices-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        Rules(UltronChecks.Fake(folder));
        Window(folder);
    }

    private static void Rules(UltronOptions o)
    {
        var s = new Settings();
        TaskNeeds Needs(string prompt) => TaskNeeds.Analyze(prompt, null, false);
        TaskNeeds Spoken(string prompt) => Needs(prompt) with { Desktop = true }; // what every spoken command gets
        Check(JsonSerializer.Deserialize<UltronOptions>("{\"On\":true,\"Talk\":true,\"ForJarvis\":true,\"Model\":\"qwen3.5:9b\",\"Voice\":\"bm_george\"}") is { On: true, Talk: true, Voice: "bm_george", JarvisReads: false }, "Settings saved when there were two assistants still load");

        const string ask = "What's the weather in Denver right now?";
        foreach (var prompt in new[] { ask, "open notepad", "fix the login bug in this repo's code", "click the Save button on my screen" })
            foreach (var options in new[] { o, o with { Primary = false }, o with { Desktop = true } })
                Check(UltronClient.LeadNeeds(Needs(prompt), options, s, false, false, false) is not null == UltronClient.Leads(Needs(prompt), options, s, false)
                    && UltronClient.LeadNeeds(Needs(prompt), options, s, false, true, false) is not null == UltronClient.Leads(Needs(prompt), options with { Primary = true }, s, false), $"Typed messages follow the switch and spoken ones always count him as primary: {prompt} (primary {options.Primary}, desktop {options.Desktop})");
        Check(UltronClient.LeadNeeds(Spoken(ask), o, s, false, true, true) == Needs(ask) with { Desktop = false }, "He takes a spoken everyday request, without the screen tools it did not ask for");
        Check(UltronClient.LeadNeeds(Spoken("fix the login bug in this repo's code"), o, s, false, true, true) is null && UltronClient.LeadNeeds(Spoken("send an email in Gmail to Bob"), o, s, false, true, true) is null, "Work he does not lead stays with normal routing when spoken too");
        Check(UltronClient.LeadNeeds(Needs("click the Save button on my screen"), o, s, false, true, false) is null && UltronClient.LeadNeeds(Needs("click the Save button on my screen"), o with { Desktop = true }, s, false, true, false) is { Desktop: true }, "A spoken screen task needs the mouse and keyboard switch");
        Check(UltronClient.LeadNeeds(Spoken(ask), o with { On = false }, s, false, true, true) is null && UltronClient.LeadNeeds(Spoken(ask), o, s with { LocalPaused = true }, false, true, true) is null
            && UltronClient.LeadNeeds(Spoken(ask), o with { BaseUrl = "https://api.example.com/v1" }, s, true, true, true) is null, "Tools off, paused or not local in a local-only chat: normal routing answers");

        var feeds = new FeedSample(new WeatherNow(71, 0, 5, 80, 60, "San Antonio"), [new Quote("AAPL", 200, 1.5, [])], ["Headline"], "9:00 AM");
        const string readings = "\nReadings on the HUD as of 9:00 AM: weather in San Antonio 71F, high 80, low 60, wind 5 mph. Markets: AAPL 200 (+1.5%). Headlines: Headline.";
        Check(MainWindow.JarvisBrief(feeds, true).StartsWith(MainWindow.JarvisBrief(null, false) + readings + "\nThe Gods Eye View globe", StringComparison.Ordinal) && MainWindow.JarvisBrief(null, false).Contains("spoken to Watts")
            && MainWindow.JarvisBrief(new FeedSample(null, [], [], "9:00 AM"), false) == MainWindow.JarvisBrief(null, false), "A spoken request comes with the HUD's readings, or without them when there are none");

        Check(MainWindow.DisplayAuthor("Quill · Ultron / GPT · Response") == "Quill · Watts / GPT · Response", "Messages saved before the merge show his name");
        var line = MainWindow.DeckNamesHint(true);
        Check(line.Contains("Watts is its assistant") && line.Contains("Jarvis or Ultron") && line.Length <= 240 && MainWindow.DeckNamesHint(false) == "", $"Every chat is told who Watts is in about {line.Length / 4} tokens");
        const string doIt = "can jarvis or ultron do it?";
        Check(!Needs(doIt).Browser && RoutingIntent.Parse(doIt, ["Smart routing", "Ultron", "Claude", "Codex"]) is null, "\"" + doIt + "\" is a question, not a page to open or an order to hand over");
        using var turn = JsonDocument.Parse("{\"m\":[{\"role\":\"user\",\"content\":\"U\"}],\"t\":[]}");
        Check(UltronBridge.Prompt(turn.RootElement.GetProperty("m"), turn.RootElement.GetProperty("t")).Contains("model behind Watts,"), "A subscription model is told it works for Watts");
        Check(RoutingIntent.Parse("/delegate watts open notepad", ["Smart routing", "Ultron", "Claude"]) is { Target: "Ultron", Task: "open notepad" } && RoutingIntent.Parse("/delegate watts open notepad", ["Ultron", "Watts"])?.Target == "Watts",
            "A task can be handed to him by the name people see, and an agent of your own with that name comes first");
    }

    // The composer, router and UltronClient are real; this test program stands in for the Python worker and keeps the message it was sent.
    private static void Window(string folder)
    {
        TestWindow.IdlePc();
        var (last, lastAt) = (JarvisFeeds.Last, JarvisFeeds.LastAt);
        JarvisFeeds.Last = new FeedSample(null, [], ["VOICES-HEADLINE"], "9:00 AM"); JarvisFeeds.LastAt = DateTimeOffset.Now.AddHours(1); // no network
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                window.SetProjectsForTests(new Project("voices", "Voices", null, "General"));
                var worker = ProviderChecks.Ultron(folder);
                File.WriteAllText(Path.Combine(worker.Source, "script.json"), "[]");
                var sent = Path.Combine(worker.Source, "run.json");
                async Task<JsonNode?> Say(UltronOptions options, string prompt = "tell me a short joke")
                {
                    File.Delete(sent);
                    store.Save("ultron-runtime", options);
                    window.Field("jarvisWorking", true);
                    try { ((TextBox)window.FindName("Prompt")).Text = prompt; await (Task)window.Invoke("SubmitAsync")!; }
                    finally { window.Field("jarvisWorking", false); }
                    return File.Exists(sent) ? JsonNode.Parse(File.ReadAllText(sent)) : null;
                }
                string Of(JsonNode? run, string key) => run?[key]?.GetValue<string>() ?? "";
                var run = await Say(worker);
                Check(Of(run, "context").Contains("spoken to Watts") && Of(run, "context").Contains("VOICES-HEADLINE") && run?["speaker"] is null, "RUN: a spoken request reaches the tools with one brief and the HUD's readings");
                Check(window.Field<System.Collections.IList>("entries").Cast<Entry>().Last() is { Author: not "You", Text: "Done." }, "RUN: the worker's answer lands in the chat");

                var settings = window.Field<Settings>("settings");
                string Context() => (string)window.Invoke("BuildContext", "hello", new List<Attachment>(), 26000)!;
                Check(Context().Contains(MainWindow.DeckNamesHint(true)) && MainWindow.ChatContext(Context(), Agent.Ollama, "hello").Contains(MainWindow.DeckNamesHint(true)), "CONTEXT: the chat hears who Watts is, a small local model too");
                store.Save("ultron-runtime", worker with { On = false });
                Check(!Context().Contains("Watts is its assistant"), "CONTEXT: with him off nothing is added");

                var status = (TextBlock)window.FindName("ComposerStatus");
                var asked = false;
                Task<string> Read(string said) { asked = true; return Task.FromResult(said); }
                store.Save("ultron-runtime", worker);
                await window.StartScreenControlAsync(_ => Read("Open Calculator"));
                Check(!asked && status.Text.Contains("Turn on computer use"), "SCREEN: he needs the mouse and keyboard switch");
                store.Save("ultron-runtime", worker with { Desktop = true });
                window.Field("settings", settings with { ComputerUse = "never" });
                await window.StartScreenControlAsync(_ => Read("Open Calculator"));
                Check(!asked, "SCREEN: computer use set to never stops him");
                window.Field("settings", settings);
                store.Save("ultron-runtime", worker with { Desktop = true, On = false });
                await window.StartScreenControlAsync(_ => Read("Open Calculator"));
                Check(!asked && status.Text.Contains("turned off"), "SCREEN: when his tools are off he says why");
                store.Save("ultron-runtime", worker with { Desktop = true });
                File.Delete(sent);
                await window.StartScreenControlAsync(_ => Read("stop"));
                Check(asked && status.Text == "Screen control stopped." && !File.Exists(sent), "SCREEN: \"stop\" ends a screen request before anything is sent");
                await window.StartScreenControlAsync(_ => Read("mute the mic"));
                Check(store.Load("jarvis-asleep", false) && !File.Exists(sent), "SCREEN: \"mute the mic\" mutes and sends nothing");
                asked = false;
                await window.StartScreenControlAsync(_ => Read("Open Calculator"));
                Check(!asked && status.Text.StartsWith("Watts is muted", StringComparison.Ordinal), "SCREEN: while muted he does not listen");

                store.Save("ultron-runtime", worker with { Talk = true, JarvisReads = true });
                window.Invoke("MergeAssistants");
                Check(window.Field<Settings>("settings").Jarvis && store.Load("ultron-runtime", new UltronOptions()) is { On: true, Talk: false, JarvisReads: false, ReadReplies: true }, "MERGE: whoever talked to Ultron keeps talking, to Watts, and answers are still read out");
                window.Field("settings", window.Field<Settings>("settings") with { Jarvis = false });
                window.Invoke("MergeAssistants");
                Check(!window.Field<Settings>("settings").Jarvis, "MERGE: turned off later, he stays off");
                window.Invoke("ShowUltron", window, new RoutedEventArgs());
                var page = ((StackPanel)window.FindName("SettingsBody")).Children.OfType<StackPanel>().Single(p => p.Visibility == Visibility.Visible);
                Check(Boxes(page).Count(b => (b.Content as TextBlock)?.Text.Contains("Talk to Watts") == true) == 1 && Boxes(page).Any(b => (b.Content as TextBlock)?.Text == "Let Watts use the mouse and keyboard"), "SETTINGS: one page holds his switch and his tools");
            }, new Settings(SetupComplete: true, UpdateNotify: false, CodexPaused: true, ClaudePaused: true, AutoSkills: false), show: true);
        }
        finally { JarvisFeeds.Last = last; JarvisFeeds.LastAt = lastAt; UltronClient.Stop(); }
    }

    private static IEnumerable<CheckBox> Boxes(DependencyObject root) => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => c is CheckBox b ? [b, .. Boxes(b)] : Boxes(c));
}
