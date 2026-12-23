using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Text.Json;
using AgentDeck;

// Watts: the animation state, the wake phrases, old settings, missing art, recorded voice lines and where the window goes.
internal static class WattsChecks
{
    public static void Run(string folder)
    {
        Reducer();
        Wake(folder);
        var old = JsonSerializer.Deserialize<Settings>("{\"Jarvis\":true,\"JarvisVoice\":\"bm_lewis\"}")!;
        Require(old is { Jarvis: true, JarvisVoice: "bm_lewis", WattsCompact: false, WattsBareWake: false, WattsStay: false, VoicePackDir: null },
            "Settings saved before Watts load unchanged, with bare \"Watts\" off");
        Require(Watts.Shown("Jarvis") == "Watts" && Watts.Shown("Ultron") == "Ultron", "Jarvis is shown as Watts; Ultron stays Ultron");

        var hud = Path.GetDirectoryName(RoutingIntentChecks.SourceFile("Jarvis/hud.html"))!;
        Require(Watts.Missing(hud).Length == 0 && Watts.Missing(folder).Length == 6, "All Watts art ships with the HUD, and missing files are noticed");

        Pack(folder);
        Places();
    }

    /// <summary>
    /// --watts-live folder [--codex-once]: the real HUD on this screen for about a minute, in an empty data folder and with the microphone off. A picture of every state, what drawing
    /// him costs, then a decision asked for by voice command, answered in Ultron's voice with its source, and picked up from the saved checkpoint by Codex (one call, only with the flag).
    /// </summary>
    public static void Live(string shots, bool codex)
    {
        Directory.CreateDirectory(shots);
        var folder = Directory.CreateTempSubdirectory("agentdeck-watts-live-").FullName;
        TestWindow.Run(folder, async (window, store) =>
        {
            var chat = new Project("orchard", "Orchard", null, "General");
            window.SetProjectsForTests(chat);
            var hud = (JarvisPanel)window.Invoke("ShowJarvis", "Jarvis")!;
            hud.Stay = true;
            await Task.Delay(4000);
            void Shot(string name)
            {
                var at = hud.PointToScreen(new(0, 0));
                var scale = System.Windows.Media.VisualTreeHelper.GetDpi(hud).DpiScaleX;
                using var picture = new System.Drawing.Bitmap((int)(hud.ActualWidth * scale), (int)(hud.ActualHeight * scale));
                using (var g = System.Drawing.Graphics.FromImage(picture)) g.CopyFromScreen((int)at.X, (int)at.Y, 0, 0, picture.Size);
                picture.Save(Path.Combine(shots, name + ".png"));
            }
            foreach (var (kind, name) in new[] { ("rest", "idle"), ("listening", "listening"), ("thinking", "thinking"), ("working", "working"), ("approval-open", "approval"), ("approval-close", "after approval"), ("error", "error"), ("ack", "after error"), ("idea", "idea"), ("done-verified", "success"), ("sleep", "sleep"), ("wake", "awake") })
            {
                window.WattsEvent(kind, null, "live");
                await Task.Delay(kind is "idea" or "done-verified" ? 500 : 1100);
                Shot(name);
                Console.WriteLine($"PASS {kind}: Watts shows {window.Field<WattsReducer>("watts").Clip}");
            }
            // Cost: this process and its browser processes, over five seconds each.
            async Task<double> Cpu()
            {
                TimeSpan Used() => System.Diagnostics.Process.GetProcesses().Where(p => p.Id == Environment.ProcessId || Children().Contains(p.Id)).Aggregate(TimeSpan.Zero, (sum, p) => { try { return sum + p.TotalProcessorTime; } catch (Exception) { return sum; } });
                var before = Used(); var clock = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(5000);
                return (Used() - before).TotalSeconds / clock.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
            }
            HashSet<int> Children()
            {
                var web = (Microsoft.Web.WebView2.Wpf.WebView2)typeof(JarvisPanel).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).First(f => f.FieldType == typeof(Microsoft.Web.WebView2.Wpf.WebView2)).GetValue(hud)!;
                return web.CoreWebView2.Environment.GetProcessInfos().Select(i => i.ProcessId).ToHashSet();
            }
            window.WattsEvent("rest"); var idle = await Cpu();
            window.WattsEvent("working"); var busy = await Cpu();
            var memory = System.Diagnostics.Process.GetProcesses().Where(p => Children().Contains(p.Id)).Sum(p => p.WorkingSet64) / 1048576;
            hud.Hide(); await Task.Delay(1500); var hidden = await Cpu(); hud.Reveal();
            Console.WriteLine($"MEASURED processor share of the whole PC: idle {idle:0.00}%, working {busy:0.00}%, hidden {hidden:0.00}%; browser processes {memory} MB");
            window.WattsEvent("cancel");
            hud.Compact(true); await Task.Delay(1500); Shot("compact"); hud.Compact(false); await Task.Delay(1000);

            // The demo.
            await window.LoadVoiceForCheck();
            Require(window.TryProjectRecall("record a decision about storage: use SQLite because it is one file and needs no server", out _), "LIVE: a decision is recorded");
            var log = window.Field<List<Entry>>("entries");
            log.Add(new Entry("You", "Add a settings table to the storage", [], DateTimeOffset.Now, Id: "ask"));
            log.Add(new Entry("Ollama", "I added the settings table. Still to do: the import screen.", [], DateTimeOffset.Now, Id: "answer"));
            var speak = (Task)window.Invoke("RunJarvisCommandAsync", "why did we choose SQLite?", hud, CancellationToken.None, false)!;
            await Task.Delay(1800); Shot("speaking the reason");
            await speak;
            var panel = (System.Windows.Controls.StackPanel)window.FindName("Conversation");
            Require(panel.Children.OfType<System.Windows.Controls.Button>().Any(b => b.Content?.ToString() == "Go to source"), "LIVE: the spoken answer is in the chat with a button to its source, in the voice " + window.UltronSettings.Voice);
            var saved = await (Task<ProjectCheckpoint?>)window.Invoke("SaveCheckpointAsync", chat, log, new WorkItem[0], new VerifiedDownload[0], "Ollama", "Stopped", null, "Add settings storage and an import screen")!;
            var notes = await (Task<string>)window.Invoke("ResumeNotesAsync", chat, "continue", true)!;
            Require(saved is not null && notes.Contains("Add settings storage"), "LIVE: the unfinished work is in the checkpoint for the next provider");
            if (codex)
            {
                var ask = (string)notes + "\n" + ProjectMemory.Handoff(store, "orchard", cloud: true) + "\n\nThe user says: continue. Use no tools. In two short sentences: which storage was decided and why, and what is left to do?";
                var reply = await Coordinator.ExecuteAsync(Agent.Codex, null, "Watts live", ask, [], null, folder, _ => { }, _ => { }, CancellationToken.None);
                Require(reply.Text.Contains("SQLite", StringComparison.OrdinalIgnoreCase) && reply.Text.Contains("import", StringComparison.OrdinalIgnoreCase), "LIVE: Codex picked the work up from another provider: " + reply.Text.ReplaceLineEndings(" "));
            }
            hud.Stay = false; hud.Close();
        }, show: true, limit: TimeSpan.FromMinutes(3));
        try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the browser may still hold its profile
    }

    private static void Reducer()
    {
        var w = new WattsReducer();
        string Then(string kind, string? task = null, string? detail = null) { w.Apply(kind, task, detail); return w.Clip; }
        Require(w.Clip == "idle" && Then("listening") == "listening" && Then("thinking") == "thinking" && Then("working") == "working" && Then("done-unverified") == "idle",
            "Listening, thinking and working show in turn, and an unverified finish goes to idle");
        Require(w.Apply("done-verified", "a") == "success" && w.Apply("done-verified", "a") is null && w.Apply("done-unverified", "b") is null && w.Apply("idea") == "idea" && w.Clip == "idle",
            "Success plays once, only for a verified finish; idea is a one-shot");

        Then("working", "t1"); Then("approval-open", "t1", "x"); Then("approval-open", "t1", "y");
        Require(new[] { "rest", "speaking-start", "speaking-stop", "thinking", "listening", "ack", "done-unverified" }.All(k => Then(k) == "approval"), "An approval stays up through idle, speech and other messages");
        Require(Then("approval-close", detail: "x") == "approval" && Then("approval-close", detail: "x") == "approval" && Then("approval-close", detail: "y") != "approval", "Each approval clears only when it resolves");

        Then("working", "t2"); Then("error", "t2");
        Require(new[] { "rest", "thinking", "working", "speaking-start", "speaking-stop", "done-unverified" }.All(k => Then(k) == "error"), "An error stays through idle and speech");
        Require(Then("working", "t3") == "working" && Then("error", "t3") == "error" && Then("ack") != "error" && Then("error") == "error" && Then("listening") == "listening", "A new task or an acknowledge clears an error");
        Require(w.Apply("done-verified", "t3") == "success", "The current task can still succeed");

        Then("working", "t4"); Then("working", "t5");
        Require(Then("error", "t4") == "working" && w.Apply("done-verified", "t4") is null && Then("thinking", "t4") == "working" && Then("approval-open", "t4", "z") == "approval" && Then("approval-close", detail: "z") == "working",
            "A replaced task changes nothing, except that its approval still shows");
        Then("done-verified", "t5");
        Require(Then("working", "t5") == "idle" && Then("approval-open", "t5", "late") == "idle", "A finished task says nothing more");

        Require(Then("speaking-stop") == "idle" && Then("speaking-start") == "speaking" && Then("speaking-start") == "speaking" && Then("speaking-stop") == "speaking" && Then("speaking-stop") == "idle",
            "Overlapping speech is counted and never goes negative");
        Require(Then("speaking-start", detail: "1") == "speaking" && Then("speaking-start", detail: "1") == "speaking" && Then("speaking-stop", detail: "1") == "idle", "A repeated speech start counts once");

        Then("working", "t6");
        Require(Then("sleep") == "sleep" && Then("approval-open", "t6", "s") == "sleep" && w.Apply("idea") is null && Then("wake") == "approval" && Then("approval-close", detail: "s") == "working",
            "Asleep shows sleep and keeps what was pending");
        Require(Then("nonsense") == "working" && w.Apply(null) is null && w.Apply("") is null, "Unknown kinds are ignored");
        w.Apply("thinking", sequence: 10);
        w.Apply("working", sequence: 9);
        Require(w.Clip == "thinking" && Then("cancel") == "idle", "An event older than the last one is dropped, and cancel returns to idle");
    }

    private static void Wake(string folder)
    {
        Require(MainWindow.SpokenCommand("Hey Watts, open my notes.") == "open my notes" && MainWindow.SpokenCommand("OK Watts stop") == "stop" && MainWindow.SpokenCommand("Watts, open my notes") == "open my notes" && MainWindow.SpokenCommand("Watts.") == "",
            "Watts's name is dropped from the command");
        Require(MainWindow.SpokenCommand("watts in a horsepower") == "watts in a horsepower" && MainWindow.SpokenCommand("60 watts") == "60 watts" && MainWindow.SpokenCommand("Hey, what's next?") == "Hey, what's next"
            && MainWindow.SpokenCommand("Watts open my notes", bareWatts: true) == "open my notes", "The word watts in a request stays, unless bare Watts is the wake name");
        Require(MainWindow.JarvisStopWords().IsMatch("stop, Watts") && MainWindow.JarvisSleepWords().IsMatch("mute Watts") && MainWindow.JarvisSleepWords().IsMatch("Watts, go to sleep") && MainWindow.Called("hey watts") == "Jarvis",
            "Stop and sleep work by the new name, which is still Jarvis inside");

        var english = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en");
        if (english is null) { Console.WriteLine("SKIP: no English Windows speech recognizer, Watts wake phrases not exercised"); return; }
        bool Wakes(string words, params string[] names)
        {
            var wav = Path.Combine(folder, "watts-" + Guid.NewGuid().ToString("N") + ".wav");
            using (var voice = new SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); voice.Speak(words); }
            using var engine = MainWindow.WakeEngine(english, names);
            engine.SetInputToWaveFile(wav);
            return engine.Recognize() is { } r && MainWindow.IsWake(r) && MainWindow.Called(r.Text) == "Jarvis";
        }
        foreach (var said in new[] { "Hey Watts", "OK Watts", "Hey Jarvis", "Jarvis" }) Require(Wakes(said, "jarvis"), $"\"{said}\" wakes him");
        foreach (var said in new[] { "60 watts", "what's next", "what time is it", "the lamp uses sixty watts" })
            Require(!Wakes(said, "jarvis"), $"\"{said}\" does not wake him");
        Require(!Wakes("Watts", "jarvis") && Wakes("Watts", "jarvis", "watts"), "Bare \"Watts\" wakes him only when that is switched on");
        // To Windows, "hey watts" and "hey what's" are the same sound, so these are turned away after Whisper reads them (WakeAsync).
        Require(MainWindow.OverheardWhats("Hey, what's next?") && MainWindow.OverheardWhats("OK what time is it") && !MainWindow.OverheardWhats("Hey Watts, what's next") && !MainWindow.OverheardWhats("Hey Jarvis, what's next")
            && !MainWindow.OverheardWhats("what's next") && MainWindow.OverheardWhats("What's next?", bareWatts: true) && !MainWindow.OverheardWhats("Watts, what's next", bareWatts: true),
            "A question that only sounded like his name is dropped once transcribed");
    }

    private static void Pack(string folder)
    {
        var pack = Path.Combine(folder, "pack");
        var outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(Path.Combine(pack, "more")); Directory.CreateDirectory(outside);
        var tone = new byte[4800];
        for (var i = 0; i < tone.Length / 2; i++) BitConverter.TryWriteBytes(tone.AsSpan(i * 2), (short)(8000 * Math.Sin(i * 2 * Math.PI * 440 / 24000)));
        void Wav(string path) { using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(24000, 16, 1)); writer.Write(tone, 0, tone.Length); }
        Wav(Path.Combine(pack, "wake.wav")); Wav(Path.Combine(pack, "more", "wake2.wav")); Wav(Path.Combine(outside, "o.wav"));
        File.WriteAllText(Path.Combine(pack, "broken.wav"), "not audio");
        File.WriteAllText(Path.Combine(pack, "tone.mp3"), "x");
        using (var big = File.Create(Path.Combine(pack, "big.wav"))) big.SetLength(6 * 1024 * 1024);
        // A junction needs no admin right, unlike a symbolic link.
        var mklink = new System.Diagnostics.ProcessStartInfo("cmd.exe") { CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var part in new[] { "/c", "mklink", "/J", Path.Combine(pack, "link"), outside }) mklink.ArgumentList.Add(part);
        using (var run = System.Diagnostics.Process.Start(mklink)!) run.WaitForExit();

        string Cue(string id, string path) => JsonSerializer.Serialize(new { id, path, transcript = id + " line" });
        void Manifest(params string[] cues) => File.WriteAllText(Path.Combine(pack, "manifest.json"), $"{{\"version\":1,\"locale\":\"en-US\",\"cues\":[{string.Join(",", cues)}]}}");
        Manifest("{\"id\":\"wake\",\"path\":\"wake.wav\",\"transcript\":\"Yeah, I'm here.\",\"variants\":[{\"path\":\"more/wake2.wav\"}]}",
            Cue("done", "../outside/o.wav"), Cue("sleep", Path.Combine(outside, "o.wav")), Cue("approval", "link/o.wav"), Cue("blocked", "big.wav"), Cue("resume", "tone.mp3"),
            Cue("clarify", "broken.wav"), "{\"id\":\"working\",\"path\":5}", Cue("shutdown", "wake.wav"));
        Require(VoicePack.Pick(pack, "wake", _ => 0) is { Wav: { } first, Transcript: "Yeah, I'm here." } && MainWindow.Recorded(new(first, null)) is { Length: 4800 }
            && VoicePack.Pick(pack, "wake", _ => 1) is { Wav: { } second, Transcript: "Yeah, I'm here." } && second.EndsWith("wake2.wav"), "A recorded line and its variant load as speech audio");
        Require(VoicePack.Pick(pack, "done") is { Wav: null, Transcript: "done line" } && VoicePack.Pick(pack, "sleep") is { Wav: null } && VoicePack.Pick(pack, "approval") is { Wav: null },
            "A path that leaves the folder, by dots, a full path or a junction, is refused");
        Require(VoicePack.Pick(pack, "blocked") is { Wav: null } && VoicePack.Pick(pack, "resume") is { Wav: null } && VoicePack.Pick(pack, "working") is { Wav: null }
            && VoicePack.Pick(pack, "clarify") is { Wav: { } bad } && MainWindow.Recorded(new(bad, null)) is null, "Too big, not a wav, or unreadable: that line is spoken instead");
        Require(VoicePack.Pick(pack, "shutdown") is null && VoicePack.Pick(pack, "wake", _ => 0)?.Wav is not null && VoicePack.Pick(null, "wake") is null && VoicePack.Pick(outside, "wake") is null,
            "Unknown cues are ignored, bad lines do not disable the rest, and no pack means no recording");
        File.WriteAllText(Path.Combine(pack, "manifest.json"), "{ not json");
        Require(VoicePack.Pick(pack, "wake") is null, "A broken manifest is ignored");
        Directory.Delete(Path.Combine(pack, "link")); // removes the junction only
    }

    private static void Places()
    {
        var main = new WattsMonitor("A", 0, 0, 1920, 1040);
        var side = new WattsMonitor("B", -1280, 0, 1280, 984);
        var saved = new WattsPlaces("B", new() { ["B"] = [100, 50], ["A"] = [5000, -40] });
        Require(Watts.Place(saved, [main, side], 380, 470) == ("B", -1180, 50), "The window returns to its place on the monitor it was on");
        Require(Watts.Place(saved, [main], 380, 470) == ("A", 1540, 0), "With that monitor gone it lands on the main one, fully on screen");
        Require(Watts.Place(null, [main], 380, 470) == ("A", 1524, 554) && Watts.Place(new("A", new() { ["A"] = [1] }), [main], 380, 470) == ("A", 1524, 554), "With nothing saved it starts bottom right");
        Require(Watts.Snap(10, 560, 380, 470, main) == (0, 570) && Watts.Snap(700, 300, 380, 470, main) == (700, 300) && Watts.Snap(1900, -90, 380, 470, main) == (1540, 0),
            "Dropped near an edge it sticks, dropped outside it comes back");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
