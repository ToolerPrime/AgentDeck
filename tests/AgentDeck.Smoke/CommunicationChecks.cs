using AgentDeck;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class CommunicationChecks
{
    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly List<(string Url, string Method, string Body)> Calls = [];
        internal bool Reject, NoVoiceAgent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization?.Scheme != "Bearer" || request.Headers.Authorization.Parameter != "fixture-secret-value") throw new InvalidOperationException("Wrong auth header.");
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct); var url = request.RequestUri!.AbsoluteUri;
            Calls.Add((url, request.Method.Method, body));
            var result = Reject ? "fixture-secret-value rejected" : url.Contains("/v0/inboxes?") ? """{"inboxes":[{"inbox_id":"inbox-1","email":"agent@example.invalid"}]}"""
                : url.Contains("/v1/numbers?") ? (NoVoiceAgent ? """{"data":[{"id":"number-1","phoneNumber":"+12105550123","status":"active","outboundSms":"enabled"}],"hasMore":false}"""
                    : """{"data":[{"id":"number-1","phoneNumber":"+12105550123","status":"active","outboundSms":"enabled","agentId":"voice-1"}],"hasMore":false}""")
                : url.Contains("/v1/agents?") ? """{"data":[{"id":"other","name":"Support Bot"}],"total":1}"""
                : url.EndsWith("/v1/agents") ? """{"id":"voice-new","name":"AgentDeck"}"""
                : url.EndsWith("/v1/numbers") ? """{"id":"number-2","phoneNumber":"+12105550199","status":"active","outboundSms":"registration_required"}"""
                : request.Method == HttpMethod.Get ? """{"messages":[{"message_id":"one","text":"test"}]}""" : """{"message_id":"submitted-1","id":"submitted-1","status":"queued"}""";
            return new HttpResponseMessage(Reject ? HttpStatusCode.Unauthorized : HttpStatusCode.OK) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
        }
    }
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    internal static async Task RunAsync()
    {
        using var fixture = new Fixture(); using var http = new HttpClient(fixture);
        var secret = Connectors.Protect("fixture-secret-value"); var ct = CancellationToken.None;
        var inboxes = await Communications.Identities("email", secret, ct, http); var numbers = await Communications.Identities("phone", secret, ct, http);
        Check(inboxes is [{ Id: "inbox-1" }] && numbers is [{ Id: "number-1", AgentId: "voice-1" }], "Email and phone setup verifies keys and discovers actual owned identities");
        var email = new CommunicationAccount(true, secret, "inbox-1"); var phone = new CommunicationAccount(true, secret, "number-1");
        await Communications.Act("email", email, "send", new JsonObject { ["to"] = "owner@example.invalid", ["subject"] = "Fixture", ["text"] = "Exact reviewed body" }, ct, http);
        var sent = fixture.Calls.Last(); using (var parsed = JsonDocument.Parse(sent.Body)) Check(sent.Url.EndsWith("/v0/inboxes/inbox-1/messages/send") && parsed.RootElement.Str("text") == "Exact reviewed body", "AgentMail sends from the selected inbox with the reviewed message content");
        await Communications.Act("phone", phone, "send", new JsonObject { ["to"] = "+12105550124", ["text"] = "SMS fixture" }, ct, http);
        using (var parsed = JsonDocument.Parse(fixture.Calls.Last().Body)) Check(parsed.RootElement.Str("number_id") == "number-1" && parsed.RootElement.Str("to_number") == "+12105550124", "AgentPhone sends from the selected number, without silently selecting another sender");
        await Communications.Act("phone", phone, "call", new JsonObject { ["to"] = "+12105550124", ["text"] = "Reviewed greeting" }, ct, http);
        using (var parsed = JsonDocument.Parse(fixture.Calls.Last().Body)) Check(parsed.RootElement.Str("fromNumberId") == "number-1" && parsed.RootElement.Str("agentId") == "voice-1" && parsed.RootElement.True("disableRecording"), "AgentPhone calls use the owned voice-agent binding and disable recording");
        var (connected, _) = await Communications.Connect("phone", secret, new CommunicationAccount(), ct, http);
        Check(connected is { On: true, Identity: "number-1", Verified: not null }, "One Connect click verifies the key and gives every agent the account's number");
        var bought = await Communications.GetPhoneNumber(secret, "210", ct, http);
        using (var parsed = JsonDocument.Parse(fixture.Calls.Last().Body))
            Check(bought is { Id: "number-2", AgentId: "voice-new" } && parsed.RootElement.Str("agentId") == "voice-new" && parsed.RootElement.Str("areaCode") == "210" && fixture.Calls.Any(c => c.Url.EndsWith("/v1/agents") && c.Method == "POST"),
                "Getting a number creates AgentDeck's voice agent once and buys the number with it attached");
        fixture.NoVoiceAgent = true;
        await Communications.Act("phone", phone, "call", new JsonObject { ["to"] = "+12105550124", ["text"] = "Reviewed greeting" }, ct, http);
        using (var parsed = JsonDocument.Parse(fixture.Calls.Last().Body))
            Check(parsed.RootElement.Str("agentId") == "voice-new" && fixture.Calls.Any(c => c.Url.EndsWith("/v1/agents/voice-new/numbers") && c.Body.Contains("number-1")), "A first call attaches the voice agent itself instead of sending the owner to the console");
        fixture.NoVoiceAgent = false;
        var before = fixture.Calls.Count; var denied = false;
        try { await Communications.Act("email", email with { On = false }, "send", [], ct, http); } catch (InvalidOperationException) { denied = true; }
        Check(denied && fixture.Calls.Count == before, "Disabled communication accounts cannot make network requests");
        fixture.Reject = true; denied = false;
        try { await Communications.Identities("email", secret, ct, http); } catch (InvalidOperationException ex) { denied = !ex.Message.Contains("fixture-secret-value") && ex.Message.Contains("401"); }
        Check(denied, "Failed connection verification reports authentication failure without exposing the key");
        Check(TaskNeeds.Analyze("Read my agent email inbox", null, false) is { Communications: true, Connector: false } && TaskNeeds.Analyze("Read my Gmail", null, false) is { Communications: false, Connector: true }, "Native agent email routes through workspace tools while personal Gmail retains its authenticated connector");
        using var readOnly = new WorkspaceSession { Needs = TaskNeeds.Analyze("List routines", null, false), RestrictTools = ["routine_list"], Invoke = (_, _, _) => Task.FromResult("read") };
        denied = false; try { await readOnly.CallAsync("routine_create", [], ct); } catch (UnauthorizedAccessException) { denied = true; }
        Check(denied && readOnly.Allowed.SequenceEqual(["routine_list"]), "Read-only Hermes checks cannot acquire routine mutation capabilities");
        Check(HermesClient.Supports(TaskNeeds.Analyze("Research current documentation", null, false)) && HermesClient.Supports(TaskNeeds.Analyze("Use my browser to research current documentation", null, false)) && !HermesClient.Supports(TaskNeeds.Analyze("Read my Gmail", null, false)), "Hermes accepts workspace tools, the personal browser included, and defers hosted connectors to compatible adapters");
    }
}
