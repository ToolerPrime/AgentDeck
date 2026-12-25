using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

/// <summary>A Web Push to one phone, always empty: the phone maker's service learns that something waits for you, never what. The words on the lock screen are fixed in
/// Worker. Each push is signed with this PC's own key (VAPID, RFC 8292), so the address the phone gave is of no use to anyone else.</summary>
internal static class PhonePush
{
    /// <summary>Runs in the phone's browser when a push arrives. It never looks at what came with it.</summary>
    internal const string Worker = """
        addEventListener('push',e=>e.waitUntil(registration.showNotification('AgentDeck needs you.',{body:'Open it to see what.',tag:'ask',renotify:true})));
        addEventListener('notificationclick',e=>{e.notification.close();e.waitUntil(clients.matchAll({type:'window',includeUncontrolled:true}).then(open=>{if(!open[0])return clients.openWindow('/');open[0].postMessage('ask');return open[0].focus()}))});
        """;
    // An iPhone gives alerts only to a page that was added to the Home Screen and opens on its own.
    internal const string Manifest = """{"name":"AgentDeck","start_url":"/","display":"standalone","background_color":"#141719","theme_color":"#141719","icons":[{"src":"/icon.png","sizes":"256x256","type":"image/png"}]}""";

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    internal static async Task<HttpStatusCode> SendAsync(HttpRequestMessage request) { using var answer = await Http.SendAsync(request); return answer.StatusCode; }

    /// <summary>Only Google's and Apple's own push services, for Chrome on Android and for the iPhone. AgentDeck calls no other address a page gives it.</summary>
    internal static bool Allowed(string address) => address.Length <= 2000 && Uri.TryCreate(address, UriKind.Absolute, out var to) && to is { Scheme: "https", IsDefaultPort: true, UserInfo: "" }
        && (to.Host == "fcm.googleapis.com" || to.Host.EndsWith(".push.apple.com", StringComparison.Ordinal));

    /// <summary>The public half of the key, as the browser wants it: the push service takes only what this key has signed.</summary>
    internal static string PublicKey(ECDsa key) { var q = key.ExportParameters(false).Q; return Url([4, .. q.X!, .. q.Y!]); }

    /// <summary>contact: a public page about AgentDeck, which the push services want to see. Nothing about this PC or you.</summary>
    internal static HttpRequestMessage Request(string address, ECDsa key, string contact)
    {
        var to = new Uri(address);
        var claims = new { aud = to.GetLeftPart(UriPartial.Authority), exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), sub = contact };
        var signed = Url("""{"typ":"JWT","alg":"ES256"}"""u8.ToArray()) + "." + Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new ByteArrayContent([]) };
        request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={signed}.{Url(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256))}, k={PublicKey(key)}");
        request.Headers.Add("TTL", "3600"); // a phone that was off gets it for an hour, then it is old news
        request.Headers.Add("Urgency", "high");
        return request;
    }

    private static string Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
