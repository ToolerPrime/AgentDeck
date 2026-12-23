using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum Tier { Light, Standard, Heavy }

/// <summary>One routing decision: how hard the task is, which model size and effort that needs, and how terse the answer should be.</summary>
internal sealed record SmartPlan(Tier Tier, string Source, bool Mechanical, string? ClaudeModel, string CodexEffort, string Style, bool Aggressive = false, bool Private = false, bool Script = false, string? CodexModel = null)
{
    public string Describe() => $"{Tier} task ({Source}) · Claude {ClaudeModel ?? "default"} · Codex {CodexModel ?? "default"} {CodexEffort} effort · {Style} output" + (Private ? " · private data" : "") + (Script ? " · code mode" : "");
}

internal static class Smart
{
    public const string SmartMode = "Smart (Jev)", TokenMax = "Token-max";
    public static readonly string[] OutputStyles = ["Auto", "Terse", "Normal", "Detailed"];

    // Set per run in Submit; Coordinator.ExecuteAsync reads it. Null means plain routing, nothing changes.
    public static readonly AsyncLocal<SmartPlan?> Current = new();

    // ponytail: capability floor per tier is my own judgment, not a benchmark lookup. One table, edit here when a model proves weak or strong.
    // Light work (summaries, formatting, small edits) is within every size; Heavy (multi-file design, debugging) keeps the largest.
    static readonly string[] ClaudeBySize = ["haiku", "sonnet", "opus"];
    static readonly string[] EffortBySize = ["low", "medium", "high"];
    // Codex used its own config default (gpt-6.3-astra, the largest) for every task, even "how are you". Size it like Claude.
    // shortcut: ids from Codex's model list on 2026-12-17; update when OpenAI renames them.
    static readonly string[] CodexBySize = ["gpt-6-luna", "gpt-6.2-sol", "gpt-6.3-astra"];
    public static readonly string[] Efforts = ["Auto", "Low", "Medium", "High", "Max"];

    /// <summary>How many agents may work at once (objective workers, swarm members) at the chosen effort. Auto keeps the Settings number.</summary>
    public static int Agents(Settings s, int auto) => s.Effort switch { "Low" => 1, "Medium" => 2, "High" => 3, "Max" => 4, _ => auto };

    // Whole words only, and no bare "security": "social security" and "immigrate" are everyday questions.
    static readonly Regex HeavyWords = new(@"\b(refactor\w*|architect\w*|debug\w*|investigat(e\w*|ing|ion)|migrat\w*|security (review|audit|flaw|hole)\w*|vulnerabilit\w*|race condition|root cause|system design|multi-file|end to end|performance bottleneck)", RegexOptions.IgnoreCase);
    // Jev is called on TypeSafe's own API (api.typesafe.ai) through Jev.cs. The key comes from Settings > API keys, or the TYPESAFE_API_KEY environment variable.
    public static bool JevReady => Jev.Ready;

    public static bool Active(Settings s) => s.Mode is SmartMode or TokenMax;

    public static async Task<SmartPlan> PlanAsync(Settings s, string prompt, bool vision, CancellationToken ct)
    {
        var (tier, source, mechanical) = Heuristic(prompt);
        bool privateData = false, script = false;
        if (s.JevRouting && JevReady)
            try
            {
                var root = await JevAsync(prompt, s, ct);
                (privateData, script) = ParseFlags(root, s);
                if (!vision) // an image task keeps the rules tier: Jev reads only the text, which undersells it
                {
                    (tier, mechanical) = ParseJev(root, tier);
                    source = "Jev";
                }
            }
            catch (Exception)
            {
                source += ", Jev unavailable"; // network, quota or shape change: the local rules above still decide
                privateData = s.JevPrivacy;     // privacy fails closed: with no answer, the user is asked
            }
        if (!vision && DeepWork(prompt)) { tier = Tier.Heavy; mechanical = false; source = "in-depth request"; }
        return Decide(s, tier, source, mechanical, stageFloor: false) with { Private = privateData, Script = script };
    }

    /// <summary>Mode and output rules on top of a tier. Pure, so it is unit tested.</summary>
    public static SmartPlan Decide(Settings s, Tier tier, string source, bool mechanical, bool stageFloor)
    {
        var size = s.Effort switch { "Low" => 0, "Medium" => 1, "High" or "Max" => 2, _ => (int)tier };
        var fixedEffort = s.Effort is "Low" or "Medium" or "High" or "Max";
        if (fixedEffort) { tier = (Tier)size; stageFloor = false; } // the user's effort wins over the task's own size
        if (!fixedEffort && s.Mode == TokenMax && size > 0 && !stageFloor) size--; // token-max accepts one size down; Heavy still gets a Standard model, never Light
        if (stageFloor) size = Math.Max(size, 1);                   // planning, handoff and review stages never drop to the smallest model
        var style = s.OutputStyle switch
        {
            "Terse" => "Terse",
            "Detailed" => "Detailed",
            "Normal" => "Normal",
            _ => tier == Tier.Light || (s.Mode == TokenMax && tier == Tier.Standard) ? "Terse" : "Normal"
        };
        return new SmartPlan(tier, source, mechanical, ClaudeBySize[size], s.Effort == "Max" ? "xhigh" : EffortBySize[size], style, s.Mode == TokenMax, CodexModel: CodexBySize[size]);
    }

    public static SmartPlan Floor(SmartPlan p) => p with { ClaudeModel = ClaudeBySize[1], CodexEffort = EffortBySize[1], CodexModel = CodexBySize[1] };

    // Only use a specialty model advertised by this sign-in. An explicit model always wins.
    internal static string? VisualModel(TaskNeeds needs, IEnumerable<(string Id, string Label)> models, string? current) =>
        (needs.Vision || needs.Desktop) && needs.Tier == Tier.Standard && current == CodexBySize[1] &&
        models.Any(m => m.Id == "gpt-6.1-terra") ? "gpt-6.1-terra" : current;

    internal static (string Id, string Label)? Alternative(IEnumerable<(string Id, string Label)> models, string? requested, string message, Tier tier)
    {
        static int Size(string id) => System.Text.RegularExpressions.Regex.IsMatch(id, "luna|mini|nano", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 0
            : System.Text.RegularExpressions.Regex.IsMatch(id, "astra|pro", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 2 : 1;
        foreach (var m in models.Where(m => !string.IsNullOrWhiteSpace(m.Id) && m.Id is not ("codex-auto-review" or "gpt-reserve") && !string.Equals(m.Id, requested, StringComparison.OrdinalIgnoreCase)
                    && !message.Contains(m.Id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => Math.Abs(Size(m.Id) - (int)tier)).ThenBy(m => Size(m.Id)))
            return m;
        return null;
    }

    public static (Tier, string, bool) Heuristic(string prompt)
    {
        var text = prompt.TrimStart();
        var lower = text.ToLowerInvariant();
        // Copy alone does not need live ranking checks. Specific research or engineering still wins.
        if (DeepWork(lower)) return (Tier.Heavy, "in-depth request", false);
        if (DraftOnly(lower) && text.Length <= 4000) return (Tier.Standard, "content draft", false);
        if (TaskFit.GameBuild(lower) || Regex.IsMatch(lower, @"\b(build|create|make|implement)\b.{0,50}\b(application|full.stack app)\b"))
            return (Tier.Heavy, "application build", false);
        var heavy = text.Length > 4000 || HeavyWords.IsMatch(lower);
        if (!heavy && TaskFit.Subject(lower) is "writing" or "coding") return (Tier.Standard, "specialist task", false);
        var tier = Coordinator.IsSimple(prompt) ? Tier.Light : heavy ? Tier.Heavy : text.Length < 300 ? Tier.Light : Tier.Standard;
        return (tier, "rules", false);
    }

    // A request for a particular effort applies to this turn, without rewriting Settings.
    internal static Settings ForTurn(Settings settings, string prompt)
    {
        if (settings.Effort != "Auto") return settings;
        var match = Regex.Match(prompt, @"(?:^|[.!?]\s+)(?:please\s+)?(?:use|set|run (?:this )?(?:at|with))\s+(low|medium|high|max(?:imum)?)\s+effort\b", RegexOptions.IgnoreCase);
        return match.Success ? settings with { Effort = match.Groups[1].Value.ToLowerInvariant() switch
            { "low" => "Low", "medium" => "Medium", "high" => "High", _ => "Max" } } : settings;
    }

    internal static bool DeepWork(string text) => Regex.IsMatch(text,
        @"\b(deep research|in[- ]depth (analysis|report|research)|comprehensive (analysis|report)|research thoroughly|work (really )?hard on|use (high|maximum|max) effort)\b", RegexOptions.IgnoreCase);

    internal static bool DraftOnly(string text) =>
        Regex.IsMatch(text, @"\b(write|draft|compose|rewrite|create)\b.{0,90}\b(blog( post)?|article|copy|newsletter|meta description)\b", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(text, @"\b(research|audit|rankings?|check|sources?|citations?|verify|competitors?|serps?|live|publish|crawl|look up|analy[sz]e|investigate|debug|refactor)\b|https?://", RegexOptions.IgnoreCase)
        && !DeepWork(text);

    static async Task<JsonElement> JevAsync(string prompt, Settings s, CancellationToken ct)
    {
        // Privacy: only the start of the prompt goes to TypeSafe, and only when the user turned Jev routing on.
        // The extra questions ride in the same call, so they add no latency; they are asked only when their switch is on.
        var questions = new Dictionary<string, object>
        {
            ["difficulty"] = new
            {
                type = "score",
                instructions = "How capable a model does this software task need?",
                criteria = new[]
                {
                    "Simple: summarize, format, extract, rename, a one-spot edit, or a factual question",
                    "Moderate: a contained change or analysis in a few places",
                    "Hard: multi-file design, debugging an unknown cause, security or architecture judgment"
                }
            },
            ["mechanical"] = Jev.Boolean("Is the task fully specified and mechanical, so a small model can do it without judgment?",
                "Every step is spelled out or obvious.", "It needs judgment, exploration or design choices."),
        };
        if (s.JevPrivacy)
            questions["private"] = Jev.Boolean("Does this task contain or ask the agent to handle private data: credentials or keys, financial account details, medical or legal records, or someone's personal information?",
                "Yes, private data is in the task or plainly will be handled.", "No private data beyond ordinary work content.");
        if (s.CodeMode)
            questions["script"] = Jev.Boolean("Will this task take many similar tool calls (opening several pages, reading many files, checking a list of items) that a short script could do in one go?",
                "Yes, it is a batch or loop over many items.", "No, it is a few steps or needs judgment between each step.");
        return await Jev.AskAsync("routing", new { task = Jev.Bound(prompt, 4000) }, questions, ct) ?? throw new InvalidOperationException("Jev unavailable");
    }

    /// <summary>Private at 0.8 (a false yes only asks the user once), script at 0.7 (a false yes only offers one more tool).</summary>
    public static (bool Private, bool Script) ParseFlags(JsonElement root, Settings s) =>
        (s.JevPrivacy && Jev.Noul(root, "private") >= 0.8, s.CodeMode && Jev.Noul(root, "script") >= 0.7);

    /// <summary>Reads the Decisions answer. Low confidence rounds the tier up: a bigger model than needed costs less than a wrong answer.</summary>
    public static (Tier, bool) ParseJev(JsonElement root, Tier fallback)
    {
        var answers = root.GetProperty("answers");
        var d = answers.GetProperty("difficulty");
        var tier = (Tier)Math.Clamp((int)Math.Round(d.GetProperty("score").GetDouble()), 0, 2);
        if (d.TryGetProperty("confidence", out var c) && c.GetDouble() < 0.6 && tier < Tier.Heavy)
            tier = (Tier)Math.Max((int)tier + 1, (int)fallback);
        var mechanical = answers.TryGetProperty("mechanical", out var m) && m.GetProperty("noul").GetDouble() >= 0.85;
        return (tier, mechanical);
    }

    /// <summary>Shortens the answer, never the question: appended after the prompt, skipped for structured (JSON) stages.</summary>
    public static string WithStyle(string prompt, string style) => style switch
    {
        "Terse" => prompt + "\n\nAnswer tersely: lead with the result, no preamble or recap. Keep code, commands and error text complete.",
        "Detailed" => prompt + "\n\nExplain your reasoning and tradeoffs fully.",
        _ => prompt
    };

    // Lossless tidy-ups always; the lossy log trim only in Token-max mode and only for long runs of lines.
    static readonly Regex Ansi = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    public static string Compact(string text, bool aggressive)
    {
        text = Ansi.Replace(text.Replace("\r\n", "\n"), "");
        var lines = text.Split('\n').Select(l => l.TrimEnd()).ToList();
        var output = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var run = 1;
            while (i + run < lines.Count && lines[i + run] == lines[i] && lines[i].Length > 0) run++;
            if (lines[i].Length == 0 && output.Count > 0 && output[^1].Length == 0 && output.Count > 1 && output[^2].Length == 0) continue;
            output.Add(lines[i]);
            if (run > 2) { output.Add($"[line repeated {run} times]"); i += run - 1; }
            else if (run == 2) { output.Add(lines[i]); i++; }
        }
        if (aggressive && output.Count > 400)
        {
            // Keep the head, and the tail where the actual request usually ends. Mark exactly what was dropped.
            var head = output.Take(120);
            var tail = output.Skip(output.Count - 200);
            output = [.. head, $"[{output.Count - 320} lines omitted to save tokens]", .. tail];
        }
        return string.Join('\n', output);
    }
}
