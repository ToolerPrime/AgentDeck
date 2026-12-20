using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Keep popup dictation local to this draft, even when focus changes while Whisper is working.
internal sealed class QuickVoice
{
    private readonly TextBox input;
    private readonly Button talk, send;
    private readonly TextBlock status;
    private readonly Func<bool> start;
    private readonly Func<byte[]?> stop;
    private readonly Func<byte[], Task<string>> recognize;
    private int generation;
    private bool processing, sending;
    public bool Recording { get; private set; }
    public bool Sending { set { sending = value; Refresh(); } }

    public QuickVoice(TextBox input, Button talk, Button send, TextBlock status,
        Func<bool> start, Func<byte[]?> stop, Func<byte[], Task<string>> recognize)
    {
        this.input = input;
        this.talk = talk;
        this.send = send;
        this.status = status;
        this.start = start;
        this.stop = stop;
        this.recognize = recognize;
        talk.Click += async (_, _) => await ToggleAsync();
        input.TextChanged += (_, _) => Refresh();
        Refresh();
    }

    private void Refresh()
    {
        talk.IsEnabled = !sending && !processing;
        input.IsReadOnly = sending;
        send.IsEnabled = !sending && !Recording && !processing && !string.IsNullOrWhiteSpace(input.Text);
        send.Opacity = send.IsEnabled ? 1 : 0.4;
        var label = Recording ? "Stop voice typing" : "Start voice typing";
        talk.Content = Recording ? "\uE71A" : "\uE720";
        talk.ToolTip = label + " (Ctrl+Alt+D)";
        AutomationProperties.SetName(talk, label);
        if (Recording) talk.Foreground = Brushes.OrangeRed;
        else talk.ClearValue(Control.ForegroundProperty);
    }

    private void Show(string message)
    {
        status.Text = message;
        status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    public void Cancel()
    {
        generation++;
        if (Recording) stop();
        Recording = processing = false;
        Show("");
    }

    public async Task ToggleAsync()
    {
        if (processing || sending) return;
        if (!Recording)
        {
            Recording = start();
            Show(Recording ? "Listening… click stop or press Enter to review." : "Microphone unavailable. Check access or stop other dictation.");
            input.Focus();
            return;
        }
        Recording = false;
        var token = ++generation;
        processing = true;
        try
        {
            var audio = stop();
            if (audio is not { Length: > 6400 }) { Show("Recording too short. Try again."); return; }
            Show(File.Exists(MainWindow.VoiceModel) ? "Transcribing on this PC…" : "Setting up voice typing (about 140 MB)…");
            var words = (await recognize(audio)).Trim();
            if (generation != token) return;
            if (words.Length == 0) { Show("No words recognized. Check the microphone and try again."); return; }
            var prefix = input.Text.Length > 0 && !char.IsWhiteSpace(input.Text[^1]) ? " " : "";
            input.AppendText(prefix + words);
            input.CaretIndex = input.Text.Length;
            input.ScrollToEnd();
            Show("");
        }
        catch (Exception) { if (generation == token) Show("Voice typing failed. Check the microphone and try again."); }
        finally
        {
            if (generation == token)
            {
                processing = false;
                Refresh();
                input.Focus();
            }
        }
    }
}
