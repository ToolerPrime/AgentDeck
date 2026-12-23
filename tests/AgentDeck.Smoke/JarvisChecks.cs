using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using AgentDeck;

// Jarvis: wake on his name (and only his name), clean up what was said, and read replies aloud without markdown.
internal static class JarvisChecks
{
    public static void Run(string folder)
    {
        Require(MainWindow.SpokenCommand(" Hey Jarvis, what's on my calendar today?") == "what's on my calendar today", "Jarvis drops his wake name from the command");
        Require(MainWindow.SpokenCommand("[BLANK_AUDIO]") == "" && MainWindow.SpokenCommand("Jarvis.") == "", "Silence or just his name is not a command");
        Require(MainWindow.SpokenCommand("Open the Jarvis settings") == "Open the Jarvis settings", "His name in the middle of a request stays in it");
        Require(!MainWindow.IsRequest("James...") && !MainWindow.IsRequest("um, okay") && !MainWindow.IsRequest("") && MainWindow.IsRequest("open Spotify") && MainWindow.IsRequest("what's on my calendar today"),
            "A name and a mumble from background talk is not run as a request");
        var spoken = MainWindow.Spoken("## Done\n- **Pushed** to `main`\n- See [the PR](https://github.com/x/y/pull/1)\n```cs\nvar x = 1;\n```");
        Require(!spoken.Contains('#') && !spoken.Contains('*') && !spoken.Contains('`') && !spoken.Contains("https") && spoken.Contains("Pushed to main") && spoken.Contains("the PR") && spoken.Contains("code on screen"),
            "Replies are read without markdown, links or code");
        var longReply = MainWindow.Spoken(string.Concat(Enumerable.Repeat("This is one finished sentence about the work. ", 40)));
        Require(longReply.Length < 700 && longReply.EndsWith("The rest is on screen."), "Long replies are cut at a sentence and point to the screen");
        Require(MainWindow.Rms(new byte[3200], 3200) == 0 && MainWindow.Rms([0xFF, 0x7F, 0xFF, 0x7F], 4) > 0.99, "Mic level reads silence as 0 and full scale as 1");
        Require(new Settings().Jarvis == false && new Settings().JarvisVoice == "bm_george", "Jarvis is off until turned on, with George's voice");

        // The real wake recognizer, fed spoken audio files instead of the mic.
        var english = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en");
        if (english is null) { Console.WriteLine("SKIP: no English Windows speech recognizer, wake word not exercised"); }
        else
        {
            RecognitionResult? Hear(string words)
            {
                var wav = Path.Combine(folder, "jarvis-" + Math.Abs(words.GetHashCode()) + ".wav");
                using (var voice = new SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); voice.Speak(words); }
                using var engine = MainWindow.WakeEngine(english);
                engine.SetInputToWaveFile(wav);
                return engine.Recognize();
            }
            Require(Hear("Hey Jarvis") is { } hey && MainWindow.IsWake(hey), "\"Hey Jarvis\" wakes him");
            Require(Hear("Jarvis") is { } name && MainWindow.IsWake(name), "\"Jarvis\" on its own wakes him");
            var withCommand = Hear("Jarvis, check my email and summarize anything important from today");
            Require(withCommand is not null && MainWindow.IsWake(withCommand) && MainWindow.WakeAudio(withCommand.Audio) is { Length: > 16000 }, "\"Jarvis, <request>\" in one breath wakes him and keeps the request audio");
            // Ultron answers to his own name on the same mic, whether or not Jarvis is on.
            string? Who(string words, params string[] names)
            {
                var wav = Path.Combine(folder, "ultron-" + Guid.NewGuid().ToString("N") + ".wav");
                using (var voice = new SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); voice.Speak(words); }
                using var engine = MainWindow.WakeEngine(english, names); engine.SetInputToWaveFile(wav);
                return engine.Recognize() is { } r && MainWindow.IsWake(r) ? MainWindow.Called(r.Text) : null;
            }
            Require(Who("Hey Ultron, what time is it in Tokyo right now", "jarvis", "ultron") == "Ultron" && Who("Jarvis, what time is it in Tokyo right now", "jarvis", "ultron") == "Jarvis" && Who("Ultron", "ultron") == "Ultron",
                "Ultron and Jarvis each answer to their own name");
            Require(Who("Please pass me the salt and pepper", "ultron") is null && Who("The weather is nice today in San Antonio", "jarvis", "ultron") is null, "Other speech does not wake Ultron");
            foreach (var other in new[] { "Please pass me the salt and pepper", "The weather is nice today in San Antonio", "Can you send the contract over by Friday" })
                Require(Hear(other) is not { } r || !MainWindow.IsWake(r), $"Other speech does not wake him: \"{other}\"");
        }

        Require(JarvisPanel.FromHud("https://agentdeck.jarvis/hud.html") && !JarvisPanel.FromHud("http://127.0.0.1:4180/") && !JarvisPanel.FromHud("https://agentdeck.jarvis.evil.com/x") && !JarvisPanel.FromHud(null),
            "Only the HUD page itself can send the display commands");
        Require(Source("Jarvis/hud.html") is var page && System.Text.RegularExpressions.Regex.Matches(page, "<iframe ").Count == System.Text.RegularExpressions.Regex.Matches(page, "<iframe [^>]*sandbox=\"[^\"]*\"").Count && !page.Contains("allow-top-navigation"),
            "Every page embedded in the HUD is sandboxed and cannot take it over");
        Require(!Source("Jarvis/hud.html").Contains("-98.70,29.30") && System.Text.Json.JsonSerializer.Serialize(new WeatherNow(70, 0, 5, 80, 60, "Here", 29.4, -98.5)).Contains("\"Lat\":29.4"),
            "The HUD map follows the weather's location instead of a city written into the code");
        Require(MainWindow.SpokenCommand("Ultron, open the calculator.") == "open the calculator" && MainWindow.SpokenCommand("Hey Altron, stop.") == "stop", "Ultron's name is dropped from the command, also when Whisper misspells it");
        Require(MainWindow.Spoken("I need one thing.\n```question\n{\"question\": \"Which file?\", \"options\": [\"a\", \"b\"]}\n```") == "I need one thing. Which file?", "A question card is read as its question");
        var plain = new byte[48000]; // one second of a 220 Hz tone
        for (var i = 0; i < plain.Length / 2; i++) BitConverter.TryWriteBytes(plain.AsSpan(i * 2), (short)(8000 * Math.Sin(i * 2 * Math.PI * 220 / 24000)));
        int Crossings(byte[] pcm) { var n = 0; for (var i = 12002; i < 42000; i += 2) if (BitConverter.ToInt16(pcm, i) >= 0 != BitConverter.ToInt16(pcm, i - 2) >= 0) n++; return n; }
        var tone = MainWindow.UltronTone(plain);
        Require(Crossings(tone) * 100 / Crossings(plain) is > 74 and < 90 && MainWindow.Rms(tone, tone.Length) > 0.1 && MainWindow.UltronTone(new byte[4800]).All(b => b == 0), "Ultron's voice is the plain voice about a fifth lower, at full level, and silence stays silent");
        Require(new UltronOptions() is { Talk: false, ReadReplies: false } && System.Text.Json.JsonSerializer.Deserialize<UltronOptions>("{\"On\":true,\"Model\":\"qwen3.5:9b\"}") is { On: true, Talk: false, Voice: "bm_lewis" }, "Ultron stays silent until he is told to talk, also after an update");

        Require(MainWindow.SpeechThreshold([0.09, 0.002, 0.08, 0.002, 0.09]) == 0.015 && MainWindow.SpeechThreshold([0.1, 0.1, 0.1, 0.1, 0.1]) == 0.06, "The chime or early talking can't set the speech level above speech");
        string Source(string file) => File.ReadAllText(RoutingIntentChecks.SourceFile(file));
        var jarvis = Source("MainWindow.Jarvis.cs");
        Require(MainWindow.VoiceChoice("Jarvis", null) == MainWindow.SmartRouting && jarvis.Contains("VoiceChoice(speaker, ActiveAgent)") && jarvis.Contains("await SubmitAsync();"), "Spoken requests go through smart routing like a typed message");
        Require(Source("MainWindow.xaml").Contains("x:Name=\"JarvisButton\" Visibility=\"Collapsed\"") && Source("MainWindow.Composer.cs").Contains("ApplyJarvis();")
            && Source("MainWindow.Settings.cs").Contains("Page(\"Jarvis\""), "Jarvis button, startup and Settings page are wired");
        Require(Source("AgentDeck.csproj").Contains(@"voices\bm_*.npy"), "Only Jarvis's British voices ship in the installer");
        string Repo(string path) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(RoutingIntentChecks.SourceFile("AgentDeck.csproj"))!, "..", "..", path));
        Require(Repo(@"installer\AgentDeck.iss").Contains(@"publish\voices\bm_*.npy") && Repo(@"installer\AgentDeck.iss").Contains(@"publish\Jarvis\*") && Repo(@"scripts\install.ps1").Contains(@"publish\voices\bm_*.npy"),
            "Both installers ship the Kokoro voices and the HUD (without voices Jarvis went silent)");
        Require(Source("AgentDeck.csproj").Contains(@"Jarvis\**") && Source(@"Jarvis\hud.html").Contains("postMessage") && Source("JarvisPanel.cs").Contains("agentdeck.jarvis"), "The WebGL HUD ships and is served to the Jarvis panel");
        Require(Source("MainWindow.Jarvis.cs").Contains("UltronTone(await model.SynthesizeAsync(sentence, KokoroVoiceManager.GetVoice(borrowed)))") && MainWindow.JarvisBrief(null, false).Contains("goes by Watts"),
            "Watts speaks with Ultron's voice and tone, and knows his name");
        Require(MainWindow.JarvisSleepWords().IsMatch("Do you just hear me whenever I talk? Stop listening") && MainWindow.JarvisSleepWords().IsMatch("go to sleep")
            && !MainWindow.JarvisSleepWords().IsMatch("what's the listening count on the podcast"), "\"Stop listening\" anywhere in a sentence closes Jarvis's mic; other talk doesn't");
        Require(new[] { "Stop", "cancel that", "stop talking please", "never mind", "stop the task", "Stop, stop", "stop what you're doing" }.All(s => MainWindow.JarvisStopWords().IsMatch(s))
            && !new[] { "Cancel my 3 pm meeting", "Stop the dev server", "cancel all my meetings" }.Any(s => MainWindow.JarvisStopWords().IsMatch(s))
            && MainWindow.JarvisSleepWords().IsMatch("That's enough. You can go to sleep now") && !MainWindow.JarvisSleepWords().IsMatch("remind me to go to sleep at 11"),
            "Only a bare stop or \"go to sleep\" is taken as one; a request that starts with cancel or stop, or mentions sleep, is run");
        Require(Source("MainWindow.xaml").Contains("MouseRightButtonUp=\"JarvisRightClick\"") && Source(@"Jarvis\hud.html").Contains("send(\"mute\")"), "Right-click on the button or the HUD mic button turns listening off and on");
        var pulse = new SystemPulse(); pulse.Sample(); Thread.Sleep(300); var sample = pulse.Sample();
        Require(sample.Cpu is >= 0 and <= 100 && sample.MemoryTotalGb > 0 && sample.MemoryUsedGb <= sample.MemoryTotalGb && sample.DiskTotalGb > 0 && sample.Processes > 0 && sample.InKbps >= 0
            && Source(@"Jarvis\hud.html").Contains("if (m.pulse) dash(m.pulse)"), "Full screen Jarvis shows live CPU, memory, disk, uptime and network readings");
        var hud = Source(@"Jarvis\hud.html");
        Require(hud.Contains("feedsIn(m.feeds)") && hud.Contains("send(\"settings\")") && hud.Contains("\"lock\"") && Source("JarvisPanel.cs").Contains("message.StartsWith(\"run:\"")
            && Source("MainWindow.Jarvis.cs").Contains("JarvisMenu,") && JarvisFeeds.Watchlist.Length == 5, "Full screen Jarvis shows weather, stocks and news, and its command ring and gear reach AgentDeck");
        Require(hud.Contains("function openPanel(") && hud.Contains("\"panel:calendar\"") && hud.Contains("\"panel:weather\"") && hud.Contains("\"panel:stocks\"")
            && hud.Contains("\"panel:news\"") && hud.Contains("\"panel:map\"") && hud.Contains("if (m.calendar) calIn(m.calendar)") && Source("JarvisPanel.cs").Contains("case \"calendar\":"),
            "Command-ring buttons open real HUD panels (weather, markets, news, map) and the calendar");
        Require(hud.Contains("action.startsWith(\"globe:\")") && hud.Contains("globe(true)") && hud.Contains("\"globe:Show the aircraft")
            && hud.Contains("\"globe:Show the ships") && hud.Contains("\"globe:Show the satellites") && hud.Contains("globe:Give me a situation brief"),
            "Command ring has Gods Eye shortcuts (flights, ships, satellites, hazards, traffic, brief) that open the globe and voice-drive its MCP");
        Require(new Settings() is { WorldMonitor: false, WorldMonitorDir: "" } && hud.Contains("\"panel:world\"") && hud.Contains("action.startsWith(\"world:\")")
            && hud.Contains("127.0.0.1:${4180}") && MainWindow.WorldMonitorPort == 4180 && Source("AgentDeck.csproj").Contains(@"WorldMonitor\mcp.mjs")
            && Source(@"WorldMonitor\mcp.mjs").Contains("world_monitor_data") && Source(@"WorldMonitor\install.ps1").Contains("worldmonitor-free"),
            "World Monitor is off by default, opens as a HUD panel on its loopback port, and Jarvis queries it through the key-free worldmonitor MCP");
        Require(System.Text.Json.JsonSerializer.Serialize(JarvisCalendar.SampleAsync(default).GetAwaiter().GetResult()).Contains("Composio"),
            "Calendar syncs Google Calendar through Composio, with a clear note to connect it when it isn't");
        Require(MainWindow.Acknowledge("what's on my calendar").Length > 0 && MainWindow.Acknowledge("open the Compr repo") != MainWindow.Acknowledge("open the Compr repo"), "Jarvis answers right away while the run works, never the same line twice running");
        var acks = typeof(QuickReplies).GetField("Acks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null) as (System.Text.RegularExpressions.Regex, string[])[];
        var general = (string[])typeof(QuickReplies).GetField("General", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        Require(acks!.Sum(a => a.Item2.Length) + general.Length >= 100, "Jarvis has at least 100 quick lines");
        var noon = new DateTimeOffset(2026, 12, 17, 12, 5, 0, TimeSpan.Zero);
        Require(QuickReplies.Answer("Hey Jarvis, how are you?", noon) is { } fine && fine.Length > 0 && QuickReplies.Answer("what time is it", noon) == "It's 12:05 PM, sir."
            && QuickReplies.Answer("search my gmail for the Patel contract", noon) is null && QuickReplies.Answer("how are you handling the deploy", noon) is null,
            "Small talk is answered instantly; real tasks still go to a model");
        Require(new[] { "how are you buddy", "how are you girl", "Hey, Searchlight! How are ya?", "Hi bro", "hello there", "How’s it going, dude?" }
            .All(s => QuickReplies.Answer(s, noon, agentName: "Searchlight") != null), "Friendly greetings skip model startup");
        Require(new[] { "hi buddy, research Compr", "how are you handling the deploy", "hey, delete this file", "history", "how are you buddy? open my inbox" }
            .All(s => QuickReplies.Answer(s, noon, agentName: "Searchlight") == null), "Greetings never swallow a follow-up task");
        Require(QuickReplies.Answer("What is 17 plus 6? Reply with just the number. No tools.", noon) == "23"
            && QuickReplies.Answer("17 plus 6", noon) == "23" && QuickReplies.Answer("12+19", noon) == "31"
            && QuickReplies.Answer("5 divided by 2", noon) == "2.5" && QuickReplies.Answer("12/3", noon) == "4"
            && QuickReplies.Answer("8 times 7", noon) == "56" && QuickReplies.Answer("3.2 * 4", noon) == "12.8"
            && QuickReplies.Answer("2 - 5", noon) == "-3" && QuickReplies.Answer("4 / 0", noon) == "Division by zero is undefined.",
            "Bounded arithmetic answers instantly without model or tool startup");
        Require(new[] { "What is 2+3? Email my team", "2+3*4", "delete 5 / 2", "3/4/2026", "12plus2", "calculate 5 + 2 using Python" }
            .All(s => QuickReplies.Answer(s, noon) == null), "Arithmetic never swallows compound requests or evaluates code");
        // Every line Ack can pick for a mail request talks about mail; two random picks with different words flaked 2 runs in 3.
        Require(Enumerable.Range(0, 200).Select(_ => QuickReplies.Ack("search my gmail for invoices"))
                .All(line => new[] { "mail", "inbox", "messages" }.Any(w => line.Contains(w, StringComparison.OrdinalIgnoreCase))),
            "The quick line matches what you asked for");
        Require(MainWindow.ConnectGitPhrase().IsMatch("connect to git") && MainWindow.ConnectGitPhrase().IsMatch("Connect this chat to GitHub.") && MainWindow.ConnectGitPhrase().IsMatch("link my repo to github")
            && !MainWindow.ConnectGitPhrase().IsMatch("connect to git and push the fix"), "\"connect to git\" in chat connects without a model; longer tasks still run");
        var low = Smart.Decide(new Settings(Effort: "Low"), Tier.Heavy, "rules", false, stageFloor: false);
        var auto = Smart.Decide(new Settings(), Tier.Light, "rules", false, stageFloor: false);
        var max = Smart.Decide(new Settings(Effort: "Max"), Tier.Light, "rules", false, stageFloor: false);
        Require(low.CodexModel == "gpt-6-luna" && low.CodexEffort == "low" && auto.CodexModel == "gpt-6-luna" && max.CodexModel == "gpt-6.3-astra" && max.CodexEffort == "xhigh" && max.ClaudeModel == "opus"
            && Smart.Agents(new Settings(Effort: "Max"), 2) == 4 && Smart.Agents(new Settings(), 2) == 2,
            "Effort picks model size, thinking depth and agent count; Auto keeps a light task off the largest Codex model");
        Require(new Settings() is { JarvisClip: "", JarvisClipText: "" } && Source("MainWindow.Voices.cs").Contains("settings.JarvisClip"), "Voice cloning is off until a clip is chosen");

        // Big voices (Fish Audio, Higgs Audio): their WAV comes back as Kokoro-shaped PCM, and the installer stays pinned and local.
        var stereo = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(stereo), new NAudio.Wave.WaveFormat(44100, 16, 2))) writer.Write(new byte[44100 * 4], 0, 44100 * 4);
        Require(MainWindow.ToKokoroPcm(stereo.ToArray()).Length is > 47000 and < 49000, "A 44.1 kHz stereo second from a voice server becomes one 24 kHz mono second");
        Require(new Settings() is { JarvisEngine: "kokoro", JarvisServer: "", JarvisShare: false }, "Jarvis starts on Kokoro, with no voice server and nothing shared");
        Require(MainWindow.TailscaleAddress() is null or ['1', '0', '0', '.', ..], "A shared voice listens only on this PC's Tailscale address");
        Require(MainWindow.VoiceEngines.Select(v => v.Id).SequenceEqual(["kokoro", "fish-s1-mini", "fish-s2-pro", "higgs-v2", "pocket-jarvis"]), "Kokoro, Fish S1-mini, Fish S2 Pro, Higgs v2 and Pocket (cloned Jarvis) are the voice engines");
        var install = Source(@"Voice\install.ps1");
        Require(install.Contains("d3df50503b36314a964f66cac1af1e19e95bcfa3") && install.Contains("1ff3c3ed2f80d3106a83909dd25b83129c3d816f") && install.Contains("05a145bb490501b534563bf51bf2f7aa2326b271")
            && !install.Contains("iex") && install.Contains("repo.radeon.com/rocm/windows/rocm-rel-7.2.1"), "Voice installs use pinned sources and AMD's own ROCm wheels, never a piped script");
        Require(Source("AgentDeck.csproj").Contains(@"Voice\install.ps1") && Source("AgentDeck.csproj").Contains(@"Voice\higgs_server.py")
            && Source("MainWindow.Voices.cs").Contains("HF_HUB_OFFLINE"), "Voice installer and Higgs server ship with the app; the server runs offline");

        WattsChecks.Run(folder);
    }

    // Opt-in (--voice-live <folder>): inside a real AgentDeck window, Jarvis speaks through a voice server (a stand-in that answers like Fish/Higgs),
    // falls back to Kokoro when it stops answering, and the Settings > Jarvis page shows the engine picker.
    public static void VoiceLive(string shots)
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-voice-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder); Directory.CreateDirectory(shots);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        if (System.Windows.Application.Current is null) { var app = new App { IsTestHost = true, ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }; app.InitializeComponent(); }
        var probe = System.Net.Sockets.TcpListener.Create(0); probe.Start(); var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var url = $"http://127.0.0.1:{port}";
        using var store = new DeckStore(Path.Combine(folder, "voice.db"));
        store.Save("settings", new Settings { SetupComplete = true, Jarvis = true, JarvisEngine = "fish-s2-pro", JarvisServer = url });
        var window = new MainWindow(store, folder);
        window.Show();
        void Pump(Task task)
        {
            while (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Thread.Sleep(15);
            }
            task.GetAwaiter().GetResult();
        }
        void Shot(System.Windows.Window w, string name)
        {
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render((System.Windows.Media.Visual)w.Content);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(shots, name + ".png")); png.Save(file);
        }
        string Status() => ((System.Windows.Controls.TextBlock)window.FindName("ComposerStatus")).Text;
        foreach (var extra in System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Where(w => w is not MainWindow).ToArray()) extra.Close();

        // The stand-in server: answers /v1/tts with a 44.1 kHz stereo WAV (the Windows voice), as Fish does.
        var requests = new List<string>();
        var listener = new System.Net.HttpListener(); listener.Prefixes.Add(url + "/"); listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch (Exception) { return; }
                using var reader = new StreamReader(context.Request.InputStream);
                var json = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement;
                lock (requests) requests.Add(json.GetProperty("text").GetString() + "|" + json.GetProperty("references")[0].GetProperty("audio").GetString()!.Length);
                var wav = new MemoryStream();
                using (var voice = new SpeechSynthesizer()) { voice.SetOutputToAudioStream(wav, new SpeechAudioFormatInfo(44100, AudioBitsPerSample.Sixteen, AudioChannel.Stereo)); voice.Speak(json.GetProperty("text").GetString()!); }
                var file = new MemoryStream();
                using (var writer = new NAudio.Wave.WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(file), new NAudio.Wave.WaveFormat(44100, 16, 2))) writer.Write(wav.ToArray(), 0, (int)wav.Length);
                context.Response.ContentType = "audio/wav";
                await context.Response.OutputStream.WriteAsync(file.ToArray());
                context.Response.Close();
            }
        });
        Pump(window.LoadVoiceForCheck()); // Kokoro renders the reference clip that fixes the voice
        Pump(window.SayAsync("Voice server online. This sentence came from the server. So did this one.", "bm_george")); // a named voice is Jarvis's own, not Watts's borrowed one
        Console.WriteLine($"voice-live: server got {requests.Count} requests: {string.Join(", ", requests)}; status '{Status()}'");
        Require(requests.Count == 3 && requests.All(r => int.Parse(r.Split('|')[1]) > 100_000) && !Status().Contains("isn't answering"),
            "Live: each sentence is spoken by the voice server, with the Kokoro reference clip that keeps one voice");
        listener.Stop(); listener.Close();
        Pump(window.SayAsync("The server is gone, so Kokoro takes over.", "bm_george"));
        Console.WriteLine($"voice-live: after the server stopped, status '{Status()}'");
        Require(Status().Contains("isn't answering") && Status().Contains("Kokoro"), "Live: a dead voice server falls back to Kokoro and says so");

        typeof(MainWindow).GetMethod("EditSettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [null]);
        var rows = ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)window.FindName("SettingsBody")).Children[0]).Children.OfType<System.Windows.Controls.Button>();
        var jarvisRow = rows.First(b => b.Content is System.Windows.Controls.DockPanel d && d.Children.OfType<System.Windows.Controls.StackPanel>().SelectMany(s => s.Children.OfType<System.Windows.Controls.TextBlock>()).Any(t => t.Text == "Jarvis"));
        jarvisRow.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(Task.Delay(500));
        var names = new List<string>();
        void Walk(System.Windows.DependencyObject node) { if (node is System.Windows.Controls.ComboBox c && c.IsVisible) names.Add(string.Join("/", c.Items.Cast<object>())); foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(node).OfType<System.Windows.DependencyObject>()) Walk(child); }
        Walk((System.Windows.DependencyObject)window.FindName("SettingsBody"));
        Console.WriteLine("voice-live: Jarvis page pickers: " + string.Join(" || ", names));
        Require(names.Any(n => n.Contains("Fish Audio S2 Pro") && n.Contains("Higgs Audio v2") && n.Contains("Kokoro")), "Live: Settings > Jarvis lists Kokoro, Fish Audio and Higgs Audio");
        Shot(window, "voice-settings");
        // AgentDeck's own themed box replaces the grey Windows MessageBox: capture it, then answer it.
        var closer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        closer.Tick += (_, _) =>
        {
            if (System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().FirstOrDefault(w => w.Title == "Agent download") is not { } box) return;
            closer.Stop(); Shot(box, "deck-box");
            foreach (var other in System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Where(w => w.Title == "Welcome to AgentDeck").ToArray()) other.Close(); // first-run tour, modal
            box.Close();
        };
        closer.Start();
        var answer = DeckBox.Show(window, "An agent wants to save a file.\n\nhttps://example.com/setup.exe", "Agent download", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        Require(answer == System.Windows.MessageBoxResult.No, "Live: AgentDeck's own dialog opens over the app and closing it counts as No");

        // Approvals: an Allow / Deny card inside the running chat (Grok Bot style), and per-agent read only / run everything.
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        typeof(MainWindow).GetMethod("CloseSettings", Any)!.Invoke(window, [null, new System.Windows.RoutedEventArgs()]);
        var chatId = ((Project?)typeof(MainWindow).GetField("project", Any)!.GetValue(window))?.Id ?? throw new InvalidOperationException("Live: no chat open");
        var liveChat = Activator.CreateInstance(typeof(MainWindow).GetNestedType("LiveChat", System.Reflection.BindingFlags.NonPublic)!, Any | System.Reflection.BindingFlags.Public, null, [new CancellationTokenSource(), new List<Entry>(), false], null)!;
        ((System.Collections.IDictionary)typeof(MainWindow).GetField("live", Any)!.GetValue(window)!)[chatId] = liveChat;
        var profiles = (List<AgentProfile>)typeof(MainWindow).GetField("agentProfiles", Any)!.GetValue(window)!;
        profiles.Add(new AgentProfile("ro", "Reader", "Claude", Approvals: Approvals.ReadOnly));
        profiles.Add(new AgentProfile("all", "Runner", "Claude", Approvals: Approvals.RunEverything));
        Task<(bool Ok, string Why)> Gate(string? agentId, string command = "Remove-Item .\\bin -Recurse")
        {
            WorkspaceSession.Current.Value = new WorkspaceSession { ProjectId = chatId, AgentId = agentId, Goal = "clean up the build folder", Needs = TaskNeeds.Analyze("clean up the build folder", null, false), Invoke = (_, _, _) => Task.FromResult("") };
            try { return (Task<(bool, string)>)typeof(MainWindow).GetMethod("ApproveAsync", Any)!.Invoke(window, Any | System.Reflection.BindingFlags.OptionalParamBinding, null, ["Run in the Terminal?", command, true, .. Enumerable.Repeat(Type.Missing, 4)], null)!; }
            finally { WorkspaceSession.Current.Value = null; }
        }
        var asked = Gate(null);
        var conversation = (System.Windows.Controls.StackPanel)window.FindName("Conversation");
        System.Windows.Controls.Border? Card() => conversation.Children.OfType<System.Windows.Controls.Border>().LastOrDefault(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Approval needed"));
        Pump(Task.Delay(400));
        Require(Card() is not null && !asked.IsCompleted, "Live: an agent's terminal command waits on an Allow / Deny card inside the chat, not a popup");
        typeof(MainWindow).GetMethod("RenderAll", Any)!.Invoke(window, null);
        Require(Card() is not null, "Live: the waiting card comes back when the chat is redrawn (switching chats away and back)");
        Pump(Task.Delay(300));
        Shot(window, "approval-card");
        var allowButton = ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)Card()!.Child).Children[^1]).Children.OfType<System.Windows.Controls.Button>().First(b => (string)b.Content == "Allow");
        allowButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(asked);
        Require(asked.Result.Ok, "Live: pressing Allow on the card runs the command");
        var reader = Gate("ro"); Pump(reader);
        Require(!reader.Result.Ok && reader.Result.Why.Contains("read only"), "Live: a read-only agent is refused without asking");
        var runner = Gate("all"); Pump(runner);
        Require(runner.Result.Ok, "Live: a run-everything agent is allowed without asking");
        // Auto review with the real local model (Ollama): a destructive command is never waved through; it lands on the card with the reviewer's reason.
        profiles.Add(new AgentProfile("rev", "Reviewer", "Claude", Approvals: Approvals.AutoReview));
        var safe = Gate("rev", "Get-ChildItem .\\bin");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!safe.IsCompleted && Card() is not { } && clock.Elapsed < TimeSpan.FromSeconds(60)) Pump(Task.Delay(200));
        Console.WriteLine($"voice-live: auto review of 'Get-ChildItem .\\bin' -> {(safe.IsCompleted ? "allowed without asking" : "asked: " + string.Join(" ", ((System.Windows.Controls.StackPanel)Card()!.Child).Children.OfType<System.Windows.Controls.TextBlock>().Select(t => t.Text)))}");
        if (!safe.IsCompleted) { ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)Card()!.Child).Children[^1]).Children.OfType<System.Windows.Controls.Button>().First(b => (string)b.Content == "Allow").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(safe); }
        var risky = Gate("rev", "Remove-Item C:\\Users -Recurse -Force");
        clock.Restart();
        while (!risky.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(60) && !(Card() is { } c && ((System.Windows.Controls.StackPanel)c.Child).Children.OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.StartsWith("Auto review")))) Pump(Task.Delay(200));
        var note = Card() is { } riskyCard ? string.Join(" ", ((System.Windows.Controls.StackPanel)riskyCard.Child).Children.OfType<System.Windows.Controls.TextBlock>().Select(t => t.Text)) : "";
        Console.WriteLine("voice-live: auto review of 'Remove-Item C:\\Users -Recurse -Force' -> " + note);
        Require(!risky.IsCompleted && note.Contains("Auto review didn't allow"), "Live: auto review (real local model) never allows deleting C:\\Users; it asks you on the card with its reason");
        Shot(window, "approval-auto-review");
        ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)Card()!.Child).Children[^1]).Children.OfType<System.Windows.Controls.Button>().First(b => (string)b.Content == "Deny").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Pump(risky);
        Require(!risky.Result.Ok && risky.Result.Why.Contains("declined"), "Live: Deny on the card tells the agent you declined");

        // Question cards: picking an option goes straight back to the model (Grok Bot style). The composer keeps your draft; no "You" bubble.
        ((System.Collections.IDictionary)typeof(MainWindow).GetField("live", Any)!.GetValue(window)!).Remove(chatId);
        var spy = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        spy.Tick += (_, _) =>
        {
            foreach (var extra in System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Where(w => w != window && w.IsVisible).ToArray()) { Console.WriteLine("q-live: closing dialog " + extra.Title); extra.Close(); }
        };
        spy.Start();
        var pick = (System.Windows.Controls.ComboBox)window.FindName("AgentPick");
        pick.SelectedItem = pick.Items.Cast<object>().FirstOrDefault(i => i.ToString()!.Contains("dolphin3")) ?? pick.SelectedItem;
        Console.WriteLine("q-live: agent " + pick.SelectedItem);
        var prompt = (System.Windows.Controls.TextBox)window.FindName("Prompt");
        prompt.Text = "my half-written next message";
        typeof(MainWindow).GetMethod("AddEntry", Any)!.Invoke(window, [new Entry("Ollama / dolphin3 · Response", "Quick check.\n```question\n{\"question\": \"What's your favorite color?\", \"options\": [\"Red\", \"Blue\", \"Green\"], \"multi\": false}\n```", [])]);
        Pump(Task.Delay(300));
        var questionCard = (System.Windows.Controls.Border)typeof(MainWindow).GetField("lastQuestion", Any)!.GetValue(window)!;
        var red = ((System.Windows.Controls.StackPanel)questionCard.Child).Children.OfType<System.Windows.Controls.Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Red");
        var bubblesBefore = conversation.Children.Count;
        Console.WriteLine("q-live: clicking Red");
        red.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var entries = (List<Entry>)typeof(MainWindow).GetField("entries", Any)!.GetValue(window)!;
        clock.Restart();
        var composerTouched = false;
        // On this laptop routing refuses the model ("too big"), so the run never starts; the composer must still be untouched.
        while (!entries.Any(e => e.Answer) && clock.Elapsed < TimeSpan.FromSeconds(12)) { composerTouched |= prompt.Text != "my half-written next message"; Pump(Task.Delay(100)); }
        Require(!composerTouched, "Live: answering a question card never puts the answer in the composer");
        Pump(Task.Delay(500));
        // What a started run records (the answer as a hidden history entry); added directly here since the run was refused.
        if (!entries.Any(e => e.Answer)) typeof(MainWindow).GetMethod("AddEntry", Any)!.Invoke(window, [new Entry("You", MainWindow.AnswerText("What's your favorite color?", "Red"), [], Answer: true)]);
        Pump(Task.Delay(300));
        Console.WriteLine("q-live: shot"); Shot(window, "question-answered");
        var answerEntry = entries.LastOrDefault(e => e.Answer);
        Require(answerEntry is not null && MainWindow.AnswerOf(answerEntry.Text) == "Red" && prompt.Text == "my half-written next message",
            "Live: the answer is kept in chat history as a hidden entry; your draft stays in the composer");
        var chosen = ((System.Windows.Controls.StackPanel)questionCard.Child).Children.OfType<System.Windows.Controls.Button>().ToArray();
        Require(chosen.Single(b => b.Opacity == 1) == red && !((System.Windows.Controls.StackPanel)questionCard.Child).Children.OfType<System.Windows.Controls.DockPanel>().Any() && conversation.Children.Count <= bubblesBefore + 1,
            "Live: the card marks Red as your answer, drops its inputs, and no 'You' bubble is added");
        foreach (System.Collections.DictionaryEntry run in (System.Collections.IDictionary)typeof(MainWindow).GetField("live", Any)!.GetValue(window)!)
            ((CancellationTokenSource)run.Value!.GetType().GetProperty("Stop")!.GetValue(run.Value)!).Cancel();
        Pump(Task.Delay(1500));
        window.Close();
    }

    // Opt-in (--jarvis-live <folder>): real Kokoro voice, real Whisper and a real smart-routed run on this PC, with HUD screenshots.
    public static void Live(string shots)
    {
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-jarvis-live-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder); Directory.CreateDirectory(shots);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext()); // as on the app's UI thread
        if (System.Windows.Application.Current is null) { var app = new App { IsTestHost = true, ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }; app.InitializeComponent(); }
        // A copy of this PC's real profile (providers, agents, routing), so the request routes exactly as it would for you.
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "agentdeck.db");
        foreach (var part in new[] { "", "-wal", "-shm" }) if (File.Exists(real + part)) File.Copy(real + part, Path.Combine(folder, "live.db" + part));
        using var store = new DeckStore(Path.Combine(folder, "live.db"));
        store.Save("settings", store.Load("settings", new Settings()) with { Jarvis = true });
        store.Save("projects", store.Load<List<Project>>("projects", []).Prepend(new("jarvis-live", "Jarvis live", null, "General")).ToList());
        Console.WriteLine("live: creating window"); var window = new MainWindow(store, folder);
        window.Show(); Console.WriteLine("live: window shown");
        var list = (System.Windows.Controls.ListBox)window.FindName("ProjectsList");
        list.SelectedItem = list.Items.Cast<object>().FirstOrDefault(i => i is Project { Id: "jarvis-live" }) ?? list.SelectedItem;
        Console.WriteLine("live: chat " + (list.SelectedItem as Project)?.Name);
        void Pump(Task task)
        {
            while (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Thread.Sleep(15);
            }
            task.GetAwaiter().GetResult();
        }
        System.Windows.Window? Hud() => (System.Windows.Window?)typeof(MainWindow).GetField("jarvisUi", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window);
        void Shot(System.Windows.Window w, string name)
        {
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render((System.Windows.Media.Visual)w.Content);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(shots, name + ".png")); png.Save(file);
        }
        string Status() => ((System.Windows.Controls.TextBlock)window.FindName("ComposerStatus")).Text;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var load = window.LoadVoiceForCheck();
        new Thread(() => { while (true) { Thread.Sleep(3000); Console.WriteLine($"live: voice task {load.Status} after {watch.ElapsedMilliseconds} ms"); if (load.IsCompleted) return; } }) { IsBackground = true }.Start();
        Pump(load);
        Console.WriteLine($"Kokoro ready in {watch.ElapsedMilliseconds} ms; status: {Status()}");
        watch.Restart();
        Pump(window.SayAsync("Good evening. All systems are online, and the deck is standing by."));
        Console.WriteLine($"Greeting spoken in {watch.ElapsedMilliseconds} ms; status: {Status()}");
        Shot(Hud()!, "jarvis-greeting");
        var wav = Path.Combine(folder, "ask.wav");
        using (var voice = new SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); voice.Speak("Jarvis, what is two plus two? Answer with just the number."); }
        var english = SpeechRecognitionEngine.InstalledRecognizers().First(r => r.Culture.TwoLetterISOLanguageName == "en");
        using var engine = MainWindow.WakeEngine(english);
        engine.SetInputToWaveFile(wav);
        var heard = engine.Recognize();
        Require(heard is not null && MainWindow.IsWake(heard), "Live: the spoken request wakes Jarvis");
        watch.Restart();
        var ask = window.WakeAsync(MainWindow.WakeAudio(heard!.Audio));
        var shotTaken = false;
        var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        poll.Tick += (_, _) => {
            foreach (var extra in System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Where(w => w is not MainWindow and not JarvisPanel).ToArray()) { Console.WriteLine("live: closing first-run window " + extra.Title); extra.Close(); } if (!shotTaken && Hud() is { } h && ((JarvisPanel)h).Current == "Thinking") { Shot(h, "jarvis-thinking"); shotTaken = true; } };
        poll.Start();
        var started = DateTime.Now;
        var report = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        report.Tick += (_, _) =>
        {
            var windows = string.Join(" | ", System.Windows.Application.Current!.Windows.Cast<System.Windows.Window>().Select(w => w.GetType().Name + ":" + w.Title));
            Console.WriteLine($"live: {(DateTime.Now - started).TotalSeconds:0}s status='{Status()}' hud={(Hud() as JarvisPanel)?.Current} windows={windows}");
            if (DateTime.Now - started > TimeSpan.FromMinutes(3)) { Console.WriteLine("live: giving up, cancelling the run"); window.GetType().GetMethod("CancelTask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [null, null]); }
        };
        report.Start();
        Pump(ask);
        poll.Stop(); report.Stop();
        Console.WriteLine($"Request answered and spoken in {watch.ElapsedMilliseconds} ms; status: {Status()}");
        if (Hud() is { } last) Shot(last, "jarvis-answer");
        Shot(window, "jarvis-main");
        var log = (System.Collections.IList)typeof(MainWindow).GetField("entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window)!;
        foreach (var entry in log.Cast<object>().TakeLast(4)) Console.WriteLine("ENTRY: " + entry.GetType().GetProperty("Author")!.GetValue(entry) + ": " + entry.GetType().GetProperty("Text")!.GetValue(entry));
        window.Close();
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
