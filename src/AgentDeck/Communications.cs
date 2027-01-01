using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record CommunicationAccount(bool On = false, string? Secret = null, string? Identity = null, DateTimeOffset? Verified = null);
internal sealed record CommunicationIdentity(string Id, string Address, string Detail, string? AgentId = null)
{
    public override string ToString() => Address + " · " + Detail;
}
internal static class Communications
{
    private static readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(40) };
    internal static string Service(string service) => service is "email" or "phone" ? service : throw new InvalidOperationException("Choose email or phone.");
    internal static async Task<JsonElement> Request(string service, string secret, string path, JsonObject? body, CancellationToken ct, HttpClient? client = null)
    {
        Service(service);
        var token = Connectors.Unprotect(secret);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, (service == "email" ? "https://api.agentmail.to/v0/" : "https://api.agentphone.ai/v1/") + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await (client ?? http).SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        text = text.Replace(token, "[redacted]");
        if (text.Length > 250_000) throw new InvalidOperationException("The account response exceeded the preview limit. Narrow the request.");
        if (!response.IsSuccessStatusCode) { var error = TextSafety.Clean(text.Replace(token, "[redacted]")); throw new InvalidOperationException($"{service} returned {(int)response.StatusCode}: " + error[..Math.Min(700, error.Length)]); }
        using var json = JsonDocument.Parse(text); return json.RootElement.Clone();
    }
    internal static async Task<CommunicationIdentity[]> Identities(string service, string secret, CancellationToken ct, HttpClient? client = null)
    {
        var list = new List<CommunicationIdentity>(); string? next = null;
        for (var page = 0; page < 10; page++)
        {
            var path = service == "email" ? "inboxes?limit=100" + (next is null ? "" : "&page_token=" + Uri.EscapeDataString(next)) : "numbers?limit=100&offset=" + (page * 100);
            var data = await Request(service, secret, path, null, ct, client);
            if (service == "email")
            {
                list.AddRange(data.Get("inboxes").Items().Where(i => i.Str("status") != "deactivated").Select(i => new CommunicationIdentity(i.Str("inbox_id") ?? "", i.Str("email") ?? i.Str("inbox_id") ?? "", i.Str("status") ?? "active")));
                next = data.Str("next_page_token"); if (next is null) break;
            }
            else
            {
                list.AddRange(data.Get("data").Items().Select(i => new CommunicationIdentity(i.Str("id") ?? "", i.Str("phoneNumber") ?? "", "SMS: " + (i.Str("outboundSms") ?? "unknown") + " · " + (i.Str("status") ?? "unknown"), i.Str("agentId"))));
                if (!data.True("hasMore")) break;
            }
        }
        return list.Where(i => i.Id.Length > 0).DistinctBy(i => i.Id).ToArray();
    }
    // One account and one identity for every agent: verify the key, keep the saved identity while it exists, else take the first one.
    internal static async Task<(CommunicationAccount Account, CommunicationIdentity[] Identities)> Connect(string service, string secret, CommunicationAccount saved, CancellationToken ct, HttpClient? client = null)
    {
        var identities = await Identities(service, secret, ct, client);
        if (identities.Length == 0 && service == "email") // AgentMail inboxes are free, so email never stops at an empty account
        {
            await Request("email", secret, "inboxes", new JsonObject { ["display_name"] = "AgentDeck" }, ct, client);
            identities = await Identities(service, secret, ct, client);
        }
        var keep = identities.FirstOrDefault(i => i.Id == saved.Identity) ?? identities.FirstOrDefault();
        return (saved with { On = true, Secret = secret, Identity = keep?.Id, Verified = DateTimeOffset.Now }, identities);
    }

    // The account's "AgentDeck" hosted voice agent, created once: calls need a voice agent on the number.
    internal static async Task<string> VoiceAgent(string secret, CancellationToken ct, HttpClient? client = null)
    {
        var agents = await Request("phone", secret, "agents?limit=100", null, ct, client);
        if (agents.Get("data").Items().FirstOrDefault(a => a.Str("name") == "AgentDeck").Str("id") is { Length: > 0 } id) return id;
        var created = await Request("phone", secret, "agents", new JsonObject { ["name"] = "AgentDeck", ["voiceMode"] = "hosted",
            ["systemPrompt"] = "You are AgentDeck's phone assistant. Be brief, polite and clear about who you are calling for.", ["beginMessage"] = "Hi, this is AgentDeck." }, ct, client);
        return created.Str("id") ?? throw new InvalidOperationException("AgentPhone did not return a voice agent.");
    }

    // Buys one US number with the voice agent attached. AgentPhone charges the first month (about $3) to the account balance.
    internal static async Task<CommunicationIdentity> GetPhoneNumber(string secret, string? areaCode, CancellationToken ct, HttpClient? client = null)
    {
        var agent = await VoiceAgent(secret, ct, client);
        var body = new JsonObject { ["country"] = "US", ["agentId"] = agent };
        if (areaCode?.Trim() is { Length: 3 } code && code.All(char.IsAsciiDigit)) body["areaCode"] = code;
        var number = await Request("phone", secret, "numbers", body, ct, client);
        return new(number.Str("id") ?? throw new InvalidOperationException("AgentPhone did not return the new number."), number.Str("phoneNumber") ?? "",
            "SMS: " + (number.Str("outboundSms") ?? "unknown") + " · " + (number.Str("status") ?? "unknown"), agent);
    }

    internal static string Segment(string id) => Uri.EscapeDataString(id);
    internal static string Recipient(string service, string value)
    {
        if (service == "email")
        {
            if (!System.Net.Mail.MailAddress.TryCreate(value, out var address) || address.Address != value || value.Any(c => c is '\r' or '\n')) throw new InvalidOperationException("Provide one plain recipient email address.");
        }
        else if (!Regex.IsMatch(value, @"\A\+[1-9][0-9]{7,14}\z")) throw new InvalidOperationException("Provide a phone number in E.164 format, such as +12105550123.");
        return value;
    }
    internal static async Task<JsonElement> Act(string service, CommunicationAccount account, string action, JsonObject args, CancellationToken ct, HttpClient? client = null, JsonObject? headers = null)
    {
        if (!account.On || account.Secret is null) throw new InvalidOperationException("Connect " + service + " in AgentDeck's Email and phone settings first.");
        if (action == "status") return JsonSerializer.SerializeToElement(await Identities(service, account.Secret, ct, client));
        var identity = account.Identity ?? throw new InvalidOperationException("Choose an inbox or phone number in Email and phone settings first.");
        var prefix = service == "email" ? "inboxes/" + Segment(identity) : "numbers/" + Segment(identity);
        if (action == "list") return await Request(service, account.Secret, prefix + "/messages?limit=20", null, ct, client);
        if (service == "phone" && action == "calls") return await Request(service, account.Secret, prefix + "/calls?limit=20", null, ct, client);
        if (service == "email" && action == "read") return await Request(service, account.Secret, prefix + "/messages/" + Segment(args["message_id"]?.GetValue<string>() ?? throw new InvalidOperationException("Provide a message ID.")), null, ct, client);
        if (action is not ("send" or "call")) throw new InvalidOperationException("Choose status, list, read, send or call. Email supports read; phone calls require an attached AgentPhone voice agent.");
        var to = Recipient(service, args["to"]?.GetValue<string>() ?? "");
        var text = args["text"]?.GetValue<string>() ?? "";
        if (text.Length is < 1 or > 10_000) throw new InvalidOperationException("Provide message text between 1 and 10,000 characters.");
        if (service == "email")
        {
            if (action != "send") throw new InvalidOperationException("Email does not support phone calls.");
            var mail = new JsonObject { ["to"] = to, ["subject"] = args["subject"]?.GetValue<string>() ?? "AgentDeck message", ["text"] = text };
            if (headers is not null) mail["headers"] = headers; // set by AgentDeck only, never from a model's arguments
            return await Request(service, account.Secret, prefix + "/messages/send", mail, ct, client);
        }
        var owned = (await Identities(service, account.Secret, ct, client)).FirstOrDefault(i => i.Id == identity) ?? throw new InvalidOperationException("The selected phone number no longer belongs to this account. Choose another number.");
        if (action == "call")
        {
            var agentId = owned.AgentId;
            if (agentId is not { Length: > 0 }) // first call: give the number AgentDeck's voice agent instead of sending the person to the console
            {
                agentId = await VoiceAgent(account.Secret, ct, client);
                await Request(service, account.Secret, "agents/" + Segment(agentId) + "/numbers", new JsonObject { ["numberId"] = identity }, ct, client);
            }
            return await Request(service, account.Secret, "calls", new JsonObject { ["agentId"] = agentId, ["fromNumberId"] = identity, ["toNumber"] = to, ["initialGreeting"] = text, ["disableRecording"] = true }, ct, client);
        }
        return await Request(service, account.Secret, "messages", new JsonObject { ["number_id"] = identity, ["to_number"] = to, ["body"] = text }, ct, client);
    }
}
