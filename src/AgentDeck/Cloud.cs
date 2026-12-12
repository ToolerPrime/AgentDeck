using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal sealed record CloudSession(string Access, string Refresh, long ExpiresAt, string UserId, string Login, string Name);

// AgentDeck accounts: a Supabase project (shared chats and agents, public devices, borrow requests). Sign-in trades the user's
// GitHub token for a session in the github-login function; the GitHub token itself is never stored there. Row-level security
// decides what each account can read and write, so this client only carries the session.
internal static class Cloud
{
    public const string Url = "https://uhdokufyufrtcfkobvib.supabase.co/";
    // Publishable key: safe to ship in the app; it grants nothing without row-level security allowing it.
    public const string Key = "sb_publishable_tRu7zyRq-gTaQLUAtb6JgQ_UvXfb-yM";
    private static readonly HttpClient Http = new() { BaseAddress = new Uri(Url), Timeout = TimeSpan.FromSeconds(25) };
    private static readonly SemaphoreSlim Refreshing = new(1);
    private static DeckStore? store;
    public static CloudSession? Session { get; private set; }

    public static void Load(DeckStore saved)
    {
        store = saved;
        try { Session = saved.Load("cloud-session", "") is { Length: > 0 } text ? JsonSerializer.Deserialize<CloudSession>(Connectors.Unprotect(text)) : null; }
        catch (Exception ex) when (ex is JsonException or FormatException or System.Security.Cryptography.CryptographicException) { Session = null; }
    }

    private static void Keep(CloudSession? session)
    {
        Session = session;
        store?.Save("cloud-session", session is null ? "" : Connectors.Protect(JsonSerializer.Serialize(session)));
    }

    public static void SignOut() => Keep(null);

    public static async Task<CloudSession> SignInAsync(string githubToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "functions/v1/github-login") { Content = JsonContent.Create(new { github_token = githubToken }) };
        request.Headers.Add("apikey", Key);
        using var response = await Http.SendAsync(request, ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!response.IsSuccessStatusCode || body?["access_token"] is null) throw new InvalidOperationException(body?["error"]?.ToString() ?? "Sign-in failed (" + (int)response.StatusCode + ").");
        var session = new CloudSession(body["access_token"]!.ToString(), body["refresh_token"]!.ToString(), body["expires_at"]!.GetValue<long>(),
            body["user_id"]!.ToString(), body["login"]!.ToString(), body["name"]?.ToString() ?? body["login"]!.ToString());
        Keep(session);
        return session;
    }

    private static async Task<string> TokenAsync(CancellationToken ct)
    {
        if (Session is null) throw new InvalidOperationException("Sign in to your AgentDeck account in Settings first.");
        if (Session.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds() > 90) return Session.Access;
        await Refreshing.WaitAsync(ct);
        try
        {
            if (Session is null) throw new InvalidOperationException("Signed out.");
            if (Session.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds() > 90) return Session.Access;
            using var request = new HttpRequestMessage(HttpMethod.Post, "auth/v1/token?grant_type=refresh_token") { Content = JsonContent.Create(new { refresh_token = Session.Refresh }) };
            request.Headers.Add("apikey", Key);
            using var response = await Http.SendAsync(request, ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!response.IsSuccessStatusCode || body?["access_token"] is null)
            {
                if ((int)response.StatusCode is 400 or 401) Keep(null);
                throw new InvalidOperationException("Your AgentDeck sign-in expired. Sign in again in Settings.");
            }
            Keep(Session with { Access = body["access_token"]!.ToString(), Refresh = body["refresh_token"]!.ToString(), ExpiresAt = body["expires_at"]!.GetValue<long>() });
            return Session!.Access;
        }
        finally { Refreshing.Release(); }
    }

    /// <summary>One REST call as the signed-in account. Path is relative to the project, e.g. "rest/v1/devices?public=eq.true".</summary>
    public static async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, string? prefer = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("apikey", Key);
        request.Headers.Authorization = new("Bearer", await TokenAsync(ct));
        if (prefer is not null) request.Headers.Add("Prefer", prefer);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = text.Length > 0 && text[0] == '{' ? JsonNode.Parse(text) is { } error ? (error["message"] ?? error["error"])?.ToString() : null : null;
            throw new InvalidOperationException("AgentDeck account: " + TextSafety.Clean(message ?? ((int)response.StatusCode).ToString()));
        }
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    public static Task<JsonNode?> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);
    public static Task<JsonNode?> RpcAsync(string name, object args, CancellationToken ct) => SendAsync(HttpMethod.Post, "rest/v1/rpc/" + name, args, ct);
    public static string Id(string value) => Uri.EscapeDataString(value);
}
