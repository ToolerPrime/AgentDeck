using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;

namespace AgentDeck;

// Push-to-talk: hold the mic to record, release to transcribe on this PC with Whisper (no cloud, no key).
// A quick click still opens Windows voice typing (Win+H).
public partial class MainWindow
{
    private WaveInEvent? mic;
    private MemoryStream? heard;
    private readonly Stopwatch held = new();

    internal static string VoiceModel => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "ggml-base.en.bin");

    private bool micLatched;   // a quick click starts dictation that keeps going until the next click or the hotkey

    private bool StartMic(bool inline = false)
    {
        if (mic is not null) return !inline;
        try
        {
            var buffer = heard = new MemoryStream();
            mic = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1) };
            mic.DataAvailable += (_, a) => { lock (buffer) buffer.Write(a.Buffer, 0, a.BytesRecorded); };
            mic.StartRecording();
            if (!inline) Listening.Show(this, ToggleDictation);
            return true;
        }
        catch (Exception ex) when (ex is NAudio.MmException or UnauthorizedAccessException) { mic?.Dispose(); mic = null; heard = null; micLatched = false; ComposerStatus.Text = "No microphone found."; return false; }
    }

    private byte[]? StopMic()
    {
        if (mic is null) return null;
        mic.StopRecording(); mic.Dispose(); mic = null; micLatched = false;
        Listening.Hide();
        var buffer = heard!;
        heard = null;
        lock (buffer) return buffer.ToArray();
    }

    private string? voiceError; // why the last transcription failed, so it is not reported as silence

    private async Task<string> TranscribeAsync(byte[] audio, bool inline = false)
    {
        voiceError = null;
        try
        {
            if (!File.Exists(VoiceModel))
            {
                if (!inline) ComposerStatus.Text = "Downloading the voice model once (about 140 MB)…";
                Directory.CreateDirectory(Path.GetDirectoryName(VoiceModel)!);
                var part = VoiceModel + ".part";
                await using (var model = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(GgmlType.BaseEn))
                await using (var file = File.Create(part))
                    await model.CopyToAsync(file);
                File.Move(part, VoiceModel, true);
            }
            if (!inline) ComposerStatus.Text = "Transcribing…";
            return await Task.Run(() => Transcribe(audio));
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or WhisperModelLoadException or WhisperProcessingException or InvalidOperationException or TaskCanceledException or UnauthorizedAccessException)
        {
            voiceError = "Voice: " + ShortError(ex);
            if (!inline) ComposerStatus.Text = voiceError;
            return "";
        }
    }

    // Where the words go: the composer when AgentDeck is in front, otherwise typed into whatever app has focus.
    private async Task DeliverAsync(string text)
    {
        if (text.Length == 0) { ComposerStatus.Text = voiceError ?? "Didn't catch that."; return; }
        ComposerStatus.Text = "";
        if (IsActive)
        {
            AddToComposer();
            Prompt.Focus();
            return;
        }
        var before = new DataObject();
        try
        {
            if (Clipboard.ContainsText()) before.SetText(Clipboard.GetText());
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image) before.SetImage(image);
            if (Clipboard.ContainsFileDropList()) before.SetFileDropList(Clipboard.GetFileDropList());
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            AddToComposer();
            ComposerStatus.Text = "The clipboard is busy, so your words are in the composer.";
            return;
        }
        GlobalKeys.Paste();
        await Task.Delay(600);
        try { if (before.GetFormats().Length > 0) Clipboard.SetDataObject(before, true); } catch (System.Runtime.InteropServices.ExternalException) { }

        void AddToComposer()
        {
            Prompt.Text = Prompt.Text.Length == 0 ? text : Prompt.Text.TrimEnd() + " " + text;
            Prompt.CaretIndex = Prompt.Text.Length;
        }
    }

    // Start or stop dictation from anywhere: the global hotkey, the pill's Stop button, or the mic button.
    internal async void ToggleDictation()
    {
        if (quickChat is { IsActive: true } && quickVoice is not null && (mic is null || quickVoice.Recording))
        {
            _ = quickVoice.ToggleAsync();
            return;
        }
        if (mic is null) { micLatched = true; StartMic(); return; }
        var audio = StopMic();
        if (audio is { Length: > 6400 }) await DeliverAsync(await TranscribeAsync(audio));
    }

    private void MicDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (mic is not null) { ToggleDictation(); return; }
        held.Restart();
        if (!StartMic()) return;
        ((UIElement)sender).CaptureMouse();
        ComposerStatus.Text = "Listening… release to type, or click once to keep listening";
    }

    private async void MicUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ((UIElement)sender).ReleaseMouseCapture();
        if (mic is null) return;
        if (held.ElapsedMilliseconds < 400) { micLatched = true; ComposerStatus.Text = "Listening… click the mic or press Ctrl+Alt+D to stop"; return; }
        if (micLatched) return;
        var audio = StopMic();
        if (audio is { Length: > 6400 }) await DeliverAsync(await TranscribeAsync(audio));
    }

    // Ctrl+Alt+D works in any window while AgentDeck is running.
    private System.Windows.Interop.HwndSource? hotkeySource;
    private void StartGlobalDictation()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        hotkeySource = System.Windows.Interop.HwndSource.FromHwnd(handle);
        hotkeySource.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (msg == 0x0312 && w == 0x4447) { handled = true; ToggleDictation(); }
            if (QuickChatKey(msg, w)) { handled = true; ToggleQuickChat(); }
            return nint.Zero;
        });
        if (!GlobalKeys.Register(handle)) ComposerStatus.Text = "Ctrl+Alt+D is taken by another app, so global dictation is off.";
        if (!GlobalKeys.RegisterQuickChat(handle)) ComposerStatus.Text = "Ctrl+Alt+Space is taken by another app, so quick chat is off.";
        Closed += (_, _) => { GlobalKeys.Unregister(handle); quickChat?.Close(); };
    }

    // Reuse the model across utterances, never the audio or the processor.
    private static readonly SemaphoreSlim whisperGate = new(1, 1);
    private static WhisperFactory? warmWhisper;
    private static readonly System.Threading.Timer whisperIdle = new(_ =>
    {
        if (!whisperGate.Wait(0)) return;
        try { warmWhisper?.Dispose(); warmWhisper = null; }
        finally { whisperGate.Release(); }
    });

    internal static async Task<string> Transcribe(byte[] pcm16)
    {
        var samples = new float[pcm16.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(pcm16, i * 2) / 32768f;
        await whisperGate.WaitAsync();
        try
        {
            whisperIdle.Change(Timeout.Infinite, Timeout.Infinite);
            warmWhisper ??= WhisperFactory.FromPath(VoiceModel);
            using var processor = warmWhisper.CreateBuilder().WithLanguage("en").Build();
            var text = new System.Text.StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples)) text.Append(segment.Text);
            return text.ToString().Trim();
        }
        finally
        {
            whisperIdle.Change(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
            whisperGate.Release();
        }
    }
}
