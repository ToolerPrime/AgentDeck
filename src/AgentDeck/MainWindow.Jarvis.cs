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

    // ponytail: confidence and loudness are fixed knobs; raise WakeConfidence if Jarvis wakes on TV talk, lower SpeechFloor for a quiet mic.
    private const float WakeConfidence = 0.72f;
    private const double SpeechFloor = 0.015;

    private SpeechRecognitionEngine? wake;
    private JarvisPanel? jarvisUi;
    private bool jarvisListening, jarvisWorking, jarvisAsleep; // asleep: the wake-word mic is closed until you turn it back on
    private WaveOutEvent? jarvisOut;
    private CancellationTokenSource? jarvisSpeech;
    private static Task<KokoroWavSynthesizer?>? kokoro;

    internal void ApplyJarvis()
    {
        JarvisButton.Visibility = settings.Jarvis ? Visibility.Visible : Visibility.Collapsed;
        ApplyVoiceServer();
        ApplyGodsEyeServer();
        ApplyWorldMonitorServer();
        if (!settings.Jarvis) { wake?.RecognizeAsyncCancel(); wake?.Dispose(); wake = null; StopVoice(); jarvisUi?.Close(); return; }
        _ = LoadVoiceAsync(null);
        if (wake is not null || jarvisAsleep) return;
        try
        {
            var english = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en")
                ?? throw new InvalidOperationException("no English speech recognizer is installed in Windows");
            var engine = WakeEngine(english);
            engine.SetInputToDefaultAudioDevice();
            engine.SpeechRecognized += (_, e) =>
            {
                if (!IsWake(e.Result)) return;
                var said = WakeAudio(e.Result.Audio);
                Dispatcher.BeginInvoke(() => Wake(said));
            };
            engine.RecognizeAsync(RecognizeMode.Multiple);
            wake = engine;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or PlatformNotSupportedException or InvalidCastException)
        {
            ComposerStatus.Text = "Jarvis can't listen for his name: " + ex.Message + ". The Jarvis button still works.";
        }
    }

    internal static SpeechRecognitionEngine WakeEngine(RecognizerInfo english)
    {
        var engine = new SpeechRecognitionEngine(english);
        var names = new Choices("jarvis", "hey jarvis", "okay jarvis");
        var withCommand = new GrammarBuilder(names); withCommand.AppendWildcard();
        engine.LoadGrammar(new Grammar(new Choices(new GrammarBuilder(names), withCommand)) { Name = "wake" });
        var anything = new GrammarBuilder(); anything.AppendWildcard();
        engine.LoadGrammar(new Grammar(anything) { Name = "other" }); // other speech lands here instead of being forced onto "jarvis"
        return engine;
    }

    internal static bool IsWake(RecognitionResult result) => result.Grammar.Name == "wake" && result.Confidence >= WakeConfidence;

    // The words after "Jarvis" in the same breath, as 16 kHz mono PCM for Whisper. Null when only the name was said.
    internal static byte[]? WakeAudio(RecognizedAudio? audio)
    {
        if (audio is null || audio.Duration < TimeSpan.FromSeconds(1.4)) return null;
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
            return pcm.ToArray();
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or IOException) { return null; }
    }

    // Stop or resume listening for "Jarvis": closes the Windows recognizer's mic entirely, not just ignoring it.
    internal void JarvisSleep(bool asleep)
    {
        jarvisAsleep = asleep;
        if (asleep) { wake?.RecognizeAsyncCancel(); wake?.Dispose(); wake = null; }
        else ApplyJarvis();
        JarvisButton.Opacity = asleep ? 0.45 : 1;
        JarvisButton.ToolTip = asleep
            ? "Jarvis isn't listening. Click to talk once; right-click to have him listen for his name again."
            : "Jarvis: click, or say \u201CJarvis\u201D. Right-click to stop listening. Shift+click for full screen.";
        ComposerStatus.Text = asleep ? "Jarvis stopped listening for his name. Right-click his button to turn it back on." : "Jarvis is listening for his name.";
        jarvisUi?.Asleep(asleep);
    }

    private void JarvisRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e) { e.Handled = true; JarvisSleep(!jarvisAsleep); }

    private void JarvisClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) { if (!ShowJarvis().FullScreen) jarvisUi!.ToggleFullScreen(); return; } // Shift+click: full screen
        Wake(null);
    }

    // Top of every Jarvis turn: a failure shows in the HUD and the status line instead of vanishing in a dropped task.
    private async void Wake(byte[]? said)
    {
        try { await WakeAsync(said); }
        catch (Exception ex)
        {
            jarvisListening = jarvisWorking = false;
            ComposerStatus.Text = "Jarvis hit a problem: " + ShortError(ex);
            jarvisUi?.State("Standing by", "Something went wrong. Details are in the status line.");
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
            ComposerStatus.Text = "Jarvis hit a problem: " + ShortError(ex);
            ui.State("Standing by", "Something went wrong. Details are in the status line.");
        }
    }

    internal async Task WakeAsync(byte[]? said)
    {
        if (jarvisListening) return;
        StopVoice(); // talking over Jarvis interrupts him
        var ui = ShowJarvis();
        var command = "";
        if (said is not null) command = SpokenCommand(await TranscribeAsync(said));
        if (command.Length == 0)
        {
            jarvisListening = true;
            ui.State("Listening");
            Chime();
            byte[] audio;
            try { audio = await ListenForCommandAsync(ui); }
            finally { jarvisListening = false; }
            if (audio.Length == 0) { ui.State("Standing by"); ui.HideSoon(); return; }
            ui.State("Thinking", "Transcribing…");
            command = SpokenCommand(await TranscribeAsync(audio));
        }
        if (ComposerStatus.Text == "Transcribing…") ComposerStatus.Text = "";
        if (command.Length == 0) { await SayAsync("Sorry, I didn't catch that."); return; }
        ui.Heard(command);
        if (JarvisSleepWords().IsMatch(command))
        {
            JarvisSleep(true);
            await SayAsync("Okay, I've stopped listening. Click my button when you need me, or right-click it to have me listen for my name again.");
            return;
        }
        if (JarvisStopWords().IsMatch(command))
        {
            if (activeRun is not null) { activeRun.Cancel(); await SayAsync("Stopped."); }
            else { ui.State("Standing by"); ui.HideSoon(); }
            return;
        }
        await RunJarvisCommandAsync(command, ui);
    }

    // What to run: the transcript without the wake name and Whisper's bracketed noise tags.
    internal static string SpokenCommand(string transcript) =>
        WakeName().Replace(Regex.Replace(transcript, @"\[[^\]]*\]|\([^)]*\)", " "), "").Trim(' ', ',', '.', '!', '?', '-').Trim();

    private async Task RunJarvisCommandAsync(string command, JarvisPanel ui)
    {
        if (project is null) { await SayAsync("Open a chat first, and I'll take it from there."); return; }
        if (preparing || activeRun is not null)
        {
            var waiting = Prompt.Text; Prompt.Text = command;
            await SubmitAsync(); // queues behind the running task
            Prompt.Text = waiting;
            await SayAsync("Queued. I'll get to it after the current task.");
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
        if (ActiveAgent is null) AgentPick.SelectedItem = SmartRouting; // a saved agent you picked stays in charge; otherwise smart routing decides
        jarvisWorking = true;
        ui.State("Thinking", "Working on it…");
        _ = SayAsync(Acknowledge(command)); // speak right away; the real answer follows when the run finishes
        try
        {
            Prompt.Text = command;
            await SubmitAsync();
        }
        finally { Prompt.Text = typed; AgentPick.SelectedItem = pick; jarvisWorking = false; }
        var reply = log.Skip(before).LastOrDefault(e => e.Author != "You")?.Text;
        await SayAsync(reply is null ? ComposerStatus.Text is { Length: > 0 } status ? status : "That didn't start. Have a look at the chat." : Spoken(reply));
    }

    /// <summary>What the agent is told for a spoken command: how to answer for the ear, the readings on the HUD, and the globe tools.</summary>
    internal static string JarvisBrief(FeedSample? feeds, bool globe)
    {
        var brief = "This request was spoken to Jarvis and your answer is read aloud. Answer in plain, natural spoken sentences: brief, no markdown, lists, code or clipped caveman phrasing. Use your tools to do what is asked instead of explaining how.";
        if (feeds is { } f)
            brief += $"\nReadings on the HUD as of {f.AsOf}:"
                + (f.Weather is { } w ? $" weather in {w.Place} {w.Temp}F, high {w.High}, low {w.Low}, wind {w.Wind} mph." : "")
                + (f.Quotes.Length > 0 ? " Markets: " + string.Join(", ", f.Quotes.Select(q => $"{q.Symbol} {q.Price} ({q.Change:+0.##;-0.##}%)")) + "." : "")
                + (f.News.Length > 0 ? " Headlines: " + string.Join("; ", f.News) + "." : "");
        if (globe) brief += "\nThe Gods Eye View globe is in the HUD. For aircraft, ships, satellites, fires, quakes, traffic or a situation brief, use the gods-eye tools, then call show_in_gods_eye_view so the result appears on the globe.";
        return brief;
    }

    // A short spoken "got it" so a long agent run never starts in silence.
    internal static string Acknowledge(string command) => QuickReplies.Ack(command);

    // Reply text to read aloud: no markdown or code, first part only; the full answer stays in the chat.
    internal static string Spoken(string reply)
    {
        var text = Regex.Replace(reply, @"```.*?(```|$)", " I've put the code on screen. ", RegexOptions.Singleline);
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
    private static Task<byte[]> ListenForCommandAsync(JarvisPanel ui)
    {
        var done = new TaskCompletionSource<byte[]>();
        var heard = new MemoryStream();
        var input = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
        double noise = 0, total = 0, quiet = 0;
        var speech = false;
        input.DataAvailable += (_, a) =>
        {
            heard.Write(a.Buffer, 0, a.BytesRecorded);
            var level = Rms(a.Buffer, a.BytesRecorded);
            var ms = a.BytesRecorded / 32.0;
            total += ms;
            ui.Dispatcher.BeginInvoke(() => ui.Level(level));
            if (total < 300) { noise = Math.Max(noise, level); return; } // room noise first, so a fan or AC doesn't count as talking
            if (level > Math.Max(SpeechFloor, noise * 2.5)) { speech = true; quiet = 0; } else quiet += ms;
            if (speech && quiet > 1100 || !speech && total > 6000 || total > 30000) input.StopRecording();
        };
        input.RecordingStopped += (_, _) => { input.Dispose(); done.TrySetResult(speech ? heard.ToArray() : []); };
        try { input.StartRecording(); }
        catch (NAudio.MmException) { input.Dispose(); done.TrySetResult([]); ui.State("Standing by", "No microphone found."); }
        return done.Task;
    }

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
                progress?.Invoke("Downloading Jarvis's voice once (164 MB)…");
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
            _ = Dispatcher.BeginInvoke(() => ComposerStatus.Text = "Jarvis's voice isn't ready (" + ex.Message + "), so he's using the Windows voice.");
            return null;
        }
    });

    internal Task<KokoroWavSynthesizer?> LoadVoiceForCheck() => LoadVoiceAsync(null);

    // Speaks sentence by sentence: the next sentence renders while this one plays, so long answers start right away.
    internal async Task SayAsync(string text, string? voice = null)
    {
        StopVoice();
        var ui = ShowJarvis();
        ui.State("Speaking", text);
        var stop = jarvisSpeech = new CancellationTokenSource();
        var sentences = Regex.Split(text, @"(?<=[.!?])\s+").Where(s => s.Trim().Length > 0).ToArray();
        var model = kokoro is { IsCompleted: true } ready ? await ready : null;
        var picked = voice ?? settings.JarvisVoice;
        if (!JarvisVoices.Contains(picked)) picked = JarvisVoices[0];
        // A big voice (Fish or Higgs) when one is picked and its server answers; else Kokoro; else the Windows voice.
        Task<byte[]> Render(string sentence) => Task.Run(async () =>
        {
            if (await ServerVoiceAsync(sentence, picked) is { } server) return server;
            if (model is not null)
                try { return await model.SynthesizeAsync(sentence, KokoroVoiceManager.GetVoice(picked)); }
                catch (Exception ex) // any Kokoro failure (a missing voices folder left him mute) still has to speak
                { _ = Dispatcher.BeginInvoke(() => ComposerStatus.Text = "Kokoro couldn't speak (" + ex.Message + "), so Jarvis is using the Windows voice."); }
            return WindowsVoice(sentence);
        });
        try
        {
            var next = sentences.Length > 0 ? Render(sentences[0]) : null;
            for (var i = 0; i < sentences.Length && !stop.IsCancellationRequested; i++)
            {
                var pcm = await next!;
                next = i + 1 < sentences.Length ? Render(sentences[i + 1]) : null;
                await PlayAsync(pcm, ui, stop.Token);
            }
        }
        catch (Exception ex) when (ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or InvalidOperationException or NAudio.MmException or ArgumentException)
        {
            ComposerStatus.Text = "Jarvis couldn't speak: " + ShortError(ex);
        }
        if (stop.IsCancellationRequested || jarvisListening) return;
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

    private Task PlayAsync(byte[] pcm, JarvisPanel ui, CancellationToken stop)
    {
        var done = new TaskCompletionSource();
        var meter = new MeteringSampleProvider(new RawSourceWaveStream(pcm, 0, pcm.Length, new WaveFormat(24000, 16, 1)).ToSampleProvider()) { SamplesPerNotification = 1200 };
        meter.StreamVolume += (_, v) => ui.Dispatcher.BeginInvoke(() => ui.Level(v.MaxSampleValues[0] * 0.5));
        var output = jarvisOut = new WaveOutEvent();
        output.PlaybackStopped += (_, _) => { output.Dispose(); done.TrySetResult(); };
        stop.Register(() => output.Stop());
        output.Init(meter);
        output.Play();
        return done.Task;
    }

    private void StopVoice() { jarvisSpeech?.Cancel(); jarvisOut?.Stop(); }

    private JarvisPanel ShowJarvis()
    {
        if (jarvisUi is { IsLoaded: true }) { jarvisUi.Reveal(); return jarvisUi; }
        jarvisUi = new JarvisPanel(WebEnvironment(), () => Wake(null), () => JarvisSleep(!jarvisAsleep), JarvisMenu,
            () => { Activate(); ShowSettings(this, new RoutedEventArgs()); }, () => { StopVoice(); jarvisUi = null; },
            text => AddEntry(new Entry("AgentDeck · Voice", "Voice call transcript:\n\n" + text, [])));
        jarvisUi.Asleep(jarvisAsleep);
        jarvisUi.Show();
        return jarvisUi;
    }

    [GeneratedRegex(@"^\s*(hey|okay|ok)?[\s,]*jarvis\b[\s,.!?]*", RegexOptions.IgnoreCase)] private static partial Regex WakeName();
    [GeneratedRegex(@"^(stop|cancel|never ?mind|that'?s all|be quiet|shut up)\b", RegexOptions.IgnoreCase)] private static partial Regex JarvisStopWords();
    // Anywhere in the sentence: "do you hear me all the time? stop listening" means close the mic.
    [GeneratedRegex(@"\b(stop|quit|no more) listening\b|\bgo to sleep\b|\bmute (yourself|the mic|jarvis)\b|\bdon'?t listen\b|\bturn (your|the) mic off\b", RegexOptions.IgnoreCase)] internal static partial Regex JarvisSleepWords();
}
