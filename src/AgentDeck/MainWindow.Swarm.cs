using System.IO;
using System.Text.Json;

namespace AgentDeck;

// Swarm chat (after SwarmChat): one append-only JSONL thread per project. Each saved agent answers in turn and
// reads the thread so far, so later agents build on, check or disagree with earlier ones.
internal sealed record SwarmMessage(DateTimeOffset Time, string From, string Type, string Text);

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

    internal void SwarmPost(string projectId, string from, string type, string text) =>
        File.AppendAllText(SwarmFile(projectId), JsonSerializer.Serialize(new SwarmMessage(DateTimeOffset.Now, from, type, Cap(text, 6000))) + "\n");

    internal List<SwarmMessage> SwarmThread(string projectId) => File.Exists(SwarmFile(projectId))
        ? File.ReadLines(SwarmFile(projectId)).Select(l => { try { return JsonSerializer.Deserialize<SwarmMessage>(l); } catch (JsonException) { return null; } })
            .OfType<SwarmMessage>().ToList()
        : [];

    // The tail of the thread, newest last, capped so long swarms stay inside the context limit.
    internal string SwarmContext(string projectId, string self)
    {
        var lines = SwarmThread(projectId).TakeLast(12).Select(m => $"[{m.Type}] {m.From}: {Cap(m.Text, 1500)}").ToList();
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
