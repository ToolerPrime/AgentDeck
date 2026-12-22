using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Picks portable skills (from Claude, Codex, shared and project folders) whose description matches the task, so the user does not have to tick them.
/// Same limits as hand-picked skills: bounded instructions, no credential-like text. Native and adapter-only skills stay discovery-only.
/// </summary>
internal static partial class AutoSkills
{
    static (string? Root, string? Vault, DateTimeOffset At, Capability[] Items) cache;
    static readonly HashSet<string> Stop = ["the", "and", "for", "you", "can", "are", "not", "but", "any", "all", "our", "how", "has", "its", "get", "use", "new", "this", "that", "with", "from", "have", "into", "your", "what", "when", "then", "than", "them", "they", "will", "would", "should", "could", "make", "need", "want", "please", "about", "like", "just", "also", "some", "does", "were", "been", "here", "there", "which", "using", "used", "uses", "skill", "skills", "task", "work", "help", "write", "tool", "tools", "file", "files"];

    [GeneratedRegex("[a-z][a-z0-9]{2,}")]
    private static partial Regex Words();

    /// <summary>Discovery scans folders, so it runs off the UI thread and is reused for a minute.</summary>
    public static async Task<Capability[]> CatalogAsync(string? root, string? vault = null)
    {
        if (cache.Items is { } items && cache.Root == root && cache.Vault == vault && DateTimeOffset.Now - cache.At < TimeSpan.FromMinutes(1)) return items;
        var found = await Task.Run(() => CapabilityRegistry.Discover(root, vault));
        cache = (root, vault, DateTimeOffset.Now, found);
        return found;
    }

    static HashSet<string> Tokens(string text) => [.. Words().Matches(text.ToLowerInvariant()).Where(m => !Stop.Contains(m.Value)).Select(m => m.Value.TrimEnd('s')).Where(w => w.Length >= 3 && !Stop.Contains(w))];

    /// <summary>On in every chat and agent until the user turns one off. The model always sees the names; the full text loads only when the task calls for it.</summary>
    internal static readonly string[] DefaultNames = ["find-skills", "ponytail", "design-taste-frontend", "web-design-guidelines", "playwright-cli"];

    [GeneratedRegex(@"\bskills?\b", RegexOptions.IgnoreCase)]
    private static partial Regex SkillWord();

    [GeneratedRegex(@"\b(ui|ux|front-?end|landing page|web ?page|website|web ?site|dashboard|css|tailwind|redesign|layout)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrontendWord();

    /// <summary>The default skills whose full text this task needs. Ponytail is left out: its own mode loads it for coding.</summary>
    internal static Capability[] DefaultsFor(string prompt, TaskNeeds needs, IEnumerable<Capability> defaults) => defaults.Where(s =>
        s.Name != "ponytail" && (prompt.Contains(s.Name, StringComparison.OrdinalIgnoreCase) || s.Name switch
        {
            "find-skills" => needs.SkillInstall && SkillWord().IsMatch(prompt),
            "design-taste-frontend" or "web-design-guidelines" or "playwright-cli" => needs.Work == "coding" && FrontendWord().IsMatch(prompt),
            _ => Pick(prompt, [s], [], 1, threshold: 1).Count > 0
        })).ToArray();

    /// <summary>Best matches first. Needs two shared words and a rarity-weighted score, so a stray common word never pulls a skill in.</summary>
    public static List<Capability> Pick(string prompt, IEnumerable<Capability> all, IEnumerable<Capability> exclude, int max, double threshold = 5.0)
    {
        if (max <= 0 || string.IsNullOrWhiteSpace(prompt)) return [];
        // Attached files and code are evidence, not the request.
        var query = prompt[..Math.Min(prompt.Length, 2000)];
        foreach (var separator in new[] { "\n\nFile ", "\n\nAttachment", "\n\nAttached", "\n```" })
            if (query.IndexOf(separator, StringComparison.OrdinalIgnoreCase) is var index and >= 0) query = query[..index];
        var wanted = Tokens(query);
        if (wanted.Count < 2) return [];
        var skip = exclude.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skills = all.Where(c => c.Kind == "Skill" && c.Portable && !skip.Contains(c.Name)).DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => (Skill: c, Name: Tokens(c.Name.Replace('-', ' ').Replace('_', ' ')), Description: Tokens(c.Description))).ToArray();
        if (skills.Length == 0) return [];
        var frequency = new Dictionary<string, int>();
        foreach (var (_, name, description) in skills)
            foreach (var word in name.Union(description)) frequency[word] = frequency.GetValueOrDefault(word) + 1;
        double Weight(string word) => Math.Log(1 + (double)skills.Length / frequency.GetValueOrDefault(word, 1));
        return skills.Select(s =>
            {
                var shared = wanted.Where(w => s.Name.Contains(w) || s.Description.Contains(w)).ToArray();
                return (s.Skill, Shared: shared.Length, Score: shared.Sum(w => Weight(w) * (s.Name.Contains(w) ? 2 : 1)));
            })
            .Where(x => x.Shared >= 2 && x.Score >= threshold)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Skill.Name, StringComparer.OrdinalIgnoreCase)
            .Take(max).Select(x => x.Skill).ToList();
    }
}
