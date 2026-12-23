using System.Globalization;
using System.IO;
using System.Speech.Recognition;
using System.Text.RegularExpressions;
using System.Windows;
using KokoroSharp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AgentDeck;

// Jarvis: say "Jarvis" or "Hey Jarvis" (or click the Jarvis button), speak a request, and it runs through smart routing like a typed
// prompt; the answer is read back in a local British voice (Kokoro). Off until turned on in Settings, Jarvis.
// Wake word: Windows' own offline recognizer. Command: local Whisper. Voice: Kokoro on this PC. Only a spoken command leaves the PC, as a prompt.
public partial class MainWindow
{
    internal static readonly string[] JarvisVoices = ["bm_george", "bm_lewis", "bm_daniel", "bm_fable"];
    internal static string JarvisVoiceName(string id) => id.Length > 3 ? char.ToUpper(id[3]) + id[4..] : id;
    internal static string KokoroModel => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "kokoro-fp16.onnx");
    private const string KokoroUrl = "https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro-fp16.onnx";

    // ponytail: confidence and loudness are fixed knobs; raise NameConfidence if Jarvis wakes on TV talk, lower SpeechFloor for a quiet mic.
    private const float WakeConfidence = 0.72f; // the whole phrase, request words included
    private const float NameConfidence = 0.85f; // the name itself: at 0.72 TV talk ("James...") woke him
    private const double SpeechFloor = 0.015;

    private SpeechRecognitionEngine? wake;
    private JarvisPanel? jarvisUi;
    private CancellationTokenSource? screenControlStop;
    private Action? stopListening;
    private bool jarvisListening, jarvisWorking, jarvisAsleep; // asleep: the wake-word mic is closed until you turn it back on
    private WaveOutEvent? jarvisOut;
    private CancellationTokenSource? jarvisSpeech;
    private static Task<KokoroWavSynthesizer?>? kokoro;
    private string speaker = "Jarvis"; // who was called last: Jarvis or Ultron. They share the mic, the HUD and this code.
    private string[] wakeNames = [];

    internal void ApplyJarvis()
    {
        var options = UltronSettings; var ultron = options is { On: true, Talk: true };
        if (options is { On: true, ReadReplies: true }) _ = LoadVoiceAsync(null);
        string[] names = [.. settings.Jarvis ? settings.WattsBareWake ? new[] { "jarvis", "watts" } : ["jarvis"] : [], .. ultron ? new[] { "ultron" } : []];
        JarvisButton.Visibility = settings.Jarvis ? Visibility.Visible : Visibility.Collapsed;
        UltronButton.Visibility = ultron ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(JarvisButton, Watts.Name);
        if (!jarvisAsleep) JarvisButton.ToolTip = ButtonTip(false);
        ApplyVoiceServer();
        ApplyGodsEyeServer();
        ApplyWorldMonitorServer();
        if (!names.SequenceEqual(wakeNames)) { wake?.RecognizeAsyncCancel(); wake?.Dispose(); wake = null; }
        wakeNames = names;
        if (names.Length == 0) { StopVoice(); jarvisUi?.Close(); return; }
        _ = LoadVoiceAsync(null);
        ListenForName();
    }

    // The recognizer ends by itself when its microphone goes away; without this he looks like he is listening and is not.
    private async void WakeLost(SpeechRecognitionEngine lost)
    {
        if (wake != lost) return; // cancelled on purpose
        lost.Dispose();
        wake = null;
        ComposerStatus.Text = "Lost the microphone, so he can't hear his name. Trying again\u2026";
        while (wake is null && !jarvisAsleep && wakeNames.Length > 0)
        {
            await Task.Delay(10000);
            ListenForName(quiet: true);
        }
        if (wake is not null) ComposerStatus.Text = "Listening for his name again.";
    }

    private void ListenForName(bool quiet = false)
    {
        var names = wakeNames;
        if (wake is not null || jarvisAsleep || names.Length == 0) return;
        try
        {
            var english = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en")
                ?? throw new InvalidOperationException("no English speech recognizer is installed in Windows");
            var engine = WakeEngine(english, names);
            engine.SetInputToDefaultAudioDevice();
            engine.SpeechRecognized += (_, e) =>
            {
                if (!IsWake(e.Result)) return;
                var said = WakeAudio(e.Result.Audio, screenControlStop is null ? 1.4 : 0); // "Ultron, stop" is short
                var who = Called(e.Result.Text);
                Dispatcher.BeginInvoke(() => { if (wake == engine && !jarvisAsleep) Wake(said, who); });
            };
            engine.RecognizeCompleted += (_, _) => Dispatcher.BeginInvoke(() => WakeLost(engine));
            engine.RecognizeAsync(RecognizeMode.Multiple);
            wake = engine;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or PlatformNotSupportedException or InvalidCastException)
        {
            if (!quiet) ComposerStatus.Text = "Can't listen for a name: " + ex.Message + ". The button still works.";
        }
    }

    internal static string Called(string heard) => heard.Contains("ultron", StringComparison.OrdinalIgnoreCase) ? "Ultron" : "Jarvis";

    internal static SpeechRecognitionEngine WakeEngine(RecognizerInfo english, params string[] called)
    {
        var engine = new SpeechRecognitionEngine(english);
        // "Hey Watts" comes with Jarvis; "watts" on its own is only listened for when it is in the list (off by default).
        string[] who = called.Length == 0 ? ["jarvis"] : called;
        var phrases = who.SelectMany(n => n == "watts" ? [n] : new[] { n, "hey " + n, "okay " + n });
        if (who.Contains("jarvis")) phrases = phrases.Concat(["hey watts", "okay watts"]);
        var names = new Choices(phrases.ToArray());
        var withCommand = new GrammarBuilder(names); withCommand.AppendWildcard();
        engine.LoadGrammar(new Grammar(new Choices(new GrammarBuilder(names), withCommand)) { Name = "wake" });
        var anything = new GrammarBuilder(); anything.AppendWildcard();
        engine.LoadGrammar(new Grammar(anything) { Name = "other" }); // other speech lands here instead of being forced onto a name
        return engine;
    }

    internal static bool IsWake(RecognitionResult result) => result.Grammar.Name == "wake" && result.Confidence >= WakeConfidence
        && result.Words.Any(w => w.Confidence >= NameConfidence && w.Text.ToLowerInvariant() is "jarvis" or "ultron" or "watts");

    /// <summary>A request has at least two real words: a name and a mumble ("James...", "um, okay") from background talk is not run.</summary>
    internal static bool IsRequest(string command) => Regex.Matches(command, @"[\p{L}\p{N}']+").Count(m => !Filler().IsMatch(m.Value)) >= 2;

    // The words after "Jarvis" in the same breath, as 16 kHz mono PCM for Whisper. Null when only the name was said.
    internal static byte[]? WakeAudio(RecognizedAudio? audio, double minSeconds = 1.4)
    {
        if (audio is null || audio.Duration < TimeSpan.FromSeconds(minSeconds)) return null;
        try
        {
            using var wav = new MemoryStream();
            audio.WriteToWaveStream(wav);
            wav.Position = 0;
            using var reader = new WaveFileReader(wav);
            var mono = new WdlResamplingSampleProvider(reader.ToSampleProvider().ToMono(), 16000);
            using var pcm = new MemoryStream();
            var buffer = new float[16000];
            int read;
            while ((read = mono.Read(buffer, 0, buffer.Length)) > 0)
                for (var i = 0; i < read; i++) pcm.Write(BitConverter.GetBytes((short)Math.Clamp(buffer[i] * 32767, short.MinValue, short.MaxValue)));
            if (pcm.Length < 40000) pcm.SetLength(40000); // Whisper hears nothing in under a second, so pad with silence
            return pcm.ToArray();
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or IOException) { return null; }
    }

    // Stop or resume listening for "Jarvis": closes the Windows recognizer's mic entirely, not just ignoring it. Muting also cuts him off mid-sentence,
    // and it is saved, so a restart or an update does not turn the mic back on.
    private int muteGeneration;
    internal void JarvisSleep(bool asleep)
    {
        var woke = jarvisAsleep && !asleep;
        jarvisAsleep = asleep;
        store.Save("jarvis-asleep", asleep);
        if (asleep) { muteGeneration++; screenControlStop?.Cancel(); StopVoiceControl(); wake?.RecognizeAsyncCancel(); wake?.Dispose(); wake = null; StopVoice(); stopListening?.Invoke(); }
        else ApplyJarvis();
        JarvisButton.Opacity = UltronButton.Opacity = asleep ? 0.45 : 1;
        JarvisButton.ToolTip = ButtonTip(asleep);
        var shown = Watts.Shown(speaker);
        ComposerStatus.Text = asleep ? $"{shown} stopped listening for his name. Right-click his button to turn it back on." : $"{shown} is listening for his name.";
        jarvisUi?.Asleep(asleep);
        WattsEvent(asleep ? "sleep" : "wake");
        if (woke) PlayCue("resume");
    }

    private static string ButtonTip(bool asleep) => asleep
        ? "Watts is muted. Right-click to unmute or open settings."
        : "Watts: click, or say \u201CHey Watts\u201D or \u201CJarvis\u201D. Right-click to stop listening or open his settings. Shift+click for full screen.";

    // Right-click: turn listening off or on, or open the settings page behind the button.
    private void JarvisRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        var page = sender == UltronButton ? "Ultron" : "Jarvis";
        var listen = new System.Windows.Controls.MenuItem { Header = jarvisAsleep ? "Listen for his name again" : "Stop listening" };
        listen.Click += (_, _) => JarvisSleep(!jarvisAsleep);
        var open = new System.Windows.Controls.MenuItem { Header = Watts.Shown(page) + " settings\u2026" };
        open.Click += (_, _) => EditSettings(page);
        _ = new System.Windows.Controls.ContextMenu { PlacementTarget = (UIElement)sender, Items = { listen, open }, IsOpen = true };
    }

    private void JarvisClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) { if (!ShowJarvis().FullScreen) jarvisUi!.ToggleFullScreen(); return; } // Shift+click: full screen
        Wake(null);
    }

    private void UltronClick(object sender, RoutedEventArgs e) => Wake(null, "Ultron");

    private async void StartScreenControl(object sender, RoutedEventArgs e) => await StartScreenControlAsync(who: ScreenSpeaker);

    // The button speaks to whoever was called last; without the switch it is always Ultron.
    private string ScreenSpeaker => settings.Jarvis && speaker == "Jarvis" && UltronSettings.ForJarvis ? "Jarvis" : "Ultron";

    private void StopScreenControl(object sender, RoutedEventArgs e)
    {
        if (settings.DesktopEngine) StopDesktop();
        screenControlStop?.Cancel();
        StopVoice();
    }

    internal static bool IsScreenControlTrigger(string who, string command, bool jarvis = false) =>
        (who == "Ultron" || jarvis && who == "Jarvis") && string.Equals(command, "navigate the display", StringComparison.OrdinalIgnoreCase);

    internal async Task StartScreenControlAsync(Func<CancellationToken, Task<string>>? readRequest = null, string who = "Ultron")
    {
        if (jarvisAsleep) { ComposerStatus.Text = $"{Watts.Shown(who)} is muted. Right-click his button to unmute."; return; }
        if (screenControlStop is not null || jarvisListening || jarvisWorking) return;
        var options = UltronSettings;
        if (settings.ComputerUse == "never" || !options.Desktop)
        {
            ComposerStatus.Text = "Enable computer use and Ultron desktop control in Settings.";
            return;
        }
        if (UltronClient.Blocker(options, Effective(), LocalOnly) is { } blocked)
        {
            ComposerStatus.Text = blocked;
            return;
        }

        using var stop = new CancellationTokenSource();
        screenControlStop = stop;
        ScreenControlButton.IsEnabled = false;
        StopScreenControlButton.Visibility = Visibility.Visible;
        speaker = who;
        StopVoice();
        StopVoiceControl();
        JarvisPanel? ui = null;
        try
        {
            ui = ShowJarvis();
            ui.State("Listening", $"Tell {Watts.Shown(who)} what to do on screen.");
            ComposerStatus.Text = $"{Watts.Shown(who)} is listening for a screen request.";
            string command;
            if (readRequest is not null) command = await readRequest(stop.Token);
            else
            {
                Chime();
                var audio = await ListenForCommandAsync(ui, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                if (audio.Length == 0)
                {
                    ComposerStatus.Text = "No screen request heard.";
                    return;
                }
                ui.State("Thinking", "Transcribing…");
                command = await TranscribeAsync(audio);
            }
            stop.Token.ThrowIfCancellationRequested();
            command = SpokenCommand(command);
            if (JarvisSleepWords().IsMatch(command)) JarvisSleep(true);
            else if (JarvisStopWords().IsMatch(command)) { stop.Cancel(); WattsEvent("cancel"); }
            stop.Token.ThrowIfCancellationRequested();
            if (!IsRequest(command))
            {
                ComposerStatus.Text = voiceError ?? "No screen request heard.";
                return;
            }
            ui.Heard(command);
            await RunJarvisCommandAsync(command, ui, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ComposerStatus.Text = "Screen control stopped.";
        }
        catch (Exception ex) { ComposerStatus.Text = "Screen control: " + ShortError(ex); WattsEvent("error"); }
        finally
        {
            screenControlStop = null;
            ScreenControlButton.IsEnabled = true;
            StopScreenControlButton.Visibility = Visibility.Collapsed;
            if (ui is { Gone: false }) { ui.State("Standing by"); ui.HideSoon(); }
        }
    }

    // Top of every Jarvis turn: a failure shows in the HUD and the status line instead of vanishing in a dropped task.
    private async void Wake(byte[]? said, string who = "Jarvis")
    {
        try { await WakeAsync(said, who); }
        catch (Exception ex)
        {
            jarvisListening = jarvisWorking = false;
            ComposerStatus.Text = Watts.Shown(who) + " hit a problem: " + ShortError(ex);
            jarvisUi?.State("Standing by", "Something went wrong. Details are in the status line.");
            WattsEvent("error");
        }
    }

    // A command button on the full-screen ring: runs like a spoken command, skipped while Jarvis is busy.
    private async void JarvisMenu(string command)
    {
        if (jarvisUi is not { } ui || jarvisWorking || jarvisListening) return;
        try { ui.Heard(command); await RunJarvisCommandAsync(command, ui); }
        catch (Exception ex)
        {
            jarvisWorking = false;
            ComposerStatus.Text = Watts.Shown(speaker) + " hit a problem: " + ShortError(ex);
            ui.State("Standing by", "Something went wrong. Details are in the status line.");
            WattsEvent("error");
        }
    }

    internal async Task WakeAsync(byte[]? said, string who = "Jarvis")
    {
        if (jarvisAsleep) { ComposerStatus.Text = $"{Watts.Shown(who)} is muted, so the microphone stays off. Right-click his button to unmute."; return; }
        if (screenControlStop is { } currentControl)
        {
            if (said is not null) // a stop said to either name
            {
                var interrupt = SpokenCommand(await TranscribeAsync(said), settings.WattsBareWake);
                if (ReferenceEquals(screenControlStop, currentControl))
                {
                    if (JarvisSleepWords().IsMatch(interrupt)) JarvisSleep(true);
                    else if (StartsWithStop().IsMatch(interrupt)) { currentControl.Cancel(); StopVoice(); WattsEvent("cancel"); }
                }
            }
            return;
        }
        if (jarvisListening) return;
        if (!jarvisWorking) speaker = who; // a running answer keeps its voice
        StopVoice(); // talking over Jarvis interrupts him
        RememberVoiceTarget(); // before the ring shows: the window in front is the one "show numbers" means
        var ui = ShowJarvis();
        var generation = muteGeneration;
        jarvisListening = true;
        var command = "";
        try
        {
            if (said is not null)
            {
                var heard = await TranscribeAsync(said);
                if (OverheardWhats(heard, settings.WattsBareWake)) { ui.State("Standing by"); ui.HideSoon(); return; } // "hey, what's..." was not for him
                command = SpokenCommand(heard, settings.WattsBareWake);
            }
            if (generation != muteGeneration || jarvisAsleep) return;
            if (command.Length == 0)
            {
                if (speaker == "Jarvis" && VoicePack.Pick(settings.VoicePackDir, "wake") is not null) await SayAsync("", cue: "wake"); // finished before the mic opens
                if (generation != muteGeneration || jarvisAsleep) return;
                ui.State("Listening");
                Chime();
                var audio = await ListenForCommandAsync(ui);
                if (audio.Length == 0) { ui.State("Standing by"); ui.HideSoon(); return; }
                ui.State("Thinking", "Transcribing…");
                command = SpokenCommand(await TranscribeAsync(audio), settings.WattsBareWake);
            }
            if (generation != muteGeneration || jarvisAsleep) return;
        }
        finally { jarvisListening = false; }
        if (jarvisAsleep) return; // mute can race with recognition or transcription
        if (ComposerStatus.Text == "Transcribing…") ComposerStatus.Text = "";
        if (command.Length == 0)
        {
            if (voiceError is not null) WattsEvent("error");
            await SayAsync(voiceError is null ? "Sorry, I didn't catch that." : "Speech recognition failed. The reason is in the status line.", cue: voiceError is null ? "clarify" : null);
            return;
        }
        ui.Heard(command);
        if (IsScreenControlTrigger(who, command, UltronSettings.ForJarvis)) { await StartScreenControlAsync(who: who); return; }
        if (JarvisSleepWords().IsMatch(command))
        {
            JarvisSleep(true);
            await SayAsync("Okay, I've stopped listening. Right-click my button to unmute me.", cue: "sleep");
            return;
        }
        if (JarvisStopWords().IsMatch(command))
        {
            WattsEvent("cancel");
            if (StopRun(project?.Id) | StopVoiceControl()) await SayAsync("Stopped.");
            else { ui.State("Standing by"); ui.HideSoon(); }
            return;
        }
        if (VoiceControl.Parse(command) is { } voice) { await VoiceControlAsync(voice, ui); return; }
        if (settings.DesktopEngine && await DesktopCommandAsync(command, true, voiceFront) is { } done) { await SayAsync(done); return; }
        if (!IsRequest(command)) { ui.State("Standing by"); ui.HideSoon(); return; } // after stop and voice control, so "stop" still works
        await RunJarvisCommandAsync(command, ui);
    }

    // What to run: the transcript without the wake name and Whisper's bracketed noise tags.
    // Windows' recognizer cannot tell "Watts" from "what's", so Whisper's reading of the same audio has the last word.
    internal static bool OverheardWhats(string transcript, bool bareWatts = false) =>
        Regex.IsMatch(transcript, bareWatts ? @"^\W*(?:(?:hey|okay|ok)\W+)?what(?:['\u2019]?s)?\b" : @"^\W*(?:hey|okay|ok)\W+what(?:['\u2019]?s)?\b", RegexOptions.IgnoreCase);

    // "Watts" is also a word, so without a "hey" it is only dropped when it stands alone ("Watts, ..."), unless the bare wake name is on.
    internal static string SpokenCommand(string transcript, bool bareWatts = false)
    {
        var said = WakeName().Replace(Regex.Replace(transcript, @"\[[^\]]*\]|\([^)]*\)", " "), "");
        if (bareWatts) said = Regex.Replace(said, @"^\s*watts\b[\s,.!?]*", "", RegexOptions.IgnoreCase);
        return said.Trim(' ', ',', '.', '!', '?', '-').Trim();
    }

    /// <summary>The composer choice for a spoken command, or null to keep the current one. Ultron answers for himself, on his own model, whatever saved agent the chat
    /// is on; with Jarvis that agent stays in charge. A single model picked under the chat is kept. With nothing picked, smart routing decides (Ultron leads what is said to him).</summary>
    internal static string? VoiceChoice(string speaker, AgentProfile? active) =>
        active is null ? SmartRouting : speaker == "Ultron" && active.Id != "model" && active.Thinker != "Ultron" ? "Ultron" : null;

    /// <summary>"this project", "this repo", "in here": the command is about the chat or project already open, so Jarvis works there.</summary>
    internal static bool MeansOpenChat(string command) => System.Text.RegularExpressions.Regex.IsMatch(command,
        @"\b(this|the current|current|my open|the open) (project|repo|repository|folder|codebase|chat|conversation|file|code|page)\b|\bin here\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>"Why did we choose X" is about the open project's decisions, so it is asked there and not in the speaker's own chat. "Undo that" only right after such a change.</summary>
    private bool AsksRecord(string command) => ProjectMemory.Parse(TextSafety.Clean(command)) is { } asked && (asked.Verb != "undo" || justChanged.Contains(project!.Id));

    /// <summary>Spoken commands go to the speaker's own chat for today (no project folder), not into whatever project happens to be open.</summary>
    private void OpenJarvisChat(string command)
    {
        if (preparing || activeRun is not null || project is not null && (MeansOpenChat(command) || AsksRecord(command))) return; // a busy chat queues the command where it is
        var id = $"{speaker.ToLowerInvariant()}-{DateTime.Now:yyyyMMdd}";
        if (project?.Id == id) return;
        if (projects.FirstOrDefault(p => p.Id == id) is not { } chat)
        {
            chat = new Project(id, $"{Watts.Shown(speaker)} · {DateTime.Now:MMM d}", null, "General");
            projects.Insert(0, chat);
            store.Save("projects", projects);
            RefreshSidebar();
        }
        ProjectsList.SelectedItem = chat;
    }

    // Spoken commands waiting on a running task. Not the typed queue: these still get the voice brief and a spoken answer.
    private readonly List<(string Chat, string Command, string Speaker)> spokenQueue = [];
    private async void DrainSpokenCommands()
    {
        while (spokenQueue.Count > 0)
        {
            var next = preparing || handingBack.Contains(project?.Id ?? "") || activeRun is not null || jarvisWorking || jarvisListening || screenControlStop is not null
                ? -1 : spokenQueue.FindIndex(q => q.Chat == project?.Id);
            if (next < 0) { await Task.Delay(300); continue; }
            var item = spokenQueue[next];
            speaker = item.Speaker;
            try { await RunJarvisCommandAsync(item.Command, ShowJarvis(), queued: true); }
            catch (Exception ex)
            {
                jarvisWorking = false;
                ComposerStatus.Text = Watts.Shown(speaker) + " hit a problem: " + ShortError(ex);
                WattsEvent("error");
            }
            spokenQueue.Remove(item); // only now, so a command queued meanwhile does not start a second drain
        }
    }

    private async Task RunJarvisCommandAsync(string command, JarvisPanel ui, CancellationToken screenControl = default, bool queued = false)
    {
        if (!queued) OpenJarvisChat(screenControl.CanBeCanceled ? "" : command);
        if (project is null) { await SayAsync("Open a chat first, and I'll take it from there."); return; }
        if (preparing || activeRun is not null)
        {
            if (screenControl.CanBeCanceled) { ComposerStatus.Text = $"Finish the current {Watts.Shown(speaker)} task before starting screen control."; return; }
            var waiting = TextSafety.Clean(command);
            if (liveObjectives.ContainsKey(project.Id)) // steering a running project applies now, as a typed message does
            {
                var steer = ApplyOrchestrationIntent(waiting);
                if (steer.Stop) { await SayAsync("Applied to the running project."); return; }
                waiting = steer.Prompt;
            }
            spokenQueue.Add((project.Id, waiting, speaker));
            if (spokenQueue.Count == 1) DrainSpokenCommands();
            await SayAsync("Queued. I'll get to it after the current task.");
            return;
        }
        if (!screenControl.CanBeCanceled && TryProjectRecall(command, out var recall))
        {
            ShowRecall(command, recall);
            await SayAsync(recall.Speak);
            return;
        }
        if (QuickReplies.Answer(command, DateTimeOffset.Now, settings.UserName) is { } quick)
        {
            // Small talk gets Jarvis's own answer at once; no model, no wait.
            AddEntry(new Entry("You", command, [])); AddEntry(new Entry("AgentDeck", quick, []));
            await SayAsync(quick);
            return;
        }
        var log = entries;
        var before = log.Count;
        var typed = Prompt.Text;
        var pick = AgentPick.SelectedItem;
        var choice = screenControl.CanBeCanceled ? null : VoiceChoice(speaker, ActiveAgent);
        if (choice is not null) AgentPick.SelectedItem = choice;
        Attachment[] files = queued ? [.. draft] : []; // attachments added while it waited are not the spoken command's
        if (queued) draft.Clear();
        jarvisWorking = true;
        ui.State("Thinking", "Working on it…");
        if (screenControl.CanBeCanceled) WattsEvent("working");
        _ = SayAsync(Acknowledge(command), cue: "working"); // speak right away; the real answer follows when the run finishes
        try
        {
            Prompt.Text = command;
            if (screenControl.CanBeCanceled) await SubmitWithModeAsync(screenControl);
            else await SubmitAsync();
        }
        finally
        {
            var now = Prompt.Text; // whatever was typed while it ran stays, after the draft from before
            Prompt.Text = now.Length == 0 || now == command ? typed : typed.Length == 0 ? now : typed + Environment.NewLine + now;
            Prompt.CaretIndex = Prompt.Text.Length;
            if (choice is not null && AgentPick.SelectedItem as string == choice) AgentPick.SelectedItem = pick; // not over a pick made meanwhile
            if (files.Length > 0) { draft.AddRange(files); RefreshDraft(); }
            jarvisWorking = false;
        }
        screenControl.ThrowIfCancellationRequested();
        var reply = log.Skip(before).LastOrDefault(e => e.Author != "You")?.Text;
        if (reply?.StartsWith("Generated image", StringComparison.Ordinal) == true) reply = "Your picture is ready. It's in the chat."; // not its prompts and seed
        await SayAsync(reply is null ? ComposerStatus.Text is { Length: > 0 } status ? status : "That didn't start. Have a look at the chat." : Spoken(reply), cue: reply is null ? "blocked" : null);
    }

    /// <summary>What the agent is told for a spoken command: how to answer for the ear, the readings on the HUD, and the globe tools.</summary>
    internal static string JarvisBrief(FeedSample? feeds, bool globe) => "This request was spoken to Jarvis, who goes by Watts, and your answer is read aloud. Answer in plain, natural spoken sentences: brief, no markdown, lists, code or clipped caveman phrasing. Use your tools to do what is asked instead of explaining how." + HudBrief(feeds, globe);

    private static string HudBrief(FeedSample? feeds, bool globe)
    {
        var brief = "";
        if (feeds is { } f)
            brief += $"\nReadings on the HUD as of {f.AsOf}:"
                + (f.Weather is { } w ? $" weather in {w.Place} {w.Temp}F, high {w.High}, low {w.Low}, wind {w.Wind} mph." : "")
                + (f.Quotes.Length > 0 ? " Markets: " + string.Join(", ", f.Quotes.Select(q => $"{q.Symbol} {q.Price} ({q.Change:+0.##;-0.##}%)")) + "." : "")
                + (f.News.Length > 0 ? " Headlines: " + string.Join("; ", f.News) + "." : "");
        if (globe) brief += "\nThe Gods Eye View globe is in the HUD. For aircraft, ships, satellites, fires, quakes, traffic or a situation brief, use the gods-eye tools, then call show_in_gods_eye_view so the result appears on the globe.";
        return brief;
    }

    /// <summary>The same for Ultron. Without the switch that shares things with Jarvis he gets no HUD readings, since he has his own weather and news tools.</summary>
    internal const string UltronBrief = "This request was spoken to you and your answer is read aloud. Answer in one to four plain spoken sentences: no markdown, lists, links or code. Sound like Ultron: calm, dry and very sure of yourself, with a little menace in the wit. Stay useful and truthful, and never say something is done unless your tool did it.";

    /// <summary>Ultron's brief with what the HUD really has: nothing is added when no reading came in.</summary>
    internal static string UltronHudBrief(FeedSample? feeds, bool globe) =>
        UltronBrief + HudBrief(feeds is { Weather: null, Quotes.Length: 0, News.Length: 0 } ? null : feeds, globe);

    // A short spoken "got it" so a long agent run never starts in silence.
    internal static string Acknowledge(string command) => QuickReplies.Ack(command);

    // Reply text to read aloud: no markdown or code, first part only; the full answer stays in the chat.
    internal static string Spoken(string reply)
    {
        var text = Regex.Replace(reply, @"```question\s*\{.*?""question""\s*:\s*""((?:[^""\\]|\\.)*)"".*?(```|$)", "$1", RegexOptions.Singleline); // a question card is asked, not called code
        text = Regex.Replace(text, @"```.*?(```|$)", " I've put the code on screen. ", RegexOptions.Singleline);
        text = Regex.Replace(text, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        text = Regex.Replace(text, @"https?://\S+", "the link on screen");
        text = Regex.Replace(text, @"(?m)^\s*(#{1,6}|[-*+]|\d+\.|>|\|)\s*", "");
        text = Regex.Replace(text, @"[*_`~|]+", "");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length <= 600) return text;
        var cut = text.LastIndexOfAny(['.', '!', '?'], 600);
        return (cut > 200 ? text[..(cut + 1)] : text[..600] + "…") + " The rest is on screen.";
    }

    // Records until a pause after speech (or 6 s of silence, or 30 s in all) at 16 kHz mono for Whisper.
    private async Task<byte[]> ListenForCommandAsync(JarvisPanel ui, CancellationToken stop = default)
    {
        var done = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var heard = new MemoryStream();
        var input = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
        double bar = SpeechFloor, total = 0, quiet = 0;
        var speech = false;
        var opening = new List<double>();
        input.DataAvailable += (_, a) =>
        {
            heard.Write(a.Buffer, 0, a.BytesRecorded);
            var level = Rms(a.Buffer, a.BytesRecorded);
            var ms = a.BytesRecorded / 32.0;
            total += ms;
            ui.Dispatcher.BeginInvoke(() => ui.Level(level));
            if (total < 300) { opening.Add(level); bar = SpeechThreshold(opening); return; } // room noise first, so a fan or AC doesn't count as talking
            if (level > bar) { speech = true; quiet = 0; } else quiet += ms;
            if (speech && quiet > 1100 || !speech && total > 6000 || total > 30000) input.StopRecording();
        };
        int discarded = 0;
        void Discard()
        {
            Interlocked.Exchange(ref discarded, 1);
            try { input.StopRecording(); }
            catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
            {
                if (stop.IsCancellationRequested) done.TrySetCanceled(stop);
                else done.TrySetResult([]);
            }
        }
        input.RecordingStopped += (_, _) =>
        {
            input.Dispose();
            if (stop.IsCancellationRequested) done.TrySetCanceled(stop);
            else done.TrySetResult(speech && Volatile.Read(ref discarded) == 0 ? heard.ToArray() : []);
        };
        stopListening = Discard;
        try
        {
            try { input.StartRecording(); }
            catch (NAudio.MmException) { input.Dispose(); ui.State("Standing by", "No microphone found."); WattsEvent("error"); return []; }
            using var registration = stop.Register(Discard);
            var audio = await done.Task;
            if (!speech && discarded == 0) ui.State("Standing by", "I didn't hear anything.");
            return audio;
        }
        finally { stopListening = null; }
    }

    // The level that counts as talking. A low opening frame and a cap, so the chime or someone talking at once can't set it above speech.
    // ponytail: 0.06 is not measured on a microphone; raise it if a loud room keeps him recording.
    internal static double SpeechThreshold(IReadOnlyCollection<double> opening) =>
        Math.Clamp(opening.Order().ElementAtOrDefault(opening.Count / 3) * 2.5, SpeechFloor, 0.06);

    internal static double Rms(byte[] pcm, int count)
    {
        double sum = 0;
        var samples = count / 2;
        for (var i = 0; i < samples; i++) { var s = BitConverter.ToInt16(pcm, i * 2) / 32768.0; sum += s * s; }
        return samples == 0 ? 0 : Math.Sqrt(sum / samples);
    }

    private static void Chime()
    {
        var tone = new SignalGenerator(24000, 1) { Frequency = 880, Gain = 0.12, Type = SignalGeneratorType.Sin }.Take(TimeSpan.FromMilliseconds(110));
        var output = new WaveOutEvent();
        output.PlaybackStopped += (_, _) => output.Dispose();
        try { output.Init(tone); output.Play(); } catch (NAudio.MmException) { output.Dispose(); }
    }

    // Download Kokoro once (164 MB), then keep it loaded. Until it's ready, Jarvis speaks with the Windows voice.
    private Task<KokoroWavSynthesizer?> LoadVoiceAsync(Action<string>? progress) => kokoro ??= Task.Run(async () =>
    {
        try
        {
            if (!File.Exists(KokoroModel))
            {
                progress?.Invoke("Downloading the voice once (164 MB)…");
                Directory.CreateDirectory(Path.GetDirectoryName(KokoroModel)!);
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(20) };
                var part = KokoroModel + ".part";
                await using (var body = await http.GetStreamAsync(KokoroUrl))
                await using (var file = File.Create(part))
                    await body.CopyToAsync(file);
                File.Move(part, KokoroModel, true);
            }
            var voices = Path.Combine(AppContext.BaseDirectory, "voices");
            if (Directory.Exists(voices)) KokoroVoiceManager.LoadVoicesFromPath(voices);
            return KokoroWavSynthesizer.LoadModel(KokoroModel);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or TaskCanceledException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or UnauthorizedAccessException)
        {
            kokoro = null; // try again next time
            _ = Dispatcher.BeginInvoke(() => ComposerStatus.Text = "The voice isn't ready (" + ex.Message + "), so the Windows voice is used.");
            return null;
        }
    });

    internal Task<KokoroWavSynthesizer?> LoadVoiceForCheck() => LoadVoiceAsync(null);

    // Speaks sentence by sentence: the next sentence renders while this one plays, so long answers start right away.
    // show: false speaks without opening the HUD (a typed message answered out loud).
    internal async Task SayAsync(string text, string? voice = null, string? who = null, bool show = true, string? cue = null)
    {
        StopVoice();
        var name = who ?? speaker;
        // A recorded line from the voice pack stands in for this one; a bad recording is spoken instead.
        byte[]? recorded = null;
        if (cue is not null && name == "Jarvis" && VoicePack.Pick(settings.VoicePackDir, cue) is { } line)
        {
            if (line.Transcript is { Length: > 0 }) text = line.Transcript;
            recorded = Recorded(line);
        }
        var ui = show ? ShowJarvis(name) : null;
        ui?.State("Speaking", text);
        var stop = jarvisSpeech = new CancellationTokenSource();
        var sentences = recorded is not null ? [text] : Regex.Split(text, @"(?<=[.!?])\s+").Where(s => s.Trim().Length > 0).ToArray();
        var model = kokoro is { IsCompleted: true } ready ? await ready : null;
        var picked = voice ?? (name == "Ultron" ? UltronSettings.Voice : settings.JarvisVoice);
        if (!JarvisVoices.Contains(picked)) picked = JarvisVoices[0];
        // Watts talks with Ultron's voice and tone; when that voice can't speak, Jarvis's own voice does.
        var borrowed = voice is null && name == "Jarvis" && UltronSettings.Voice is var theirs && JarvisVoices.Contains(theirs) ? theirs : null;
        // A big voice (Fish or Higgs) when one is picked and its server answers; else Kokoro; else the Windows voice.
        // Every voice comes out as 24 kHz 16-bit mono PCM, so another engine for one of them (an ElevenLabs voice for Ultron) is one more line here.
        Task<byte[]> Render(string sentence) => recorded is not null ? Task.FromResult(recorded) : Task.Run(async () =>
        {
            if (name == "Ultron") return UltronTone(await LocalVoice(sentence));
            if (borrowed is not null && model is not null)
                try { return UltronTone(await model.SynthesizeAsync(sentence, KokoroVoiceManager.GetVoice(borrowed))); }
                catch (Exception) { } // any Kokoro failure: fall through to Jarvis's own voice
            return await ServerVoiceAsync(sentence, picked) ?? await LocalVoice(sentence);
        });
        async Task<byte[]> LocalVoice(string sentence)
        {
            if (model is not null)
                try { return await model.SynthesizeAsync(sentence, KokoroVoiceManager.GetVoice(picked)); }
                catch (Exception ex) // any Kokoro failure (a missing voices folder left him mute) still has to speak
                { _ = Dispatcher.BeginInvoke(() => ComposerStatus.Text = "Kokoro couldn't speak (" + ex.Message + "), so the Windows voice is used."); }
            return WindowsVoice(sentence);
        }
        var speech = (++speeches).ToString(CultureInfo.InvariantCulture);
        try
        {
            var next = sentences.Length > 0 ? Render(sentences[0]) : null;
            for (var i = 0; i < sentences.Length && !stop.IsCancellationRequested; i++)
            {
                var pcm = await next!;
                next = i + 1 < sentences.Length ? Render(sentences[i + 1]) : null;
                if (i == 0) WattsEvent("speaking-start", detail: speech);
                await PlayAsync(pcm, ui, stop.Token);
            }
        }
        catch (Exception ex) when (ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or InvalidOperationException or NAudio.MmException or ArgumentException)
        {
            ComposerStatus.Text = Watts.Shown(name) + " couldn't speak: " + ShortError(ex);
            if (cue is null) WattsEvent("error"); // not for a voice pack line: "blocked" would fail the same way, forever
        }
        finally { WattsEvent("speaking-stop", detail: speech); }
        if (ui is null || stop.IsCancellationRequested || jarvisListening) return;
        ui.State(jarvisWorking ? "Thinking" : "Standing by");
        if (!jarvisWorking) ui.HideSoon();
    }

    // Kokoro and this fallback both give 24 kHz 16-bit mono PCM.
    private static byte[] WindowsVoice(string text)
    {
        using var audio = new MemoryStream();
        using (var voice = new System.Speech.Synthesis.SpeechSynthesizer())
        {
            voice.SetOutputToAudioStream(audio, new System.Speech.AudioFormat.SpeechAudioFormatInfo(24000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
            voice.Speak(text);
        }
        return audio.ToArray();
    }

    /// <summary>Ultron's sound, made from any plain voice: lower, with two very short echoes that give it a metal body.</summary>
    internal static byte[] UltronTone(byte[] pcm)
    {
        var padded = new byte[pcm.Length + 24000]; // half a second more, so the pitch shifter and the echoes can ring out
        pcm.CopyTo(padded, 0);
        var low = new SmbPitchShiftingSampleProvider(new RawSourceWaveStream(padded, 0, padded.Length, new WaveFormat(24000, 16, 1)).ToSampleProvider(), 2048, 8, 0.82f);
        var sound = new float[padded.Length / 2];
        for (int at = 0, read; at < sound.Length && (read = low.Read(sound, at, sound.Length - at)) > 0;) at += read;
        for (var i = 0; i < sound.Length; i++) // 5.5 ms and 8.8 ms; they feed back into later samples
            sound[i] += (i >= 131 ? 0.34f * sound[i - 131] : 0) - (i >= 211 ? 0.2f * sound[i - 211] : 0);
        var peak = Math.Max(0.01f, sound.Max(Math.Abs));
        var output = new byte[padded.Length];
        for (var i = 0; i < sound.Length; i++) BitConverter.TryWriteBytes(output.AsSpan(i * 2), (short)(sound[i] / peak * 0.9f * short.MaxValue));
        return output;
    }

    private Task PlayAsync(byte[] pcm, JarvisPanel? ui, CancellationToken stop)
    {
        var done = new TaskCompletionSource();
        var meter = new MeteringSampleProvider(new RawSourceWaveStream(pcm, 0, pcm.Length, new WaveFormat(24000, 16, 1)).ToSampleProvider()) { SamplesPerNotification = 1200 };
        if (ui is not null) meter.StreamVolume += (_, v) => ui.Dispatcher.BeginInvoke(() => ui.Level(v.MaxSampleValues[0] * 0.5));
        var output = jarvisOut = new WaveOutEvent();
        output.PlaybackStopped += (_, _) => { output.Dispose(); done.TrySetResult(); };
        stop.Register(() => output.Stop());
        output.Init(meter);
        output.Play();
        return done.Task;
    }

    private void StopVoice() { jarvisSpeech?.Cancel(); jarvisOut?.Stop(); }

    private JarvisPanel ShowJarvis(string? who = null)
    {
        who ??= speaker;
        if (jarvisUi is { Gone: true } dead) dead.Close(); // its browser crashed: Closed clears jarvisUi, so a fresh HUD is built below
        if (jarvisUi is { IsLoaded: true }) { jarvisUi.Persona(who); jarvisUi.Reveal(); return jarvisUi; }
        jarvisUi = new JarvisPanel(WebEnvironment(), () => Wake(null, speaker), () => JarvisSleep(!jarvisAsleep), JarvisMenu,
            () => { RestoreFromTray(); EditSettings("Jarvis"); }, () => { StopVoice(); jarvisUi = null; },
            text => AddEntry(new Entry("AgentDeck · Voice", "Voice call transcript:\n\n" + text, [])));
        jarvisUi.Persona(who);
        jarvisUi.Asleep(jarvisAsleep);
        WireWatts(jarvisUi);
        jarvisUi.Show();
        jarvisUi.CheckCovered(); // not over a game or a full screen app
        return jarvisUi;
    }

    [GeneratedRegex(@"^\s*(hey|okay|ok)?[\s,]*(?:jarvis|ultron|altron|all ?tron)\b[\s,.!?]*|^\s*(?:(?:hey|okay|ok)[\s,]+watts\b|watts(?=\s*(?:[,.!?]|$)))[\s,.!?]*", RegexOptions.IgnoreCase)] private static partial Regex WakeName(); // Whisper does not always know "Ultron"
    // The whole utterance: "cancel my 3 pm meeting" and "stop the dev server" are requests, not a stop.
    [GeneratedRegex(@"^(stop|cancel|never ?mind|that'?s all|be quiet|shut up)([\s,.!?]+(stop|cancel|it|that|this|now|right now|for now|please|thanks|thank you|jarvis|watts|ultron|all|everything|talking|speaking|working|doing (it|that|this)|what you'?re doing|((the|this|that|your) )?(current )?(task|run|request)))*[\s,.!?]*$", RegexOptions.IgnoreCase)] internal static partial Regex JarvisStopWords();
    // While Ultron controls the screen nothing else is taken by voice, so any sentence that starts with stop stops him ("stop clicking that").
    [GeneratedRegex(@"^(stop|cancel|never ?mind|that'?s all|be quiet|shut up)\b", RegexOptions.IgnoreCase)] private static partial Regex StartsWithStop();
    [GeneratedRegex(@"^(um+|uh+|e[hr]m?|ah+|hm+|mm+|oh|hey|ok(ay)?|so|yeah|well)$", RegexOptions.IgnoreCase)] private static partial Regex Filler();
    // Anywhere in the sentence: "do you hear me all the time? stop listening" means close the mic.
    // "Go to sleep" must be its own sentence: "remind me to go to sleep at 11" is a request.
    [GeneratedRegex(@"\b(stop|quit|no more) listening\b|(^|[.!?]\s*)((please|now|just|okay|ok|you can|jarvis|watts|ultron)[\s,]+)*go (back )?to sleep([\s,]+(now|please|jarvis|watts|ultron|thanks|thank you))*\s*([.!?]|$)|\bmute (yourself|the mic|jarvis|watts|ultron)\b|\bdon'?t listen\b|\bturn (your|the) mic off\b", RegexOptions.IgnoreCase)] internal static partial Regex JarvisSleepWords();
}
