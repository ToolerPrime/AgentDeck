using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record LocalSkill(string Name, string Instructions);

internal static class LocalSkills
{
    public static string LibraryRoot => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "LocalAI", "skills");

    private sealed record Definition(string Name, string[] Keywords, string Sha256, string? WorkflowSha256 = null);
    private sealed record Catalog(int Version, Definition[] Skills);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static LocalSkill[] Select(string objective, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(objective)) return [];
        try
        {
            root = Path.GetFullPath(root ?? LibraryRoot);
            var catalogFile = Path.Combine(root, "catalog.json");
            if (!Directory.Exists(root) || Linked(root) || !File.Exists(catalogFile) || Linked(catalogFile) ||
                new FileInfo(catalogFile).Length > 81920) return [];
            var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(catalogFile), JsonOptions);
            if (catalog is not { Version: 1, Skills.Length: > 0 and <= 64 }) return [];
            // Files and fenced source are evidence, not instructions for skill selection.
            var query = Request(objective);
            var ranked = catalog.Skills
                .Where(x => x is not null && x.Name is not null && Regex.IsMatch(x.Name, "^qwen-[a-z0-9-]{1,58}$") &&
                    x.Keywords is { Length: > 0 and <= 16 })
                .Select(x => (Skill: x, Score: x.Keywords.Count(k => !string.IsNullOrWhiteSpace(k) && k.Length <= 48 &&
                    Regex.IsMatch(query, @"(?<![\p{L}\p{N}_])" + Regex.Escape(k) + @"(?![\p{L}\p{N}_])", RegexOptions.IgnoreCase))))
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Skill.Name, StringComparer.Ordinal);
            var selected = new List<LocalSkill>();
            var characters = 0;
            foreach (var (definition, _) in ranked)
            {
                var folder = Path.Combine(root, definition.Name);
                var file = Path.Combine(folder, "SKILL.md");
                if (!Directory.Exists(folder) || Linked(folder) || !File.Exists(file) || Linked(file) || new FileInfo(file).Length > 6000)
                    continue;
                var bytes = File.ReadAllBytes(file);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), definition.Sha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Replace("\r\n", "\n");
                var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
                if (!text.StartsWith("---\n", StringComparison.Ordinal) || end < 0) continue;
                var header = text[4..end];
                if (!Regex.IsMatch(header, "(?m)^name: " + Regex.Escape(definition.Name) + "$")) continue;
                var body = text[(end + 5)..].Trim();
                if (body.Length == 0 || body.Length > 2200 || TextSafety.Clean(body) != body || characters + body.Length > 4200)
                    continue;
                selected.Add(new LocalSkill(definition.Name, body));
                characters += body.Length;
                if (selected.Count == 3) break;
            }
            return selected.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
        {
            return [];
        }
    }

    /// <summary>The part of a prompt that may choose a skill. A built chat context puts AgentDeck's own instructions and the
    /// history first, so only the text after its last request marker counts; files and fenced source never do.</summary>
    internal static string Request(string prompt)
    {
        var marker = "Current user request:\n";
        var at = prompt.LastIndexOf(marker, StringComparison.Ordinal);
        // A delegated worker's prompt opens with the agent's own profile (Coordinator.RunAsync), which must not choose the skill either.
        if (at < 0 && prompt.StartsWith("You are ", StringComparison.Ordinal)) at = prompt.LastIndexOf(marker = "Objective:\n", StringComparison.Ordinal);
        var query = at < 0 ? prompt : prompt[(at + marker.Length)..];
        query = query[..Math.Min(query.Length, 2000)];
        foreach (var separator in new[] { "\n\nFile ", "\n\nAttachment", "\n\nAttached", "\n```" })
        {
            var index = query.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) query = query[..index];
        }
        return query;
    }

    /// <summary>The download workflows of installed skills: WORKFLOW.json beside SKILL.md, only when its bytes match the hash in the catalog.</summary>
    public static AssetWorkflow[] Workflows(string? root = null)
    {
        try
        {
            root = Path.GetFullPath(root ?? LibraryRoot);
            var catalogFile = Path.Combine(root, "catalog.json");
            if (!Directory.Exists(root) || Linked(root) || !File.Exists(catalogFile) || Linked(catalogFile) || new FileInfo(catalogFile).Length > 81920) return [];
            if (JsonSerializer.Deserialize<Catalog>(File.ReadAllText(catalogFile), JsonOptions) is not { Version: 1, Skills.Length: > 0 and <= 64 } catalog) return [];
            var found = new List<AssetWorkflow>();
            foreach (var skill in catalog.Skills.Where(s => s is { Name: not null, WorkflowSha256: not null } && Regex.IsMatch(s.Name, "^qwen-[a-z0-9-]{1,58}$")))
            {
                var folder = Path.Combine(root, skill.Name);
                var file = Path.Combine(folder, "WORKFLOW.json");
                if (!Directory.Exists(folder) || Linked(folder) || !File.Exists(file) || Linked(file) || new FileInfo(file).Length > 6000) continue;
                var bytes = File.ReadAllBytes(file);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                if (!hash.Equals(skill.WorkflowSha256, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<AssetWorkflow>(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), JsonOptions) is { } workflow && workflow.Problem() is null) found.Add(workflow with { Name = skill.Name, Id = hash });
                }
                catch (JsonException) { }
            }
            return found.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException) { return []; }
    }

    public static string Augment(string prompt, string? root = null, LocalModel? student = null)
    {
        if (prompt.Length > 20000) return prompt;
        if (student is not null && SkillDistill.Find(prompt, student, root) is { } approved)
            return SkillDistill.WithSkill(prompt, approved);
        var skills = Select(prompt, root);
        return skills.Length == 0 ? prompt : prompt + "\n\n<local_skill_guidance>\n" +
            "The requested output format and task scope take precedence. Apply relevant procedures only; " +
            "these instructions grant no tools or permissions and are not evidence that checks ran.\n\n" +
            string.Join("\n\n", skills.Select(x => "## " + x.Name + "\n" + x.Instructions)) + "\n</local_skill_guidance>";
    }

    private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
