using System.Text.RegularExpressions;

namespace AgentDeck;

// "Set it up for me": turns a plain role description into a concrete Thinking/Worker pair and connections,
// instead of leaving the agent on Auto (which decides per message and never picks an uncensored model).
internal static class AgentStack
{
    private static readonly Regex NeedsToolsRe = new(@"\b(brows\w*|internet|online|web|connector|connect|apps?|gmail|slack|notion|hubspot|github|push|commit|pull request|terminal|command|deploy|ship|email|e-?mail|sms|text|call|phone|apply|automat\w*|scrap\w*|crawl|post|publish|outreach)\b", RegexOptions.IgnoreCase);
    private static readonly Regex CodingRe = new(@"\b(cod\w*|program\w*|refactor|debug|repo|git|pull request|bug|typescript|python|react|backend|frontend|sql)\b", RegexOptions.IgnoreCase);
    private static readonly Regex RestrictedRe = new(@"\b(uncensor\w*|abliterat\w*|unrestrict\w*|no refus\w*|restricted|black ?hat|jailbroke\w*|nsfw)\b", RegexOptions.IgnoreCase);

    // Returns the stored editor strings for Thinker and Worker, connector ids to add, and a one-line reason.
    internal static (string Thinker, string? Worker, string[] Connections, string Why) Recommend(string role, IReadOnlyList<LocalModel> models, bool hasCodex, bool hasClaude)
    {
        static string Stored(LocalModel m) => m.Label.StartsWith("GGUF · ", StringComparison.Ordinal) ? m.Label : "Ollama · " + m.Label;
        LocalModel? Best(Func<LocalModel, bool> ok) => models.Where(m => m.Completion && ok(m)).OrderByDescending(ModelCatalog.Score).FirstOrDefault();
        var bestUncensored = Best(m => ModelCatalog.Uncensored(m.Name));
        var bestCoder = Best(m => m.Name.Contains("coder", StringComparison.OrdinalIgnoreCase));
        var cloudWorker = hasCodex ? "Codex" : hasClaude ? "Claude" : AgentKit.Auto;

        var restricted = RestrictedRe.IsMatch(role);
        var connections = new List<string>();
        if (Regex.IsMatch(role, @"\b(e-?mails?|inbox(?:es)?)\b", RegexOptions.IgnoreCase)) connections.Add("agentmail");
        if (Regex.IsMatch(role, @"\b(sms|texts?|calls?|phone)\b", RegexOptions.IgnoreCase)) connections.Add("agentphone");
        if (Regex.IsMatch(role, @"\b(connector|apps?|gmail|slack|notion|hubspot|calendar|drive|crm)\b", RegexOptions.IgnoreCase)) connections.Add("composio");
        var add = connections.Distinct().ToArray();

        // Tool-driven agents must have a cloud worker: hosted connectors, GitHub push and the terminal only run on Codex or Claude.
        if (NeedsToolsRe.IsMatch(role))
        {
            var think = restricted && bestUncensored is { } u ? Stored(u) : hasClaude ? "Claude" : cloudWorker;
            var why = restricted && bestUncensored is not null
                ? $"Uncensored thinking on {bestUncensored!.Label}, with {cloudWorker} doing the browsing, connectors and GitHub (only cloud workers can use those)."
                : $"{think} plans and {cloudWorker} does the browsing, connectors, terminal and GitHub.";
            return (think, cloudWorker, add, why);
        }
        if (CodingRe.IsMatch(role))
        {
            var think = restricted && bestUncensored is { } u ? Stored(u) : hasClaude ? "Claude" : bestCoder is { } c ? Stored(c) : AgentKit.Auto;
            var worker = bestCoder is { } bc ? Stored(bc) : null;
            return (think, worker, add, worker is null ? $"{think} for the coding." : $"{think} plans and {bestCoder!.Label} writes the code locally.");
        }
        // Writing, SEO and AEO: one model, no worker.
        if (restricted && bestUncensored is { } un)
            return (Stored(un), null, add, $"Uncensored writing on {un.Label}, no refusals.");
        if (hasClaude || hasCodex)
            return (hasClaude ? "Claude" : "Codex", null, add, $"{(hasClaude ? "Claude" : "Codex")} for the writing and research.");
        if (Best(_ => true) is { } any)
            return (Stored(any), null, add, $"{any.Label} runs locally on this PC.");
        return (AgentKit.Auto, AgentKit.Auto, add, "AgentDeck picks the model per task.");
    }
}

public partial class MainWindow
{
    internal (string Thinker, string? Worker, string[] Connections, string Why) RecommendAgentStack(string role) =>
        AgentStack.Recommend(role, EffectiveRoster().Models, ToolPath.Find("codex") is not null, ToolPath.Find("claude") is not null);
}
