using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
        Require(Watts.Shown("Ultron") == "Watts" && Watts.Shown(Agent.Ultron) == "Watts" && Watts.Shown("Codex") == "Codex", "The engine is shown as Watts and other names stay");

        var hud = Path.GetDirectoryName(RoutingIntentChecks.SourceFile("Jarvis/hud.html"))!;
        Require(Watts.Missing(hud).Length == 0 && Watts.Missing(folder).Length == 6, "All Watts art is in the source, and missing files are noticed");
        Art(folder, hud);
        Shipped();
        Film(hud);
        Floating(folder);

        Pack(folder);
        Places();
    }

    /// <summary>
    /// --watts-live folder [--codex-once]: the real floating window on this screen for about a minute, in an empty data folder and with the microphone off. A picture of every state, what drawing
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
            var hud = (WattsCompanion)window.Invoke("ShowJarvis")!;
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
            // Cost: this process over five seconds each. The floating window starts no browser process.
            async Task<double> Cpu()
            {
                using var me = System.Diagnostics.Process.GetCurrentProcess();
                var before = me.TotalProcessorTime; var clock = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(5000);
                me.Refresh();
                return (me.TotalProcessorTime - before).TotalSeconds / clock.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
            }
            window.WattsEvent("rest"); var idle = await Cpu();
            window.WattsEvent("working"); var busy = await Cpu();
            hud.Hide(); await Task.Delay(500); var hidden = await Cpu(); hud.Reveal();
            Console.WriteLine($"MEASURED processor share of the whole PC: idle {idle:0.00}%, working {busy:0.00}%, hidden {hidden:0.00}%");
            window.WattsEvent("cancel");
            hud.Look(180, orb: true, top: true, bubbles: true); await Task.Delay(500); Shot("orb"); hud.Look(180, orb: false, top: true, bubbles: true);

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

    private static void Art(string folder, string hud)
    {
        _ = Application.Current; // sets up pack: addresses, which the running app has already
        var said = WattsArt.Check(hud);
        Require(said.StartsWith("OK: 10 animations, 50 frames, 3 orbs and the still face"), "Every frame of every animation draws with a see-through background: " + said);
        var copy = Path.Combine(folder, "art", "Watts");
        void Fresh() { Directory.CreateDirectory(copy); foreach (var f in Directory.GetFiles(Path.Combine(hud, "Watts"))) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)), true); }
        bool Refused() { try { WattsArt.Check(Path.GetDirectoryName(copy)!); return false; } catch (InvalidDataException) { return true; } }
        Fresh(); Require(!Refused(), "An untouched copy passes");
        foreach (var file in new[] { "watts.png", "watts-idle.png", "watts-listening.png", "watts-thinking.png", "clips.js" })
        {
            Fresh(); File.Delete(Path.Combine(copy, file)); var missing = Refused();
            Fresh(); using (var cut = File.OpenWrite(Path.Combine(copy, file))) cut.SetLength(cut.Length / 3);
            Require(missing && Refused(), $"A missing or cut-off {file} fails the check");
        }
        Fresh(); File.Copy(Path.Combine(copy, "watts-idle.png"), Path.Combine(copy, "watts.png"), true);
        Require(Refused() && WattsArt.Load(Path.GetDirectoryName(copy)!) is { Clips: null, Orbs.Count: 3, Problem: not null }, "A picture of the wrong size is refused; the orbs still work");
        Fresh(); File.Delete(Path.Combine(copy, "watts-idle.png"));
        Require(WattsArt.Load(Path.GetDirectoryName(copy)!) is { Clips: not null, Orbs.Count: 2, Problem: not null }, "Without an orb picture the character still works");
    }

    // The packer hides large PNGs inside the exe unless a file is marked, and nothing said so until he was gone.
    private static void Shipped()
    {
        var project = RoutingIntentChecks.SourceFile("AgentDeck.csproj");
        var loose = System.Xml.Linq.XDocument.Load(project).Descendants("Content").ToArray();
        Require(loose.Length > 10 && loose.All(c => (string?)c.Attribute("ExcludeFromSingleFile") == "true"), "Every loose file is kept out of the single exe");
        string[] Named(string kind) => [.. System.Xml.Linq.XDocument.Load(project).Descendants(kind).Select(e => (string?)e.Attribute("Include") ?? "")];
        Require(!Named("Resource").Intersect(Named("Content"), StringComparer.OrdinalIgnoreCase).Any(), "No picture is both Resource and Content");
        string Script(string name) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!, "..", "..", "scripts", name));
        Require(File.ReadAllText(project).Contains("AfterTargets=\"Publish\"") && Script("install.ps1").Split("Test-Assets.ps1").Length == 3 && Script("Build-Installer.ps1").Contains("Test-Assets.ps1") && Script("Install-Desktop.ps1").Contains("Test-Assets.ps1"),
            "A publish that lost a file fails, and every installer checks the pictures; install.ps1 before and after copying");
    }

    /// <summary>The round picture in the toolbar follows the reducer, with or without him on screen.</summary>
    private static async Task Toolbar(MainWindow window)
    {
        Require(WattsClips.Needed.All(c => Watts.Orb(c) == c switch { "listening" => "listening", "thinking" or "working" => "thinking", _ => "idle" }), "Three round pictures cover every state");
        Image orb = (Image)window.FindName("JarvisOrb"), before = (Image)window.FindName("JarvisOrbBefore");
        await (Task)window.Invoke("LoadOrbsAsync")!; // Watts is off in a test window
        var pictures = window.Field<Dictionary<string, BitmapSource>>("orbs");
        Require(pictures.Count == 3 && pictures.Values.All(p => p.PixelWidth == 96), "The three pictures are read at toolbar size");
        bool Shows(string name) => ReferenceEquals(orb.Source, pictures[name]);
        Require(Shows("idle") && window.Field<WattsCompanion?>("jarvisUi") is null, "Standby shows the star, before he was ever called up");
        foreach (var (kind, name) in new[] { ("listening", "listening"), ("thinking", "thinking"), ("rest", "idle"), ("working", "thinking"), ("cancel", "idle") })
        {
            var old = orb.Source;
            window.WattsEvent(kind);
            Require(Shows(name) && (!SystemParameters.ClientAreaAnimation || ReferenceEquals(before.Source, old) && orb.HasAnimatedProperties), $"{kind} fades to the {name} picture over the old one");
            for (var i = 0; i < 60 && before.Source is not null; i++) await Task.Delay(25);
            Require(before.Source is null && orb.Opacity == 1, $"{name} is alone and solid after the fade");
        }
        window.WattsEvent("listening"); window.WattsEvent("thinking"); window.WattsEvent("cancel");
        window.WattsEvent("sleep"); var muted = Shows("idle"); window.WattsEvent("thinking", "typed");
        Require(muted && Shows("thinking") && window.Field<WattsReducer>("watts").Clip == "sleep", "Muted, a typed task still shows as busy in the toolbar while he sleeps on screen");
        window.WattsEvent("done-unverified", "typed"); Require(Shows("idle"), "And standby again when it is done"); window.WattsEvent("wake");
        await Task.Delay(500);
        Require(Shows("idle") && before.Source is null && orb.Opacity == 1, "Quick changes end on the latest state");

        var icon = ((StackPanel)((Button)window.FindName("JarvisButton")).Content).Children[0];
        icon.Measure(new Size(60, 40)); icon.Arrange(new Rect(icon.DesiredSize)); icon.UpdateLayout();
        var drawn = new RenderTargetBitmap(40, 40, 96, 96, PixelFormats.Pbgra32); drawn.Render(icon);
        var pixels = new byte[40 * 40 * 4]; drawn.CopyPixels(pixels, 160, 0);
        var solid = Enumerable.Range(0, 1600).Count(i => pixels[i * 4 + 3] > 200);
        Require(((Grid)icon).Width is >= 28 and <= 32 && solid is > 450 and < 900 && pixels[3] == 0, $"It is a circle on a clear background, {solid} solid pixels");
    }

    private static void Film(string hud)
    {
        var clips = WattsClips.Read(hud);
        var film = new WattsFilm(clips);
        int Cycle() { var ms = 0; var first = film.Frame(); do { ms += film.Wait!.Value; film.Next(); } while (film.Frame() != first); return ms; }
        foreach (var (name, clip) in clips.Clips.Where(c => c.Value.Loop))
        {
            film.Play(name);
            Require(film.Frame() == clip.Start && Cycle() == clip.Ms.Sum() && film.Frame(still: true) == clip.Start + clip.Count / 2, $"{name} runs its {clip.Count} frames and starts over; with motion off it holds one");
        }
        film.Play("working", "success");
        Require(film.Showing == "success", "A one-shot plays over the current animation");
        film.Play("thinking");
        for (var i = 0; i < clips.Clips["success"].Count; i++) { Require(film.Showing == "success", "It is not cut short by the next state"); film.Next(); }
        Require(film.Showing == "thinking" && film.Frame() == clips.Clips["thinking"].Start, "Then the latest state goes on");
        film.Play("idle", "idea"); film.Play("approval");
        Require(film.Showing == "approval", "An approval is never covered by a one-shot");
        film.Play("error"); film.Next(); film.Next(); film.Next();
        Require(film.Wait is null && film.Frame() == clips.Clips["error"].Start + 2, "An error holds its last frame and needs no more drawing");
        film.Play("nonsense");
        Require(film.Showing == "error", "An unknown state changes nothing");
    }

    private static void Floating(string folder)
    {
        Require(WattsCompanion.Short(" two\n words ") == "two words" && WattsCompanion.Short(string.Concat(Enumerable.Repeat("word ", 100))) is { Length: <= 220 } cut && cut.EndsWith("word\u2026"), "A bubble shows a short line");
        TestWindow.Run(Path.Combine(folder, "floating"), async (window, store) =>
        {
            store.Save("watts-places", new WattsPlaces()); store.Save("watts-met", true);
            await Toolbar(window);
            window.Invoke("JarvisClick", window, new System.Windows.RoutedEventArgs());
            var him = window.Field<WattsCompanion>("jarvisUi");
            Require(him is { AllowsTransparency: true, WindowStyle: System.Windows.WindowStyle.None, ShowInTaskbar: false, ShowActivated: false, Topmost: true, Width: 180, Height: 180, Dashboard: null }
                && him.Background is System.Windows.Media.SolidColorBrush { Color.A: 0 } && him.Content is System.Windows.Controls.Image, "The button brings up a see-through window with only his picture in it, 180 high");
            Require(!window.Field<bool>("jarvisListening") && him.Summoned, "The button does not open the microphone");
            if (him.Covered) { Console.WriteLine("SKIP: a full screen app is open, so he stays away; mouse checks not run"); return; }
            var picture = (System.Windows.Controls.Image)him.Content;
            for (var i = 0; i < 100 && picture.Source is null; i++) await Task.Delay(50);
            Require(picture.Source is System.Windows.Media.Imaging.CroppedBitmap { PixelWidth: 384 }, "He is drawn from the animation sheet");
            var frame = picture.Source;
            for (var i = 0; i < 40 && picture.Source == frame; i++) await Task.Delay(50);
            Require(picture.Source != frame, "He moves");

            int talks = 0, stops = 0, expands = 0;
            (him.Talk, him.Interrupt, him.Expand) = (() => talks++, () => stops++, () => expands++);
            void Mouse(System.Windows.RoutedEvent kind, int count = 1)
            {
                var e = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = kind };
                typeof(System.Windows.Input.MouseButtonEventArgs).GetField("_count", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(e, count);
                him.RaiseEvent(e);
            }
            void Click(int count = 1) { Mouse(System.Windows.UIElement.MouseLeftButtonDownEvent, count); Mouse(System.Windows.UIElement.MouseLeftButtonUpEvent, count); }
            Click(); await Task.Delay(600);
            Require((talks, stops, expands) == (1, 0, 0), "One click talks");
            Click(); Click(2); await Task.Delay(600);
            Require((talks, stops, expands) == (1, 0, 1), "A double-click opens the dashboard and does not talk");
            window.WattsEvent("speaking-start", detail: "t"); Click();
            Require((talks, stops) == (1, 1), "A click while he speaks stops him at once");
            window.WattsEvent("sleep"); Click();
            Require((talks, stops) == (1, 2) && window.Field<WattsReducer>("watts").Clip == "sleep", "Also when he is muted and shows as asleep");
            window.WattsEvent("wake"); window.WattsEvent("speaking-stop", detail: "t");

            void Wheel(int notches) => him.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, 120 * notches) { RoutedEvent = System.Windows.UIElement.MouseWheelEvent });
            Wheel(5); await Task.Delay(900);
            Require(him.Width == 240 && store.Load("settings", new Settings()).WattsSize == 240 && store.Load("watts-places", new WattsPlaces()) is { Last: not null, At.Count: 1 }, "The wheel resizes him, and size and place are saved");
            Wheel(100); Wheel(-3); Wheel(-100);
            Require(him.Width == WattsCompanion.Smallest, "Size stays within its limits");

            // The dashboard, with a browser that never starts.
            var closed = 0;
            var panel = new JarvisPanel(new TaskCompletionSource<Microsoft.Web.WebView2.Core.CoreWebView2Environment>().Task, () => { }, () => { }, _ => { }, () => { }, () => { closed++; him.Open(null); }, him.TranscriptText, _ => { });
            him.Open(panel);
            Require(!him.IsVisible && him.Dashboard == panel, "He steps aside while the dashboard is open, so he is drawn once");
            him.State("Working", "x");
            Require(!him.IsVisible, "New states do not bring him back over it");
            panel.Close();
            Require(closed == 1 && him.IsVisible && him.Dashboard is null, "He comes back when it closes");

            him.Close(); await Task.Delay(100);
            Require(window.Field<WattsCompanion?>("jarvisUi") is null, "Hidden, he is gone for good until called");
            window.Invoke("JarvisClick", window, new System.Windows.RoutedEventArgs());
            Require(window.Field<WattsCompanion>("jarvisUi").Width == WattsCompanion.Smallest, "Called again, he has his saved size");
            window.Field<WattsCompanion>("jarvisUi").Close();
        }, new Settings(SetupComplete: true, UpdateNotify: false, Jarvis: false), limit: TimeSpan.FromMinutes(1));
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
        Require(MainWindow.JarvisStopWords().IsMatch("stop, Watts") && MainWindow.JarvisSleepWords().IsMatch("mute Watts") && MainWindow.JarvisSleepWords().IsMatch("Watts, go to sleep"),
            "Stop and sleep work by his name");

        var english = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en");
        if (english is null) { Console.WriteLine("SKIP: no English Windows speech recognizer, Watts wake phrases not exercised"); return; }
        bool Wakes(string words, params string[] names)
        {
            var wav = Path.Combine(folder, "watts-" + Guid.NewGuid().ToString("N") + ".wav");
            using (var voice = new SpeechSynthesizer()) { voice.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); voice.Speak(words); }
            using var engine = MainWindow.WakeEngine(english, names);
            engine.SetInputToWaveFile(wav);
            return engine.Recognize() is { } r && MainWindow.IsWake(r);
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
