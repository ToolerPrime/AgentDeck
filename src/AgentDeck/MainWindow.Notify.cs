using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace AgentDeck;

internal enum NotifyEvent { Response, Notification, Question, Finished, Calling }

internal sealed record NotifySettings(bool Sounds = true, double Volume = 0.6, bool Flash = true, Dictionary<NotifyEvent, string>? Picks = null)
{
    public static readonly Dictionary<NotifyEvent, string> Defaults = new()
    {
        [NotifyEvent.Response] = "Glass", [NotifyEvent.Notification] = "Pop", [NotifyEvent.Question] = "Rise",
        [NotifyEvent.Finished] = "Bloom", [NotifyEvent.Calling] = "Pulse",
    };

    public string Pick(NotifyEvent e) => Picks?.GetValueOrDefault(e) ?? Defaults[e];
}

// Soft, modern UI sounds synthesized at play time (no audio files): short sine chords with fast attack,
// gentle decay and a touch of shimmer, closer to current phone OS cues than classic Windows beeps.
internal static class Chimes
{
    public static readonly string[] Names = ["Glass", "Pop", "Rise", "Bloom", "Pulse", "None"];

    private static (double Start, double Freq, double Length)[] Notes(string name) => name switch
    {
        "Glass" => [(0, 1318.5, 0.32), (0.07, 1975.5, 0.38)],
        "Pop" => [(0, 880, 0.12), (0.05, 1174.7, 0.16)],
        "Rise" => [(0, 783.99, 0.18), (0.09, 987.77, 0.18), (0.18, 1318.5, 0.34)],
        "Bloom" => [(0, 659.26, 0.5), (0.06, 987.77, 0.5), (0.12, 1318.5, 0.6), (0.2, 1975.5, 0.5)],
        "Pulse" => [(0, 1046.5, 0.16), (0.22, 1046.5, 0.16), (0.5, 1046.5, 0.16), (0.72, 1046.5, 0.16)],
        _ => [],
    };

    public static byte[] Wave(string name, double volume)
    {
        const int rate = 44100;
        var notes = Notes(name);
        var length = notes.Length == 0 ? 0 : notes.Max(n => n.Start + n.Length) + 0.05;
        var samples = new short[(int)(length * rate)];
        for (var i = 0; i < samples.Length; i++)
        {
            var t = (double)i / rate;
            var v = 0.0;
            foreach (var (start, freq, len) in notes)
            {
                var u = t - start;
                if (u < 0 || u > len) continue;
                var envelope = Math.Min(1, u / 0.006) * Math.Exp(-u * 5.5 / len); // 6 ms attack, smooth decay
                v += envelope * (Math.Sin(2 * Math.PI * freq * u) + 0.18 * Math.Sin(2 * Math.PI * freq * 2.01 * u));
            }
            samples[i] = (short)Math.Clamp(v * 0.28 * volume * short.MaxValue, short.MinValue, short.MaxValue);
        }
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8); w.Write(36 + samples.Length * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
        return stream.ToArray();
    }

    public static void Play(string name, double volume)
    {
        if (name == "None" || volume <= 0) return;
        var player = new SoundPlayer(new MemoryStream(Wave(name, volume)));
        player.Play();
    }
}

public partial class MainWindow
{
    internal NotifySettings notify = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags; public uint Count; public uint Timeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    private void LoadNotify() => notify = store.Load("notify", new NotifySettings());

    // Sound plus a taskbar flash when AgentDeck is in the background.
    internal void Notify(NotifyEvent e, string what)
    {
        if (notify.Sounds && Application.Current is not App { IsTestHost: true }) Chimes.Play(notify.Pick(e), notify.Volume);
        if (notify.Flash && !IsActive && new WindowInteropHelper(this).Handle is var handle && handle != IntPtr.Zero)
        {
            var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = 3 | 12, Count = 3 }; // caption+tray until focused
            FlashWindowEx(ref info);
        }
        Log("Notify: " + what);
    }

    private static string EventName(NotifyEvent e) => e switch
    {
        NotifyEvent.Response => "New chat response",
        NotifyEvent.Notification => "New notification",
        NotifyEvent.Question => "Plan or multiple-choice question",
        NotifyEvent.Finished => "Agent finished a task",
        _ => "Agent needs you (approval or call)",
    };

    // The Notifications section in Settings: master switches, volume, and a sound per event with a preview.
    private FrameworkElement[] NotifySettingsUi(out Func<NotifySettings> read)
    {
        var sounds = new CheckBox { Content = "Play sounds", IsChecked = notify.Sounds };
        var flash = new CheckBox { Content = "Flash the taskbar when AgentDeck is in the background", IsChecked = notify.Flash, Margin = new Thickness(0, 6, 0, 0) };
        var volume = new Slider { Minimum = 0, Maximum = 1, Value = notify.Volume, SmallChange = 0.05, LargeChange = 0.1, Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(volume, "Notification volume");
        var picks = new Dictionary<NotifyEvent, ComboBox>();
        var items = new List<FrameworkElement> { sounds, flash, new TextBlock { Text = "Volume", FontSize = 12, Margin = new Thickness(0, 10, 0, 0) }, volume };
        foreach (var e in Enum.GetValues<NotifyEvent>())
        {
            var pick = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = Chimes.Names, SelectedItem = notify.Pick(e), Width = 110 };
            System.Windows.Automation.AutomationProperties.SetName(pick, EventName(e) + " sound");
            var play = new Button { Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Preview",
                Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") } };
            System.Windows.Automation.AutomationProperties.SetName(play, "Preview " + EventName(e));
            play.Click += (_, _) => Chimes.Play(pick.SelectedItem as string ?? "None", volume.Value);
            picks[e] = pick;
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            DockPanel.SetDock(play, Dock.Right);
            DockPanel.SetDock(pick, Dock.Right);
            row.Children.Add(play);
            row.Children.Add(pick);
            row.Children.Add(new TextBlock { Text = EventName(e), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
            items.Add(row);
        }
        read = () => new NotifySettings(sounds.IsChecked == true, volume.Value, flash.IsChecked == true, picks.ToDictionary(p => p.Key, p => p.Value.SelectedItem as string ?? "None"));
        return items.ToArray();
    }
}
