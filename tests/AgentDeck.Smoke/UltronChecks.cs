using AgentDeck;
using NAudio.Wave;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;

/// <summary>Ultron as the primary agent. Run covers routing rules and policy; Live drives a real window, worker and local model. The worker itself is checked by tests/ultron/host_test.py.</summary>
internal static class UltronChecks
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    /// <summary>An install that exists on disk but is never started.</summary>
    internal static UltronOptions Fake(string folder)
    {
        var source = Path.Combine(folder, "ultron-fake");
        Directory.CreateDirectory(Path.Combine(source, "src", "ultron", "server"));
        File.WriteAllText(Path.Combine(source, "src", "ultron", "server", "ultron_brain.py"), "");
        var python = Path.Combine(source, "python.exe"); File.WriteAllText(python, "");
        return new UltronOptions(true, source, python, "qwen3.5:9b");
    }

    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-ultron-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(folder);
        var o = Fake(folder); var s = new Settings();
        TaskNeeds Needs(string prompt) => TaskNeeds.Analyze(prompt, null, false);
        bool Leads(string prompt, UltronOptions? options = null, Settings? settings = null, bool localOnly = false) => UltronClient.Leads(Needs(prompt), options ?? o, settings ?? s, localOnly);

        foreach (var everyday in new[] { "Translate hello into Spanish", "What's the weather in Denver right now?", "open spotify", "open notepad", "please close the calculator", "look up the latest news about solar panels", "list my routines" })
            Check(Leads(everyday), $"Ultron takes everyday work first: {everyday}");
        foreach (var other in new[] { "fix the login bug in this repo's code", "refactor the whole app across the modules", "send an email in Gmail to Bob", "make a spreadsheet of my sales data", "prove that the square root of 2 is irrational", "do a deep research report on batteries" })
            Check(!Leads(other), $"Other agents keep work Ultron is not built for: {other}");
        Check(!UltronClient.Supports(TaskNeeds.Analyze("what is this", null, true), o), "Images go to an agent that can see them");
        Check(!Leads("click the Save button on my screen") && !Leads("open notepad and type hello in notepad") && Leads("click the Save button on my screen", o with { Desktop = true }), "Mouse and keyboard tasks need the user's own switch");

        Check(!Leads("hi", o with { On = false }) && !Leads("hi", o with { Primary = false }) && !Leads("hi", o with { Python = "missing" }), "Turning Ultron or its primary role off brings the old routing back");
        Check(!Leads("hi", settings: s with { LocalPaused = true }) && !Leads("hi", settings: s with { OffModels = [o.Model] }), "Paused local models and models turned off in Settings also stop Ultron");
        var patch = new AgentProfile("a1", "Patch Smith", "Claude Sonnet");
        Check(MainWindow.VoiceChoice("Ultron", patch) == "Ultron" && MainWindow.VoiceChoice("Jarvis", patch) is null && MainWindow.VoiceChoice("Ultron", patch with { Id = "model" }) is null
            && MainWindow.VoiceChoice("Ultron", null) == MainWindow.SmartRouting, "What is said to Ultron goes to Ultron and his model, not to the saved agent picked under the chat");
        Check(UltronClient.Supports(Needs("years ago. But. Has the weather today"), o), "Ultron can take a spoken weather question himself");
        Check(Leads("hi", localOnly: true) && !Leads("hi", o with { BaseUrl = "http://127.0.0.1:20128/v1" }, localOnly: true) && !Leads("hi", o with { Model = "glm:cloud" }, localOnly: true) && !Leads("hi", o with { BaseUrl = "https://api.example.com/v1" }, localOnly: true),
            "A local-only chat refuses a gateway on this PC, an Ollama cloud model and a remote endpoint");
        foreach (var bad in new[] { "http://example.com/v1", "https://user:pass@example.com/v1", "https://example.com/v1?key=x", "file:///c:/x", "" })
        {
            var refused = false; try { UltronClient.Validate(o with { BaseUrl = bad }); } catch (InvalidOperationException) { refused = true; }
            Check(refused, $"Ultron refuses the endpoint \"{bad}\"");
        }
        UltronClient.Validate(o);

        foreach (var (agent, model, url) in UltronClient.Subscriptions)
        {
            var sub = o with { Model = model, BaseUrl = url };
            UltronClient.Validate(sub);
            Check(UltronClient.Subscription(sub) == agent && !UltronClient.OnThisPc(sub) && !Leads("hi", sub, localOnly: true), $"{model} is a subscription model that never counts as local");
        }
        UltronOptions On(Agent? agent) => UltronClient.Subscriptions.Single(x => x.Agent == agent) is var p ? o with { Model = p.Model, BaseUrl = p.Url } : o;
        var gpt = On(Agent.Codex); var claude = On(Agent.Claude); var auto = On(null);
        Check(Leads("hi", gpt) && !Leads("hi", gpt, s with { CodexPaused = true }) && Leads("hi", gpt, s with { LocalPaused = true }), "GPT follows the Codex pause, not the local one");
        Check(!Leads("hi", claude) && !Leads("hi", claude, s with { ClaudePaused = false }) && Leads("hi", claude, s with { ClaudePaused = false, ClaudeCreditsOff = true }), "Claude needs Claude unpaused and usage credits confirmed off");
        Check(Leads("hi", auto) && Leads("hi", auto, s with { CodexPaused = true, ClaudePaused = false, ClaudeCreditsOff = true }) && !Leads("hi", auto, s with { CodexPaused = true }),
            "Auto runs while either subscription is usable and stops only when both are out");
        var both = s with { ClaudePaused = false, ClaudeCreditsOff = true };
        string Describe(UltronPick[] picks) => string.Join(" > ", picks.Select(p => $"{p.Agent} {string.Join("/", p.Models)} {p.Effort}".Trim()));
        Check(Describe(UltronClient.Picks(auto, both, Tier.Light)) == "Codex gpt-5.6-terra/gpt-5.5 low > Claude claude-opus-4-8" && Describe(UltronClient.Picks(auto, both, Tier.Standard)) == "Codex gpt-5.6-terra/gpt-5.5 medium > Claude claude-opus-4-8"
            && Describe(UltronClient.Picks(auto, both, Tier.Heavy)) == "Claude claude-opus-4-8 > Codex gpt-6-astra/gpt-5.6-sol high", "Auto picks GPT Terra (low effort for quick asks, medium for standard work), and Claude Opus 4.8 first for hard tasks");
        Check(Describe(UltronClient.Picks(auto, s, Tier.Heavy)) == "Codex gpt-6-astra/gpt-5.6-sol high" && UltronClient.Picks(gpt, both, Tier.Heavy).All(p => p.Agent == Agent.Codex) && UltronClient.Picks(o, both, Tier.Heavy).Length == 0,
            "Paused Claude drops out of Auto, a fixed choice stays with its provider, and a local model has no subscription picks");
        Check(UltronBridge.ChooseModel(["gpt-5.6-terra", "gpt-5.5"], ["gpt-5.5", "gpt-6-astra"]) == "gpt-5.5" && UltronBridge.ChooseModel(["gpt-5.6-luna"], ["gemma4:26b"]) is null,
            "Only a GPT model the sign-in offers is used; otherwise Codex keeps its default");
        var parsed = UltronBridge.Parse("""Sure: {"content":"","tool_calls":[{"name":"web_search","arguments":"{\"query\":\"x\"}"},{"name":"","arguments":"{}"}]}""");
        Check(parsed["tool_calls"] is System.Text.Json.Nodes.JsonArray { Count: 1 } calls && calls[0]!["function"]!["name"]!.ToString() == "web_search" && calls[0]!["function"]!["arguments"]!.ToString() == """{"query":"x"}""",
            "A bridged reply becomes OpenAI-style tool calls, and a nameless call is dropped");
        var tools = System.Text.Json.JsonDocument.Parse("""[{"type":"function","function":{"name":"browser_download","parameters":{"type":"object","properties":{"click":{"type":"string"},"timeout_seconds":{"type":"integer"}}}}}]""").RootElement;
        var pairs = UltronBridge.Parse("""{"content":"","tool_calls":[{"name":"browser_download","args":[{"key":"click","value":"Slow \"download\" 300"},{"key":"timeout_seconds","value":"600"}]}]}""", tools);
        Check(System.Text.Json.Nodes.JsonNode.Parse(pairs["tool_calls"]![0]!["function"]!["arguments"]!.ToString()) is System.Text.Json.Nodes.JsonObject a && a["click"]!.GetValue<string>() == "Slow \"download\" 300" && a["timeout_seconds"]!.GetValue<int>() == 600,
            "Key/value arguments reach the tool intact: a text stays text (quotes and all) and an integer becomes a number");
        Check(UltronBridge.Parse("Just text, no JSON.") is var plain && plain["content"]!.ToString() == "Just text, no JSON." && plain["tool_calls"] is null, "A reply that is not the JSON object is a plain answer, never a tool call");
        using (var turn = System.Text.Json.JsonDocument.Parse("""{"m":[{"role":"system","content":"S"},{"role":"user","content":"U"},{"role":"assistant","content":"","tool_calls":[{"id":"c1","type":"function","function":{"name":"get_weather","arguments":"{}"}}]},{"role":"tool","tool_call_id":"c1","content":"sunny"}],"t":[{"type":"function","function":{"name":"get_weather","description":"Weather","parameters":{"type":"object"}}}]}"""))
        {
            var prompt = UltronBridge.Prompt(turn.RootElement.GetProperty("m"), turn.RootElement.GetProperty("t"));
            Check(prompt.Contains("- get_weather: Weather") && prompt.Contains("(called get_weather with {})") && prompt.Contains("[result of get_weather]\nsunny".Replace("\n", Environment.NewLine)), "The bridged prompt lists the tools, the calls made and their results");
        }

        LocalModel Tooled(string name, long bytes) => new(name, ["completion", "tools"]) { Bytes = bytes };
        LocalModel[] shelf = [Tooled("huihui_ai/deepseek-r1-abliterated:8b", 5), Tooled("reviewer-qwen:latest", 6), Tooled("qwen3.5:9b", 7)];
        Check(MainWindow.PickUltronModel(shelf, null) == "qwen3.5:9b" && MainWindow.PickUltronModel(shelf, "reviewer-qwen:latest") == "reviewer-qwen:latest" && MainWindow.PickUltronModel(shelf[..1], null) == shelf[0].Name,
            "Setup gives Ultron the user's default or a model that really calls tools, and a weak one only when nothing else is there");

        WorkspaceSession Session(string prompt) => new() { Needs = Needs(prompt), Goal = prompt, Invoke = (_, _, _) => Task.FromResult("ok") };
        Check(UltronClient.DeckNames(Session("open https://example.com in the browser")).Contains("browser_open") && UltronClient.OwnBrowser.Contains("open_website") && UltronClient.DeckNames(Session("download the latest 7zip installer")).Contains("browser_download")
            && UltronClient.DeckNames(Session("list my routines")).Contains("routine_list"), "Ultron opens sites in AgentDeck's Browser tab, never its own Edge window or the default browser");
        var kit = new WorkspaceSession { Needs = Needs("Open Nexus Mods.com"), ToolNeeds = UltronClient.Kit(Needs("Open Nexus Mods.com")), Goal = "x", Invoke = (_, _, _) => Task.FromResult("ok") };
        Check(new[] { "browser_open", "browser_read", "browser_run_js", "browser_download", "download_file", "terminal_run" }.All(UltronClient.DeckNames(kit).Contains) && !Needs("hello there").Tools && kit.Needs is { Browser: true, Download: false },
            "Ultron gets the browser, downloads and the terminal on every task, while what the words asked for still decides routing and the did-it-act check");

        var shots = new WorkspaceSession { Needs = Needs("Open Nexus Mods.com"), ToolNeeds = UltronClient.Kit(Needs("Open Nexus Mods.com")), Goal = "x", Invoke = (_, _, _) => Task.FromResult("ok") };
        Check(shots.Allowed.Contains("browser_screenshot") && !UltronClient.DeckNames(shots).Contains("browser_screenshot"), "Ultron is not offered a screenshot it cannot be shown");
        var prelude = "You are Felix.\n" + new string('s', 12000) + "\nASSIGNED-SKILL\nTo remember something for future chats, add one ```memory block with one short line per fact.\n\n";
        var cut = UltronClient.Background(prelude + new string('h', 40000) + "NEWEST", 32768);
        Check(cut.StartsWith(prelude, StringComparison.Ordinal) && cut.EndsWith("NEWEST", StringComparison.Ordinal) && cut.Contains("[...]") && cut.Length < 32800
            && UltronClient.Background(prelude, 32768) == prelude, "A long Ultron background loses old history, never a saved agent's skills");
        var member = "You are Felix.\n" + new string('s', 12000) + "\nTEAM-SKILL\n" + UltronClient.TeamPreludeEnd + "\n";
        Check(UltronClient.Background(member + new string('h', 40000), 32768).StartsWith(member, StringComparison.Ordinal), "A project team member's skills stay whole in a long Ultron background too");

        using var store = new DeckStore(Path.Combine(folder, "deck.db"));
        store.Save("settings", new Settings(SetupComplete: true, AutoSkills: false)); store.Save("ultron-runtime", o);
        var window = new MainWindow(store, folder);
        try
        {
            var delegated = true;
            Check(window.AgentRoute(new AgentProfile("model", "Ultron", "Ultron"), false, ref delegated) == (Agent.Ultron, null) && !delegated && window.ModelChoices().Contains("Ultron"), "Ultron can be picked under the chat or be a saved agent's thinker");
            Check(window.RoutingBlocker("Ultron") is null, "/delegate ultron is open when Ultron is set up");
            store.Save("ultron-runtime", o with { On = false });
            Check(window.RoutingBlocker("Ultron")!.Contains("turned off"), "/delegate ultron names why it cannot run");
            Check(!MainWindow.IsCloudPick("Ultron") && MainWindow.ModelLabel(Agent.Ultron, null, null, null, "qwen3.5:9b") == "qwen3.5:9b", "Replies show the model Ultron used");
            // Settings on a subscription, one agent on its own local model: the agent never touches the plan.
            store.Save("ultron-runtime", o with { Model = UltronClient.Subscriptions[1].Model, BaseUrl = UltronClient.Subscriptions[1].Url });
            var plan = new AgentProfile("u1", "On the plan", "Ultron", AgentKit.Auto);
            var own = new AgentProfile("u2", "On this PC", "Ultron", "qwen3.5:9b");
            Check(UltronClient.OnSubscription(window.UltronFor(plan)) && window.UltronFor(own) is { Model: "qwen3.5:9b", BaseUrl: UltronClient.OllamaUrl, Secret: null } mine && UltronClient.OnThisPc(mine),
                "An Ultron agent with its own local worker model runs on that model; one without keeps the model in Settings");
            Check(window.UltronFor(own with { Worker = "gone:1b" }) is { Model: "gone:1b", BaseUrl: UltronClient.OllamaUrl }, "A missing local model is never replaced by the subscription");
            Check(window.ThinkerBlocker("Ultron", true, plan)!.Contains("local models only") && window.ThinkerBlocker("Ultron", true, own) is null, "A local-only chat takes the agent on this PC and refuses the one on the plan");
            var agents = (List<AgentProfile>)typeof(MainWindow).GetField("agentProfiles", Flags)!.GetValue(window)!;
            agents.AddRange([plan, own]);
            Check(window.TryAgentProvider(own, true, out var seat, out _) && window.LocalBlocker(seat!) is null && !window.TryAgentProvider(plan, true, out _, out _), "A local-only team seats the agent on this PC only");
            using (var step = window.ObjectiveToolSession(new Project("p", "P", null, ""), false, seat!, null, null, "x", default))
                Check(step?.Ultron is { Model: "qwen3.5:9b" } && step.UltronPicks is { Length: 0 }, "Its team steps run on that model with no subscription to fall back to");
            Check(MainWindow.OwnUltronModel(own) == "qwen3.5:9b" && MainWindow.OwnUltronModel(plan) is null && MainWindow.OwnUltronModel(own with { Thinker = "Codex" }) is null, "Only an Ultron agent with a named local model is kept off the stronger agents");
            store.Save("ultron-runtime", o with { On = false });
            typeof(MainWindow).GetMethod("ShowUltron", Flags)!.Invoke(window, [window, new System.Windows.RoutedEventArgs()]);
            Check(Buttons(window).Any(b => b.Content as string == "Turn Ultron on"), "The Ultron page opens in Settings");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<Button> Buttons(System.Windows.DependencyObject root) => System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>().SelectMany(c => c is Button b ? [b, .. Buttons(b)] : Buttons(c));

    /// <summary>--ultron-live source python model [prompt…]: sends real prompts through the composer. Approval cards are denied unless the prompt starts with "+", and a
    /// prompt that starts with "!" is stopped after three seconds. Source "install" runs the real setup in a temporary folder. AGENTDECK_LIVE_ULTRON_URL sets another endpoint.</summary>
    public static void Live(string source, string python, string model, string[] prompts)
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-ultron-live-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(folder);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        if (System.Windows.Application.Current is null) { var app = new App { IsTestHost = true, ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }; app.InitializeComponent(); }
        using var store = new DeckStore(Path.Combine(folder, "live.db"));
        // Cloud agents stay paused unless asked for, so the check costs nothing.
        var cloud = Environment.GetEnvironmentVariable("AGENTDECK_LIVE_ULTRON_CLOUD") == "1";
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: !cloud, ClaudePaused: !cloud, ClaudeCreditsOff: cloud, AutoSkills: false, LocalModel: model));
        store.Save("ultron-runtime", source == "install" ? new UltronOptions() : new UltronOptions(true, source, python, model, Environment.GetEnvironmentVariable("AGENTDECK_LIVE_ULTRON_URL") ?? UltronClient.OllamaUrl));
        store.Save("projects", new List<Project> { new("ultron-live", "Ultron live", null, "General") });
        var window = new MainWindow(store, folder) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -10000, Top = -10000 }; // off screen: the owner may be using this PC
        window.Show();
        void Pump(Func<bool> until)
        {
            while (!until())
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
                Dispatcher.PushFrame(frame); Thread.Sleep(15);
            }
        }
        foreach (var extra in System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Where(w => w is not MainWindow).ToArray()) extra.Close();
        var wait = System.Diagnostics.Stopwatch.StartNew();
        Pump(() => window.EffectiveRoster().Models.Length > 0 || wait.Elapsed.TotalSeconds > 60);
        foreach (var name in new[] { "CodexHealth", "ClaudeHealth" }) Console.WriteLine($"  {name}: {(window.FindName(name) as TextBlock)?.Text}");
        if (source == "install")
        {
            var setup = window.SetUpUltronAsync(line => Console.WriteLine("  setup: " + line), window.UltronSettings with { Model = model }, CancellationToken.None);
            Pump(() => setup.IsCompleted);
            Console.WriteLine($"  set up in {wait.Elapsed.TotalSeconds:0}s: {setup.GetAwaiter().GetResult().Python}");
        }
        var entries = (List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!;
        // AGENTDECK_LIVE_CODEX_EDIT names a PNG: Codex edits it on the ChatGPT plan, which uses a little of its quota.
        if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_CODEX_EDIT") is { Length: > 0 } picture)
        {
            var edited = CodexClient.GenerateImageAsync(Path.Combine(folder, "codex"), "Change only the robot's color to bright orange. Keep everything else the same.", [new Attachment("robot.png", picture, new FileInfo(picture).Length, 1, 1)], CancellationToken.None);
            Pump(() => edited.IsCompleted);
            File.WriteAllBytes(Path.ChangeExtension(picture, ".edited.png"), edited.GetAwaiter().GetResult());
        }
        foreach (var raw in prompts)
        {
            // "?question|answer": the agent asks with a card, and the answer is typed into it and sent with its button.
            if (raw.StartsWith('?') && raw[1..].Split('|') is [var question, var reply])
            {
                typeof(MainWindow).GetMethod("AddEntry", Flags)!.Invoke(window, [new Entry("Ollama / test · Response", "```question\n" + System.Text.Json.JsonSerializer.Serialize(new { question, options = new[] { "Download PNG", "Generate Embedded" }, multi = false }) + "\n```", [])]);
                var drawn = System.Diagnostics.Stopwatch.StartNew(); Pump(() => drawn.ElapsedMilliseconds > 400);
                var card = (Border)typeof(MainWindow).GetField("lastQuestion", Flags)!.GetValue(window)!;
                var row = ((Panel)card.Child).Children.OfType<DockPanel>().Single();
                ((Grid)row.Children.OfType<Border>().Single().Child).Children.OfType<TextBox>().Single().Text = reply;
                var from = entries.Count;
                row.Children.OfType<Button>().Single().RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var busy = (Func<bool>)(() => (bool)typeof(MainWindow).GetField("preparing", Flags)!.GetValue(window)! || typeof(MainWindow).GetProperty("activeRun", Flags)!.GetValue(window) is not null);
                Pump(() => !busy());
                Console.WriteLine($"? {question} -> {reply}\n  {((TextBlock)window.FindName("ComposerStatus")).Text}\n  card: {string.Join(" / ", ((Panel)card.Child).Children.OfType<TextBlock>().Skip(1).Select(t => t.Text))}");
                foreach (var e in entries.Skip(from)) Console.WriteLine($"  [{e.Author}] {e.Text.ReplaceLineEndings(" ")}{(e.Attachments.Length > 0 ? " + picture" : "")}");
                continue;
            }
            // "~request": said out loud by the Windows voice, heard by the wake recognizer and Whisper, answered by Ultron through the speakers.
            if (raw.StartsWith('~'))
            {
                typeof(MainWindow).GetField("kokoro", Flags | BindingFlags.Static)!.SetValue(null, Task.FromResult<KokoroSharp.KokoroWavSynthesizer?>(null)); // no 164 MB download for a check
                var wav = Path.Combine(folder, "said.wav");
                using (var voice = new System.Speech.Synthesis.SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new(16000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono)); voice.Speak("Ultron, " + raw[1..]); }
                using var ear = MainWindow.WakeEngine(System.Speech.Recognition.SpeechRecognitionEngine.InstalledRecognizers().First(r => r.Culture.TwoLetterISOLanguageName == "en"), "jarvis", "ultron");
                ear.SetInputToWaveFile(wav); var said = ear.Recognize();
                Check(said is not null && MainWindow.IsWake(said) && MainWindow.Called(said.Text) == "Ultron", "A spoken request wakes Ultron");
                var start = entries.Count; var clock = System.Diagnostics.Stopwatch.StartNew();
                var answer = window.WakeAsync(MainWindow.WakeAudio(said!.Audio), "Ultron");
                JarvisPanel Hud() => (JarvisPanel)typeof(MainWindow).GetField("jarvisUi", Flags)!.GetValue(window)!;
                var web = (Microsoft.Web.WebView2.Wpf.WebView2?)null;
                Pump(() => { web ??= typeof(MainWindow).GetField("jarvisUi", Flags)!.GetValue(window) is JarvisPanel ui ? (Microsoft.Web.WebView2.Wpf.WebView2)typeof(JarvisPanel).GetField("web", Flags)!.GetValue(ui)! : null; return answer.IsCompleted || web?.CoreWebView2 is not null && clock.Elapsed.TotalSeconds > 6; });
                if (web?.CoreWebView2 is { } core)
                {
                    using var shot = File.Create(Path.Combine(folder, "hud.png")); var capture = core.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, shot);
                    Pump(() => capture.IsCompleted); Console.WriteLine("  HUD: " + shot.Name);
                }
                Pump(() => answer.IsCompleted); answer.GetAwaiter().GetResult();
                entries = (List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!;
                foreach (var e in entries.Skip(start)) Console.WriteLine($"  [{e.Author}] {e.Text.ReplaceLineEndings(" ")}");
                Console.WriteLine($"  spoken in {clock.Elapsed.TotalSeconds:0}s:\n  {Hud().TranscriptText().ReplaceLineEndings("\n  ")}");
                // Whisper understands his voice, so a person can too.
                var sound = MainWindow.UltronTone((byte[])typeof(MainWindow).GetMethod("WindowsVoice", Flags | BindingFlags.Static)!.Invoke(null, ["The calculator is open. Tell me what you want done."])!);
                var sixteen = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(new NAudio.Wave.RawSourceWaveStream(sound, 0, sound.Length, new NAudio.Wave.WaveFormat(24000, 16, 1)).ToSampleProvider(), 16000).ToWaveProvider16();
                using var small = new MemoryStream(); var part = new byte[16000]; for (int n; (n = sixteen.Read(part, 0, part.Length)) > 0;) small.Write(part, 0, n);
                var understood = Task.Run(() => MainWindow.Transcribe(small.ToArray())); Pump(() => understood.IsCompleted);
                Check(understood.Result.Contains("calculator is open", StringComparison.OrdinalIgnoreCase) && understood.Result.Contains("want done", StringComparison.OrdinalIgnoreCase), "Ultron's voice is understood: " + understood.Result);
                continue;
            }
            var allow = raw.StartsWith('+'); var prompt = raw.TrimStart('+', '!');
            var before = entries.Count;
            ((TextBox)window.FindName("Prompt")).Text = prompt;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var run = (Task)typeof(MainWindow).GetMethod("SubmitPromptAsync", Flags)!.Invoke(window, [])!;
            Pump(() =>
            {
                if (raw.StartsWith('!') && watch.Elapsed.TotalSeconds > 3) ((CancellationTokenSource?)typeof(MainWindow).GetProperty("activeRun", Flags)!.GetValue(window))?.Cancel();
                foreach (var card in ((Panel)window.FindName("Conversation")).Children.OfType<Border>().Where(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Approval needed")).ToArray())
                {
                    Console.WriteLine($"  card: {System.Windows.Automation.AutomationProperties.GetName(card)} -> {(allow ? "Allow" : "Deny")}");
                    Buttons(card).First(b => b.Content as string == (allow ? "Allow" : "Deny")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                return run.IsCompleted;
            });
            run.GetAwaiter().GetResult();
            entries = (List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!;
            Console.WriteLine($"> {prompt}\n  {((TextBlock)window.FindName("ComposerStatus")).Text} · {watch.Elapsed.TotalSeconds:0.0}s");
            foreach (var e in entries.Skip(before).Where(e => e.Author != "You")) Console.WriteLine($"  [{e.Author}] {e.Text.ReplaceLineEndings(" ")}");
        }
        // The hand-off to a stronger agent, with that agent stubbed so no subscription is used.
        string? asked = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var handOff = new WorkspaceSession { Needs = TaskNeeds.Analyze("ask", null, false), ProjectId = "hand-off", Goal = "Use ask_agent to ask which is larger, 9.11 or 9.9, and tell me its answer.", Ultron = window.UltronSettings, UltronHome = Path.Combine(folder, "ultron"),
            Invoke = (_, _, _) => Task.FromResult("Error: unexpected"), Approve = (_, _, _) => Task.FromResult((false, "Error: unexpected")), Stop = limit.Token,
            Delegate = (task, _) => { asked = task; return Task.FromResult("Stub answered:\n9.9 is larger"); } };
        WorkspaceSession.Current.Value = handOff;
        var handed = UltronClient.RunAsync("", _ => { }, limit.Token);
        Pump(() => handed.IsCompleted);
        Console.WriteLine($"  handed over: {asked}\n  answer: {handed.GetAwaiter().GetResult().Text}");
        Check(asked?.Contains("9.11") == true && handed.GetAwaiter().GetResult().Text.Contains("9.9"), "A real local model hands a task to another agent and reports its answer");
        window.Close();
    }
}
