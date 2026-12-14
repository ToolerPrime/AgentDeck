using System.Text.Json.Nodes;

namespace AgentDeck;

// The Jarvis HUD calendar panel pulls Google Calendar events through the person's own Composio connection
// (the same path the agent uses), so no extra Google sign-in or API key lives in AgentDeck. Local quick-tasks
// stay in the HUD's own storage; this file only fetches the real events.
internal static class JarvisCalendar
{
    // Events for the HUD: a flat list the panel groups by day. note carries any "connect this first" hint.
    internal static async Task<object> SampleAsync(CancellationToken ct)
    {
        if (Connectors.ComposioKey is null)
            return new { events = Array.Empty<object>(), note = "Turn on Composio in Connectors, then connect Google Calendar, to sync your calendar." };
        try
        {
            var now = DateTimeOffset.Now;
            var accounts = await Connectors.AccountIdsAsync("googlecalendar", ct);
            if (accounts.Length == 0)
                return new { events = Array.Empty<object>(), note = "Connect Google Calendar in Connect apps (top bar) to sync your calendar." };
            // Composio Connect runs app tools through COMPOSIO_MULTI_EXECUTE_TOOL; one item per signed-in calendar account, merged.
            var args = new { timeMin = now.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:sszzz"), timeMax = now.AddDays(45).ToString("yyyy-MM-ddTHH:mm:sszzz"), singleEvents = true, orderBy = "startTime", maxResults = 100,
                fields = "items(summary,start,end)" }; // only what the panel shows: a full response comes back as a cut preview with no events
            var data = await Connectors.ConnectCallAsync(Connectors.ComposioKey, "COMPOSIO_MULTI_EXECUTE_TOOL",
                new { tools = accounts.Select(a => new { tool_slug = "GOOGLECALENDAR_EVENTS_LIST", arguments = args, account = a }).ToArray(), sync_response_to_workbench = false }, ct);
            var events = Items(data).Select(Parse).Where(e => e is not null).ToArray();
            return new { events, note = events.Length == 0 ? "No upcoming events." : null };
        }
        catch (Exception ex)
        {
            return new { events = Array.Empty<object>(), note = TextSafety.Clean(ex.Message) };
        }
    }

    // Every "items" array in the response, wherever Composio nests each account's result.
    internal static IEnumerable<JsonNode?> Items(JsonNode? n) => n switch
    {
        JsonObject o => (o["items"] as JsonArray ?? []).Concat(o.Where(p => p.Key != "items").SelectMany(p => Items(p.Value))),
        JsonArray a => a.SelectMany(Items),
        _ => [],
    };

    private static object? Parse(JsonNode? n)
    {
        var start = n?["start"]; var end = n?["end"];
        var startText = start?["dateTime"]?.ToString() ?? start?["date"]?.ToString();
        if (startText is null) return null;
        var allDay = start?["dateTime"] is null;
        var endText = end?["dateTime"]?.ToString() ?? end?["date"]?.ToString();
        return new { title = n?["summary"]?.ToString() ?? "(busy)", start = startText, end = endText, allDay };
    }
}
