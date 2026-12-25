using System.IO;
using System.Text.Json;

namespace AgentDeck;

// Watts is the one assistant. Jarvis (voice and HUD) and Ultron (the engine with the tools) are what he is made of: code, saved keys and chat ids keep
// those names, people only see Watts. "Jarvis" and "Ultron" still work as names to call him by.
// No WPF types here: the animation state and the window position rules are unit tested.
internal static class Watts
{
    public const string Name = "Watts";
    /// <summary>An engine or a thinking model choice as people see it.</summary>
    public static string Shown(string engine) => engine switch { "Ultron" => Name, "Acp" => "Added agents", _ => engine };
    public static string Shown(Agent engine) => engine == Agent.Acp && AcpClient.Picked.Value is { } pick ? pick.Agent.Name : Shown(engine.ToString());

    private static readonly string[] Art = ["watts.png", "clips.js", "player.js"];
    internal static readonly string[] Orbs = ["watts-idle.png", "watts-listening.png", "watts-thinking.png"];

    /// <summary>The round picture for a clip: standby, listening, or busy. Used by the toolbar and by the small orb.</summary>
    internal static string Orb(string clip) => clip switch { "listening" => "listening", "thinking" or "working" => "thinking", _ => "idle" };

    /// <summary>Art files missing from the HUD folder. He then shows as a still face and says so.</summary>
    internal static string[] Missing(string hudFolder) => Art.Concat(Orbs).Where(f => !File.Exists(Path.Combine(hudFolder, "Watts", f))).ToArray();

    /// <summary>Where the window goes, in physical pixels: the last monitor used if it is still there, else the first (primary) one; never off screen.</summary>
    internal static (string Monitor, int X, int Y) Place(WattsPlaces? saved, IReadOnlyList<WattsMonitor> monitors, int width, int height)
    {
        var monitor = monitors.FirstOrDefault(m => m.Name == saved?.Last) ?? monitors[0];
        var (x, y) = saved?.At is { } at && at.TryGetValue(monitor.Name, out var p) && p is { Length: 2 }
            ? (monitor.X + p[0], monitor.Y + p[1])
            : (monitor.X + monitor.Width - width - 16, monitor.Y + monitor.Height - height - 16);
        (x, y) = Inside(x, y, width, height, monitor);
        return (monitor.Name, x, y);
    }

    internal static (int X, int Y) Inside(int x, int y, int width, int height, WattsMonitor monitor) =>
        (Math.Clamp(x, monitor.X, monitor.X + Math.Max(0, monitor.Width - width)), Math.Clamp(y, monitor.Y, monitor.Y + Math.Max(0, monitor.Height - height)));

    /// <summary>A window dropped near an edge of its monitor sticks to it; one dropped outside comes back in.</summary>
    internal static (int X, int Y) Snap(int x, int y, int width, int height, WattsMonitor monitor, int near = 24)
    {
        static int Edge(int value, int low, int high, int near) => value <= low + near ? low : value >= high - near ? Math.Max(low, high) : value;
        return (Edge(x, monitor.X, monitor.X + monitor.Width - width, near), Edge(y, monitor.Y, monitor.Y + monitor.Height - height, near));
    }
}

/// <summary>One animation: where it starts in the sheet, how long each frame stays, and whether it repeats.</summary>
internal sealed record WattsClip(int Start, int Count, int[] Ms, bool Loop);

/// <summary>Jarvis\Watts\clips.js, the one list of his animations, shared by the dashboard page and the floating window.</summary>
internal sealed record WattsClips(string Sheet, int Width, int Height, int Columns, Dictionary<string, WattsClip> Clips)
{
    internal static readonly string[] Needed = ["idle", "listening", "thinking", "speaking", "working", "idea", "success", "approval", "error", "sleep"];
    public int Frames => Clips.Values.Max(c => c.Start + c.Count);

    internal static WattsClips Read(string hudFolder)
    {
        var text = File.ReadAllText(Path.Combine(hudFolder, "Watts", "clips.js"));
        int from = text.IndexOf('{'), to = text.LastIndexOf('}');
        var data = from < 0 || to < from ? null : JsonSerializer.Deserialize<WattsClips>(text.AsSpan(from, to - from + 1), JsonSerializerOptions.Web);
        if (data is not { Sheet.Length: > 0, Width: > 0, Height: > 0, Columns: > 0, Clips: not null }
            || Needed.Any(n => !data.Clips.TryGetValue(n, out var c) || c is not { Start: >= 0, Count: > 0, Ms: not null } || c.Ms.Length != c.Count || c.Ms.Any(ms => ms <= 0)))
            throw new InvalidDataException("clips.js does not describe all of Watts's animations.");
        return data;
    }
}

/// <summary>Which frame shows, by the same rules as player.js and hud.html: a one-shot plays over the current clip once, then the latest clip goes on.</summary>
internal sealed class WattsFilm(WattsClips clips)
{
    private string clip = "idle";
    private string? shot;
    private int at;
    public string Showing => shot ?? clip;
    private WattsClip Now => clips.Clips[Showing];

    /// <summary>The frame in the sheet. With motion reduced: the middle one, and it stays.</summary>
    public int Frame(bool still = false) => Now.Start + (still ? Now.Count / 2 : at);

    /// <summary>How long this frame stays, in milliseconds; null when nothing more will change.</summary>
    public int? Wait => shot is null && !Now.Loop && at == Now.Count - 1 ? null : Now.Ms[at];

    public void Play(string next, string? once = null)
    {
        if (!clips.Clips.ContainsKey(next)) return;
        var before = Showing;
        clip = next;
        if (next is "sleep" or "approval" or "error" or "listening") shot = null; // these must not be covered up
        else if (once is not null && clips.Clips.ContainsKey(once)) { shot = once; at = 0; }
        if (Showing != before) at = 0;
    }

    /// <summary>Ends a one-shot now, for when nobody can see it.</summary>
    public void Cut() { if (shot is not null) { shot = null; at = 0; } }

    public void Next()
    {
        if (at + 1 < Now.Count) at++;
        else if (shot is not null) { shot = null; at = 0; }
        else if (Now.Loop) at = 0;
    }
}

internal sealed record WattsMonitor(string Name, int X, int Y, int Width, int Height); // the working area
internal sealed record WattsPlaces(string? Last = null, Dictionary<string, int[]>? At = null); // offsets inside each monitor

/// <summary>
/// Host events in, the clip to show out. Kinds: listening, thinking, working, speaking-start, speaking-stop (detail: speech id),
/// approval-open, approval-close (detail: approval id), error, done-verified, done-unverified, idea, sleep, wake, cancel, ack,
/// and rest (nothing going on; finishes no task). Approval and error are latched; unknown kinds change nothing.
/// </summary>
internal sealed class WattsReducer
{
    private readonly HashSet<string> approvals = [], speeches = [], finished = [], superseded = [];
    private bool asleep, listening, thinking, working, error;
    private int speaking;
    private string? task;
    private long last;
    private (string, string?, string?) previous;

    public string Clip => asleep ? "sleep" : approvals.Count > 0 ? "approval" : error ? "error" : Speaking ? "speaking"
        : listening ? "listening" : working ? "working" : thinking ? "thinking" : "idle";

    /// <summary>For the toolbar: muted, he sleeps on screen, but the button still shows that typed work is going on.</summary>
    public string Button => asleep && (working || thinking) ? "working" : Clip;

    /// <summary>He is talking, whatever else he shows: muted or waiting for an approval he can still read something out.</summary>
    public bool Speaking => speaking > 0 || speeches.Count > 0;

    /// <summary>Applies one event and returns the one-shot clip to play over <see cref="Clip"/>, or null.</summary>
    public string? Apply(string? kind, string? taskId = null, string? detail = null, long sequence = 0)
    {
        if (kind is null || sequence > 0 && sequence <= last) return null;
        if (sequence > 0) last = sequence;
        var key = (kind, taskId, detail);
        if (key == previous && !kind.StartsWith("speaking-", StringComparison.Ordinal)) return null;
        previous = key;
        if (kind == "approval-close") { approvals.Remove(detail ?? taskId ?? ""); return null; }
        // A task that finished says nothing more. One that a newer task replaced can still ask for approval.
        if (taskId is not null && (finished.Contains(taskId) || kind != "approval-open" && superseded.Contains(taskId))) return null;
        var fresh = false;
        if (kind is "listening" or "thinking" or "working" && taskId is not null && taskId != task)
        {
            if (task is not null) superseded.Add(task);
            (task, fresh) = (taskId, true);
        }
        switch (kind)
        {
            case "listening": (listening, thinking, working, error) = (true, false, false, false); break;
            case "thinking": (listening, thinking, working) = (false, true, false); if (fresh) error = false; break;
            case "working": (listening, working) = (false, true); if (fresh) error = false; break;
            case "speaking-start": if (detail is null) speaking++; else speeches.Add(detail); break;
            case "speaking-stop": if (detail is null) speaking = Math.Max(0, speaking - 1); else speeches.Remove(detail); break;
            case "approval-open": approvals.Add(detail ?? taskId ?? ""); break;
            case "error": (listening, thinking, working, error) = (false, false, false, true); break;
            case "rest": (listening, thinking, working) = (false, false, false); break;
            case "done-verified" or "done-unverified" or "cancel":
                (listening, thinking, working) = (false, false, false);
                if (taskId is not null) finished.Add(taskId);
                if (kind == "cancel") { speaking = 0; speeches.Clear(); }
                break;
            case "ack": error = false; break;
            case "sleep": asleep = true; break;
            case "wake": asleep = false; break;
        }
        var shot = kind == "done-verified" ? "success" : kind == "idea" ? "idea" : null;
        return Clip is "sleep" or "approval" or "error" ? null : shot;
    }
}
