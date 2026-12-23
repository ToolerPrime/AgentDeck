using System.Text.Json;

namespace AgentDeck;

// Only known read operations in the same connector session can share one explicit grant.
internal sealed record GmailRead(string Server, string Session, bool Threads)
{
    public static GmailRead? Parse(string server, string tool, JsonElement args)
    {
        static bool Keys(JsonElement e, params string[] names) => e.ValueKind == JsonValueKind.Object
            && e.EnumerateObject().All(p => names.Contains(p.Name))
            && e.EnumerateObject().Select(p => p.Name).Distinct().Count() == e.EnumerateObject().Count();
        if (server is not ("composio" or Connectors.AppsId) || tool != "COMPOSIO_MULTI_EXECUTE_TOOL"
            || !Keys(args, "session_id", "current_step", "sync_response_to_workbench", "tools")
            || args.Get("session_id") is not { ValueKind: JsonValueKind.String } id || string.IsNullOrWhiteSpace(id.GetString())
            || args.Get("current_step").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String)
            || args.Get("sync_response_to_workbench").ValueKind != JsonValueKind.False
            || args.Get("tools") is not { ValueKind: JsonValueKind.Array } batch || batch.GetArrayLength() == 0) return null;
        var threads = false;
        foreach (var call in batch.EnumerateArray())
        {
            if (!Keys(call, "tool_slug", "arguments") || call.Get("tool_slug").ValueKind != JsonValueKind.String) return null;
            var p = call.Get("arguments");
            switch (call.Str("tool_slug"))
            {
                case "GMAIL_FETCH_EMAILS" when Keys(p, "query", "max_results", "verbose", "page_token")
                    && p.Get("query").ValueKind == JsonValueKind.String && p.Get("verbose").ValueKind is JsonValueKind.Undefined or JsonValueKind.False or JsonValueKind.True
                    && p.Get("page_token").ValueKind is JsonValueKind.Undefined or JsonValueKind.String
                    && p.Get("max_results").ValueKind is JsonValueKind.Undefined or JsonValueKind.Number: break;
                case "GMAIL_FETCH_MESSAGE_BY_THREAD_ID" when Keys(p, "thread_id") && p.Get("thread_id").ValueKind == JsonValueKind.String:
                    threads = true;
                    break;
                default: return null;
            }
        }
        return new(server, id.GetString()!, threads);
    }
}

// The display layer only receives short labels. Never retain connector payloads here.
internal sealed record ToolProgress(string Brand, string Label)
{
    public static readonly AsyncLocal<Action<ToolProgress>?> Current = new();
    public static ToolProgress Connector(string server, string tool, JsonElement args)
    {
        if (server.Contains("playwright", StringComparison.OrdinalIgnoreCase)) return new("Playwright",
            tool.Contains("screenshot", StringComparison.OrdinalIgnoreCase) ? "Capturing a Playwright screenshot" : "Using Playwright");
        if (server is "composio" or Connectors.AppsId && tool == "COMPOSIO_MULTI_EXECUTE_TOOL"
            && args.ValueKind == JsonValueKind.Object && args.Get("tools") is { ValueKind: JsonValueKind.Array } batch)
        {
            var steps = batch.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
                .Select(c => Service(c.Str("tool_slug") ?? "")).Distinct().ToArray();
            if (steps.Length == 1) return steps[0];
            if (steps.Length > 1 && steps.All(x => x.Brand == "Gmail"))
                return steps.All(x => x.Label is "Searching Gmail" or "Reading Gmail threads")
                    ? new("Gmail", "Searching Gmail and reading threads") : new("Gmail", "Using Gmail");
            return new("Composio", "Using connected apps");
        }
        if (tool.StartsWith("COMPOSIO_SEARCH_", StringComparison.Ordinal)) return new("Composio", "Finding connected tools");
        if (tool.StartsWith("COMPOSIO_MANAGE_", StringComparison.Ordinal)) return new("Composio", "Checking connections");
        return Service(tool) is { Brand: not "Composio" } specific ? specific : new(server, "Using " + Connectors.NameOf(server));
    }

    private static ToolProgress Service(string slug) => slug switch
    {
        "GMAIL_FETCH_EMAILS" => new("Gmail", "Searching Gmail"),
        "GMAIL_FETCH_MESSAGE_BY_THREAD_ID" => new("Gmail", "Reading Gmail threads"),
        _ => slug.Split('_')[0] switch
        {
            "GMAIL" => new("Gmail", "Using Gmail"),
            "GOOGLEDRIVE" => new("Google Drive", "Using Google Drive"),
            "GOOGLECALENDAR" => new("Google Calendar", "Checking Google Calendar"),
            "GOOGLESHEETS" => new("Google Sheets", "Using Google Sheets"),
            "NOTION" => new("Notion", "Using Notion"),
            "SLACK" => new("Slack", "Using Slack"),
            "GITHUB" => new("GitHub", "Using GitHub"),
            _ => new("Composio", "Using connected apps")
        }
    };

    internal static ToolProgress Command(string command)
    {
        var words = command.TrimStart().ToLowerInvariant().Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        var first = words.FirstOrDefault() ?? "";
        if (first == "playwright" || first is "npx" or "pnpm" or "yarn" or "bunx" && words.ElementAtOrDefault(1) == "playwright")
            return new("Playwright", words.Contains("test") ? "Running Playwright tests" : "Using Playwright");
        if (words.Contains("--version") && first is "python" or "python3" && words.Contains("git"))
            return new("Terminal", "Check Python and Git versions");
        var verb = words.ElementAtOrDefault(1) ?? "";
        return new("Terminal", (first, verb) switch
        {
            ("git", "status" or "diff") => "Checking changed files",
            ("git", "log" or "show") => "Reviewing commit history",
            ("git", "fetch" or "pull") => "Fetching repository updates",
            ("git", "push") => "Pushing commits",
            ("git", "commit") => "Creating a commit",
            ("dotnet", "build") => "Building the app",
            ("dotnet", "test") or ("npm" or "pnpm" or "yarn", "test") or ("pytest", _) => "Running tests",
            ("dotnet", "publish") => "Packaging the app",
            ("rg" or "grep" or "select-string", _) => "Searching files",
            ("cat" or "get-content" or "head" or "tail", _) => "Reading a file",
            ("ls" or "get-childitem" or "dir", _) => "Listing files",
            ("pwd" or "get-location", _) => "Checking the working folder",
            _ => "Running a command"
        });
    }

    internal static string Site(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return "Browser";
        var host = uri.IdnHost.ToLowerInvariant();
        foreach (var (domain, brand) in Sites)
            if (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal)) return brand;
        return "Browser";
    }
    private static readonly (string, string)[] Sites = [("mail.google.com","Gmail"), ("drive.google.com","Google Drive"),
        ("github.com","GitHub"), ("notion.so","Notion"), ("cloudflare.com","Cloudflare"), ("stripe.com","Stripe"), ("dropbox.com","Dropbox")];
}
