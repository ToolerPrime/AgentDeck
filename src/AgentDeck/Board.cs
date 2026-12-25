using System.Text.Json.Serialization;

namespace AgentDeck;

internal enum BoardColumn { NeedsYou, Working, Done }

/// <summary>One card on the board. Detail and Answer live only while the app runs: an approval is never saved.</summary>
internal sealed record BoardItem(BoardColumn Column, string Title, string Line, string Agent = "", string? ChatId = null, string? Tool = null, DateTimeOffset? At = null)
{
    public string Id { get; init; } = "";
    [JsonIgnore] public string? Detail { get; init; }
    [JsonIgnore] public Func<bool, bool>? Answer { get; init; } // UI thread; false = already answered
}

/// <summary>Cards posted by work that is not a chat run. Set works from any thread.</summary>
internal sealed class Board
{
    private readonly Dictionary<string, BoardItem> items = [];
    public Action? Changed;

    /// <summary>Puts a card up, or removes it with null. Disposing the result while the card still says Working turns it into "Stopped early".</summary>
    public IDisposable Set(string id, BoardItem? item)
    {
        lock (items)
        {
            if (item is null) items.Remove(id);
            else items[id] = item with { Id = id, Title = TextSafety.Clean(item.Title), Line = TextSafety.Clean(item.Line), At = item.At ?? DateTimeOffset.Now };
        }
        Changed?.Invoke();
        return new Handle(this, id);
    }

    private sealed class Handle(Board board, string id) : IDisposable
    {
        public void Dispose() => board.Change(i => i.Id == id && i.Column == BoardColumn.Working,
            i => i with { Column = BoardColumn.NeedsYou, Line = "Stopped early", At = DateTimeOffset.Now, Answer = null });
    }

    /// <summary>The person opened these: a card that only reports something moves to Done. A card that waits for an answer stays.</summary>
    public void Opened(Func<BoardItem, bool> which) => Change(i => i.Column == BoardColumn.NeedsYou && i.Answer is null && which(i), i => i with { Column = BoardColumn.Done });

    private void Change(Func<BoardItem, bool> which, Func<BoardItem, BoardItem> to)
    {
        BoardItem[] found;
        lock (items)
        {
            found = items.Values.Where(which).ToArray();
            foreach (var item in found) items[item.Id] = to(item);
        }
        if (found.Length > 0) Changed?.Invoke();
    }

    public void RemoveChat(string chatId)
    {
        lock (items)
            foreach (var id in items.Values.Where(i => i.ChatId == chatId).Select(i => i.Id).ToArray()) items.Remove(id);
        Changed?.Invoke();
    }

    public void Load(IEnumerable<BoardItem> saved)
    {
        lock (items)
            foreach (var item in saved) items.TryAdd(item.Id, item);
    }

    public BoardItem[] All() { lock (items) return [.. items.Values]; }
}

internal static class BoardRules
{
    // Step labels can hold file names, site addresses and connector names, so only these fixed names are ever repeated.
    private static readonly HashSet<string> Named = ["Gmail", "Google Drive", "Google Calendar", "Google Sheets", "Notion", "Slack", "GitHub", "Files",
        "Terminal", "Browser", "Desktop", "Playwright", "Composio", "Cloudflare", "Stripe", "Dropbox"];

    public static string Did(IEnumerable<ToolProgress> steps) =>
        string.Join(", ", steps.Select(s => s.Brand).Where(Named.Contains).Distinct()) is { Length: > 0 } used ? "Used " + used : "";

    /// <summary>A plan that stays in Needs you, opened or not, until it is approved, replaced or dismissed.</summary>
    public static bool AwaitsApproval(string status) => status is "Awaiting approval" or "Plan ready for review";

    /// <summary>The card for a chat's newest run once it is no longer running.</summary>
    public static BoardItem Ended(RunRecord run, bool unread, string title)
    {
        var status = run.Status switch { "Running" or "Planning" => "Stopped early", "Completed" => "Finished", "Needs review: not proven" when run.Proof is not null => "Needs review", var other => other };
        return new(unread || AwaitsApproval(run.Status) ? BoardColumn.NeedsYou : BoardColumn.Done, title, string.Join(" · ", new[] { status, run.Did, run.Proof?.Label }.Where(s => !string.IsNullOrEmpty(s))),
            run.Agent ?? "", run.Project, run.Agent == "Team" ? "Mission" : null, run.Updated) { Id = "run:" + run.Id };
    }
}
