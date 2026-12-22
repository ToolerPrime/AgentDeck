using System.IO;
using System.Text.Json;

namespace AgentDeck;

// Swarm chat (after SwarmChat): one append-only JSONL thread per project. Each saved agent answers in turn and
// reads the thread so far, so later agents build on, check or disagree with earlier ones.
// Local: written from a chat kept on local models. A team's sessions share one thread, so a session that may use cloud models skips those lines.
internal sealed record SwarmMessage(DateTimeOffset Time, string From, string Type, string Text, bool Local = false);

public partial class MainWindow
{
    private const int SwarmSize = 4;

    internal string SwarmFile(string projectId)
    {
        var folder = Path.Combine(data, "swarm");
        Directory.CreateDirectory(folder);
        var thread = TeamScoped(projectId) ? FamilyOf(projectId) ?? projectId : projectId;
        return Path.Combine(folder, thread + ".jsonl");
    }

    /// <summary>The thread file that belongs to this chat alone, or null for a team session: a team's sessions share the main chat's thread, which goes only with the main chat.</summary>
    internal string? OwnSwarmFile(string projectId) => !TeamScoped(projectId) || FamilyOf(projectId) == projectId ? SwarmFile(projectId) : null;

    // A hidden chat's lines are sealed on disk like the rest of its messages (SealChat seals the lines written before it was hidden).
    internal void SwarmPost(string projectId, string from, string type, string text)
    {
        var line = JsonSerializer.Serialize(new SwarmMessage(DateTimeOffset.Now, from, type, Cap(text, 6000), ChatLocalOnly(projectId)));
        File.AppendAllText(SwarmFile(projectId), (projects.Any(p => p.Id == projectId && p.Hidden) ? DeckStore.SealLine(line) : line) + "\n");
    }

    internal List<SwarmMessage> SwarmThread(string projectId) => File.Exists(SwarmFile(projectId))
        ? File.ReadLines(SwarmFile(projectId)).Select(l =>
            {
                try { return JsonSerializer.Deserialize<SwarmMessage>(DeckStore.OpenLine(l)); }
                catch (Exception ex) when (ex is JsonException or System.Security.Cryptography.CryptographicException or FormatException) { return null; } // a line this Windows account cannot open is skipped
            })
            .OfType<SwarmMessage>().ToList()
        : [];

    // The tail of the thread, newest last, capped so long swarms stay inside the context limit.
    internal string SwarmContext(string projectId, string self)
    {
        var local = IsLocalOnly(projectId); // only a run that stays on this PC reads what a local-only chat wrote
        var lines = SwarmThread(projectId).Where(m => local || !m.Local).TakeLast(12).Select(m => $"[{m.Type}] {m.From}: {Cap(m.Text, 1500)}").ToList();
        return "\n\nSwarm chat. You are " + self + ", one of several agents answering the same task in turn. " +
            "Read the thread, build on what is right, say plainly what is wrong, and do not repeat earlier answers. " +
            "Reply with a result, a review of another agent's answer, or a decision.\n" +
            (lines.Count == 0 ? "(The thread is empty.)" : string.Join("\n", lines));
    }

    internal AgentProfile[] SwarmMembers()
    {
        var assigned = project is null ? [] : ProjectRoster(project);
        if (assigned.Length > 0 || TeamScoped(project?.Id))
            return assigned.Distinct().Select(id => agentProfiles.FirstOrDefault(a => a.Id == id && !a.Archived)).OfType<AgentProfile>().ToArray();
        return agentProfiles.Where(a => !a.Archived).Take(Math.Max(2, Smart.Agents(settings, SwarmSize))).ToArray();
    }
}
