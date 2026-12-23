using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal static class ZephyrBids
{
    internal const string Site = "https://zephyr-contracting.trevor-c2f.workers.dev";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 4_000_000 };

    internal static JsonObject Read(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : new();
    internal static JsonObject Parse(string text)
    {
        if (text.Length > 8_000_000) throw new InvalidDataException("Workspace too large.");
        var root = JsonNode.Parse(text);
        if (root is JsonArray rows) root = new JsonObject { ["items"] = rows.DeepClone() };
        if (root is not JsonObject obj || obj["items"] is not JsonArray { Count: <= 1000 })
            throw new InvalidDataException("Expected a Zephyr workspace with up to 1,000 items.");
        return obj;
    }

    internal static void Merge(JsonObject state, JsonObject incoming, bool workspace)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var row in (state["items"] as JsonArray ?? []).Concat(incoming["items"]!.AsArray()).OfType<JsonObject>())
        {
            var id = row["id"]?.ToString();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 100 || id is "__proto__" or "constructor" or "prototype" ||
                string.IsNullOrWhiteSpace(row["title"]?.ToString()) ||
                !Uri.TryCreate(row["url"]?.ToString(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) continue;
            byId[id] = row;
        }
        if (byId.Count > 1000) throw new InvalidDataException("Merged workspace exceeds the site limit of 1,000 items.");
        state["items"] = new JsonArray(byId.Values.Select(r => r.DeepClone()).ToArray());
        if (workspace)
        {
            if (incoming["pins"] is JsonArray pins) state["pins"] = pins.DeepClone();
            if (incoming["review"] is JsonObject review) state["review"] = review.DeepClone();
        }
    }

    internal static async Task Refresh(JsonObject state, CancellationToken ct)
    {
        async Task<(string, JsonObject?)> Fetch(string key, string label)
        {
            try
            {
                var raw = await Client.GetStringAsync(Site + "/api/bids/" + key, ct);
                var src = Parse(raw);
                return ($"{label}: {src["items"]!.AsArray().Count}" + (src["partial"]?.ToString() == "true" ? " (partial)" : ""), src);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            { return (label + ": unavailable, cached records may be stale", null); }
        }
        var feeds = await Task.WhenAll(Fetch("sam", "SAM.gov"), Fetch("scan", "Sourcewell"));
        ct.ThrowIfCancellationRequested();
        if (feeds.All(f => f.Item2 is null)) throw new InvalidOperationException("Both feeds are unavailable. Previous data kept.");
        foreach (var (_, feed) in feeds) if (feed is not null) Merge(state, feed, false);
        state["coverage"] = string.Join(" • ", feeds.Select(f => f.Item1));
        state["refreshed"] = DateTimeOffset.UtcNow.ToString("u");
    }

    internal static void Write(string path, JsonObject state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = state.ToJsonString();
        if (text.Length > 8_000_000) throw new InvalidDataException("Workspace too large.");
        var temp = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, text);
        File.Move(temp, path, true);
    }

    internal static string Detail(JsonObject state, string id)
    {
        var row = (state["items"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(r => string.Equals(id, r["id"]?.ToString(), StringComparison.OrdinalIgnoreCase));
        if (row == null) return "Run /bids first, then use /bid followed by the exact notice ID.";
        var data = JsonSerializer.Serialize(new { notice = row, review = (state["review"] as JsonObject)?[row["id"]!.ToString()] },
            new JsonSerializerOptions { WriteIndented = true });
        return "Unverified workspace data. Check the current notice and all amendments.\n" + TextSafety.Clean(data[..Math.Min(data.Length, 7000)]);
    }

    internal static string Summary(JsonObject state, bool display = false)
    {
        if (state["items"] is not JsonArray items) return "No bid snapshot yet. Run /bids to refresh.";
        var pins = (state["pins"] as JsonArray ?? []).Select(n => n?.ToString()).ToHashSet();
        var rows = items.OfType<JsonObject>().Where(r => r["inactive"]?.ToString() != "true")
            .OrderByDescending(r => pins.Contains(r["id"]?.ToString()))
            .ThenBy(r => DateOnly.TryParse(r["due"]?.ToString(), out var d) && d >= DateOnly.FromDateTime(DateTime.Today) ? d : DateOnly.MaxValue);
        var lines = new List<string> { $"Last feed check: {state["refreshed"] ?? "none"} • {state["coverage"] ?? "import only"}. {items.Count} cached records. Selected entries only, pinned first. Verify deadlines and eligibility." };
        foreach (var r in rows.Take(25))
        {
            var id = r["id"]!.ToString();
            var line = display
                ? $"\n{(pins.Contains(id) ? "★ " : "")}{r["title"]} • {r["agency"]}\n{r["kind"]} • due {r["due"] ?? "verify"} • /bid {id}\n{r["url"]}"
                : JsonSerializer.Serialize(new { id, pinned = pins.Contains(id), kind = r["kind"], title = r["title"], agency = r["agency"], due = r["due"], url = r["url"], track = r["track"] });
            if (lines.Sum(l => l.Length) + line.Length > 5500) break;
            lines.Add(line);
        }
        return TextSafety.Clean(string.Join("\n", lines));
    }
}
