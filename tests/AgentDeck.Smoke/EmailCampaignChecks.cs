using AgentDeck;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

// Email campaigns against a scripted mail server: who gets one, one approval, one message each, the daily limit, resume and the errors that stop it. No network.
internal static class EmailCampaignChecks
{
    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly List<JsonObject> Bodies = [];
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string Reply = """{"message_id":"submitted"}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add((JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            return new HttpResponseMessage(Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }
    private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }

    internal static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-campaign-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var ct = CancellationToken.None;
        using var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        var account = new CommunicationAccount(true, Connectors.Protect("fixture-secret-value"), "inbox-1");
        var sender = new CampaignSender("agentmail", "inbox-1", "agent@example.invalid");
        var approvals = 0;
        Task<bool> Yes(string title, string prompt, JsonObject card) { approvals++; return Task.FromResult(true); }
        Task<bool> No(string title, string prompt, JsonObject card) { approvals++; return Task.FromResult(false); }
        var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
        Task Run(DeckStore store, string id, Func<string?>? blocked = null) => EmailCampaigns.RunAsync(store, id,
            (c, to, subject, text) => EmailCampaigns.SendAgentMailAsync(account, c.From, to, subject, text, http), _ => blocked?.Invoke(), ct, (_, _) => Task.CompletedTask, () => now);
        JsonObject Args(int? limit = null) => new() { ["subject"] = "News for {{first_name|you}}", ["body"] = "Hi {{ First Name | there }},{{missing}}", ["list"] = "list.csv", ["daily_limit"] = limit };
        string[] To() => fixture.Bodies.Select(b => b["to"]!.GetValue<string>()).ToArray();
        var five = "email,first_name\na@example.com,A\nb@example.com,B\nc@example.com,C\nd@example.com,D\ne@example.com,E";

        var messy = "\uFEFFEmail,First Name\r\nann@example.com,Ann\r\nANN@example.com,Again\r\nnot-an-address,X\r\n\"two@example.com, three@example.com\",Y\r\nstop@example.com,Stop\r\nbo@example.com,\r\n";
        var rows = EmailCampaigns.Recipients(messy, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "STOP@example.com" });
        Check(rows.Keep.Select(r => r.Email).SequenceEqual(["ann@example.com", "bo@example.com"]) && rows.Invalid == 2 && rows.Duplicate == 1 && rows.Suppressed == 1,
            "A campaign list drops invalid, duplicate and suppressed addresses and never turns one cell into two recipients");
        Check(EmailCampaigns.Fill("Hi {{first_name|friend}}{{nothing}}", rows.Keep[0].Fields) == "Hi Ann" && EmailCampaigns.Fill("Hi {{first_name|friend}}{{first_name}}", rows.Keep[1].Fields) == "Hi friend",
            "Placeholders fill from the list's columns and fall back to the default or nothing");

        using (var store = new DeckStore(Path.Combine(folder, "decline.db")))
        {
            var (reply, run) = await EmailCampaigns.StartAsync(store, Args(), sender, "chat", null, five, No);
            Check(run is null && reply.Contains("declined") && approvals == 1 && fixture.Bodies.Count == 0 && EmailCampaigns.All(store).Count == 0, "A declined campaign sends nothing and saves nothing");
        }

        using (var store = new DeckStore(Path.Combine(folder, "cap.db")))
        {
            approvals = 0;
            var (_, id) = await EmailCampaigns.StartAsync(store, Args(2), sender, "chat", null, five, Yes, now);
            await Run(store, id!);
            var first = EmailCampaigns.Find(store, id!)!;
            Check(approvals == 1 && first is { State: "waiting", Sent: 2, Next: 2 } && fixture.Bodies.Count == 2, "One approval covers the campaign, and the daily limit stops the sending");
            var (_, again) = await EmailCampaigns.StartAsync(store, Args(2), sender, "chat", null, five, Yes, now);
            Check(again == id && approvals == 1, "Asking for the same unfinished campaign resumes it without a second approval");
            for (var day = 0; day < 2; day++)
            {
                now = now.AddHours(25);
                EmailCampaigns.Set(store, id!, "running");
                await Run(store, id!);
            }
            Check(EmailCampaigns.Find(store, id!) is { State: "done", Sent: 5 } && To().SequenceEqual(["a@example.com", "b@example.com", "c@example.com", "d@example.com", "e@example.com"]),
                "A resumed campaign goes on with the next recipient and sends nobody twice");
            Check(fixture.Bodies.All(b => b["to"] is JsonValue && b["cc"] is null && b["bcc"] is null), "Every campaign email has exactly one recipient");
            Check(fixture.Bodies.All(b => b["text"]!.GetValue<string>().EndsWith(EmailCampaigns.Footer) && b["headers"]?["List-Unsubscribe"]?.GetValue<string>() == "<mailto:agent@example.invalid?subject=unsubscribe>"),
                "Every campaign email carries the unsubscribe line and the List-Unsubscribe header");
            Check(fixture.Bodies[0]["subject"]!.GetValue<string>() == "News for A" && fixture.Bodies[0]["text"]!.GetValue<string>().StartsWith("Hi A,\n"), "Each email is filled from its own row");
        }

        using (var store = new DeckStore(Path.Combine(folder, "auth.db")))
        {
            fixture.Bodies.Clear(); fixture.Status = HttpStatusCode.Unauthorized;
            var (_, id) = await EmailCampaigns.StartAsync(store, Args(), sender, "chat", null, five, Yes, now);
            await Run(store, id!);
            Check(fixture.Bodies.Count == 1 && EmailCampaigns.Find(store, id!) is { State: "paused", Sent: 0, Next: 0 }, "An account error stops the campaign at the first email");
            fixture.Bodies.Clear(); fixture.Status = HttpStatusCode.OK;
            EmailCampaigns.Set(store, id!, "running");
            Check(EmailCampaigns.Suppress(store, "C@example.com") && !EmailCampaigns.Suppress(store, "nobody"), "The do-not-email list takes real addresses only");
            await Run(store, id!);
            Check(To().SequenceEqual(["a@example.com", "b@example.com", "d@example.com", "e@example.com"]) && EmailCampaigns.Find(store, id!) is { State: "done", Suppressed: 1 },
                "An address suppressed while a campaign is under way is skipped");
        }

        using (var store = new DeckStore(Path.Combine(folder, "stop.db")))
        {
            fixture.Bodies.Clear();
            var (_, id) = await EmailCampaigns.StartAsync(store, Args(), sender, "chat", null, five, Yes, now);
            await EmailCampaigns.RunAsync(store, id!, (c, to, subject, text) => { EmailCampaigns.Set(store, c.Id, "stopped"); return Task.CompletedTask; }, _ => null, ct, (_, _) => Task.CompletedTask, () => now);
            Check(EmailCampaigns.Find(store, id!) is { State: "stopped", Sent: 1, Next: 1 }, "Stop takes effect after the email that was under way, and is kept");
            var cut = EmailCampaigns.Set(store, id!, "running")!;
            cut.Next = 2; cut.Sending = true; // as saved when AgentDeck closes in the middle of the second email
            EmailCampaigns.Save(store, cut);
            await Run(store, id!);
            Check(To().SequenceEqual(["c@example.com", "d@example.com", "e@example.com"]) && EmailCampaigns.Find(store, id!)!.Failures.Values.Sum() == 1,
                "An email cut off by a restart is counted as unconfirmed and never sent again");
        }

        using (var gmail = new Fixture())
        using (var client = new HttpClient(gmail))
        {
            static string Envelope(string inner) => new JsonObject { ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["text"] = inner }) } }.ToJsonString();
            gmail.Reply = Envelope("""{"successful":true,"data":{"results":[{"response":{"successful":true,"data":{"id":"1"}}}]}}""");
            await EmailCampaigns.SendGmailAsync("ck_fixture", null, "a@example.com", "S", "T", client);
            var call = gmail.Bodies[0]["params"]!["arguments"]!["tools"]![0]!;
            Check(call["tool_slug"]!.GetValue<string>() == "GMAIL_SEND_EMAIL" && call["arguments"]!["recipient_email"]!.GetValue<string>() == "a@example.com" && call["arguments"]!["extra_recipients"] is null,
                "A Gmail campaign email goes through Composio to one recipient");
            gmail.Reply = Envelope("""{"successful":false,"error":"1 tool failed","data":{"results":[{"error":"429 rate limit exceeded"}]}}""");
            var error = "";
            try { await EmailCampaigns.SendGmailAsync("ck_fixture", null, "a@example.com", "S", "T", client); } catch (InvalidOperationException ex) { error = ex.Message; }
            Check(EmailCampaigns.AccountProblem(error), "A Gmail quota error is recognised as one that stops the campaign");
        }

        var reached = 0;
        var needs = TaskNeeds.Analyze("Read my agent email inbox", null, false);
        using var readOnly = new WorkspaceSession { Needs = needs, MailAccounts = ["agentmail"], IsReadOnly = () => true, Invoke = (_, _, _) => { reached++; return Task.FromResult("sent"); } };
        Check(readOnly.Allowed.Contains("email_campaign") && (await readOnly.CallAsync("email_campaign", [], ct)).StartsWith("Error: this agent is read only") && reached == 0,
            "A read-only agent is refused a campaign at the broker");
        using var none = new WorkspaceSession { Needs = needs, Invoke = (_, _, _) => Task.FromResult("") };
        Check(!none.Allowed.Contains("email_campaign"), "Without a connected mail account the campaign tools are not offered");
    }
}
