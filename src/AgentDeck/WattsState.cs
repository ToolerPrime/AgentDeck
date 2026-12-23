using System.IO;

namespace AgentDeck;

// Watts is the one assistant. Jarvis (voice and HUD) and Ultron (the engine with the tools) are what he is made of: code, saved keys and chat ids keep
// those names, people only see Watts. "Jarvis" and "Ultron" still work as names to call him by.
// No WPF types here: the animation state and the window position rules are unit tested.
internal static class Watts
{
    public const string Name = "Watts";
    /// <summary>An engine or a thinking model choice as people see it.</summary>
    public static string Shown(string engine) => engine == "Ultron" ? Name : engine;
    public static string Shown(Agent engine) => Shown(engine.ToString());

    private static readonly string[] Art = ["watts.png", "clips.js", "player.js"];
    internal static readonly string[] Orbs = ["watts-idle.png", "watts-listening.png", "watts-thinking.png"];

    /// <summary>Art files missing from the HUD folder. The HUD then keeps its old look.</summary>
    internal static string[] Missing(string hudFolder) => Art.Concat(Orbs).Where(f => !File.Exists(Path.Combine(hudFolder, "Watts", f))).ToArray();

    /// <summary>Where the window goes, in physical pixels: the last monitor used if it is still there, else the first (primary) one; never off screen.</summary>
    internal static (string Monitor, int X, int Y) Place(WattsPlaces? saved, IReadOnlyList<WattsMonitor> monitors, int width, int height)
    {
        var monitor = monitors.FirstOrDefault(m => m.Name == saved?.Last) ?? monitors[0];
        var (x, y) = saved?.At is { } at && at.TryGetValue(monitor.Name, out var p) && p is { Length: 2 }
            ? (monitor.X + p[0], monitor.Y + p[1])
            : (monitor.X + monitor.Width - width - 16, monitor.Y + monitor.Height - height - 16);
        return (monitor.Name, Math.Clamp(x, monitor.X, monitor.X + Math.Max(0, monitor.Width - width)), Math.Clamp(y, monitor.Y, monitor.Y + Math.Max(0, monitor.Height - height)));
    }

    /// <summary>A window dropped near an edge of its monitor sticks to it; one dropped outside comes back in.</summary>
    internal static (int X, int Y) Snap(int x, int y, int width, int height, WattsMonitor monitor, int near = 24)
    {
        static int Edge(int value, int low, int high, int near) => value <= low + near ? low : value >= high - near ? Math.Max(low, high) : value;
        return (Edge(x, monitor.X, monitor.X + monitor.Width - width, near), Edge(y, monitor.Y, monitor.Y + monitor.Height - height, near));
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

    public string Clip => asleep ? "sleep" : approvals.Count > 0 ? "approval" : error ? "error" : speaking > 0 || speeches.Count > 0 ? "speaking"
        : listening ? "listening" : working ? "working" : thinking ? "thinking" : "idle";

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
