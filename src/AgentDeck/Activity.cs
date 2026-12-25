using System.Text.Json;

namespace AgentDeck;

// What an agent touched during a run: connectors, commands, files, skills. Clients report; the window shows it
// as one quiet line in the chat ("Used AgentMail, ran 2 commands") and in the right panel's Outputs and Connectors.
internal enum ActivityKind { Connector, Command, File, Skill, Browser }

internal sealed record AgentUse(ActivityKind Kind, string Detail, DateTimeOffset Time);

internal static class AgentActivity
{
    public static event Action<AgentUse>? Used;

    public static void Report(ActivityKind kind, string detail) =>
        Used?.Invoke(new AgentUse(kind, detail.Length > 300 ? detail[..300] : detail, DateTimeOffset.Now));

    // Codex app-server item/completed payloads.
    public static void FromCodex(JsonElement item)
    {
        // Anything that is not plain conversation counts, so an item type added later is never read as "no tool ran".
        if (item.Str("type") is not ("userMessage" or "hookPrompt" or "agentMessage" or "plan" or "reasoning" or "contextCompaction")) WorkspaceSession.Current.Value?.NativeCall();
        if (item.Str("type") is not ("userMessage" or "hookPrompt" or "agentMessage" or "plan" or "reasoning" or "contextCompaction") && !(item.Str("type") == "mcpToolCall" && item.Str("server") == DeckTools.Server))
            WorkspaceSession.Current.Value?.OwnCall(item.Str("type") == "webSearch",
                item.Str("type") == "fileChange" && item.Get("changes") is { ValueKind: JsonValueKind.Array } written ? written.EnumerateArray().Select(c => c.Str("path")).ToArray() : null);
        switch (item.Str("type"))
        {
            case "mcpToolCall" when item.Str("server") is { } server:
                Report(server == DeckTools.Server ? ActivityKind.Command : ActivityKind.Connector, server == DeckTools.Server ? item.Str("tool") ?? server : server);
                break;
            case "commandExecution" when item.Str("command") is { } command:
                Report(ActivityKind.Command, command);
                break;
            case "fileChange" when item.Get("changes") is { ValueKind: JsonValueKind.Array } changes:
                foreach (var change in changes.EnumerateArray())
                    if (change.Str("path") is { } path) Report(ActivityKind.File, path);
                break;
        }
    }

    // Claude stream-json assistant messages: tool_use blocks named mcp__<server>__<tool>.
    public static void FromClaude(JsonElement message)
    {
        if (message.Str("type") != "assistant" || message.Get("message").Get("content") is not { ValueKind: JsonValueKind.Array } blocks) return;
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.Str("type") != "tool_use" || block.Str("name") is not { } name) continue;
            if (name == "TodoWrite")
            {
                WorkChecklist.Updates.Value?.Invoke(WorkChecklist.Parse(block.Get("input").Get("todos")));
                continue;
            }
            WorkspaceSession.Current.Value?.NativeCall();
            if (!name.StartsWith("mcp__" + DeckTools.Server + "__"))
                WorkspaceSession.Current.Value?.OwnCall(name is "Read" or "Glob" or "Grep" or "LS" or "NotebookRead" or "WebSearch" or "WebFetch" or "ToolSearch",
                    name is "Edit" or "Write" or "MultiEdit" or "NotebookEdit" ? [block.Get("input").Str("file_path") ?? block.Get("input").Str("notebook_path")] : null);
            if (!name.StartsWith("mcp__"))
            {
                if (name is "Bash" or "PowerShell" && block.Get("input").Str("command") is { } ran) Report(ActivityKind.Command, ran);
                if (name is "Edit" or "Write" or "NotebookEdit" && (block.Get("input").Str("file_path") ?? block.Get("input").Str("notebook_path")) is { } wrote) Report(ActivityKind.File, wrote);
                if (name == "Skill" && block.Get("input").Str("skill") is { } skill) Report(ActivityKind.Skill, skill);
                ToolProgress.Current.Value?.Invoke(name switch
                {
                    "Bash" or "PowerShell" => ToolProgress.Command(block.Get("input").Str("command") ?? ""),
                    "Read" => new("Files", "Reading a file"),
                    "Edit" or "Write" => new("Files", "Updating files"),
                    "Glob" or "Grep" => new("Files", "Searching files"),
                    "WebSearch" or "WebFetch" => new("Browser", "Checking the web"),
                    "Task" or "Agent" => new("Agent", "Delegating work"),
                    _ => new("Tools", "Using a tool")
                });
                continue;
            }
            var server = name.Split("__")[1];
            if (server == DeckTools.Server || server == BrowserTool.Server) continue; // AgentDeck reports its own tools when they run
            ToolProgress.Current.Value?.Invoke(ToolProgress.Connector(server, name.Split("__", 3).Last(), block.Get("input")));
            Report(ActivityKind.Connector, server);
        }
    }

    public static string Summary(IReadOnlyCollection<AgentUse> items)
    {
        if (items.Count == 0) return "";
        var parts = new List<string>();
        var connectors = items.Where(i => i.Kind == ActivityKind.Connector).Select(i => Connectors.NameOf(i.Detail)).Distinct().ToList();
        if (connectors.Count > 0) parts.Add("used " + string.Join(", ", connectors));
        var skills = items.Where(i => i.Kind == ActivityKind.Skill).Select(i => i.Detail).Distinct().ToList();
        if (skills.Count > 0) parts.Add("followed " + string.Join(", ", skills));
        void Count(ActivityKind kind, string verb, string one, string many)
        {
            var n = items.Count(i => i.Kind == kind);
            if (n > 0) parts.Add($"{verb} {n} {(n == 1 ? one : many)}");
        }
        Count(ActivityKind.Command, "ran", "command", "commands");
        Count(ActivityKind.Browser, "browsed", "page", "pages");
        var files = items.Where(i => i.Kind == ActivityKind.File).Select(i => i.Detail).Distinct().Count();
        if (files > 0) parts.Add($"changed {files} {(files == 1 ? "file" : "files")}");
        var text = string.Join(", ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
