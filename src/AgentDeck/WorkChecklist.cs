using System.Text.Json;

namespace AgentDeck;

internal sealed record WorkItem(string Label, string State, string Key = "");

// Per run, never global. An explicit provider plan supersedes the capability outline.
internal sealed class WorkChecklist
{
    internal static readonly AsyncLocal<Action<string,bool>?> ConnectorFinished = new();
    internal static readonly AsyncLocal<Action<WorkItem[]>?> Updates = new();
    internal WorkItem[] Items { get; private set; } = [];
    internal bool Open = true;
    private bool provider;

    internal static WorkItem[] Parse(JsonElement rows)
    {
        var items = new List<WorkItem>();
        foreach (var row in rows.Items())
        {
            var state = row.Str("status") switch
            {
                "pending" => "pending",
                "inProgress" or "in_progress" => "active",
                "completed" => "done",
                "failed" or "blocked" => "blocked",
                _ => null
            };
            if (state == null || (row.Str("step") ?? row.Str("content")) is not { } text || text.Length > 2000) return [];
            text = TextSafety.Clean(text).Replace('\n', ' ').Replace('\r',' ').Trim();
            if (text.Length == 0 || items.Count == 64) return [];
            items.Add(new(text.Length > 180 ? text[..179] + "…" : text, state));
        }
        return [.. items];
    }

    internal void SetTasks(WorkTask[] tasks)
    {
        provider = true;
        Items = tasks.Select(task => new WorkItem(TextSafety.Clean(task.Title), task.Status switch
        {
            "Running" => "active",
            "Done" => "done",
            "Blocked" or "Failed" => "blocked",
            _ => "pending"
        })).ToArray();
    }

    internal void SetPlan(WorkItem[] items)
    {
        if (items.Length == 0) return;
        provider = true;
        Items = items;
    }

    internal void Start(TaskNeeds n)
    {
        var steps = new List<WorkItem>();
        void Add(string key, string label) => steps.Add(new(label, "pending", key));
        if (n.Brain) Add("brain_search","Search Second Brain");
        if (n.Files) Add("file_read","Read project files");
        foreach (var app in n.RequiredApps) Add(app, "Check " + app);
        if (n.Connector && n.Vision) Add("web_image","Inspect linked images");
        if (n.Browser && !n.Connector) Add("web","Check online sources");
        if (n.Seo) Add("seo_harvest","Collect SEO data");
        if (n.Terminal) Add("terminal_run","Run terminal commands");
        if (n.ImageGeneration) Add("image_generate","Generate images");
        if (n.VideoGeneration) Add("video_generate","Generate video");
        if (n.Document) Add("document_create","Create the document");
        if (n.GitHub) Add("github","Check GitHub");
        Items = [.. steps];
    }

    // Only executor events create live action rows. Repeated calls get independent identities.
    internal string? BeginAction(string tool, string label)
    {
        if (provider) return null;
        var key = "call/" + Guid.NewGuid().ToString("N");
        var row = new WorkItem(label, "active", key);
        var index = Array.FindIndex(Items, x => x.State == "pending" && x.Key == ToolKey(tool));
        if (index >= 0) Items[index] = row;
        else Items = [.. Items.TakeLast(79), row];
        return key;
    }

    internal bool FinishAction(string? key, bool ok)
    {
        if (key == null || provider) return false;
        int index = Array.FindIndex(Items, x => x.Key == key && x.State == "active");
        if (index < 0) return false;
        Items[index] = Items[index] with { State = ok ? "done" : "blocked" };
        return true;
    }

    private static string ToolKey(string tool) => tool switch
    {
        "gmail_lookup" => "Gmail",
        "browser_open" or "web_read" or "web_search" or "browser_read" => "web",
        "github_status" or "github_sync" => "github",
        _ => tool
    };
    internal bool HasActivity => Items.Length > 1 || Items.Any(i => i.State != "pending");

    internal static WorkItem Final(WorkItem step) => step.State switch
    {
        "active" => step with { State = "unconfirmed" },
        "pending" => step with { State = "skipped" },
        _ => step
    };

    internal bool Update(string tool, string state)
    {
        if (provider) return false;
        var key = ToolKey(tool);
        int i = Array.FindIndex(Items, x => x.Key == key);
        if (i < 0 || Items[i].State == state) return false;
        Items[i] = Items[i] with { State = state };
        return true;
    }

    internal WorkItem[]? Snapshot() => !HasActivity ? null : Items.Select(Final).ToArray();
}
