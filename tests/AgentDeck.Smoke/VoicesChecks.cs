using AgentDeck;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

/// <summary>Jarvis on Ultron's engine, what Ultron gets back, and what every chat is told about the two. The worker's own half (name, Skyrim tools) is in tests/ultron/host_test.py.</summary>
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
        var s = new Settings(); var shared = o with { ForJarvis = true };
        TaskNeeds Needs(string prompt) => TaskNeeds.Analyze(prompt, null, false);
        TaskNeeds Spoken(string prompt) => Needs(prompt) with { Desktop = true }; // what every command to Jarvis gets
        Check(JsonSerializer.Deserialize<UltronOptions>("{\"On\":true,\"Model\":\"qwen3.5:9b\",\"Voice\":\"bm_george\"}") is { On: true, Voice: "bm_george", ForJarvis: false, JarvisReads: false }, "Settings saved before this load with both new switches off");

        const string ask = "What's the weather in Denver right now?";
        Check(UltronClient.LeadNeeds(Spoken(ask), o, s, false, "Jarvis", true) is null, "With the switch off Jarvis never gets Ultron's engine");
        foreach (var prompt in new[] { ask, "open notepad", "fix the login bug in this repo's code", "click the Save button on my screen" })
            foreach (var options in new[] { o, shared, o with { Primary = false }, o with { Desktop = true } })
                Check(UltronClient.LeadNeeds(Needs(prompt), options, s, false, null, false) is not null == UltronClient.Leads(Needs(prompt), options, s, false)
                    && UltronClient.LeadNeeds(Needs(prompt), options, s, false, "Ultron", false) is not null == UltronClient.Leads(Needs(prompt), options with { Primary = true }, s, false), $"Typed messages and Ultron's own commands route as before: {prompt} (primary {options.Primary}, desktop {options.Desktop}, shared {options.ForJarvis})");
        Check(UltronClient.LeadNeeds(Spoken(ask), shared, s, false, "Jarvis", true) == Needs(ask) with { Desktop = false }, "With it on Ultron's engine takes Jarvis's everyday request, without the screen tools it did not ask for");
        Check(UltronClient.LeadNeeds(Spoken("fix the login bug in this repo's code"), shared, s, false, "Jarvis", true) is null && UltronClient.LeadNeeds(Spoken("send an email in Gmail to Bob"), shared, s, false, "Jarvis", true) is null, "Work Ultron does not lead stays with normal routing for Jarvis too");
        Check(UltronClient.LeadNeeds(Needs("click the Save button on my screen"), shared, s, false, "Jarvis", false) is null && UltronClient.LeadNeeds(Needs("click the Save button on my screen"), shared with { Desktop = true }, s, false, "Jarvis", false) is { Desktop: true }, "A screen task for Jarvis needs the same mouse and keyboard switch");
        Check(UltronClient.LeadNeeds(Spoken(ask), shared with { On = false }, s, false, "Jarvis", true) is null && UltronClient.LeadNeeds(Spoken(ask), shared, s with { LocalPaused = true }, false, "Jarvis", true) is null
            && UltronClient.LeadNeeds(Spoken(ask), shared with { BaseUrl = "https://api.example.com/v1" }, s, true, "Jarvis", true) is null, "Ultron off, paused or not local in a local-only chat: normal routing answers for Jarvis");
        Check(MainWindow.VoiceChoice("Jarvis", new AgentProfile("a1", "Patch Smith", "Claude Sonnet")) is null, "A saved agent picked in the chat stays in charge when Jarvis is asked");

        Check(MainWindow.IsScreenControlTrigger("Jarvis", "Navigate the display", true) && !MainWindow.IsScreenControlTrigger("Jarvis", "navigate the display") && MainWindow.IsScreenControlTrigger("Ultron", "navigate the display")
            && !MainWindow.IsScreenControlTrigger("Jarvis", "navigate to the display settings", true), "\"Jarvis, navigate the display\" works only with the switch on");

        var feeds = new FeedSample(new WeatherNow(71, 0, 5, 80, 60, "San Antonio"), [new Quote("AAPL", 200, 1.5, [])], ["Headline"], "9:00 AM");
        const string readings = "\nReadings on the HUD as of 9:00 AM: weather in San Antonio 71F, high 80, low 60, wind 5 mph. Markets: AAPL 200 (+1.5%). Headlines: Headline.";
        var jarvis = MainWindow.JarvisBrief(feeds, true); var ultron = MainWindow.UltronHudBrief(feeds, true);
        Check(jarvis[MainWindow.JarvisBrief(null, false).Length..] == ultron[MainWindow.UltronBrief.Length..] && ultron.StartsWith(MainWindow.UltronBrief + readings + "\nThe Gods Eye View globe", StringComparison.Ordinal), "Ultron gets the same readings and globe line as Jarvis, after his own short style");
        Check(MainWindow.UltronHudBrief(null, false) == MainWindow.UltronBrief && MainWindow.UltronHudBrief(new FeedSample(null, [], [], "9:00 AM"), false) == MainWindow.UltronBrief, "With no readings Ultron's brief is what it was");

        Check(UltronClient.ReadsTyped(Agent.Codex, true, o) is null && UltronClient.ReadsTyped(Agent.Ultron, true, o) is null && UltronClient.ReadsTyped(Agent.Codex, true, o with { ReadReplies = true }) is null
            && UltronClient.ReadsTyped(Agent.Ultron, false, o with { ReadReplies = true }) == "Ultron", "Typed replies are read out as before while Jarvis's switch is off");
        var both = o with { ReadReplies = true, JarvisReads = true };
        Check(UltronClient.ReadsTyped(Agent.Codex, true, both) == "Jarvis" && UltronClient.ReadsTyped(Agent.Ultron, true, both) == "Ultron" && UltronClient.ReadsTyped(Agent.Codex, false, both) is null, "Jarvis reads typed replies only when he is on, and one reply never gets two voices");

        var line = MainWindow.DeckNamesHint(true, true);
        Check(line.Contains("Jarvis is its voice assistant") && line.Contains("Ultron is its own agent engine") && line.Length <= 240, $"Every chat is told what Jarvis and Ultron are in about {line.Length / 4} tokens");
        Check(!MainWindow.DeckNamesHint(true, false).Contains("Ultron") && !MainWindow.DeckNamesHint(false, true).Contains("Jarvis") && MainWindow.DeckNamesHint(false, false) == "", "Only the ones that are on are named");
        const string doIt = "can jarvis or ultron do it?";
        Check(!Needs(doIt).Browser && RoutingIntent.Parse(doIt, ["Smart routing", "Ultron", "Claude", "Codex"]) is null, "\"" + doIt + "\" is a question, not a page to open or an order to hand over");
        using var turn = JsonDocument.Parse("{\"m\":[{\"role\":\"user\",\"content\":\"U\"}],\"t\":[]}");
        string Bridge(string? who) => who is null ? UltronBridge.Prompt(turn.RootElement.GetProperty("m"), turn.RootElement.GetProperty("t")) : UltronBridge.Prompt(turn.RootElement.GetProperty("m"), turn.RootElement.GetProperty("t"), who);
        Check(Bridge(null).Contains("model behind Ultron,") && Bridge("Jarvis") == Bridge(null).Replace("model behind Ultron,", "model behind Jarvis,"), "A subscription model is told it works for Jarvis when it does");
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
                async Task<JsonNode?> Say(string who, UltronOptions options, string prompt = "tell me a short joke")
                {
                    File.Delete(sent);
                    store.Save("ultron-runtime", options);
                    window.Field("speaker", who); window.Field("jarvisWorking", true);
                    try { ((TextBox)window.FindName("Prompt")).Text = prompt; await (Task)window.Invoke("SubmitAsync")!; }
                    finally { window.Field("jarvisWorking", false); }
                    return File.Exists(sent) ? JsonNode.Parse(File.ReadAllText(sent)) : null;
                }
                string Of(JsonNode? run, string key) => run?[key]?.GetValue<string>() ?? "";
                var shared = worker with { ForJarvis = true };

                Check(await Say("Jarvis", worker) is null, "RUN: switch off, a command to Jarvis never reaches Ultron's worker");
                var before = await Say("Ultron", worker);
                Check(Of(before, "speaker") == "Ultron" && Of(before, "context").Contains(MainWindow.UltronBrief) && !Of(before, "context").Contains("VOICES-HEADLINE"), "RUN: switch off, Ultron answers as himself with his old brief");
                var run = await Say("Jarvis", shared);
                Check(Of(run, "speaker") == "Jarvis" && Of(run, "context").Contains("spoken to Jarvis") && Of(run, "context").Contains("VOICES-HEADLINE") && !Of(run, "context").Contains("Sound like Ultron"), "RUN: switch on, Ultron's worker answers as Jarvis in Jarvis's style");
                Check(window.Field<System.Collections.IList>("entries").Cast<Entry>().Last() is { Author: not "You", Text: "Done." }, "RUN: the worker's answer lands in the chat");
                run = await Say("Ultron", shared);
                Check(Of(run, "speaker") == "Ultron" && Of(run, "context").Contains("Sound like Ultron") && Of(run, "context").Contains("VOICES-HEADLINE"), "RUN: switch on, Ultron keeps his name and style and gets the HUD's readings");

                var settings = window.Field<Settings>("settings");
                string Context() => (string)window.Invoke("BuildContext", "hello", new List<Attachment>(), 26000)!;
                Check(Context().Contains(MainWindow.DeckNamesHint(false, true)), "CONTEXT: with only Ultron on, the chat hears about Ultron");
                window.Field("settings", settings with { Jarvis = true });
                Check(Context().Contains(MainWindow.DeckNamesHint(true, true)), "CONTEXT: with both on, the chat hears about both");
                Check(MainWindow.ChatContext(Context(), Agent.Ollama, "hello").Contains(MainWindow.DeckNamesHint(true, true)), "CONTEXT: a small local model gets the line too");
                string Button(string last, bool on) { window.Field("speaker", last); store.Save("ultron-runtime", shared with { ForJarvis = on }); return (string)typeof(MainWindow).GetProperty("ScreenSpeaker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!; }
                Check(Button("Jarvis", true) == "Jarvis" && Button("Ultron", true) == "Ultron" && Button("Jarvis", false) == "Ultron", "SCREEN: the button speaks to whoever was called last, and only to Ultron with the switch off");
                store.Save("ultron-runtime", worker with { On = false });
                window.Field("settings", settings);
                Check(!Context().Contains("Ultron is its own") && !Context().Contains("Jarvis is its voice"), "CONTEXT: with both off nothing is added");

                var status = (TextBlock)window.FindName("ComposerStatus");
                var asked = false;
                Task<string> Read(string said) { asked = true; return Task.FromResult(said); }
                store.Save("ultron-runtime", shared);
                await window.StartScreenControlAsync(_ => Read("Open Calculator"), "Jarvis");
                Check(!asked && status.Text.Contains("Enable computer use"), "SCREEN: Jarvis needs the same mouse and keyboard switch");
                store.Save("ultron-runtime", shared with { Desktop = true });
                window.Field("settings", settings with { ComputerUse = "never" });
                await window.StartScreenControlAsync(_ => Read("Open Calculator"), "Jarvis");
                Check(!asked, "SCREEN: computer use set to never stops Jarvis too");
                window.Field("settings", settings);
                store.Save("ultron-runtime", shared with { Desktop = true, On = false });
                await window.StartScreenControlAsync(_ => Read("Open Calculator"), "Jarvis");
                Check(!asked && status.Text.Contains("turned off"), "SCREEN: a blocked Ultron says why");
                store.Save("ultron-runtime", shared with { Desktop = true });
                File.Delete(sent);
                await window.StartScreenControlAsync(_ => Read("stop"), "Jarvis");
                Check(asked && status.Text == "Screen control stopped." && window.Field<string>("speaker") == "Jarvis" && !File.Exists(sent), "SCREEN: \"stop\" ends Jarvis's screen request before anything is sent");
                await window.StartScreenControlAsync(_ => Read("mute the mic"), "Jarvis");
                Check(store.Load("jarvis-asleep", false) && !File.Exists(sent), "SCREEN: \"mute the mic\" mutes and sends nothing");
                asked = false;
                await window.StartScreenControlAsync(_ => Read("Open Calculator"), "Jarvis");
                Check(!asked && status.Text.StartsWith("Jarvis is muted", StringComparison.Ordinal), "SCREEN: while muted Jarvis does not listen");

                store.Save("ultron-runtime", worker);
                window.Invoke("ShowUltron", window, new RoutedEventArgs());
                var toggle = Boxes(window).Single(b => (b.Content as TextBlock)?.Text == "Let Jarvis use Ultron's brain and tools");
                Check(toggle.IsChecked == false, "SETTINGS: the switch is on the Ultron page and starts off");
                toggle.IsChecked = true; toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Check(store.Load("ultron-runtime", new UltronOptions()) == shared, "SETTINGS: turning it on saves that switch and nothing else");
            }, new Settings(SetupComplete: true, UpdateNotify: false, CodexPaused: true, ClaudePaused: true, AutoSkills: false), show: true);
        }
        finally { JarvisFeeds.Last = last; JarvisFeeds.LastAt = lastAt; UltronClient.Stop(); }
    }

    private static IEnumerable<CheckBox> Boxes(DependencyObject root) => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => c is CheckBox b ? [b, .. Boxes(b)] : Boxes(c));
}
