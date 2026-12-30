using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>The lines of a reply's ```memory block and the saved notes they change. A saved agent keeps them in its MEMORY.md, a project team in its own
/// notes, and a chat without a saved agent in the project's memory. What is worth saving, end dates and taking facts back are adapted from Rakazo
/// (see THIRD_PARTY_NOTICES.md).</summary>
internal static partial class AgentMemory
{
    /// <summary>One fact. Until is the last day it holds. Forget takes a saved fact back.</summary>
    internal sealed record Line(string Text, DateOnly? Until = null, bool Forget = false)
    {
        public override string ToString() => Forget ? "Forgot: " + Text : Until is { } end ? $"{Text} (until {end:yyyy-MM-dd})" : Text;
    }

    // One line: ChatContext takes it out whole.
    internal const string Format = "Keep what will still matter next time: for every new or changed fact about the user, people they know, their work or their decisions, even one mentioned in passing, " +
        "end your reply with one ```memory block, one short line per fact. Start a line with \"until YYYY-MM-DD:\" when it holds only until that day, and write \"forget: \" and the saved text when a saved fact no longer holds. " +
        "No block when nothing is new. Skip one-time details, promises and work still to do. Never save passwords, keys or other secrets. " +
        "Before you say something about the user or an earlier chat is unknown, look in the memory and messages here, then use recall when you have it.";

    internal static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    internal static Line[] Parse(string reply) => MainWindow.MemoryFacts(TextSafety.Clean(reply)).Select(Read).Where(l => l.Text.Length > 0).Take(10).ToArray();

    private static Line Read(string text)
    {
        if (ForgetLead().Match(text) is { Success: true } forget) return new(Bare(text[forget.Length..]).Trim('"', ' '), Forget: true);
        return UntilLead().Match(text) is { Success: true } until && DateOnly.TryParseExact(until.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? new(Bare(text[until.Length..]), day) : new(Bare(text));
    }

    /// <summary>A note without its dash and its date.</summary>
    internal static string Bare(string note) => Stamp().Replace(note.Trim().TrimStart('-', '*', ' '), "") is var text && text.Length > 300 ? text[..300] : text;
    private static string Plain(string note) => Spaces().Replace(Bare(note), " ").TrimEnd('.', ' ').ToLowerInvariant();
    private static DateOnly? End(Match stamp) => DateOnly.TryParseExact(stamp.Groups["end"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>The saved notes that still hold and may go to this model: one from a chat kept on local models never reaches a cloud model.</summary>
    internal static string Shown(string notes, bool cloud, DateOnly today) => string.Join('\n', notes.Split('\n')
        .Where(n => Stamp().Match(n) is not { Success: true } m || !(End(m) < today) && !(cloud && m.Groups["here"].Success)));

    /// <summary>The notes after these lines, and how many changed. A note without a date was typed by the person, so an agent never takes it back, unless own says that agents wrote them all.</summary>
    internal static (string[] Notes, int Changed) Update(string[] notes, Line[] lines, DateOnly today, bool local, bool own = false)
    {
        var now = notes.ToList();
        var changed = 0;
        foreach (var line in lines)
        {
            if (line.Forget)
            {
                var gone = Meant(now.Select(n => own || Stamp().IsMatch(n) ? n : "").ToArray(), line.Text);
                foreach (var i in gone.Reverse()) now.RemoveAt(i);
                changed += gone.Length;
                continue;
            }
            if (line.Until < today) continue;
            var here = local;
            if (now.FindLastIndex(n => Plain(n) == Plain(line.Text)) is >= 0 and var at)
            {
                // Known already. It is written again only with another end, or when a chat that may use a cloud model said it too.
                var stamp = Stamp().Match(now[at]);
                here &= stamp.Groups["here"].Success;
                if (!stamp.Success || End(stamp) == line.Until && stamp.Groups["here"].Success == here) continue;
                now.RemoveAt(at);
            }
            now.Add($"- {line.Text} ({today:yyyy-MM-dd}{(line.Until is { } end ? $", until {end:yyyy-MM-dd}" : "")}{(here ? ", this PC only" : "")})");
            changed++;
        }
        return ([.. now], changed);
    }

    /// <summary>Which saved texts a "forget" line means: the same text, else the only one that holds it or is held by it. Never a guess between several.</summary>
    internal static int[] Meant(IReadOnlyList<string> saved, string asked)
    {
        var want = Plain(asked);
        if (want.Length == 0) return [];
        var all = saved.Select(Plain).ToArray();
        int[] Where(Func<string, bool> fits) => Enumerable.Range(0, all.Length).Where(i => fits(all[i])).ToArray();
        return Where(s => s == want) is { Length: > 0 } same ? same
            : want.Length >= 8 && Where(s => s.Length >= 8 && (s.Contains(want) || want.Contains(s))) is [_] only ? only : [];
    }

    [GeneratedRegex(@"\s*\(\d{4}-\d{2}-\d{2}(?:, until (?<end>\d{4}-\d{2}-\d{2}))?(?<here>, this PC only)?\)\s*$")]
    private static partial Regex Stamp();
    [GeneratedRegex(@"^until (\d{4}-\d{2}-\d{2})\s*[:,]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex UntilLead();
    [GeneratedRegex(@"^forget\s*:\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ForgetLead();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
