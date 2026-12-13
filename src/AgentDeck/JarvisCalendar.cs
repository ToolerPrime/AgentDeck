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
            // shortcut: Composio GOOGLECALENDAR_EVENTS_LIST argument and response field names are assumed from Google's
            // events.list; if Composio reports an unknown argument, adjust these names. Parsing below is tolerant.
            var args = new
            {
                calendar_id = "primary",
                timeMin = now.AddDays(-1).ToString("o"),
                timeMax = now.AddDays(45).ToString("o"),
                single_events = true,
                order_by = "startTime",
                max_results = 100,
            };
            var data = await Connectors.ConnectCallAsync(Connectors.ComposioKey, "GOOGLECALENDAR_EVENTS_LIST", args, ct);
            var items = (data?["items"] ?? data?["events"] ?? data?["response_data"]?["items"] ?? data) as JsonArray ?? [];
            var events = items.Select(Parse).Where(e => e is not null).ToArray();
            return new { events, note = events.Length == 0 ? "No upcoming events." : null };
        }
        catch (Exception ex)
        {
            return new { events = Array.Empty<object>(), note = TextSafety.Clean(ex.Message) };
        }
    }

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
