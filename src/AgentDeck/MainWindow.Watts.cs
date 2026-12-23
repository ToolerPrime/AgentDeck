using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace AgentDeck;

// Watts on screen: the events that animate him, what clicks on him do, his right-click menu, his dashboard, files dropped on him and recorded voice lines.
public partial class MainWindow
{
    private readonly WattsReducer watts = new();
    private int speeches; // one id per spoken line, so overlapping starts and stops stay balanced

    /// <summary>
    /// Tells Watts what is happening, from any thread. Kinds: listening, thinking, working, speaking-start, speaking-stop (detail: speech id),
    /// approval-open, approval-close (detail: approval id), error, done-verified, done-unverified, idea, sleep, wake, cancel, ack.
    /// Nothing is drawn while he is away; the state is kept, so it shows when he comes back.
    /// </summary>
    internal void WattsEvent(string kind, string? taskId = null, string? detail = null)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => WattsEvent(kind, taskId, detail)); return; }
        var shot = watts.Apply(kind, taskId, detail);
        ShowOrb();
        if (jarvisUi is { Gone: false } ui) ui.Animate(watts.Clip, shot);
        // A voice pack can also say these; without one nothing new is spoken.
        var cue = kind switch { "approval-open" => "approval", "done-verified" => "done", "error" => "blocked", _ => null };
        if (cue is not null && !jarvisAsleep && !jarvisListening && !jarvisWorking && watts.Clip != "speaking") PlayCue(cue);
    }

    // ---- His toolbar picture ----

    private Dictionary<string, BitmapSource>? orbs;
    private bool orbsAsked;

    private async Task LoadOrbsAsync()
    {
        if (orbsAsked) return;
        orbsAsked = true;
        try { orbs = await Task.Run(() => WattsArt.Icons(WattsArt.Folder)); }
        catch (Exception ex)
        {
            App.LogError(new InvalidDataException("Watts's toolbar pictures: " + ex.Message, ex));
            JarvisOrb.Source = WattsArt.Face; // inside the exe, so always there
            return;
        }
        ShowOrb();
    }

    /// <summary>The round picture for what he is doing. A new one fades in over the old one, so the button is never empty.</summary>
    private void ShowOrb()
    {
        if (orbs is null || orbs[Watts.Orb(watts.Button)] is var next && ReferenceEquals(JarvisOrb.Source, next)) return;
        JarvisOrbBefore.Source = JarvisOrb.Source;
        JarvisOrb.Source = next;
        if (JarvisOrbBefore.Source is null || !SystemParameters.ClientAreaAnimation) { JarvisOrbBefore.Source = null; return; }
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => { if (ReferenceEquals(JarvisOrb.Source, next)) JarvisOrbBefore.Source = null; };
        JarvisOrb.BeginAnimation(OpacityProperty, fade);
    }

    private void PlayCue(string cue)
    {
        if (settings.Jarvis && VoicePack.Pick(settings.VoicePackDir, cue) is not null) _ = SayAsync("", show: false, cue: cue);
    }

    /// <summary>A recording as Kokoro-shaped PCM, or null so the line is spoken instead.</summary>
    internal static byte[]? Recorded(VoicePack.Line line)
    {
        if (line.Wav is null) return null;
        try { return ToKokoroPcm(File.ReadAllBytes(line.Wav)) is { Length: > 0 } pcm ? pcm : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException) { return null; }
    }

    /// <summary>How a run ended, for Watts: only a result AgentDeck checked itself is celebrated.</summary>
    internal static string EndOf(string status, bool verified) => status switch
    {
        "Completed" => verified ? "done-verified" : "done-unverified",
        "Failed" or "Timed out" => "error",
        "Stopped" or "Cancelled or timed out" => "cancel",
        _ => "done-unverified",
    };

    private void WireWatts(WattsCompanion ui)
    {
        ui.Stated = state => WattsEvent(state switch { "Listening" => "listening", "Thinking" => "thinking", "Working" => "working", _ => "rest" }, null, null);
        ui.Talk = () => Wake(null);
        ui.Interrupt = InterruptWatts;
        ui.Speaking = () => watts.Speaking;
        ui.Expand = OpenDashboard;
        ui.Menu = WattsMenu;
        ui.Dropped = WattsDrop;
        ui.LoadPlaces = () => store.Load("watts-places", new WattsPlaces());
        ui.SavePlaces = places => store.Save("watts-places", places);
        ui.SaveSize = size => { settings = settings with { WattsSize = size }; store.Save("settings", settings); };
        LookOfWatts(ui);
        ui.Animate(watts.Clip, null);
    }

    private void LookOfWatts(WattsCompanion ui)
    {
        ui.Stay = settings.WattsStay;
        ui.Look(settings.WattsSize, settings.WattsCompact, settings.WattsTop, settings.WattsBubbles);
    }

    private void InterruptWatts()
    {
        StopVoice();
        if (jarvisUi is not { Gone: false } ui) return;
        ui.State(jarvisWorking ? "Thinking" : "Standing by");
        if (!jarvisWorking) ui.HideSoon();
    }

    /// <summary>The full view. There is still one Watts: the character hands over to it and comes back when it closes.</summary>
    private void OpenDashboard()
    {
        var ui = ShowJarvis();
        if (ui.Dashboard is { } open) { open.Activate(); return; }
        if (ui.Covered) return;
        var panel = new JarvisPanel(WebEnvironment(), () => { if (watts.Speaking) InterruptWatts(); else Wake(null); }, () => JarvisSleep(!jarvisAsleep), JarvisMenu,
            () => { RestoreFromTray(); EditSettings("Watts"); }, () => ui.Open(null), ui.TranscriptText,
            text => AddEntry(new Entry("AgentDeck \u00B7 Voice", "Voice call transcript:\n\n" + text, [])))
        {
            Menu = WattsMenu, Interrupt = InterruptWatts, Dropped = WattsDrop, Failed = ui.Note,
            LoadPlaces = () => store.Load("watts-dashboard-places", new WattsPlaces()), SavePlaces = places => store.Save("watts-dashboard-places", places),
        };
        ui.Open(panel);
        panel.Show();
        panel.ToggleFullScreen();
    }

    private void StopEverything()
    {
        screenControlStop?.Cancel();
        StopRun(project?.Id);
        StopVoiceControl();
        StopVoice();
        stopListening?.Invoke();
        WattsEvent("cancel");
        if (jarvisUi is { Gone: false } ui) { ui.State("Standing by"); ui.HideSoon(); }
    }

    private void WattsMenu()
    {
        if (jarvisUi is not { Gone: false } ui) return;
        System.Windows.Window view = ui.Dashboard is { } open ? open : ui;
        var menu = new ContextMenu { PlacementTarget = view, Placement = PlacementMode.MousePoint };
        void Add(string header, Action run, bool check = false)
        {
            var item = new MenuItem { Header = header, IsChecked = check };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        void Keep(Settings next) { settings = next; store.Save("settings", settings); LookOfWatts(ui); }
        Add("Talk", () => Wake(null));
        Add("Stop", StopEverything);
        Add(jarvisAsleep ? "Wake microphone" : "Sleep microphone", () => JarvisSleep(!jarvisAsleep));
        if (ui.Dashboard is null) Add("Open dashboard", OpenDashboard); else Add("Close dashboard", () => ui.Dashboard?.Close());
        menu.Items.Add(new Separator());
        Add(settings.WattsCompact ? "Full character" : "Compact orb", () => Keep(settings with { WattsCompact = !settings.WattsCompact }));
        Add("Keep on screen", () => { Keep(settings with { WattsStay = !settings.WattsStay }); ui.Summoned = false; ui.HideSoon(); }, settings.WattsStay);
        Add("Always on top", () => Keep(settings with { WattsTop = !settings.WattsTop }), settings.WattsTop);
        Add("Speech bubbles", () => Keep(settings with { WattsBubbles = !settings.WattsBubbles }), settings.WattsBubbles);
        Add("Reset size and place", () => { store.Save("watts-places", new WattsPlaces()); Keep(settings with { WattsSize = WattsCompanion.Normal }); ui.Position(); });
        Add("Also wake on just \u201CWatts\u201D", () => { Keep(settings with { WattsBareWake = !settings.WattsBareWake }); ApplyJarvis(); }, settings.WattsBareWake);
        Add("Voice pack folder\u2026", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Folder with your recorded lines and manifest.json" };
            if (dialog.ShowDialog() != true) return;
            Keep(settings with { VoicePackDir = dialog.FolderName });
            var found = VoicePack.Cues.Count(c => VoicePack.Pick(dialog.FolderName, c, _ => 0)?.Wav is not null);
            ComposerStatus.Text = $"Voice pack set: {found} of {VoicePack.Cues.Length} lines are recorded. The rest use the normal voice.";
        });
        if (settings.VoicePackDir is not null) Add("Stop using the voice pack", () => Keep(settings with { VoicePackDir = null }));
        menu.Items.Add(new Separator());
        Add("Open chat", () => { RestoreFromTray(); OpenJarvisChat(""); });
        Add("Settings\u2026", () => { RestoreFromTray(); EditSettings("Watts"); });
        Add("Hide", ui.Close);
        ui.Hold(); // he must not leave under an open menu
        menu.Closed += (_, _) => ui.Release();
        view.Activate(); // otherwise a click elsewhere does not close the menu
        menu.IsOpen = true;
    }

    // Dropped files are staged in the message box like a drop on the main window. Nothing is opened, run or sent.
    private void WattsDrop(string[] paths)
    {
        if (paths.Length == 0) return;
        var before = draft.Count;
        ImportFiles(paths);
        var added = draft.Count - before;
        var note = added == 0 ? "Nothing was attached. The reason is in AgentDeck's status line."
            : $"Attached {added} {(added == 1 ? "file" : "files")} to the message box in {project?.Name ?? "the open chat"}. Nothing was sent.";
        if (added > 0 && ComposerStatus.Text.Length == 0) ComposerStatus.Text = note;
        jarvisUi?.Note(note);
    }

    // Settings, Watts: how he looks on the desktop. Each choice counts at once, like the rest of that page.
    private System.Windows.UIElement[] WattsOnScreen()
    {
        void Keep(Settings next) { settings = next; store.Save("settings", settings); if (jarvisUi is { Gone: false } ui) LookOfWatts(ui); }
        CheckBox Box(string label, bool on, Func<Settings, bool, Settings> change)
        {
            var box = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = System.Windows.TextWrapping.Wrap }, IsChecked = on };
            box.Click += (_, _) => Keep(change(settings, box.IsChecked == true));
            return box;
        }
        var label = new TextBlock();
        void Label(double height) => label.Text = $"Size: {height:0}";
        Label(settings.WattsSize);
        var size = new Slider { Minimum = WattsCompanion.Smallest, Maximum = WattsCompanion.Largest, SmallChange = 12, LargeChange = 48, Value = settings.WattsSize, Margin = new System.Windows.Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(size, "Watts's size");
        size.ValueChanged += (_, e) => { Label(e.NewValue); Keep(settings with { WattsSize = Math.Round(e.NewValue) }); };
        return
        [
            Muted("Click the Watts button to bring him up. Click him to talk or to cut him off, drag to move, scroll to resize, double-click for the dashboard, right-click for the rest."),
            label, size,
            Box("Keep him on screen, also after a restart", settings.WattsStay, (s, on) => s with { WattsStay = on }),
            Box("Keep him above other windows", settings.WattsTop, (s, on) => s with { WattsTop = on }),
            Box("Show what is said in a speech bubble", settings.WattsBubbles, (s, on) => s with { WattsBubbles = on }),
            Box("Show the small orb instead of the character", settings.WattsCompact, (s, on) => s with { WattsCompact = on }),
        ];
    }
}
