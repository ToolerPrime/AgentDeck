using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Headless Nexus Mods download for a Premium account. Resolves a mod id (or mod page URL) to its primary/newest MAIN file,
/// asks the Nexus API for a Premium download link (no nxm key, no browser), and returns the direct CDN URL for the caller to fetch.
/// Works even for mods whose author disabled the website's Manual download (manager-only), because the API link is account-based.
/// The key is read from the vault (NEXUS_API_KEY) and only ever sent in the apikey header.
/// </summary>
internal static partial class NexusApi
{
    internal sealed record NexusFile(Uri Uri, string FileName, string Version);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private const string Base = "https://api.nexusmods.com/v1";

    [GeneratedRegex(@"nexusmods\.com/([a-z0-9]+)/mods/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ModUrl();

    /// <summary>Parses "mod" into (game domain, mod id). A full mod URL wins; otherwise the game argument, defaulting to Skyrim Special Edition.</summary>
    internal static (string Game, int Id) Parse(string mod, string? game)
    {
        mod = mod.Trim();
        if (ModUrl().Match(mod) is { Success: true } m)
            return (m.Groups[1].Value.ToLowerInvariant(), int.Parse(m.Groups[2].Value));
        var domain = string.IsNullOrWhiteSpace(game) ? "skyrimspecialedition" : game.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(domain, "^[a-z0-9]+$")) throw new InvalidOperationException("game must be a Nexus domain like skyrimspecialedition or cyberpunk2077.");
        if (!int.TryParse(Regex.Match(mod, @"\d+").Value, out var id) || id <= 0) throw new InvalidOperationException("mod must be a numeric Nexus mod id or a mod page URL.");
        return (domain, id);
    }

    internal static async Task<NexusFile> ResolveAsync(string mod, string? game, string? file, string apiKey, CancellationToken ct)
    {
        var (domain, id) = Parse(mod, game);
        using var files = await GetAsync($"{Base}/games/{domain}/mods/{id}/files.json", apiKey, ct);
        var list = files.RootElement.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array ? fs : throw new InvalidOperationException($"No files listed for mod {id} on {domain}.");

        long fileId = 0; string name = "", version = "";
        bool WantId(JsonElement f) => long.TryParse(file, out var want) && f.TryGetProperty("file_id", out var fid) && fid.GetInt64() == want;
        static bool IsPrimary(JsonElement f) => f.TryGetProperty("is_primary", out var p) && p.ValueKind == JsonValueKind.True;
        static string Category(JsonElement f) => f.TryGetProperty("category_name", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
        static long Uploaded(JsonElement f) => f.TryGetProperty("uploaded_timestamp", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0;

        var chosen = default(JsonElement); var found = false; long best = -1;
        foreach (var f in list.EnumerateArray())
        {
            var category = Category(f);
            if (category is "OLD_VERSION" or "ARCHIVED") continue; // never the stale or removed files
            bool take;
            if (!string.IsNullOrWhiteSpace(file)) take = WantId(f);           // an explicit file id wins outright
            else if (IsPrimary(f)) { take = true; best = long.MaxValue; }      // the author's marked main file
            else take = Uploaded(f) > best && category is "MAIN" or "";         // newest MAIN, else newest uncategorised
            if (!take) continue;
            chosen = f; found = true;
            if (string.IsNullOrWhiteSpace(file) && !IsPrimary(f)) best = Uploaded(f); else if (!string.IsNullOrWhiteSpace(file)) break;
        }
        if (!found) throw new InvalidOperationException(string.IsNullOrWhiteSpace(file) ? $"No MAIN file to download for mod {id} on {domain}." : $"No file {file} on mod {id} ({domain}).");

        fileId = chosen.GetProperty("file_id").GetInt64();
        name = chosen.TryGetProperty("file_name", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString()! : chosen.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
        version = chosen.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        using var link = await GetAsync($"{Base}/games/{domain}/mods/{id}/files/{fileId}/download_link.json", apiKey, ct);
        var uri = link.RootElement.ValueKind == JsonValueKind.Array && link.RootElement.GetArrayLength() > 0
            && link.RootElement[0].TryGetProperty("URI", out var u) && u.GetString() is { Length: > 0 } cdn
            ? cdn : throw new InvalidOperationException("Nexus returned no download link for that file.");
        return new NexusFile(new Uri(uri), name, version);
    }

    private static async Task<JsonDocument> GetAsync(string url, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("apikey", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("AgentDeck/1.0");
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Nexus rejected the API key. Check NEXUS_API_KEY is a valid Premium key at nexusmods.com/users/myaccount?tab=api.",
                HttpStatusCode.NotFound => "That mod or file was not found on Nexus.",
                HttpStatusCode.TooManyRequests => "Nexus API rate limit reached. Wait a minute and retry.",
                _ => $"Nexus API error {(int)response.StatusCode}."
            });
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}
