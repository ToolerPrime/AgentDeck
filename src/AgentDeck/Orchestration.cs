using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>How a project runs requests, and its spending limits. Saved per project family under project-run:{id}.</summary>
internal sealed record ProjectRunSettings(string Execution = "Automatic", int MaxCalls = ObjectiveWorkflow.MaxCalls,
    int MaxTokens = ObjectiveWorkflow.MaxReportedTokens, int MaxCloudCalls = 12,
    int AutoContinue = 0); // how many times a run may take the calls and tokens again by itself; cloud calls are never extended

internal static partial class Orchestration
{
    public static readonly string[] Executions = ["Automatic", "Single agent", "Swarm", "Local only", "Hybrid", "Manual"];

    /// <summary>Whether a request goes to the swarm. Automatic, Local only and Hybrid start one only for a request with several
    /// independent parts; everything else keeps the normal single-agent path.</summary>
    public static bool Starts(string execution, string prompt) => execution switch
    {
        "Swarm" or "Manual" => true,
        "Single agent" => false,
        _ => Worthwhile(prompt)
    };

    public static bool Worthwhile(string prompt)
    {
        if (Explicit().IsMatch(prompt)) return true;
        var items = ListItem().Matches(prompt).Count;
        if (items >= 3 && prompt.Length >= 80) return true;
        var kinds = WorkVerb().Matches(prompt.ToLowerInvariant()).Select(m => m.Groups[1].Value[..4]).Distinct().Count();
        return prompt.Length >= 600 && kinds >= 3;
    }

    [GeneratedRegex(@"\b(in parallel|swarm|multiple agents|several agents|team of agents|split (this|it) up|break (this|it) down|decompose)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Explicit();
    [GeneratedRegex(@"^\s*(?:[-*•]|\d+[.)])\s+\S", RegexOptions.Multiline)]
    private static partial Regex ListItem();
    [GeneratedRegex(@"\b(research|investigat|analy[sz]|design|implement|build|test|review|document|compar|benchmark|refactor|audit)")]
    private static partial Regex WorkVerb();
}
