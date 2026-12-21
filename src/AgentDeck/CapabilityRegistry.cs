using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record Capability(string Name, string Description, string Ecosystem, string Kind,
    string Compatibility, string Path, string Dependencies, string Tools)
{
    public bool Portable => Compatibility is "Portable" or "Instructions only";
    public string Label => $"{Name}   ·   {Ecosystem}   ·   {Compatibility}";
}

internal static partial class CapabilityRegistry
{
    internal const int InstructionChars = 60000, SkillFileBytes = 128000, ChatChars = 96000;
    internal static string SkillSourceFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "skill-vault.txt");
    internal static string? SkillVault => ReadSmall(SkillSourceFile, 4096)?.Trim() is { Length: > 0 } path
        && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") ? path : null;

    internal static Capability[] VaultSkills(string? vault)
    {
        if (string.IsNullOrWhiteSpace(vault)) return [];
        var found = new List<Capability>();
        ScanSkills(Path.Combine(vault, ".claude", "skills"), "Second Brain", found);
        return found.ToArray();
    }

    public static Capability[] Discover(string? root, string? vault = null)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(user, ".codex");
        var claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(user, ".claude");
        var found = new List<Capability>
        {
            new("concise-review", "Write a compact review with Finding and Next step headings.", "AgentDeck", "Skill",
                "Portable", "", "None", "None")
        };
        if (ReadSkill(Path.Combine(AppContext.BaseDirectory, "Blender", "SKILL.md"), "AgentDeck bundled") is { } blender) found.Add(blender);
        found.AddRange(VaultSkills(vault));
        ScanSkills(Path.Combine(codex, "skills"), "Codex user", found, true);
        ScanSkills(Path.Combine(user, ".agents", "skills"), "Shared user", found);
        ScanSkills(Path.Combine(claude, "skills"), "Claude user", found);
        ScanSkills(LocalSkills.LibraryRoot, "Local shared", found);
        ScanAgents(Path.Combine(claude, "agents"), "*.md", "Claude user", found);
        ScanAgents(Path.Combine(codex, "agents"), "*.toml", "Codex user", found);
        ScanPlugins(Path.Combine(claude, "plugins", "installed_plugins.json"), "Claude Code", found);
        ScanPluginCache(Path.Combine(codex, "plugins", "cache"), "Codex", found);
        ScanCodexMcp(Path.Combine(codex, "config.toml"), "Codex user", found);
        if (root is not null)
        {
            ScanSkills(Path.Combine(root, ".agents", "skills"), "Shared project", found);
            ScanSkills(Path.Combine(root, ".claude", "skills"), "Claude project", found);
            ScanAgents(Path.Combine(root, ".claude", "agents"), "*.md", "Claude project", found);
            ScanAgents(Path.Combine(root, ".codex", "agents"), "*.toml", "Codex project", found);
            ScanCodexMcp(Path.Combine(root, ".codex", "config.toml"), "Codex project", found);
            ScanProjectMcp(Path.Combine(root, ".mcp.json"), "Claude project", found);
        }
        return found.DistinctBy(x => (x.Name, x.Ecosystem, x.Kind)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string Instructions(Capability selected)
    {
        if (!selected.Portable)
            throw new InvalidOperationException($"{selected.Name} requires its native provider or an adapter.");
        if (selected.Ecosystem == "AgentDeck")
            return "## concise-review\nUse two headings: Finding and Next step. Be concise and specific.";
        var current = ReadSkill(selected.Path, selected.Ecosystem);
        if (current is null || !current.Portable || current.Name != selected.Name)
            throw new InvalidOperationException($"Review {selected.Name} again. Its source or requirements changed.");
        var text = ReadSmall(selected.Path, SkillFileBytes) ?? throw new InvalidOperationException("The selected skill cannot be read.");
        var body = Split(text).Body;
        if (current.Compatibility == "Instructions only") body = TextSafety.Clean(body);
        if (body.Length > InstructionChars || TextSafety.Clean(body) != body)
            throw new InvalidOperationException($"The selected skill {selected.Name} exceeds the context limit or contains credential-like text.");
        var scope = current.Compatibility == "Instructions only"
            ? "Instructions only. Native hooks, scripts, tool permissions and supporting files are not imported. Use only authorized tools. Report missing requirements. Never use redacted values as credentials.\n" : "";
        if (selected.Ecosystem == "AgentDeck bundled") scope += $"Bundled workflow directory: {Path.GetDirectoryName(selected.Path)}\n";
        return $"## {selected.Name}\n{scope}{body}";
    }

    private static void ScanSkills(string folder, string ecosystem, List<Capability> found, bool includeSystem = false)
    {
        foreach (var sub in Entries(folder, true))
        {
            if (includeSystem && Path.GetFileName(sub) == ".system")
            {
                ScanSkills(sub, ecosystem, found);
                continue;
            }
            var skill = ReadSkill(Path.Combine(sub, "SKILL.md"), ecosystem);
            if (skill is not null)
                found.Add(skill);
            else if (ecosystem == "Second Brain" && File.Exists(Path.Combine(sub, "SKILL.md")))
                found.Add(new(Path.GetFileName(sub), "File too large or unavailable.", ecosystem, "Skill", "Unsupported",
                    Path.Combine(sub, "SKILL.md"), "Unknown", "Unknown"));
        }
    }

    internal static Capability? ReadSkill(string file, string ecosystem)
    {
        var text = ReadSmall(file, SkillFileBytes);
        if (text is null) return null;
        var (header, body) = Split(text);
        var name = Header(header, "name");
        var description = Header(header, "description");
        if (name.Length == 0 || description.Length == 0 || body.Length == 0)
            return new Capability(Path.GetFileName(Path.GetDirectoryName(file)) ?? "Unknown skill",
                "Missing or unsupported SKILL.md metadata.", ecosystem, "Skill", "Unsupported", file, "Unknown", "Unknown");
        var compatibility = Header(header, "compatibility");
        var tools = Header(header, "allowed-tools");
        var folder = Path.GetDirectoryName(file)!;
        var resources = new[] { "scripts", "references", "assets" }.Where(x => Directory.Exists(Path.Combine(folder, x))).ToArray();
        var native = Regex.IsMatch(header, @"(?m)^(?:context|agent|model|hooks|disable-model-invocation|user-invocable):") ||
                     File.Exists(Path.Combine(folder, "agents", "openai.yaml"));
        var dependencies = string.Join(", ", resources.Concat(compatibility.Length == 0 ? [] : new[] { compatibility }));
        var classification = native ? "Native" : tools.Length > 0 || resources.Length > 0 || compatibility.Length > 0
            ? "Requires adaptation" : "Portable";
        // The chosen vault can contribute the markdown of a resource-backed skill.
        // No script, hook, provider directive or tool grant is imported with it.
        var sanitized = TextSafety.Clean(body);
        if (ecosystem == "Second Brain" && !Regex.IsMatch(header,
            @"(?im)^(?:disable-model-invocation:\s*true|user-invocable:\s*false|context:|agent:|model:)"))
        {
            if (classification != "Portable" || sanitized != body) classification = "Instructions only";
            if (sanitized != body) dependencies = "Credential-like text redacted. " + dependencies;
        }
        if (classification is "Portable" or "Instructions only" && (sanitized.Length > InstructionChars
            || body.Length > InstructionChars || classification == "Portable" && sanitized != body))
            classification = "Requires adaptation";
        return new Capability(name, description, ecosystem, "Skill", classification, file,
            dependencies.Length == 0 ? "None declared" : dependencies, tools.Length == 0 ? "None declared" : tools);
    }

    // A skill whose description says nothing gets the first prose lines of its SKILL.md instead.
    internal static string Summary(Capability skill)
    {
        var description = skill.Description.Trim();
        var vague = description.Length < 12 || description.StartsWith("Missing or unsupported", StringComparison.Ordinal) ||
                    description.Equals(skill.Name, StringComparison.OrdinalIgnoreCase);
        if (skill.Kind != "Skill" || !vague || ReadSmall(skill.Path, SkillFileBytes) is not { } text) return skill.Description;
        return FirstLines(text) is { Length: > 0 } lines ? lines : skill.Description;
    }

    internal static string FirstLines(string markdown, int limit = 220)
    {
        var body = Split(markdown).Body;
        if (body.Length == 0) body = markdown.Replace("\r\n", "\n");
        var picked = new StringBuilder();
        var fenced = false;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim().TrimStart('>', ' ');
            if (line.StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            // Headings, tables, HTML, images, rules and front matter keys are not a description.
            if (fenced || line.Length == 0 || line[0] is '#' or '|' or '<' or '!' || line.StartsWith("---", StringComparison.Ordinal) || Regex.IsMatch(line, @"^[\w-]+:(\s|$)")) continue;
            line = Regex.Replace(Regex.Replace(line, @"^([-*+]|\d+\.)\s+", ""), @"\[([^\]]+)\]\([^)]*\)", "$1").Replace("**", "").Replace("__", "").Replace("`", "");
            if (!line.Any(char.IsLetter)) continue;
            picked.Append(picked.Length > 0 ? " " : "").Append(line);
            if (picked.Length >= limit) break;
        }
        var result = TextSafety.Clean(picked.ToString());
        return result.Length > limit ? result[..limit].TrimEnd() + "…" : result;
    }

    private static (string Header, string Body) Split(string text)
    {
        var normalized = text.TrimStart('\uFEFF').Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal)) return ("", "");
        var end = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        return end < 0 ? ("", "") : (normalized[4..end], normalized[(end + 5)..].Trim());
    }

    private static string Header(string header, string key)
    {
        var match = Regex.Match(header, $@"(?m)^{Regex.Escape(key)}:\s*([^\n]+)(\n[ \t]+[^\n]+)*");
        if (!match.Success) return "";
        var value = match.Groups[1].Value.Trim();
        if (value.StartsWith('>') || value.StartsWith('|'))
            value = string.Join(" ", match.Groups[2].Captures.Select(x => x.Value.Trim()));
        return TextSafety.Clean(value.Trim('"', '\''));
    }

    private static void ScanAgents(string folder, string pattern, string ecosystem, List<Capability> found)
    {
        foreach (var file in Entries(folder, false, pattern))
            found.Add(new Capability(Path.GetFileNameWithoutExtension(file), "Custom agent definition.", ecosystem, "Agent",
                "Native", file, "Provider runtime", "Provider tools"));
    }

    private static void ScanPlugins(string inventory, string ecosystem, List<Capability> found)
    {
        using var json = ReadJson(inventory);
        if (json?.RootElement.Get("plugins") is not { ValueKind: JsonValueKind.Object } plugins)
            return;
        foreach (var plugin in plugins.EnumerateObject())
        {
            var install = plugin.Value.Items().FirstOrDefault().Str("installPath");
            found.Add(new Capability(plugin.Name, "Installed provider plugin.", ecosystem, "Plugin",
                "Provider-specific", install ?? inventory, "Native plugin runtime", "Provider-dependent"));
        }
    }

    private static void ScanPluginCache(string cache, string ecosystem, List<Capability> found)
    {
        foreach (var marketplace in Entries(cache, true))
        foreach (var plugin in Entries(marketplace, true))
        {
            var version = Entries(plugin, true).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
            if (version is null) continue;
            var manifest = Path.Combine(version, ".codex-plugin", "plugin.json");
            using var json = ReadJson(manifest);
            if (json is null) continue;
            var node = json.RootElement;
            found.Add(new Capability(node.Str("name") ?? Path.GetFileName(plugin),
                TextSafety.Clean(node.Str("description") ?? "Cached provider plugin."), ecosystem, "Plugin",
                "Provider-specific", manifest, "Native plugin runtime", "Provider-dependent"));
        }
    }

    private static void ScanProjectMcp(string file, string ecosystem, List<Capability> found)
    {
        using var json = ReadJson(file);
        if (json?.RootElement.Get("mcpServers") is not { ValueKind: JsonValueKind.Object } servers) return;
        foreach (var item in servers.EnumerateObject())
            found.Add(Mcp(item.Name, ecosystem, file));
    }

    private static void ScanCodexMcp(string file, string ecosystem, List<Capability> found)
    {
        var text = ReadSmall(file, 200000);
        if (text is null) return;
        foreach (Match item in McpTable().Matches(text))
            found.Add(Mcp(item.Groups[1].Value.Trim('"', '\''), ecosystem, file));
    }

    private static Capability Mcp(string name, string ecosystem, string file) => new(name, "Configured MCP server. Tool metadata has not been queried.",
        ecosystem, "MCP", "Requires adaptation", file, "Configured MCP endpoint or executable", "Unverified");

    [GeneratedRegex(@"(?m)^\s*\[mcp_servers\.([^\]\r\n.]+)\]\s*(?:#.*)?$")]
    private static partial Regex McpTable();

    private static string[] Entries(string path, bool directories, string pattern = "*")
    {
        try
        {
            if (!SafePath(path) || !Directory.Exists(path)) return [];
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return (directories ? Directory.EnumerateDirectories(path, pattern, options) :
                Directory.EnumerateFiles(path, pattern, options)).Take(500).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    internal static bool SafePath(string file)
    {
        for (var current = Path.GetFullPath(file); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) &&
                File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                return false;
        return true;
    }

    private static string? ReadSmall(string file, int limit)
    {
        try
        {
            if (!File.Exists(file) || !SafePath(file)) return null;
            using var stream = File.OpenRead(file);
            if (stream.Length > limit) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return reader.ReadToEnd();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static JsonDocument? ReadJson(string file)
    {
        var text = ReadSmall(file, 200000);
        try { return text is null ? null : JsonDocument.Parse(text); }
        catch (JsonException) { return null; }
    }
}
