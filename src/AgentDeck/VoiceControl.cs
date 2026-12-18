using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum VoiceKind { ShowNumbers, HideNumbers, Click, Repeat }
internal sealed record VoiceCommand(VoiceKind Kind, int Number = 0);
/// <summary>One recorded step: the control by its name and type, so a replay finds it again instead of trusting an old number or pixel.</summary>
internal sealed record VoiceStep(string Name, string Type);
/// <summary>Steps said in one window during this voice session. Kept in memory only, never saved, so nothing on screen is stored.</summary>
internal sealed record VoiceWorkflow(int Version, string App, VoiceStep[] Steps)
{
    public const int Format = 1;
}

/// <summary>
/// Spoken desktop control in the style of numbered-control voice tools: "show numbers", "click control 4", "repeat this workflow".
/// Parsing and replay planning only; the window runs each action through DesktopControl.ActAsync, so the same app approval,
/// identity checks, desktop lease and stop apply as for an agent.
/// </summary>
internal static partial class VoiceControl
{
    private static readonly string[] Words = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty"];

    public static VoiceCommand? Parse(string said)
    {
        var text = Regex.Replace(said.ToLowerInvariant(), @"[^\w\s]", " ").Trim();
        text = Regex.Replace(text, @"\s+", " ");
        if (ShowWords().IsMatch(text)) return new(VoiceKind.ShowNumbers);
        if (HideWords().IsMatch(text)) return new(VoiceKind.HideNumbers);
        if (RepeatWords().IsMatch(text)) return new(VoiceKind.Repeat);
        var click = ClickWords().Match(text);
        return click.Success && Number(click.Groups[1].Value) is { } n and > 0 ? new(VoiceKind.Click, n) : null;
    }

    /// <summary>"4", "four", "number four", "twenty one" up to 99.</summary>
    internal static int? Number(string word)
    {
        word = word.Trim();
        if (int.TryParse(word, out var n)) return n;
        var parts = word.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tens = new Dictionary<string, int> { ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90 };
        if (parts.Length == 1) return Array.IndexOf(Words, parts[0]) is var i and >= 0 ? i : tens.TryGetValue(parts[0], out var t) ? t : null;
        if (parts.Length == 2 && tens.TryGetValue(parts[0], out var ten) && Array.IndexOf(Words, parts[1]) is var unit and > 0 and < 10) return ten + unit;
        return null;
    }

    /// <summary>The control for a recorded step among the controls on screen now: one with the same name and type, or a reason to stop.</summary>
    public static (DesktopControl.ElementRef? Match, string? Why) Find(VoiceStep step, DesktopControl.ElementRef[] now)
    {
        if (step.Name.Length == 0) return (null, "that step's control had no name, so it cannot be found again safely.");
        var same = now.Where(e => e.Name == step.Name && e.Type == step.Type && !e.Password).ToArray();
        return same.Length switch
        {
            1 => (same[0], null),
            0 => (null, $"the window no longer has the {step.Type.ToLowerInvariant()} \"{step.Name}\"."),
            _ => (null, $"{same.Length} controls are named \"{step.Name}\" now, and nothing tells them apart."),
        };
    }

    [GeneratedRegex(@"^(show|display) (the )?(numbers|labels|controls)$|^number (the )?controls$")] private static partial Regex ShowWords();
    [GeneratedRegex(@"^(hide|clear|remove) (the )?(numbers|labels)$")] private static partial Regex HideWords();
    [GeneratedRegex(@"^(repeat|redo|replay) (this|that|the) (workflow|steps)$|^do (that|it) again$")] private static partial Regex RepeatWords();
    [GeneratedRegex(@"^(?:click|press|tap|choose|select) (?:on )?(?:control |number |item )?(?:number )?((?:\d+)|(?:[a-z]+(?: [a-z]+)?))$")] private static partial Regex ClickWords();
}
