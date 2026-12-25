using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentDeck;

/// <summary>The phone app's API: who may change things, what it shows, and that an answer from the phone settles the card on the PC.</summary>
internal static class PhoneChecks
{
    private const string Owner = "you@example.com";
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    private static WorkspaceSession Session(string chat) => new() { ProjectId = chat, Goal = "Test", Permission = "Ask", Needs = new(false, false, false, false, false, false, false, Tier.Light, ToolTarget.Embedded, Speech: true), Invoke = (_, _, _) => Task.FromResult("") };

    /// <summary>live keeps the sample chats open for a browser until the file named by AGENTDECK_PHONE_STOP exists.</summary>
    public static void Run(bool live = false) => TestWindow.Run(Path.Combine(Path.GetTempPath(), "AgentDeck-phone", Guid.NewGuid().ToString("N")), live ? LiveAsync : ChecksAsync);

    private static HttpRequestMessage Request(string path, object? body = null, string login = Owner, bool header = true)
    {
        var r = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{MainWindow.RemotePort}{path}");
        r.Headers.Add("Tailscale-User-Login", login);
        if (body is null) return r;
        r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, header ? "application/json" : "text/plain");
        if (header) r.Headers.Add("X-AgentDeck", "1");
        return r;
    }

    private static async Task ChecksAsync(MainWindow window, DeckStore store)
    {
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        window.SetProjectsForTests(new Project("a", "Alpha", null, ""), new Project("b", "Beta", null, ""), new Project("h", "Private", null, "", Hidden: true));
        store.Save("entries:b", new List<Entry> { new("You", "hello from beta", [], DateTimeOffset.Now) });
        store.Save("entries:h", new List<Entry> { new("You", "hidden words", [], DateTimeOffset.Now) });
        window.RemoteOwner = Owner;
        window.RemotePeerTrusted = (_, _) => true; // stand in for the Tailscale service
        window.StartRemote();
        using var http = new HttpClient();
        async Task<(HttpStatusCode Code, JsonElement Json)> Call(HttpRequestMessage r)
        {
            using var reply = await http.SendAsync(r);
            var text = await reply.Content.ReadAsStringAsync();
            return (reply.StatusCode, reply.IsSuccessStatusCode ? JsonDocument.Parse(text).RootElement : default);
        }
        async Task<string> Status(string path, object body) => (await Call(Request(path, body))).Json.GetProperty("status").GetString()!;
        try
        {
            using (var page = await http.SendAsync(Request("/")))
                Check(page.IsSuccessStatusCode && page.Headers.GetValues("Content-Security-Policy").Single().Contains("frame-ancestors 'none'"), "The phone page cannot be framed by another site");
            foreach (var theme in Appearance.Themes)
                if (MainWindow.PhonePage(theme) is var html && (!html.Contains("--mint:" + Appearance.Palette(theme)[6]) || html.Contains("/*theme*/") || html.Contains("{canvas}") || html.Contains("{statusbar}")))
                    throw new InvalidOperationException("The phone page is not in the colors of " + theme);
            Check(MainWindow.PhonePage("Grok Bot Light").Contains("color-scheme:light") && MainWindow.PhonePage("Grok Bot Dark").Contains("color-scheme:dark"), "The phone page takes every theme, light or dark");
            using (var icon = await http.SendAsync(Request("/icon.png")))
                Check((await icon.Content.ReadAsByteArrayAsync()).AsSpan(1, 3).SequenceEqual("PNG"u8), "The home screen icon is a PNG");
            var chats = (await Call(Request("/chats"))).Json.GetProperty("chats").EnumerateArray().ToArray();
            Check(chats.Select(c => c.GetProperty("id").GetString()).Order().SequenceEqual(["a", "b"]) && (await Call(Request("/thread?chat=h"))).Json.TryGetProperty("missing", out _),
                "The phone lists the chats but never a hidden one");
            Check((await Call(Request("/thread?chat=b"))).Json.GetProperty("entries")[0].GetProperty("text").GetString() == "hello from beta" && window.Field<Project>("project").Id != "b",
                "Reading a chat on the phone does not change the chat open on the PC");

            window.Invoke("BeginRun", window.Field<List<Project>>("projects").Single(p => p.Id == "a"), new List<Entry>(), new CancellationTokenSource(), false);
            Task<bool> Ask(string detail)
            {
                WorkspaceSession.Current.Value = Session("a");
                try { return window.AskInChatAsync("Run a command", detail, null, "key"); }
                finally { WorkspaceSession.Current.Value = null; }
            }
            async Task<JsonElement> Waiting() => (await Call(Request("/chats"))).Json.GetProperty("asks").EnumerateArray().Single();
            var asked = Ask("git push");
            var card = await Waiting();
            var id = card.GetProperty("id").GetString()!;
            Check(card.GetProperty("detail").GetString() == "git push" && card.GetProperty("chatName").GetString() == "Alpha", "An approval waiting on the PC shows on the phone with the whole command");
            Check((await Call(Request("/answer", new { id, choice = "allow" }, header: false))).Code == HttpStatusCode.BadRequest && !asked.IsCompleted, "Another site's page on the phone cannot approve anything");
            Check((await Call(Request("/answer", new { id, choice = "allow" }, login: "guest@example.com"))).Code == HttpStatusCode.Forbidden && !asked.IsCompleted, "Someone else on the tailnet cannot approve anything");
            Check(await Status("/answer", new { id, choice = "always" }) != "" && !asked.IsCompleted, "Always allow is not offered to the phone");
            Check(await Status("/answer", new { id, choice = "allow" }) == "" && await asked, "Allow on the phone lets the action run");
            Check(await Status("/answer", new { id, choice = "deny" }) != "", "An answered card cannot be answered again");
            asked = Ask("git push");
            Check(await Status("/answer", new { id = (await Waiting()).GetProperty("id").GetString(), choice = "deny" }) == "" && !await asked, "Deny on the phone stops the action");
            asked = Ask(new string('x', MainWindow.PhoneDetail + 1));
            card = await Waiting();
            id = card.GetProperty("id").GetString()!;
            Check(!card.GetProperty("canAllow").GetBoolean() && await Status("/answer", new { id, choice = "allow" }) != "" && !asked.IsCompleted, "An action too long to show in full cannot be allowed from the phone");
            await Status("/answer", new { id, choice = "deny" });
            await asked;

            Vault.Add(store, "site", "example.com", "me", "Saved-pass-7788");
            Task<string> Question(string kind, params string[] options) => window.ToolForTests("ask_user", new() { ["kind"] = kind, ["question"] = "Which size?",
                ["options"] = new System.Text.Json.Nodes.JsonArray(options.Select(o => (System.Text.Json.Nodes.JsonNode?)o).ToArray()) }, Session("a"), default);
            async Task<string> WaitingId() { for (var i = 0; i < 100; i++) { if ((await Call(Request("/chats"))).Json.GetProperty("asks") is var asks && asks.GetArrayLength() == 1) return asks[0].GetProperty("id").GetString()!; await Task.Delay(50); } throw new InvalidOperationException("No question reached the phone."); }
            var answer = Question("question", "Small", "Large");
            Check(await Status("/answer", new { id = await WaitingId(), choice = "option", text = "Large" }) == "" && await answer == "The person answered: Large", "An option picked on the phone answers the agent");
            answer = Question("question");
            id = await WaitingId();
            Check((await Status("/answer", new { id, choice = "text", text = "it is Saved-pass-7788" })).Contains("not sent") && !answer.IsCompleted, "A saved password typed on the phone is not sent to the agent");
            Check(await Status("/answer", new { id, choice = "text", text = "Medium please" }) == "" && await answer == "The person answered: Medium please", "A typed answer from the phone reaches the agent");
            answer = Question("sign_in");
            id = await WaitingId();
            Check(await Status("/answer", new { id, choice = "text", text = "hello" }) != "" && !answer.IsCompleted, "A sign-in is only named on the phone");

            Check(await Status("/send", new { chat = "a", prompt = "8 times 7" }) != "", "A chat that is still working refuses a phone message with the reason");
            Check(await Status("/stop", new { chat = "a" }) == "" && await Status("/stop", new { chat = "b" }) != "", "Stop works on a running chat only");
            window.Invoke("EndRun", "a");
            var sent = await Status("/send", new { chat = "b", prompt = "8 times 7" });
            // With no model on this PC the send is refused; the phone must then get the PC's own reason. ProjectTeamChecks covers the answer itself.
            Check(window.Field<Project>("project").Id == "b" && (sent == "" ? store.Load<List<Entry>>("entries:b", []).Any(e => e.Author == "You" && e.Text == "8 times 7") : sent.StartsWith("No agent can answer")),
                "A phone message goes to the chat it was written in, or the phone is told why it was not sent");
            Check(await Status("/send", new { chat = "h", prompt = "hi" }) != "", "A phone message cannot reach a hidden chat");
            for (var i = 0; i < 100 && !window.PhoneThread("b").Contains("\"busy\":false"); i++) await Task.Delay(100);
            var made = (await Call(Request("/new", new { }))).Json.GetProperty("id").GetString();
            Check(made is not null && window.Field<List<Project>>("projects").Any(p => p.Id == made), "New chat on the phone makes one on the PC");
        }
        finally { window.StopRemote(); }
    }

    private static async Task LiveAsync(MainWindow window, DeckStore store)
    {
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        var now = DateTimeOffset.Now;
        store.Save("entries:site", new List<Entry>
        {
            new("You", "Check why the pricing page is slow and fix it.", [], now.AddMinutes(-22)),
            new("Nova", "The hero image was the problem. It shipped at **4.2 MB**.\n\n1. Converted it to WebP, now 180 KB\n2. Added a `width` and `height` so nothing jumps\n3. Lazy loaded the logos below the fold\n\n| Page | Before | After |\n|---|---|---|\n| Pricing | 5.1 s | 1.3 s |\n| Home | 2.4 s | 1.9 s |\n\n```powershell\nnpm run build\n```", [], now.AddMinutes(-15)),
            new("You", "Great. Push it.", [], now.AddMinutes(-1)),
        });
        store.Save("entries:trip", new List<Entry> { new("You", "Plan three days in Austin", [], now.AddHours(-3)), new("Atlas", "Here are three days, with one long drive in total.", [], now.AddHours(-3)) });
        store.Save("entries:books", new List<Entry> { new("You", "Sort last month's receipts", [], now.AddDays(-1)), new("Ledger", "Sorted 48 receipts. Two have no date.", [], now.AddDays(-1)) });
        store.Save("entries:notes", new List<Entry> { new("You", "Summarize the meeting notes", [], now.AddDays(-3)), new("AgentDeck", "Four decisions and two open questions.", [], now.AddDays(-3)) });
        window.SetProjectsForTests(new Project("empty", "New idea", null, ""), new Project("site", "Pricing page speed", null, ""), new Project("trip", "Austin weekend", null, ""), new Project("books", "Receipts", null, ""), new Project("notes", "Meeting notes", null, ""));
        SidebarState.Unread.Add("trip"); SidebarState.Failed.Add("books");
        window.RefreshSidebar();
        if (Environment.GetEnvironmentVariable("AGENTDECK_PHONE_THEME") is { Length: > 0 } theme) typeof(MainWindow).GetField("settings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, window.Field<Settings>("settings") with { Theme = theme });
        window.RemoteOwner = Owner;
        window.RemotePeerTrusted = (_, _) => true;
        window.StartRemote();
        var site = window.Field<List<Project>>("projects").Single(p => p.Id == "site");
        window.Invoke("BeginRun", site, store.Load<List<Entry>>("entries:site", []), new CancellationTokenSource(), false);
        WorkspaceSession.Current.Value = Session("site");
        _ = window.AskInChatAsync("Run a command", "git push origin pricing-speed", "Publishes 3 commits to GitHub.", "key");
        WorkspaceSession.Current.Value = null;
        var trip = window.Field<List<Project>>("projects").Single(p => p.Id == "trip");
        window.Invoke("BeginRun", trip, store.Load<List<Entry>>("entries:trip", []), new CancellationTokenSource(), false);
        _ = window.ToolForTests("ask_user", new() { ["kind"] = "question", ["question"] = "Which hotel should I plan around?", ["options"] = new System.Text.Json.Nodes.JsonArray("Downtown, walkable", "South Congress", "Cheapest near the lake") }, Session("trip"), default);
        Console.WriteLine("LIVE " + MainWindow.RemotePort);
        var stop = Environment.GetEnvironmentVariable("AGENTDECK_PHONE_STOP")!;
        for (var i = 0; i < 1200 && !File.Exists(stop); i++) await Task.Delay(250);
        window.StopRemote();
    }
}
