using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal static class ZephyrSearch
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 4_000_000 };

    internal static async Task<string> SearchAsync(bool grants, string query, CancellationToken ct)
    {
        if (query.Length is < 2 or > 80 || !Regex.IsMatch(query, @"^[\p{L}\p{N} .,&()/\-]+$"))
            return "Use a short public search term, for example /demand bridge inspection or /grants corrosion.";
        var today = DateTime.UtcNow.Date;
        var url = grants ? "https://api.grants.gov/v1/api/search2" : "https://api.usaspending.gov/api/v2/search/spending_by_award/";
        object request = grants ? new { rows = 30, keyword = query, oppStatuses = "posted", eligibilities = "23|99", fundingInstruments = "G|CA" }
            : new
            {
                filters = new { time_period = new[] { new { start_date = today.AddYears(-2).ToString("yyyy-MM-dd"), end_date = today.ToString("yyyy-MM-dd") } },
                    award_type_codes = new[] { "A", "B", "C", "D" }, keywords = new[] { query } },
                fields = new[] { "Award ID", "Recipient Name", "Award Amount", "Awarding Agency", "Description", "Start Date", "End Date" },
                limit = 30, page = 1, sort = "Award Amount", order = "desc"
            };
        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new System.Net.Http.StringContent(System.Text.Json.JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json")
        };
        message.Headers.UserAgent.ParseAdd("AgentDeck/0.7 (Zephyr public procurement research)");
        message.Headers.Accept.ParseAdd("application/json");
        using var response = await Client.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var rows = (grants ? root?["data"]?["oppHits"] : root?["results"]) as JsonArray
            ?? throw new InvalidOperationException("The source did not return a results list.");
        return Report(rows, grants, today);
    }

    internal static string Report(JsonArray rows, bool grants, DateTime today)
    {
        string Clean(JsonObject r, string key, int n = 135)
        {
            var value = Regex.Replace(r[key]?.ToString() ?? "", @"\s+", " ").Trim();
            return value.Length > n ? value[..n] + "…" : value;
        }
        var lines = new List<string> { grants
            ? $"Grants.gov • {today:yyyy-MM-dd} • posted grants and cooperative agreements, small business or unrestricted. Check the full notice for exceptions, partners and cost share. A match is not an eligibility decision."
            : $"USAspending • {today:yyyy-MM-dd} • two-year contract search, up to 30 largest matches. Historical awards are buyer leads, not open bids, budgets or profit." };
        var list = rows.OfType<JsonObject>().Where(r => Clean(r, grants ? "id" : "generated_internal_id").Length > 0)
            .DistinctBy(r => Clean(r, grants ? "id" : "generated_internal_id")).ToArray();
        if (!grants)
        {
            var repeats = list.GroupBy(r => Clean(r, "Awarding Agency")).Where(g => g.Count() > 1 && g.Key != "")
                .OrderByDescending(g => g.Count()).Take(5).Select(g => $"{g.Key} ({g.Count()})").ToArray();
            if (repeats.Length > 0) lines.Add("Repeat agencies in this sample: " + string.Join(", ", repeats));
        }
        var shown = 0;
        foreach (var r in list)
        {
            if (grants)
            {
                var id = Clean(r, "id");
                if (!long.TryParse(id, out _) || Clean(r, "oppStatus") != "posted") continue;
                var due = Clean(r, "closeDate");
                if (DateTime.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date < today) continue;
                lines.Add($"{Clean(r, "number")} • {Clean(r, "agencyCode")} • closes {(due == "" ? "verify date" : due)}\n{Clean(r, "title")}\nhttps://www.grants.gov/search-results-detail/{id}");
            }
            else
            {
                var key = Uri.EscapeDataString(Clean(r, "generated_internal_id", 300));
                var amount = decimal.TryParse(Clean(r, "Award Amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost)
                    ? cost.ToString("C0", CultureInfo.GetCultureInfo("en-US")) : "unreported";
                lines.Add($"{Clean(r, "Awarding Agency")} • {Clean(r, "Recipient Name")} • {amount} • end {Clean(r, "End Date")}\n{Clean(r, "Description")}\nhttps://www.usaspending.gov/award/{key}");
            }
            if (++shown == 10) break;
        }
        if (shown == 0) lines.Add("No matching entries to show. Try a broader term.");
        return TextSafety.Clean(string.Join("\n\n", lines));
    }
}
