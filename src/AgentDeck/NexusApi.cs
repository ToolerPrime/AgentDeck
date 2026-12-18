using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>
/// Headless Nexus Mods download for a Premium account. Resolves a mod id (or mod page URL) to the pinned file, or its primary or only MAIN file,
/// asks the Nexus API for a Premium download link (no nxm key, no browser), and returns the direct CDN URL for the caller to fetch.
/// Works even for mods whose author disabled the website's Manual download (manager-only), because the API link is account-based.
/// The key is read from the vault (NEXUS_API_KEY) and only ever sent in the apikey header.
/// </summary>
internal static partial class NexusApi
{
    /// <summary>Bytes is the size Nexus lists, when it lists one. Note tells about other files the person may have meant.</summary>
    internal sealed record NexusFile(Uri Uri, string FileName, string Version, long FileId = 0, long? Bytes = null, string Note = "");

    private static HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    /// <summary>Tests answer the API themselves; no request leaves this PC.</summary>
    internal static IDisposable UseForTests(HttpMessageHandler handler) { var real = Http; Http = new HttpClient(handler); return new Restore(() => Http = real); }
    private sealed class Restore(Action undo) : IDisposable { public void Dispose() => undo(); }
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

    /// <summary>A file id in a mod address ("?tab=files&amp;file_id=123") pins that file.</summary>
    internal static string? PinnedFile(string mod) => ModUrl().IsMatch(mod) && Regex.Match(mod, @"[?&]file_id=(\d+)") is { Success: true } m ? m.Groups[1].Value : null;

    internal static async Task<NexusFile> ResolveAsync(string mod, string? game, string? file, string apiKey, CancellationToken ct, string? version = null, string? name = null)
    {
        var (domain, id) = Parse(mod, game);
        if (string.IsNullOrWhiteSpace(file)) file = PinnedFile(mod);
        if (!string.IsNullOrWhiteSpace(file) && !long.TryParse(file, out _)) throw new InvalidOperationException("file must be a numeric Nexus file id.");
        using var files = await GetAsync($"{Base}/games/{domain}/mods/{id}/files.json", apiKey, ct);
        var list = files.RootElement.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array ? fs : throw new InvalidOperationException($"No files listed for mod {id} on {domain}.");

        static string Text(JsonElement f, string key) => f.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static long Number(JsonElement f, string key) => f.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        static string FileNameOf(JsonElement f) => Text(f, "file_name") is { Length: > 0 } n ? n : Text(f, "name");
        static bool IsPrimary(JsonElement f) => f.TryGetProperty("is_primary", out var p) && p.ValueKind == JsonValueKind.True;
        static string Line(JsonElement f) => $"{Number(f, "file_id")} = {TextSafety.Clean(Text(f, "name") is { Length: > 0 } n ? n : FileNameOf(f))}{(Text(f, "version") is { Length: > 0 } v ? " " + TextSafety.Clean(v) : "")}";
        bool Fits(JsonElement f) => (string.IsNullOrWhiteSpace(version) || Text(f, "version").Trim().TrimStart('v', 'V').Equals(version.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(name) || MainWindow.NameFits(FileNameOf(f), name));

        var all = list.EnumerateArray().ToArray();
        JsonElement chosen;
        var note = "";
        if (!string.IsNullOrWhiteSpace(file))
        {
            // A pinned file wins outright, an old version too: a game profile can depend on exactly that one.
            var pinned = all.Where(f => Number(f, "file_id") == long.Parse(file)).ToArray();
            if (pinned.Length == 0) throw new InvalidOperationException($"No file {file} on mod {id} ({domain}).");
            chosen = pinned[0];
            if (!Fits(chosen)) throw new InvalidOperationException($"File {Line(chosen)} on mod {id} is not the version or file name asked for, so it was not downloaded.");
        }
        else
        {
            var named = !string.IsNullOrWhiteSpace(version) || !string.IsNullOrWhiteSpace(name);
            // Without a version or name only current main files count, never the stale or removed ones.
            var current = all.Where(f => Text(f, "category_name") is not ("OLD_VERSION" or "ARCHIVED")).ToArray();
            var pool = named ? current.Where(Fits).ToArray() : current.Where(f => IsPrimary(f) || Text(f, "category_name") is "MAIN" or "").ToArray();
            if (named && pool.Length == 0) pool = all.Where(Fits).ToArray();
            if (pool.Length == 0) throw new InvalidOperationException(named ? $"No file on mod {id} ({domain}) has that version and name. Current files: {string.Join("; ", current.Take(10).Select(Line))}." : $"No MAIN file to download for mod {id} on {domain}.");
            var primary = pool.Where(IsPrimary).ToArray();
            // The author's marked main file, else the newest upload of the one thing offered. Different things are the person's choice.
            static string Thing(JsonElement f) => Regex.Replace(Text(f, "name"), @"[\s\-_.v]*\d[\d.\-_a-z]*$", "", RegexOptions.IgnoreCase).Trim().ToLowerInvariant();
            if (primary.Length != 1 && pool.Select(Thing).Distinct().Count() > 1)
                throw new InvalidOperationException($"Mod {id} ({domain}) has several different files that fit, so none was downloaded. Choose one and pass its id as file: {string.Join("; ", pool.Take(10).Select(Line))}.");
            chosen = primary.Length == 1 ? primary[0] : pool.OrderByDescending(f => Number(f, "uploaded_timestamp")).First();
            var others = pool.Where(f => Number(f, "file_id") != Number(chosen, "file_id")).ToArray();
            if (others.Length > 0) note = $" The mod also offers {string.Join("; ", others.Take(5).Select(Line))}.";
        }
        var fileId = Number(chosen, "file_id");
        var fileName = FileNameOf(chosen);
        var bytes = Number(chosen, "size_in_bytes");

        using var link = await GetAsync($"{Base}/games/{domain}/mods/{id}/files/{fileId}/download_link.json", apiKey, ct);
        var uri = link.RootElement.ValueKind == JsonValueKind.Array && link.RootElement.GetArrayLength() > 0
            && link.RootElement[0].TryGetProperty("URI", out var u) && u.GetString() is { Length: > 0 } cdn
            ? cdn : throw new InvalidOperationException("Nexus returned no download link for that file.");
        return new NexusFile(new Uri(uri), fileName, Text(chosen, "version"), fileId, bytes > 0 ? bytes : null, note);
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
                HttpStatusCode.Unauthorized => "Nexus rejected the API key. Check NEXUS_API_KEY at nexusmods.com/users/myaccount?tab=api.",
                HttpStatusCode.Forbidden when url.EndsWith("download_link.json", StringComparison.Ordinal) => "Nexus accepted the key but refused a direct download. Direct links need a Premium account, and some files are restricted. Open the mod page in the browser and use its Slow download button instead.",
                HttpStatusCode.Forbidden => "Nexus refused access to that mod. It may be hidden or under review.",
                HttpStatusCode.NotFound => "That mod or file was not found on Nexus.",
                HttpStatusCode.TooManyRequests => "Nexus API rate limit reached. Wait a minute and retry.",
                _ => $"Nexus API error {(int)response.StatusCode}."
            });
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}
