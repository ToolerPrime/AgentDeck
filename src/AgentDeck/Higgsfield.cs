using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentDeck;

/// <summary>Higgsfield (api.higgsfield.ai): cloud video for video_generate, used only when the call names it. Paid per clip, so it is
/// never picked by itself, and local-only chats and Going Dark refuse it. Keys HF_API_KEY_ID and HF_API_KEY_SECRET from Settings > Keys and logins.</summary>
internal static class Higgsfield
{
    internal const string KeyIdName = "HF_API_KEY_ID", SecretName = "HF_API_KEY_SECRET";
    internal static readonly Uri Base = new("https://api.higgsfield.ai/");
    // Kling 4.5 Preview text to video: 3 to 45 seconds, 1080p (docs.higgsfield.ai/docs/models/kling-4-5-preview/text-to-video, 2026-12-19).
    internal const string Endpoint = "kling-video/v4.5-preview/text-to-video";

    internal static bool Ready => Vault.Key(KeyIdName) is not null && Vault.Key(SecretName) is not null;

    internal static object Body(VideoPrompts p) => new { prompt = p.Positive, duration = Math.Clamp(p.Seconds, 3, 45), aspect_ratio = p.Aspect, resolution = "1080p" };

    /// <summary>Submits, polls the returned status URL until the request ends, then saves the mp4 in folder.</summary>
    internal static async Task<string> GenerateAsync(string keyId, string secret, VideoPrompts prompts, string folder, Action<string> say, CancellationToken ct,
        HttpMessageHandler? handler = null, TimeSpan? poll = null)
    {
        using var api = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, handler is null) { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(60) };
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Key", $"{keyId}:{secret}");
        using var submit = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(Body(prompts)) };
        submit.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var accepted = await api.SendAsync(submit, ct);
        if (!accepted.IsSuccessStatusCode) throw new InvalidOperationException(Failure((int)accepted.StatusCode));
        var status = Own(JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(ct)).RootElement.Str("status_url"));
        for (var started = DateTime.UtcNow; DateTime.UtcNow - started < TimeSpan.FromMinutes(30);)
        {
            await Task.Delay(poll ?? TimeSpan.FromSeconds(5), ct);
            string reply; // the clip is already paid for, so a passing error waits for the next poll
            try { reply = await api.GetStringAsync(status, ct); }
            catch (Exception ex) when (Passing(ex, ct)) { continue; }
            catch (HttpRequestException ex) { throw new InvalidOperationException($"Higgsfield answered {(int?)ex.StatusCode} to a status check. The paid request is at {status}"); }
            using var json = JsonDocument.Parse(reply);
            var state = json.RootElement.Str("status");
            say($"Higgsfield: {state?.Replace('_', ' ')}…");
            switch (state)
            {
                case "completed":
                    var url = json.RootElement.Get("video").Str("url") is { } u && Uri.TryCreate(u, UriKind.Absolute, out var video) && video.Scheme == "https"
                        ? video : throw new InvalidOperationException("Higgsfield finished without an https video link.");
                    // The CDN link carries no key: a separate client, so the Authorization header never leaves api.higgsfield.ai.
                    using (var cdn = new HttpClient(handler ?? new SocketsHttpHandler(), handler is null) { Timeout = TimeSpan.FromMinutes(5) })
                    {
                        byte[] mp4;
                        for (var attempt = 1; ; attempt++)
                        {
                            try { mp4 = await cdn.GetByteArrayAsync(url, ct); break; }
                            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                            {
                                if (attempt == 3) throw new InvalidOperationException($"Higgsfield made the video but the download failed. It is at {url.AbsoluteUri}");
                                await Task.Delay(poll ?? TimeSpan.FromSeconds(5), ct);
                            }
                        }
                        if (mp4.Length < 12 || !mp4.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidOperationException($"Higgsfield did not return an mp4 video. The link is {url.AbsoluteUri}");
                        Directory.CreateDirectory(folder); var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4");
                        await File.WriteAllBytesAsync(path, mp4, ct); return path;
                    }
                case "nsfw": throw new InvalidOperationException("Higgsfield's moderation rejected this prompt or its result.");
                case "failed" or "canceled": throw new InvalidOperationException($"Higgsfield {state} the request.");
            }
        }
        throw new TimeoutException($"Higgsfield did not finish within 30 minutes. The paid request is at {status}");
    }

    // A dropped connection, timeout, 429 or 5xx; never the user's Stop.
    private static bool Passing(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is TaskCanceledException or HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError };

    // The key only ever goes to api.higgsfield.ai: a status link to any other host is refused.
    internal static Uri Own(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == Base.Host
        ? u : throw new InvalidOperationException("Higgsfield answered without its own status link.");

    private static string Failure(int code) => code switch
    {
        401 => "Higgsfield refused the key. Check HF_API_KEY_ID and HF_API_KEY_SECRET under Settings > Keys and logins.",
        402 => "Higgsfield says the account is out of credits.",
        404 or 423 or 503 => "This Higgsfield account cannot use Kling 4.5 Preview right now.",
        429 => "Higgsfield is rate limiting this account. Try again shortly.",
        _ => $"Higgsfield answered {code}.",
    };
}
