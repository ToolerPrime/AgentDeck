using System.IO;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentDeck;

// Watts, the face of Jarvis in the HUD: the events that animate him, his right-click menu, files dropped on him and recorded voice lines.
public partial class MainWindow
{
    private readonly WattsReducer watts = new();
    private int speeches; // one id per spoken line, so overlapping starts and stops stay balanced

    /// <summary>
    /// Tells Watts what is happening, from any thread. Kinds: listening, thinking, working, speaking-start, speaking-stop (detail: speech id),
    /// approval-open, approval-close (detail: approval id), error, done-verified, done-unverified, idea, sleep, wake, cancel, ack.
    /// Nothing is drawn while the HUD is closed; the state is kept, so it shows when the HUD opens.
    /// </summary>
    internal void WattsEvent(string kind, string? taskId = null, string? detail = null)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => WattsEvent(kind, taskId, detail)); return; }
        var shot = watts.Apply(kind, taskId, detail);
        if (jarvisUi is { Gone: false } ui) ui.Animate(watts.Clip, shot);
        // A voice pack can also say these; without one nothing new is spoken.
        var cue = kind switch { "approval-open" => "approval", "done-verified" => "done", "error" => "blocked", _ => null };
        if (cue is not null && !jarvisAsleep && !jarvisListening && !jarvisWorking && watts.Clip != "speaking") PlayCue(cue);
    }

    private void PlayCue(string cue)
    {
        if (settings.Jarvis && VoicePack.Pick(settings.VoicePackDir, cue) is not null) _ = SayAsync("", who: "Jarvis", show: false, cue: cue);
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

    // Everything the HUD needs besides what its constructor takes.
    private void WireWatts(JarvisPanel ui)
    {
        ui.Stated = state => WattsEvent(state switch { "Listening" => "listening", "Thinking" => "thinking", "Working" => "working", _ => "rest" }, null, null);
        ui.Menu = WattsMenu;
        ui.Interrupt = () =>
        {
            StopVoice();
            ui.State(jarvisWorking ? "Thinking" : "Standing by");
            if (!jarvisWorking) ui.HideSoon();
        };
        ui.Dropped = WattsDrop;
        ui.LoadPlaces = () => store.Load("watts-places", new WattsPlaces());
        ui.SavePlaces = places => store.Save("watts-places", places);
        ui.Stay = settings.WattsStay;
        ui.Compact(settings.WattsCompact);
        ui.Animate(watts.Clip, null);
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
        var menu = new ContextMenu { PlacementTarget = ui, Placement = PlacementMode.MousePoint };
        void Add(string header, Action run, bool check = false)
        {
            var item = new MenuItem { Header = header, IsChecked = check };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        void Keep(Settings next) { settings = next; store.Save("settings", settings); }
        Add("Talk", () => Wake(null, speaker));
        Add("Stop", StopEverything);
        Add(jarvisAsleep ? "Wake microphone" : "Sleep microphone", () => JarvisSleep(!jarvisAsleep));
        menu.Items.Add(new Separator());
        Add(settings.WattsCompact ? "Full character" : "Compact orb", () => { Keep(settings with { WattsCompact = !settings.WattsCompact }); ui.Compact(settings.WattsCompact); });
        Add("Keep on screen", () => { Keep(settings with { WattsStay = !settings.WattsStay }); ui.Stay = settings.WattsStay; }, settings.WattsStay);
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
        Add("Settings\u2026", () => { RestoreFromTray(); EditSettings("Jarvis"); });
        Add("Hide", ui.Close);
        ui.Hold(); // the HUD must not close under an open menu
        menu.Closed += (_, _) => ui.Release();
        ui.Activate(); // otherwise a click elsewhere does not close the menu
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
}
