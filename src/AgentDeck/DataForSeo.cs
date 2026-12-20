using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

/// <summary>DataForSEO (api.dataforseo.com): paid Google results for seo_harvest when the call sets engine "dataforseo". Used only when
/// named, since each request is billed. DATAFORSEO_LOGIN and DATAFORSEO_PASSWORD from Settings > Keys and logins.</summary>
internal static class DataForSeo
{
    internal const string LoginName = "DATAFORSEO_LOGIN", PasswordName = "DATAFORSEO_PASSWORD";
    internal static readonly Uri Base = new("https://api.dataforseo.com/v3/");

    /// <summary>Live Google organic results, advanced (one task per call; billed per 10 results of depth). United States, English.</summary>
    internal static async Task<Serp> SerpAsync(string query, int count, CancellationToken ct, HttpMessageHandler? handler = null, (string Login, string Password)? keys = null)
    {
        var (login, password) = keys ?? (Vault.Key(LoginName) is { } l && Vault.Key(PasswordName) is { } p ? (l, p)
            : throw new InvalidOperationException("DataForSEO needs DATAFORSEO_LOGIN and DATAFORSEO_PASSWORD under Settings > Keys and logins."));
        using var http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, handler is null) { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(120) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login}:{password}")));
        using var response = await http.PostAsync("serp/google/organic/live/advanced",
            JsonContent.Create(new[] { new { keyword = query, location_code = 2840, language_code = "en", device = "desktop", depth = count } }), ct);
        if ((int)response.StatusCode == 401) throw new InvalidOperationException("DataForSEO refused the login. Check DATAFORSEO_LOGIN and DATAFORSEO_PASSWORD.");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Parse(json.RootElement, query);
    }

    internal static Serp Parse(JsonElement root, string query)
    {
        var task = root.Get("tasks").Items().FirstOrDefault();
        // 20000 is DataForSEO's "Ok."; anything else (40xxx credits or limits) is reported, not turned into empty results.
        if (task.ValueKind != JsonValueKind.Object || task.Int("status_code") is not 20000)
            return new(query, "dataforseo", [], [], null, [], [], "dataforseo: " + ((task.ValueKind == JsonValueKind.Object ? task.Str("status_message") : root.Str("status_message")) ?? "no result"));
        var items = task.Get("result").Items().FirstOrDefault().Get("items").Items().ToArray();
        var organic = items.Where(i => i.Str("type") == "organic")
            .Select(i => new SerpHit(i.Int("rank_group") ?? 0, i.Str("title") ?? "", i.Str("url") ?? "", i.Str("description") ?? "")).Where(h => h.Url.Length > 0).ToArray();
        var paa = items.Where(i => i.Str("type") == "people_also_ask").SelectMany(i => i.Get("items").Items()).Select(i => i.Str("title")).OfType<string>().ToArray();
        var overview = items.FirstOrDefault(i => i.Str("type") == "ai_overview");
        var text = overview.ValueKind == JsonValueKind.Object ? string.Join("\n", overview.Get("items").Items().Select(i => i.Str("text")).OfType<string>()) : "";
        var cited = overview.ValueKind == JsonValueKind.Object ? overview.Get("references").Items().Select(r => r.Str("url")).OfType<string>().Distinct().ToArray() : [];
        var related = items.Where(i => i.Str("type") == "related_searches").SelectMany(i => i.Get("items").Items()).Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).OfType<string>().ToArray();
        return new(query, "dataforseo", organic, paa, text.Length > 0 ? text : null, cited, related);
    }
}
