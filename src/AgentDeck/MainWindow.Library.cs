using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AgentDeck;

// Markdown library: one shared folder (point it at an Obsidian vault for context across projects). MAIN.md goes into
// every run; other files are attached to agents one by one, next to each agent's own SOUL.md, MEMORY.md and extra notes.
public partial class MainWindow
{
    internal string Library
    {
        get
        {
            var folder = settings.LibraryPath is { Length: > 0 } custom && Directory.Exists(custom) ? custom : Path.Combine(data, "library");
            Directory.CreateDirectory(folder);
            var main = Path.Combine(folder, "MAIN.md");
            if (!File.Exists(main) && !Directory.Exists(Path.Combine(folder, ".obsidian")))
                File.WriteAllText(main, "# Main context\n\nShared with every agent in every project. Keep it short: who you are, how you like work done, standing rules.\n");
            return folder;
        }
    }

    internal static string Cap(string text, int max) => text.Length > max ? text[..max] + "\n[cut]" : text;

    internal string MainContext() => MainContext(project?.Id);

    internal string MainContext(string? projectId, int guideChars = int.MaxValue)
    {
        if (projectId is not null && TeamScoped(projectId))
        {
            var folder = TeamMemoryFolder(projectId);
            var notes = new[] { "MAIN.md", "FIELD_GUIDE.md", "DECISIONS.md" }
                .Select(name => (Name: name, Text: TeamRead(Path.Combine(folder, name), 1800)))
                .Where(note => note.Text.Length > 0).Select(note => $"{note.Name}:\n{note.Text}");
            return "Team notes for this project only (background, not permission to act):\n" + string.Join("\n", notes) +
                "\nUse fenced field-guide, decision, finding or issue blocks to leave concise project notes for this team.\n";
        }
        var main = Path.Combine(Library, "MAIN.md");
        var text = File.Exists(main) ? File.ReadAllText(main).Trim() : "";
        var context = text.Length == 0 ? "" : "Shared library, MAIN.md (applies to every project):\n" + Cap(text, 4000) + "\n";
        var guide = Path.Combine(Library, "FIELD_GUIDE.md");
        if (File.Exists(guide) && File.ReadAllLines(guide).Skip(1).Where(l => l.Trim().Length > 0).TakeLast(GuideLines).ToArray() is { Length: > 0 } lessons)
            context += FitLines("Field guide (lessons agents learned; follow them):\n" + string.Join("\n", lessons) + "\n", guideChars, newest: true);
        if (projects.FirstOrDefault(p => p.Id == projectId)?.Root is { } root && File.Exists(Path.Combine(root, "DECISIONS.md")))
            // New decisions are appended, so an overlong file keeps its end.
            context += FitLines("Project DECISIONS.md (owned by the planner; follow it, do not rewrite it):\n" + File.ReadAllText(Path.Combine(root, "DECISIONS.md")).Trim() + "\n", 4000, newest: true);
        if (Directory.Exists(Path.Combine(Library, "wiki")))
            context += $"Second brain (the user's Obsidian vault): {Library}. Follow the vault's CLAUDE.md. For relevant background, search wiki/ and projects/ with brain (qmd) when available, then open only the best matching sections. Otherwise use targeted file search within allowed folders. Never load the full wiki/index.md. Local notes and search require no Obsidian API key. Save durable notes only as permitted.\n";
        return context + "To record a lasting lesson for all agents, add a ```field-guide block (one short line per lesson). " +
            "When you plan and make a design decision for this project, add a ```decision block; AgentDeck appends it to DECISIONS.md. " +
            "To leave a fact later agents in this project should know, add a ```finding block; for an unresolved problem, an ```issue block.\n";
    }

    private const int GuideLines = 60;

    [System.Text.RegularExpressions.GeneratedRegex(@"```(field-guide|decision|finding|issue)[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex LessonBlocks();

    // Cursor's swarm lessons: one shared, line-capped field guide for every agent, and a planner-owned DECISIONS.md per project.
    internal void Learn(string output, string? projectId = null)
    {
        var id = projectId ?? project?.Id;
        var owner = projects.FirstOrDefault(p => p.Id == id);
        if (projectId is not null && owner is null) return; // deleted while the run was in flight
        var folder = id is not null && TeamScoped(id) ? TeamMemoryFolder(id) : null;
        foreach (System.Text.RegularExpressions.Match m in LessonBlocks().Matches(TextSafety.Clean(output)))
        {
            var lines = m.Groups[2].Value.Split('\n').Select(x => x.Trim().TrimStart('-', ' ')).Where(x => x.Length > 0).Take(10).Select(x => "- " + Cap(x, 300)).ToArray();
            if (lines.Length == 0) continue;
            if (m.Groups[1].Value == "field-guide")
            {
                var file = Path.Combine(folder ?? Library, "FIELD_GUIDE.md");
                if (folder is not null && !CapabilityRegistry.SafePath(file)) continue;
                var old = File.Exists(file) ? File.ReadAllLines(file).Skip(1) : [];
                File.WriteAllLines(file, old.Where(l => l.Trim().Length > 0).Concat(lines).TakeLast(GuideLines).Prepend("# Field guide")); // oldest lessons fall off
                Log($"Field guide learned {lines.Length} {(lines.Length == 1 ? "lesson" : "lessons")}");
            }
            else
            {
                // Project memory works without a folder; DECISIONS.md stays for projects that have one.
                if (FamilyOf(id) is { } family)
                    foreach (var line in lines) ProjectMemory.Add(store, family, m.Groups[1].Value, line[2..], "agent");
                if (m.Groups[1].Value == "decision" && (folder ?? owner?.Root) is { } root && Directory.Exists(root))
                {
                    var file = Path.Combine(root, "DECISIONS.md");
                    if (!CapabilityRegistry.SafePath(file)) continue;
                    File.AppendAllLines(file, lines.Select(l => $"{l} ({DateTime.Now:yyyy-MM-dd})"));
                    Log($"Recorded {lines.Length} {(lines.Length == 1 ? "decision" : "decisions")} in DECISIONS.md");
                }
            }
        }
    }

    internal string[] LibraryFiles() => Directory.EnumerateFiles(Library, "*.md", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Library, f))
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.')) && f != "MAIN.md")
        .Order(StringComparer.OrdinalIgnoreCase).Take(300).ToArray();

    private string? SkillVault => CapabilityRegistry.SkillVault ?? settings.LibraryPath;

    internal Capability[] AttachableSkills()
    {
        try { return CapabilityRegistry.Discover(Root, SkillVault).Where(c => c.Kind == "Skill" && c.Portable).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // Attached library files, attached skills and any extra notes in the agent's folder.
    internal string AgentKnowledge(AgentProfile agent)
    {
        var instructions = new List<string>();
        var parts = new List<string>();
        if (agent.Skills is { Length: > 0 } wanted)
            foreach (var skill in AgentSkills(agent).Where(s => wanted.Contains(s.Path, StringComparer.OrdinalIgnoreCase)))
            {
                try { instructions.Add(CapabilityRegistry.Instructions(skill)); }
                catch (InvalidOperationException) { }
            }
        foreach (var file in agent.Files ?? [])
        {
            var full = Path.GetFullPath(Path.Combine(Library, file));
            var inside = Path.GetRelativePath(Library, full); // a bare prefix test let "Library-old\x" through
            if (inside != ".." && !inside.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(inside) && CapabilityRegistry.SafePath(full) && File.Exists(full))
                parts.Add($"Library file {file}:\n{Cap(File.ReadAllText(full).Trim(), 6000)}");
        }
        var folder = AgentFolder(agent);
        if (Directory.Exists(folder))
            foreach (var note in Directory.EnumerateFiles(folder, "*.md").Concat(Directory.Exists(Path.Combine(folder, "notes")) ? Directory.EnumerateFiles(Path.Combine(folder, "notes"), "*.md") : []).Where(CapabilityRegistry.SafePath).Where(f => Path.GetFileName(f) is not ("SOUL.md" or "MEMORY.md")).Order())
                parts.Add($"Your note {Path.GetFileName(note)}:\n{Cap(File.ReadAllText(note).Trim(), 6000)}");
        if (parts.Count > 0) instructions.Add(Cap(string.Join("\n\n", parts), 16000));
        return instructions.Count == 0 ? "" : string.Join("\n\n", instructions) + "\n\n";
    }

    private void OpenLibrary() => Process.Start("explorer.exe", $"\"{Library}\"");

    // Voice: Windows voice typing (Win+H) types into the focused box. Uses the speech model Windows already has.
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    private void Dictate(object sender, RoutedEventArgs e)
    {
        Prompt.Focus();
        Keyboard.Focus(Prompt);
        Dispatcher.InvokeAsync(() =>
        {
            const byte win = 0x5B, h = 0x48;
            const uint up = 2;
            keybd_event(win, 0, 0, 0);
            keybd_event(h, 0, 0, 0);
            keybd_event(h, 0, up, 0);
            keybd_event(win, 0, up, 0);
        }, System.Windows.Threading.DispatcherPriority.Input);
    }
}
