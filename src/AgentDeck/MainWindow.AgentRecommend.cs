using System.Text.RegularExpressions;

namespace AgentDeck;

// "Set it up for me": turns a plain role description into a concrete Thinking/Worker pair and connections,
// instead of leaving the agent on Auto (which decides per message and never picks an uncensored model).
internal static class AgentStack
{
    // Only a cloud agent can do these: hosted connectors (Composio apps, AgentMail/Phone, Higgsfield, Postiz), your own signed-in browser, vision and desktop control.
    private static readonly Regex CloudOnlyRe = new(@"\b(connector|apps?|gmail|slack|notion|hubspot|salesforce|calendar|google drive|crm|higgsfield|postiz|composio|e-?mails?|inbox|sms|texts?|calls?|phone|my (?:browser|chrome|brave|edge(?! (?:functions?|cases?|workers?|runtime|devices?|nodes?|config)))|personal browser|desktop|screenshot|vision)\b", RegexOptions.IgnoreCase);
    // Hermes runs these on a local model: terminal, git, files, the app's own browser, scraping and SEO.
    private static readonly Regex EmbeddedToolsRe = new(@"\b(brows\w*|internet|online|web|github|push|commit|pull request|terminal|command|shell|deploy|ship|git|repo|scrap\w*|crawl|files?|search console|harvest)\b", RegexOptions.IgnoreCase);
    private static readonly Regex CodingRe = new(@"\b(cod\w*|program\w*|refactor|debug|repo|git|pull request|bug|typescript|python|react|backend|frontend|sql)\b", RegexOptions.IgnoreCase);
    private static readonly Regex RestrictedRe = new(@"\b(uncensor\w*|abliterat\w*|unrestrict\w*|no refus\w*|restricted|black ?hat|jailbroke\w*|nsfw)\b", RegexOptions.IgnoreCase);

    // Returns the stored editor strings for Thinker and Worker, connector ids to add, and a one-line reason.
    internal static (string Thinker, string? Worker, string[] Connections, string Why) Recommend(string role, IReadOnlyList<LocalModel> models, bool hasCodex, bool hasClaude)
    {
        static string Stored(LocalModel m) => m.ViaOllama ? "Ollama · " + m.Label : m.Label;
        LocalModel? Best(Func<LocalModel, bool> ok) => models.Where(m => m.Completion && !UsagePreference.PaidApi(m) && ok(m)).OrderByDescending(ModelCatalog.Score).FirstOrDefault();
        var bestUncensored = Best(m => ModelCatalog.Uncensored(m.Name));
        var bestCoder = Best(m => m.Name.Contains("coder", StringComparison.OrdinalIgnoreCase));
        // Hermes drives tools only through an Ollama model that advertises tool use.
        var bestTool = Best(m => m.ViaOllama && m.Capabilities.Contains("tools"));
        var bestUncensoredTool = Best(m => m.ViaOllama && m.Capabilities.Contains("tools") && ModelCatalog.Uncensored(m.Name));
        var cloudWorker = hasCodex ? "Codex" : hasClaude ? "Claude" : AgentKit.Auto;
        var cloudThinker = hasClaude ? "Claude" : hasCodex ? "Codex" : AgentKit.Auto;

        var restricted = RestrictedRe.IsMatch(role);
        var connections = new List<string>();
        if (Regex.IsMatch(role, @"\b(e-?mails?|inbox(?:es)?)\b", RegexOptions.IgnoreCase)) connections.Add("agentmail");
        if (Regex.IsMatch(role, @"\b(sms|texts?|calls?|phone)\b", RegexOptions.IgnoreCase)) connections.Add("agentphone");
        if (Regex.IsMatch(role, @"\b(connector|apps?|gmail|slack|notion|hubspot|calendar|drive|crm)\b", RegexOptions.IgnoreCase)) connections.Add("composio");
        var add = connections.Distinct().ToArray();

        // Hosted connectors, your own signed-in browser, vision or desktop: only a cloud agent can do these.
        if (CloudOnlyRe.IsMatch(role))
        {
            var think = restricted && bestUncensored is { } u ? Stored(u) : cloudThinker;
            var why = restricted && bestUncensored is not null
                ? $"Uncensored thinking on {bestUncensored!.Label}; {cloudWorker} runs the hosted connectors and your own browser (only a cloud agent can)."
                : $"{think} plans and {cloudWorker} runs the hosted connectors, your own browser and anything vision or desktop.";
            return (think, cloudWorker, add, why);
        }
        // Terminal, git, files, the app's own browser and SEO run on a local model through Hermes, no cloud needed.
        if (EmbeddedToolsRe.IsMatch(role))
        {
            var local = restricted ? bestUncensoredTool ?? bestTool : bestTool ?? bestUncensoredTool;
            if (local is { } lt)
                return (Stored(lt), null, add, $"Runs locally on {lt.Label} through Hermes: terminal, git, the app's own browser and SEO, no cloud. Turn on Hermes if it is off.");
            return (restricted && bestUncensored is { } u2 ? Stored(u2) : cloudThinker, cloudWorker, add,
                $"No local tools-capable Ollama model yet, so {cloudWorker} runs the terminal, git and browser. Pull a tools model into Ollama to run it locally through Hermes.");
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
    internal (string Thinker, string? Worker, string[] Connections, string Why) RecommendAgentStack(string role)
    {
        var live = EffectiveRoster(); // signed in and allowed, not merely installed
        return AgentStack.Recommend(role, live.Models, live.Codex, live.Claude);
    }
}
