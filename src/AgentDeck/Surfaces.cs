using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Which surface a request means: AgentDeck's browser or the apps on this PC. The words come first; "this page", "click the gear" and an app's own name
/// are settled by what is open right now. It only chooses among tools: whether an agent may use the screen stays the person's setting.
/// </summary>
internal static partial class Surfaces
{
    /// <summary>What is open: the names of apps with a window, the one in front apart from AgentDeck, and whether AgentDeck's browser shows a page.</summary>
    internal sealed record Scene(string[] Apps, string? Front, bool Page);

    [GeneratedRegex(@"https?://|\b[\w-]+\.(?:com|org|net|io|ai|dev|gov|edu|co|tv|us)\b|\b(?:go|navigate|browse) to\b", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
    [GeneratedRegex(@"\b(?:click|double.?click|right.?click|press|tap|select|hover|drag|scroll|type|toggle|tick|untick|find|locate|point (?:to|at|out)|open|close|hit|switch|turn|read|look at|what(?:'s| is| does)|show me)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Acts();
    [GeneratedRegex(@"\b(?:click|double.?click|right.?click|press|tap|hover|drag)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Presses();
    [GeneratedRegex(@"\bon (?:my|the|this) (?:screen|monitor|desktop)\b|\b(?:in|on|inside) (?:this|that|the|my) (?:(?:open|current|active|other)\s+)+(?:app|application|program|window|game|dialog)\b|\b(?:in|on|inside) (?:this|that) (?:application|program|window|dialog)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Screen();
    [GeneratedRegex(@"\b(?:on|in|from|of) (?:this|the (?:current|open)) (?:web ?)?(?:page|site|tab)\b|\bthis (?:web ?)?page\b", RegexOptions.IgnoreCase)]
    private static partial Regex Page();
    [GeneratedRegex(@"^\s*(?:how (?:do|does|can|to)|explain|describe how|teach me|why)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Asks();
    [GeneratedRegex(@"^(?:google chrome|chrome|microsoft edge|edge|firefox|brave.*|opera.*|vivaldi|arc|agentdeck|windows explorer|explorer)$", RegexOptions.IgnoreCase)]
    private static partial Regex NotNamed();

    /// <summary>The words alone put it on the screen: "the gear on my screen", "gear in this open application".</summary>
    internal static bool OnScreen(string text) => Screen().IsMatch(text) && Acts().IsMatch(text) && !Address().IsMatch(text) && !Asks().IsMatch(text);

    /// <summary>What is open can decide this one, so it is worth looking.</summary>
    internal static bool Depends(TaskNeeds needs, string text) => !needs.Edits && !needs.ImageGeneration && !needs.Desktop && needs.Target == ToolTarget.Embedded
        && Acts().IsMatch(text) && !Address().IsMatch(text) && !Asks().IsMatch(text);

    internal static TaskNeeds Refine(TaskNeeds needs, string text, Scene scene)
    {
        if (!Depends(needs, text)) return needs;
        if (Page().IsMatch(text)) return scene.Page ? needs with { Browser = true } : scene.Front is null ? needs : ToScreen(needs);
        if (scene.Apps.Any(a => a.Length > 3 && !NotNamed().IsMatch(a) && Regex.IsMatch(text, @"\b(?:in|on|inside|from|using) (?:the |my )?" + Regex.Escape(a) + @"\b", RegexOptions.IgnoreCase)) && !needs.Connector) return ToScreen(needs);
        // "Click the gear" names no place at all: it means whatever is showing.
        if (Presses().IsMatch(text) && !needs.Tools) return scene.Page ? needs with { Browser = true } : scene.Front is null ? needs : ToScreen(needs);
        return needs;
    }

    private static TaskNeeds ToScreen(TaskNeeds needs) => needs with { Desktop = true, Vision = true, Browser = false };

    /// <summary>
    /// After several looks in a row that came back empty: the thing may be on the other surface. Names tools this task already has; without them the agent has to ask the person, because
    /// a failed look is no reason for more access.
    /// </summary>
    internal static string Reconsider(string tool, IReadOnlyCollection<string> allowed)
    {
        var page = tool.StartsWith("browser_", StringComparison.Ordinal);
        var other = page ? "computer_elements" : "browser_read";
        var (here, there) = page ? ("this web page", "in an app on the PC") : ("this window", "in AgentDeck's browser");
        return $"\n(Several tries in a row found nothing. Maybe it is not in {here} but {there}. " + (allowed.Contains(other)
            ? $"Check with {other} before trying here again.)"
            : "This task has no tools for that, so do not keep trying: tell the person what you looked at and ask where it is.)");
    }
}
