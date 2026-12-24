using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace AgentDeck;

/// <summary>One place the finder pointed at: the words it looked for, the screen point it gave, and the frame and window it looked at.</summary>
internal sealed record DesktopGuess(string Phrase, int X, int Y, long Frame, DesktopControl.Target? Window, DateTime At);

/// <summary>A press that comes from a guess and that nothing on the PC confirms: what the approval card shows. The person answers it, for this one time.</summary>
internal sealed record GuessedPress(string Phrase, string Action, int X, int Y, string? Control, string Why, BitmapSource? Preview = null, string? Also = null)
{
    public string Title(string app) => $"{Action switch { "double_click" => "Double-click", "right_click" => "Right-click", "drag" => "Drag", _ => "Click" }} what looks like \"{Phrase}\" in {app}?";
    public string Detail(string app) => Describe("App", app, "on the screen", "Windows");
    public string PageDetail(string site) => Describe("Site", site, "in the page", "The page");
    private string Describe(string kind, string app, string place, string source) => $"{kind}: {app}\nLooked for: {Phrase}\nAction: {Action.Replace('_', ' ')} at ({X}, {Y}) {place}\n" +
        $"{source} says this is: {(string.IsNullOrWhiteSpace(Control) ? "nothing with a name" : $"\"{Control}\"")}\n{Why}{(Also is null ? "" : "\nIt also needs your OK because: " + Also)}";
}

/// <summary>
/// Remembers where the finder pointed, for as long as the work goes on. It belongs to the task and its chat, not to a screenshot, so a new picture, a marked
/// or whole-screen one, a fresh list of controls or slightly different coordinates do not make a guess look like something the PC confirmed.
/// </summary>
internal static class DesktopGuesses
{
    private const int Near = 64;            // pixels at 100% scaling: about one toolbar button around the place the finder gave
    private const int PerTask = 40, Tasks = 64;
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(60);
    private static readonly Dictionary<string, List<DesktopGuess>> Known = [];

    // The chat, so coordinates repeated in its next message are still known to be a guess; the task itself when it has no chat.
    private static string Key(WorkspaceSession scope) => scope.ProjectId.Length > 0 ? scope.ProjectId : scope.Id;

    /// <summary>Records the points of one successful look. A look that found nothing records nothing and forgets nothing.</summary>
    internal static void Add(WorkspaceSession scope, string phrase, DesktopControl.Frame frame, (int X, int Y)[] points)
    {
        if (points.Length == 0) return;
        lock (Known)
        {
            if (!Known.TryGetValue(Key(scope), out var list))
            {
                if (Known.Count >= Tasks) Known.Remove(Known.MinBy(k => k.Value.Count == 0 ? DateTime.MinValue : k.Value[^1].At).Key);
                Known[Key(scope)] = list = [];
            }
            foreach (var p in points)
            {
                var (x, y) = DesktopControl.ToScreen(frame, p.X, p.Y);
                list.Add(new(phrase, x, y, frame.Id, frame.Target, DateTime.UtcNow));
            }
            if (list.Count > PerTask) list.RemoveRange(0, list.Count - PerTask);
        }
    }

    internal static DesktopGuess[] Of(WorkspaceSession scope)
    {
        lock (Known) return Known.TryGetValue(Key(scope), out var list) ? [.. list.Where(g => DateTime.UtcNow - g.At < Kept)] : [];
    }

    /// <summary>Why this press needs the person, or null when it has nothing to do with a guess or the control there is positively the thing that was looked for.</summary>
    /// <param name="control">The name of the real control at the point, read from Windows now; null when there is none.</param>
    /// <param name="listed">The control was picked by its number in the list, so only a guess right on top of it counts.</param>
    internal static GuessedPress? Check(WorkspaceSession scope, DesktopControl.Target? target, string action, (int X, int Y) point, string? control, bool listed = false)
    {
        var guesses = Of(scope);
        if (guesses.Length == 0) return null;
        var reach = Near * Math.Max(1, (target?.Dpi ?? 96) / 96.0);
        bool Close((int X, int Y) g) => Math.Abs(g.X - point.X) <= reach && Math.Abs(g.Y - point.Y) <= reach;
        // The newest guess about this place wins. A window that moved took its contents along, so both the old and the moved place count.
        var near = guesses.LastOrDefault(g => Close((g.X, g.Y)) || g.Window is { } w && target?.Handle == w.Handle && Close((g.X + target.Bounds.X - w.Bounds.X, g.Y + target.Bounds.Y - w.Bounds.Y)));
        if (near is not null)
        {
            var why = Doubt(near.Phrase, control);
            return why is null ? null : new(near.Phrase, action, point.X, point.Y, control, why);
        }
        if (listed || !string.IsNullOrWhiteSpace(control)) return null;
        // Somewhere else in the same app, on something without a name: it cannot be told whether the coordinates come from the guess, so the person decides.
        var same = guesses.LastOrDefault(g => g.Window is not { } w || target is null || w.Handle == target.Handle || w.Pid == target.Pid && w.Started == target.Started);
        return same is null ? null : new(same.Phrase, action, point.X, point.Y, null, "The last look here was a guess from the picture, and this place has no name either.");
    }

    /// <summary>Why a press on a guess needs the person, or null when the control's own name confirms it and it is nothing risky.</summary>
    internal static string? Doubt(string phrase, string? control) =>
        DesktopControl.Risky.IsMatch(phrase) || control is not null && DesktopControl.Risky.IsMatch(control) ? "This can send, buy, delete or change something, and the place is a guess from the picture."
            : string.IsNullOrWhiteSpace(control) ? "The place is a guess from the picture. It may be something else."
            : Matches(phrase, control) ? null : "The place is a guess from the picture, and the control there has another name.";

    // Words that say where a thing is or what it looks like, not what it does.
    private static readonly HashSet<string> Filler = [.. ("a an the this that my your of in on at to for from with and or by as is it its top bottom left right upper lower middle center centre corner side edge next near above below under over inside outside " +
        "icon icons button buttons image picture symbol logo thing item control shape shaped looks like looking small large big little tiny round square circle circular rectangular bright dark light " +
        "red blue green yellow orange purple pink white black grey gray first second third last one").Split(' ')];

    // What people call a picture, and the names Windows programs give the same thing. Each line is one meaning.
    private static readonly string[][] Same =
    [
        ["gear", "cog", "cogwheel", "settings", "preferences", "options", "configuration"], ["magnifier", "magnifying", "glass", "search", "find"], ["hamburger", "menu"], ["house", "home"],
        ["cross", "x", "close"], ["plus", "add", "new"], ["floppy", "disk", "save"], ["pencil", "pen", "edit"], ["bell", "notifications", "alerts"], ["printer", "print"], ["arrow", "back", "forward"],
        ["speaker", "volume", "sound", "mute"], ["microphone", "mic"], ["question", "help"], ["refresh", "reload"], ["triangle", "play"], ["star", "favorite", "favourite", "bookmark"], ["person", "profile", "account"],
    ];

    /// <summary>Whether the control's own name says it is what was looked for. At least half of each side's meaningful words must agree: "Settings" is a gear, "Close tab" is not "tab settings".</summary>
    internal static bool Matches(string phrase, string control)
    {
        static string[] Words(string text) => [.. Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{Nd}]+").Select(m => m.Value).Where(w => !Filler.Contains(w)).Distinct()];
        static bool Alike(string a, string b) => a == b || a.Length >= 4 && b.Length >= 4 && Math.Abs(a.Length - b.Length) <= 3 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
            || Same.Any(s => s.Contains(a) && s.Contains(b));
        var (asked, named) = (Words(phrase), Words(control));
        var askedHits = asked.Count(a => named.Any(n => Alike(a, n)));
        var namedHits = named.Count(n => asked.Any(a => Alike(a, n)));
        return askedHits > 0 && askedHits * 2 >= asked.Length && namedHits * 2 >= named.Length;
    }
}
