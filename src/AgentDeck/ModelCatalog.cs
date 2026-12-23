using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>One pickable model: its provider, the routing choice it maps to, what it can do, and why it is greyed out (null when usable).</summary>
internal sealed record ModelOption(string Provider, string Choice, string Label, string[] Tags, int Score, string? Unavailable, string? GoodAt = null);

// The composer's LLM and model pickers, and the capability facts smart routing uses (Venice-style tags).
// ponytail: scores are a hand-kept rough index (cloud table, local by parameter count), not live benchmark data.
internal static partial class ModelCatalog
{
    internal static readonly string[] Providers = ["ChatGPT", "Claude", "Gemini", "Grok", "Qwen", "DeepSeek", "NVIDIA", "Mistral"];

    // Current Claude Code model IDs. Which ones a plan can use is decided by Anthropic; a refusal shows in the chat.
    internal static readonly (string Id, string Label, int Score)[] Claude =
        [("claude-fable-5-2", "Fable 5.2", 96), ("claude-opus-5-5", "Opus 5.5", 93), ("claude-sonnet-5-5", "Sonnet 5.5", 88), ("claude-haiku-5-5", "Haiku 5.5", 74)];

    // Shown greyed out with the pull command when not installed.
    internal static readonly (string Provider, string Name)[] Suggested =
        [("NVIDIA", "nemotron-3-nano:4b"), ("NVIDIA", "nemotron-3-nano:30b"), ("Mistral", "mistral-5-nano:latest"), ("Qwen", "qwen4:35b-a3b"), ("Qwen", "qwen3:8b"), ("Qwen", "qwen3:32b"), ("Qwen", "qwen3-coder:30b"), ("DeepSeek", "deepseek-r1:8b"), ("DeepSeek", "deepseek-r1:32b"),
         ("Qwen", "huihui_ai/qwen3-abliterated:8b"), ("Llama", "dolphin3:8b")];

    internal static string ProviderOf(string modelName)
    {
        if (modelName.StartsWith("Venice · ", StringComparison.Ordinal)) return "Venice";
        var n = modelName.ToLowerInvariant();
        return n.Contains("nemotron") ? "NVIDIA" : n.Contains("qwen") || n.Contains("qwq") ? "Qwen" : n.Contains("deepseek") ? "DeepSeek" : n.Contains("grok") ? "Grok"
            : n.Contains("llama") || n.Contains("dolphin") ? "Llama" : n.Contains("gemma") ? "Gemma" : Regex.IsMatch(n, "mistral|mixtral|devstral|magistral") ? "Mistral"
            : n.Contains("phi") ? "Phi" : n.Contains("gpt-oss") ? "GPT-OSS" : n.Contains("hermes") ? "Nous Hermes" : "Other local";
    }

    internal static int RentalGb(string name) => name.ToLowerInvariant() switch
    {
        "qwen4" or "qwen4:latest" or "qwen4:35b-a3b" => 48,
        "mistral-5-nano" or "mistral-5-nano:latest" => 64,
        "nemotron-3-nano:30b" => 32,
        _ => 0
    };

    internal static bool Uncensored(string modelName) => UncensoredName().IsMatch(modelName);

    // Categories with a clear leader in the 2026-12-11 study of 104 models (second brain: llm-category-leaders), mapped onto the agents
    // AgentDeck can call. Coding, browsing and overall are within a few points across Codex and Claude, so balanced routing keeps those.
    // Video understanding leads with Gemini too, but its CLI adapter takes text only, so images stay with Codex (GPT-6.2 Astra is runner-up).
    internal static readonly Dictionary<string, (Agent[] Order, string Why)> Leaders = new()
    {
        ["math"] = ([Agent.Codex, Agent.Claude], "GPT-6.2 Astra leads MathArena at 86.1%"),
        ["design"] = ([Agent.Claude, Agent.Codex], "Opus 5.5 and Fable 5.2 lead Arena WebDev by 43 Elo"),
        ["social"] = ([Agent.Grok], "Grok searches X posts in real time"),
        ["facts"] = ([Agent.Gemini], "Gemini hallucinates least, 4% on AA-Omniscience"),
    };

    // Eight-check suite run once through Ollama on the RX 9070 XT, 2026-12-11: two tool calls, three hidden-test functions, JSON, one word problem.
    // ponytail: one PC, one run; RouteStats outcomes on this PC take over as real results build up.
    internal static readonly Dictionary<string, (int Passed, int Of)> Measured = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qwen3.5:9b"] = (4, 8), ["batiai/qwen4-35b:iq3"] = (5, 8), ["qwen4:35b-a3b"] = (8, 8),
    };

    /// <summary>Rough intelligence index 0-100. Local: by parameter count (8B about 50, 32B about 70, 70B about 81), averaged with the measured pass rate when there is one.</summary>
    internal static int Score(LocalModel m)
    {
        var size = Uncensored(m.Name) && m.Parameters == 0 ? 50 : m.Parameters > 0 ? (int)Math.Clamp(20 + 10 * Math.Log2(m.Parameters), 10, 90) : 55;
        return Measured.TryGetValue(m.Name, out var run) ? (int)Math.Round((size + 100.0 * run.Passed / run.Of) / 2) : size;
    }

    internal static int CodexScore(string model) => SmallName().IsMatch(model) ? 72 : model.Contains("codex", StringComparison.OrdinalIgnoreCase) ? 90 : 92;

    /// <summary>The heaviest task an API model is cut for, from its family name: Light for small models, Heavy for flagships, Standard for the rest.</summary>
    // shortcut: name patterns, because API lists give no size or benchmark; add a family here when a new one ships.
    internal static Tier Ability(LocalModel m) =>
        SmallName().IsMatch(m.Name) || NamedSize(m.Name) is > 0 and < 20 ? Tier.Light : TopName().IsMatch(m.Name) ? Tier.Heavy : Tier.Standard;

    // Billions of parameters when the name says so ("8b"), else 0.
    // TryParse: \d also matches digits of other scripts, which Parse refuses, and a model list must not stop routing.
    private static double NamedSize(string name) => Regex.Match(name, @"(\d+(?:\.\d+)?)b\b", RegexOptions.IgnoreCase) is { Success: true } b
        && double.TryParse(b.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : 0;

    internal static string[] LocalTags(LocalModel m) => new[]
    {
        m.Vision ? "Vision" : null, m.Capabilities.Contains("tools") ? "Tools" : null, m.Capabilities.Contains("tools") ? "Browse" : null,
        m.Capabilities.Contains("thinking") ? "Reasoning" : null, Uncensored(m.Name) ? "Uncensored" : null,
        m.ContextTokens >= 1000 ? $"{m.ContextTokens / 1000}K" : null, UsagePreference.Price(m),
    }.OfType<string>().ToArray();

    /// <summary>What a model is good at, in a few plain words, from its name, size, abilities and this PC's test run. Shown under each model.</summary>
    // shortcut: name patterns and size, not per-task benchmarks; RouteStats on this PC is the real record once it builds up.
    internal static string GoodAt(string name, LocalModel? m = null)
    {
        var n = name.ToLowerInvariant();
        bool Has(string pattern) => Regex.IsMatch(n, pattern);
        // Cloud models first: one line each.
        if (Has("fable")) return "Hardest coding, design and long agent tasks";
        if (Has("opus")) return "Hard coding, design and careful writing";
        if (Has("sonnet")) return "Fast everyday coding and writing";
        if (Has("haiku")) return "Quick, cheap answers and small edits";
        if (m is null && Has(@"\bgpt|codex|astra|\bo\d")) return SmallName().IsMatch(n) ? "Quick, cheap tasks" : Has("codex") ? "Coding in your project" : "Math, coding and images";
        if (m is null && Has("grok")) return "Live X and news, current events";
        if (m is null && Has("gemini")) return "Facts, research and long documents";
        var good = new List<string>();
        if (Has("embed")) return "Search indexing only, not chat";
        if (Has(@"coder|devstral|codestral|starcoder|codellama|codegemma")) good.Add("Coding");
        if (m?.Vision == true || Has(@"[-_.]vl\b|[-_.]vl[-_.]|vision|llava|moondream|minicpm-v")) good.Add("Reading images and screenshots");
        if (Has(@"\br1\b|-r1|qwq|reason|magistral|thinking")) good.Add("Step-by-step reasoning and math");
        if (Has("hermes")) good.Add("Tool calls and agent tasks");
        if (Has("gpt-oss")) good.Add("Reasoning and tool use");
        if (Has("kimi")) good.Add("Long agent tasks and coding");
        if (Has("glm")) good.Add("Coding and agents");
        if (Has("minimax")) good.Add("Long documents and agents");
        if (m is null && Has("deepseek") && good.Count == 0) good.Add("Coding and general chat, low cost");
        if (Uncensored(name)) good.Add("Uncensored model family");
        var size = m?.Parameters ?? 0;
        if (size == 0) size = NamedSize(n);
        if (Measured.TryGetValue(name, out var run) && run.Passed == run.Of) good.Insert(0, $"Best local all-rounder (passed all {run.Of} checks here)");
        else if (good.Count < 2 && size >= 24) good.Add("Strongest local all-rounder" + (Has(@"a\db") ? ", fast for its size" : ""));
        else if (good.Count == 0 && size is > 0 and <= 4) good.Add("Fast short answers and simple tasks");
        else if (good.Count == 0 && Has("gemma")) good.Add("Writing and summaries");
        else if (good.Count == 0 && Has("mistral|mixtral|llama|dolphin")) good.Add("General chat and writing");
        else if (good.Count == 0) good.Add("Everyday chat and writing");
        if (m is not null && good.Count < 3 && m.Capabilities.Contains("tools") && m.ContextTokens >= 32000 && !good.Any(g => g.Contains("agent") || g.Contains("all-rounder"))) good.Add("can run tools");
        return string.Join(", ", good.Take(3).Select((g, i) => (i == 0 ? char.ToUpperInvariant(g[0]) : char.ToLowerInvariant(g[0])) + g[1..]));
    }

    [GeneratedRegex("uncensored|abliterat|huihui|dolphin|unrestricted|nsfw|lexi|tiger-gemma|wizard-vicuna", RegexOptions.IgnoreCase)]
    private static partial Regex UncensoredName();

    // "mini" is not the end of "gemini" or the start of "minimax".
    [GeneratedRegex(@"luna|nano|(?<!ge)mini(?!max)|haiku|flash|small|tiny|\blite\b|grok.*fast", RegexOptions.IgnoreCase)]
    private static partial Regex SmallName();

    [GeneratedRegex(@"fable|opus|gpt-[5-9]|codex|astra|grok-[4-9]|\bpro\b|-max\b|large|ergo|kimi|glm-[5-9]", RegexOptions.IgnoreCase)]
    private static partial Regex TopName();

    // Adult requests go to an uncensored model instead of being refused by a filtered one.
    [GeneratedRegex(@"\b(porn\w*|nsfw|xxx|nude|nudes|naked|hentai|onlyfans|erotic\w*|explicit (?:sex|content|scene|story|image)|sex (?:scene|story|tape|video)|smut|fetish|stripper|camgirl|pornhub|xvideos|xhamster|rule ?34)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex Explicit();

    // Hard stop: AgentDeck never routes sexual content involving minors anywhere.
    [GeneratedRegex(@"\b(child|children|kid|kids|minor|minors|underage|under-age|teen|teens|preteen|loli|lolita|shota|schoolgirl|schoolboy|(?:[1-9]|1[0-7])[ -]?(?:yo|y/o|year[ -]old))\b", RegexOptions.IgnoreCase)]
    internal static partial Regex Minor();
}
