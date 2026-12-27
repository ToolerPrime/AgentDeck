using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentDeck;

/// <summary>The phone app's API: who may change things, what it shows, and that an answer from the phone settles the card on the PC.</summary>
internal static class PhoneChecks
{
    private const string Owner = "you@example.com", Site = "https://pc.tail1.ts.net";
    private static string? cookie;
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    private static WorkspaceSession Session(string chat) => new() { ProjectId = chat, Goal = "Test", Permission = "Ask", Needs = new(false, false, false, false, false, false, false, Tier.Light, ToolTarget.Embedded, Speech: true), Invoke = (_, _, _) => Task.FromResult("") };

    /// <summary>live keeps the sample chats open for a browser until the file named by AGENTDECK_PHONE_STOP exists.</summary>
    public static void Run(bool live = false) => TestWindow.Run(Path.Combine(Path.GetTempPath(), "AgentDeck-phone", Guid.NewGuid().ToString("N")), live ? LiveAsync : ChecksAsync);

    private static HttpRequestMessage Request(string path, object? body = null, string login = Owner, bool header = true)
    {
        var r = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{MainWindow.RemotePort}{path}");
        r.Headers.Host = new Uri(Site).Host;
        r.Headers.Add("Tailscale-User-Login", login);
        r.Headers.Add("X-Forwarded-For", "100.99.1.2");
        r.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (cookie is not null) r.Headers.Add("Cookie", $"{MainWindow.PhoneCookie}={cookie}");
        if (body is null) return r;
        r.Headers.Add("Origin", Site);
        r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, header ? "application/json" : "text/plain");
        if (header) r.Headers.Add("X-AgentDeck", "1");
        return r;
    }

    private static async Task Pair(MainWindow window, HttpClient http)
    {
        window.RemoteAddress = Site + "/";
        window.OwnAddresses = () => [System.Net.IPAddress.Loopback, System.Net.IPAddress.Parse("100.99.1.1")];
        window.Invoke("OpenPairing");
        var code = window.Field<(string Code, DateTime Until, int Tries)?>("pairing")!.Value.Code;
        using var paired = await http.SendAsync(Request("/pair", new { code }));
        cookie = paired.Headers.GetValues("Set-Cookie").Single().Split(';')[0].Split('=')[1];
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
        await Pair(window, http);
        async Task<(HttpStatusCode Code, JsonElement Json)> Call(HttpRequestMessage r)
        {
            using var reply = await http.SendAsync(r);
            var text = await reply.Content.ReadAsStringAsync();
            return (reply.StatusCode, reply.IsSuccessStatusCode ? JsonDocument.Parse(text).RootElement : default);
        }
        async Task<HttpStatusCode> Answer(object body) => (await Call(Request("/answer", body))).Code;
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
                try { return window.AskInChatAsync("Run a command", detail, null, "key", phone: true); }
                finally { WorkspaceSession.Current.Value = null; }
            }
            async Task<JsonElement> Waiting() => (await Call(Request("/chats"))).Json.GetProperty("asks").EnumerateArray().Single();
            // The words the page shows, as it works them out itself.
            static string Seen(JsonElement card) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
                [card.GetProperty("title").GetString(), card.GetProperty("detail").GetString(), card.GetProperty("note").GetString(), .. card.GetProperty("options").EnumerateArray().Select(o => o.GetString())]))));
            var asked = Ask("git push");
            var card = await Waiting();
            var id = card.GetProperty("id").GetString()!;
            Check(card.GetProperty("detail").GetString() == "git push" && card.GetProperty("chatName").GetString() == "Alpha", "An approval waiting on the PC shows on the phone with the whole command");
            Check((await Call(Request("/answer", new { id, seen = Seen(card), allow = true }, header: false))).Code == HttpStatusCode.Forbidden && !asked.IsCompleted, "Another site's page on the phone cannot approve anything");
            Check((await Call(Request("/answer", new { id, seen = Seen(card), allow = true }, login: "guest@example.com"))).Code == HttpStatusCode.Forbidden && !asked.IsCompleted, "Someone else on the tailnet cannot approve anything");
            Check((await Call(Request("/answer", new { id, allow = true }))).Code == HttpStatusCode.Conflict && (await Call(Request("/answer", new { id, seen = "other words", choice = "always", allow = true }))).Code == HttpStatusCode.Conflict && !asked.IsCompleted, "An answer that does not say which words the phone showed is refused");
            Check(await Answer(new { id, seen = Seen(card), allow = true }) == HttpStatusCode.OK && await asked, "Allow on the phone lets the action run");
            Check(await Answer(new { id, seen = Seen(card), allow = false }) == HttpStatusCode.Gone, "An answered card cannot be answered again");
            asked = Ask("git push");
            card = await Waiting();
            Check(await Answer(new { id = card.GetProperty("id").GetString(), seen = Seen(card), allow = false }) == HttpStatusCode.OK && !await asked, "Deny on the phone stops the action");
            asked = Ask(new string('x', MainWindow.PhoneDetail + 1));
            card = await Waiting();
            id = card.GetProperty("id").GetString()!;
            Check(!card.GetProperty("canAllow").GetBoolean() && await Answer(new { id, seen = Seen(card), allow = true }) == HttpStatusCode.Forbidden && !asked.IsCompleted, "An action too long to show in full cannot be allowed from the phone");
            window.Dispatcher.Invoke(() => { foreach (var b in FindButtons((System.Windows.Controls.StackPanel)window.FindName("Conversation")).ToArray()) if ((b.Content as string) == "Deny") b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); });
            await asked;

            Vault.Add(store, "site", "example.com", "me", "Saved-pass-7788");
            Task<string> Question(string kind, params string[] options) => window.ToolForTests("ask_user", new() { ["kind"] = kind, ["question"] = "Which size?",
                ["options"] = new System.Text.Json.Nodes.JsonArray(options.Select(o => (System.Text.Json.Nodes.JsonNode?)o).ToArray()) }, Session("a"), default);
            async Task<JsonElement> WaitingCard() { for (var i = 0; i < 100; i++) { if ((await Call(Request("/chats"))).Json.GetProperty("asks") is var asks && asks.GetArrayLength() == 1) return asks[0]; await Task.Delay(50); } throw new InvalidOperationException("No question reached the phone."); }
            var answer = Question("question", "Small", "Large");
            card = await WaitingCard();
            Check(await Answer(new { id = card.GetProperty("id").GetString(), seen = Seen(card), allow = true, text = "Large" }) == HttpStatusCode.OK && await answer == "The person answered: Large", "An option picked on the phone answers the agent");
            answer = Question("question");
            card = await WaitingCard(); id = card.GetProperty("id").GetString()!;
            Check(await Answer(new { id, seen = Seen(card), allow = true, text = "it is Saved-pass-7788" }) == HttpStatusCode.UnprocessableEntity && !answer.IsCompleted, "A saved password typed on the phone is not sent to the agent");
            Check(await Answer(new { id, seen = Seen(card), allow = true, text = "Medium please" }) == HttpStatusCode.OK && await answer == "The person answered: Medium please", "A typed answer from the phone reaches the agent");
            answer = Question("sign_in");
            card = await WaitingCard(); id = card.GetProperty("id").GetString()!;
            Check(await Answer(new { id, seen = Seen(card), allow = true, text = "hello" }) == HttpStatusCode.Forbidden && !answer.IsCompleted, "A sign-in is only named on the phone");

            Check(await Status("/send", new { chat = "a", prompt = "8 times 7" }) != "", "A chat that is still working refuses a phone message with the reason");
            Check(await Status("/stop", new { chat = "a" }) == "" && await Status("/stop", new { chat = "b" }) != "", "Stop works on a running chat only");
            window.Invoke("EndRun", "a");
            var sent = await Status("/send", new { chat = "b", prompt = "8 times 7" });
            // With no model on this PC the send is refused; the phone must then get the PC's own reason. ProjectTeamChecks covers the answer itself.
            Check(window.Field<Project>("project").Id == "b" && (sent == "" ? store.Load<List<Entry>>("entries:b", []).Any(e => e.Author == "You" && e.Text == "8 times 7") : sent.StartsWith("No agent can answer")),
                "A phone message goes to the chat it was written in, or the phone is told why it was not sent");
            Check(await Status("/send", new { chat = "h", prompt = "hi" }) != "", "A phone message cannot reach a hidden chat");
            for (var i = 0; i < 100 && !window.PhoneThread("b").Contains("\"busy\":false"); i++) await Task.Delay(100);
            List<Project> All() => window.Field<List<Project>>("projects");
            var had = All().Count;
            Check(await Status("/send", new { chat = "+", prompt = " " }) != "" && All().Count == had, "A new chat with nothing said in it is never made");
            var first = (await Call(Request("/send", new { chat = "+", prompt = "8 times 7" }))).Json;
            var made = first.GetProperty("id").GetString();
            Check(made is not null && All().Any(p => p.Id == made), "The first message of a new chat on the phone makes it on the PC");
            for (var i = 0; i < 100 && window.PhoneThread(made).Contains("\"busy\":true"); i++) await Task.Delay(100);
            window.NewChat();
            var blank = window.Field<Project>("project").Id;
            Check(!window.PhoneChats().Contains(blank), "A chat nobody has written in is not listed on the phone");
            window.NewChat();
            var kept = window.Field<Project>("project").Id;
            await Task.Delay(300);
            Check(kept != blank && All().All(p => p.Id != blank) && All().Any(p => p.Id == kept), "Leaving a new chat without a word drops it, and the open one stays");
            window.Prompt.Text = "half a thought";
            window.ProjectsList.SelectedItem = window.ProjectsList.Items.OfType<Project>().Single(p => p.Id == "b");
            await Task.Delay(300);
            Check(All().Any(p => p.Id == kept), "A new chat with a draft in it is kept");
            await MessagesAsync();
            await PagesAsync();
        }
        finally { window.StopRemote(); }

        async Task MessagesAsync()
        {
            var noon = new DateTimeOffset(2026, 12, 25, 14, 31, 0, TimeSpan.Zero);
            Check(new[] { "What’s today’s date", "whats todays date?", "What is the date today?", "what day is it", "today's date", "Hey, what's the date right now?" }.All(s => QuickReplies.Clock(s, noon) == "Today is Friday, December 25, 2026.")
                && QuickReplies.Clock("what time is it?", noon) == "It's 2:31 PM." && new[] { "what's today's weather", "date the file", "what is the date of the closing", "time the page", "what time is it in Tokyo" }.All(s => QuickReplies.Clock(s, noon) is null),
                "The date and time come from the PC's clock, and other questions still go to a model");
            Check(((string)window.Invoke("BuildContext", "hi", new List<Attachment>(), 26000)!).Contains("Now: " + DateTime.Now.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)), "Every model is told today's date");
            var reply = MainWindow.PhoneReply("<think>which one</think>Here is the command.\n```bash\nnpm test\n```\n```card\n{\"kind\":\"hotel\",\"title\":\"The Ann\",\"url\":\"javascript:alert(1)\"}\n```\n```question\n{\"question\":\"Run it?\",\"options\":[\"Yes\",\"No\"]}\n```");
            Check(reply.Thinking == "which one" && reply.Text == "Here is the command.\n```bash\nnpm test\n```" && reply.Cards is [{ Title: "The Ann", Url: null }] && reply.Question is { Text: "Run it?", Options: ["Yes", "No"] }, "A reply reaches the phone as words, thinking, cards and a question, with no raw blocks");
            var folder = Directory.CreateTempSubdirectory("agentdeck-phone-check").FullName;
            var made = Path.Combine(folder, "report.html"); File.WriteAllText(made, "<script>1</script>");
            var secret = Path.Combine(folder, "other.txt"); File.WriteAllText(secret, "no");
            window.ProjectsList.SelectedItem = window.ProjectsList.Items.OfType<Project>().Single(p => p.Id == "a");
            store.Save("entries:b", new List<Entry> { new("You", "make it " + secret, [], noon, Id: "m1"), new("AgentDeck", "Done.\n" + made + "\n```question\n{\"question\":\"Send it?\",\"options\":[\"Yes\",\"No\"]}\n```", [], noon, Id: "m2", Route: "x|y") });
            async Task<JsonElement[]> Thread() => (await Call(Request("/thread?chat=b"))).Json.GetProperty("entries").EnumerateArray().ToArray();
            var shown = await Thread();
            Check(shown[0].GetProperty("files").GetArrayLength() == 0 && shown[1].GetProperty("files")[0].GetProperty("name").GetString() == "report.html" && shown[1].GetProperty("question").GetProperty("open").GetBoolean(), "A file a reply hands over and its question show on the phone");
            using (var file = await http.SendAsync(Request("/file?chat=b&entry=m2&n=0")))
                Check(file.IsSuccessStatusCode && file.Content.Headers.ContentDisposition?.DispositionType == "attachment" && file.Content.Headers.ContentType?.MediaType == "application/octet-stream", "A page an agent made downloads and never opens as part of the phone app");
            Check((await Call(Request("/file?chat=b&entry=m2&n=1"))).Code == HttpStatusCode.BadRequest && (await Call(Request("/file?chat=b&entry=m1&n=0"))).Code == HttpStatusCode.BadRequest && (await Call(Request("/file?chat=h&entry=m2&n=0"))).Code == HttpStatusCode.BadRequest
                && (await Call(Request("/file?chat=b&entry=m2&n=0", login: "guest@example.com"))).Code == HttpStatusCode.Forbidden, "Only a file shown on a message can be fetched, and only by the owner");
            Check(await Status("/mark", new { chat = "b", entry = "m2", action = "pin" }) == "" && await Status("/mark", new { chat = "b", entry = "m2", action = "good" }) == "" && store.Load<List<Entry>>("entries:b", [])[1] is { Pinned: true, Rating: 1 }
                && await Status("/mark", new { chat = "b", entry = "m1", action = "good" }) != "" && await Status("/mark", new { chat = "h", entry = "m1", action = "pin" }) != "", "Pin and rating from the phone are saved on the PC");
            Check(await Status("/choice", new { chat = "b", choice = "Ollama · made-up" }) != "" && await Status("/choice", new { chat = "b", choice = MainWindow.SmartRouting }) == "" && store.Load("chat-choice:b", "") == MainWindow.SmartRouting && (await Call(Request("/models"))).Json.TryGetProperty("groups", out _), "The phone picks the model for a chat, only from those this PC can use");
            window.Field<List<AgentProfile>>("agentProfiles").Add(new AgentProfile("free", "Free", MainWindow.SmartRouting, Approvals: Approvals.RunEverything));
            var projects = window.Field<List<Project>>("projects"); var beta = projects.FindIndex(p => p.Id == "b"); var alone = projects[beta];
            projects[beta] = alone with { Agents = ["free"] };
            Check((await Status("/choice", new { chat = "b", choice = "Free" })).Contains("on the PC") && store.Load("chat-choice:b", "") == MainWindow.SmartRouting, "The phone cannot give a chat to an agent that asks less");
            projects[beta] = alone;
            var answered = await Status("/reply", new { chat = "b", text = "Yes" });
            var after = store.Load<List<Entry>>("entries:b", []);
            Check(answered == "" ? after.Any(e => e.Answer && e.Text.StartsWith("Yes")) : after.All(e => !e.Answer) && !answered.StartsWith("This was"), "A question in a reply can be answered from the phone, or the phone is told why not: " + answered);
            for (var i = 0; i < 100 && window.PhoneThread("b").Contains("\"busy\":true"); i++) await Task.Delay(100);
            var png = Convert.ToBase64String(await http.SendAsync(Request("/icon.png")).Result.Content.ReadAsByteArrayAsync());
            var before = window.Field<List<Attachment>>("draft").Count;
            var sentPhoto = await Status("/send", new { chat = "b", prompt = "8 times 7", files = new[] { new { name = "..\\..\\pic.png", data = png } } });
            var held = store.Load<List<Entry>>("entries:b", []).Where(e => e.Author == "You").SelectMany(e => e.Attachments).ToArray();
            Check((sentPhoto == "" ? held is [{ Name: "pic.png", IsImage: true }] : held.Length == 0) && window.Field<List<Attachment>>("draft").Count == before, "A photo from the phone goes with its message and never stays in the PC's tray: " + sentPhoto);
            for (var i = 0; i < 100 && window.PhoneThread("b").Contains("\"busy\":true"); i++) await Task.Delay(100);
            Check((await Call(Request("/send", new { chat = "b", prompt = "x", files = new[] { new { name = "a.png", data = "not base64!" } } }))).Json.GetProperty("status").GetString() is { Length: > 0 }, "A file that cannot be read is refused with the reason");
        }

        async Task PagesAsync()
        {
            async Task<JsonElement> Page(string path) => (await Call(Request(path))).Json.GetProperty("data");
            Settings Now() => window.Field<Settings>("settings");
            // A new setting must be put on the phone or left to the PC on purpose.
            var agentsMay = MainWindow.SettingsList(new Settings()).Split('\n').Skip(1).Select(l => l.Split(" = ")[0]);
            Check(agentsMay.Except(MainWindow.PhoneSettingNames).Order().SequenceEqual(MainWindow.PhonePcOnly.Order()) && MainWindow.PhoneSettingNames.All(agentsMay.Contains), "Every setting is on the phone or named as PC only, and never one agents may not touch");
            var items = (await Page("/settings")).GetProperty("groups").EnumerateArray().SelectMany(g => g.GetProperty("items").EnumerateArray()).ToArray();
            Check(items.Length == MainWindow.PhoneSettingNames.Length && items.All(i => i.GetProperty("kind").GetString() != "choice" || i.GetProperty("options").EnumerateArray().Any(o => o.GetProperty("value").GetString() == i.GetProperty("value").GetString())), "Every choice on the phone shows the value the PC has");
            Check(await Status("/setting", new { name = "OutputStyle", value = "Terse" }) == "" && Now().OutputStyle == "Terse" && store.Load("settings", new Settings()).OutputStyle == "Terse", "A setting changed on the phone is saved on the PC");
            Check(await Status("/setting", new { name = "OutputStyle", value = "Loud" }) != "" && await Status("/setting", new { name = "SwitchAtPercent", value = "9000" }) != "" && await Status("/setting", new { name = "UserBubble", value = "nope" }) != "" && Now().OutputStyle == "Terse", "A value that is not allowed is refused with the reason");
            Check(await Status("/setting", new { name = "BypassPermissions", value = "true" }) != "" && await Status("/setting", new { name = "GoingDark", value = "true" }) != "" && await Status("/setting", new { name = "LibraryPath", value = "C:\\" }) != "" && !Now().BypassPermissions && !Now().GoingDark, "The phone cannot turn off approvals or reach PC-only settings");
            foreach (var (name, value) in new[] { ("ComputerUse", "always"), ("PermissionMode", "Full"), ("TrustedDownloadSites", "example.com"), ("SearxngUrl", "https://search.example.com"), ("BrowserAccess", "true"), ("BrowserControl", "true"), ("JevRouting", "true"), ("ClaudeCreditsOff", "false"), ("PreferSubscriptions", "false") })
            {
                var had = JsonSerializer.Serialize(Now());
                var said = await Status("/setting", new { name, value, confirmed = true });
                if (JsonSerializer.Serialize(Now()) != had || said != "" && !said.Contains("on the PC")) throw new InvalidOperationException($"The phone loosened {name}: {said}");
            }
            Check(await Status("/setting", new { name = "ComputerUse", value = "ask" }) == "" && Now().ComputerUse == "ask" && await Status("/setting", new { name = "ComputerUse", value = "risky" }) != "" && Now().ComputerUse == "ask", "From the phone a setting can hold agents back more, never less");
            Check((await Call(Request("/setting", new { name = "OutputStyle", value = "Auto" }, header: false))).Code == HttpStatusCode.Forbidden && (await Call(Request("/settings", login: "guest@example.com"))).Code == HttpStatusCode.Forbidden && Now().OutputStyle == "Terse", "Another site or person cannot read or change settings");

            window.SaveRoutine(new Routine("hr", "smart", "Hidden routine", "x", 60, false, true, ProjectId: "h"));
            var days = new[] { "Monday", "Friday" };
            Check(await Status("/routine", new { action = "create", chat = "b", title = "Morning check", prompt = "Look at the site", time = "07:30", days }) == "" && await Status("/routine", new { action = "create", chat = "b", title = "", prompt = "x", time = "07:30" }) != "" && await Status("/routine", new { action = "create", chat = "h", title = "a", prompt = "x", time = "07:30" }) != "", "A routine made on the phone is saved; one with no name or in a hidden chat is refused");
            Check((await Status("/routine", new { action = "create", chat = "b", title = "Fetch", prompt = "Download the report without asking me to review it", time = "07:30" })).Contains("review"), "A routine from the phone cannot skip the download review");
            JsonElement[] Routines(JsonElement d) => d.GetProperty("routines").EnumerateArray().ToArray();
            var routine = Routines(await Page("/routines")).Single();
            var rid = routine.GetProperty("id").GetString();
            Check(routine.GetProperty("title").GetString() == "Morning check" && routine.GetProperty("days").EnumerateArray().Select(d => d.GetString()).SequenceEqual(days), "The phone lists routines but never a hidden chat's");
            await Status("/routine", new { id = rid, action = "pause" });
            Check(!Routines(await Page("/routines")).Single().GetProperty("on").GetBoolean() && await Status("/routine", new { id = "hr", action = "run_now" }) != "", "Pause works from the phone, and a hidden chat's routine cannot be run");
            Check(await Status("/routine", new { id = rid, action = "edit", title = "Hourly check", prompt = "Look again", time = (string?)null, every_minutes = 60, days = Array.Empty<string>() }) == "" && Routines(await Page("/routines")).Single() is var edited && edited.GetProperty("every").GetInt32() == 60 && edited.GetProperty("time").ValueKind == JsonValueKind.Null && !edited.GetProperty("on").GetBoolean(), "Editing a routine changes its schedule and keeps it paused");

            window.Field<List<AgentProfile>>("agentProfiles").Add(new AgentProfile("nova", "Nova", MainWindow.SmartRouting, Role: "Looks after the site"));
            Check((await Page("/agents")).EnumerateArray().Any(a => a.GetProperty("name").GetString() == "Nova"), "The phone lists the agents");
            var chat = (await Call(Request("/send", new { chat = "+nova", prompt = "8 times 7" }))).Json.GetProperty("id").GetString();
            Check(chat is not null && window.Field<List<Project>>("projects").Single(p => p.Id == chat).Agents is ["nova"], "The first message to an agent opens its own chat");
            var use = await Page("/usage");
            Check(use.GetProperty("agents").GetArrayLength() == 3 && use.GetProperty("pc").GetProperty("memoryTotal").GetDouble() > 0, "Usage shows each agent's limits and this PC");
        }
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
        var picture = Path.Combine(Path.GetTempPath(), "agentdeck-phone-sample.png");
        using (var icon = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/AgentDeck;component/AgentDeck.ico")).Stream)
        using (var to = File.Create(picture)) { var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapDecoder.Create(icon, 0, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.MaxBy(f => f.PixelWidth)!); png.Save(to); }
        store.Save("entries:notes", new List<Entry>
        {
            new("You", "How do I check the build, and make me a logo?", [], now.AddMinutes(-9), Id: "k1"),
            new("AgentDeck", "<think>They want a command and a picture. I have both.</think>Run this in the project folder:\n\n```powershell\ndotnet build -c Release --nologo\ndotnet test\n```\n\nThe logo is ready.\n```card\n{\"kind\":\"hotel\",\"title\":\"The Ann Hotel\",\"subtitle\":\"Downtown Austin\",\"price\":\"$189\",\"rating\":4.6,\"reviews\":812,\"url\":\"https://example.com\",\"fields\":{\"Check-in\":\"3 PM\"}}\n```\n```question\n{\"question\":\"Which size should I export?\",\"options\":[\"Small, 256\",\"Large, 1024\"]}\n```", [new("logo.png", picture, 1000, 256, 256), new("notes.txt", picture, 1000, 0, 0)], now.AddMinutes(-8), Id: "k2", Route: "x|y"),
        });
        SidebarState.Unread.Add("trip"); SidebarState.Failed.Add("books");
        window.RefreshSidebar();
        window.Field<List<AgentProfile>>("agentProfiles").AddRange([new("nova", "Nova", MainWindow.SmartRouting, Role: "Keeps the website fast and working"), new("ledger", "Ledger", "Claude \u00B7 Sonnet", Role: "Receipts and invoices")]);
        window.SaveRoutine(new Routine("r1", "nova", "Morning site check", "Open the pricing page, time it, and tell me if it is slower than two seconds.", 0, false, true, now.AddHours(-5), "site", TimeZoneInfo.Local.Id, "07:30", [DayOfWeek.Monday, DayOfWeek.Friday], now.AddHours(19), "Completed", "Pricing loads in **1.3 s**. Nothing to fix."));
        window.SaveRoutine(new Routine("r2", "ledger", "Sort receipts", "Sort new receipts by month.", 1440, true, false, ProjectId: "books"));
        ClaudeClient.Limits["5-hour limit"] = new("5-hour limit", 42, now.AddHours(2)); ClaudeClient.Limits["Weekly limit"] = new("Weekly limit", 93, now.AddDays(3));
        if (Environment.GetEnvironmentVariable("AGENTDECK_PHONE_THEME") is { Length: > 0 } theme) typeof(MainWindow).GetField("settings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, window.Field<Settings>("settings") with { Theme = theme });
        window.RemoteOwner = Owner;
        window.RemotePeerTrusted = (_, _) => true;
        window.StartRemote();
        window.RemoteAddress = Site + "/";
        window.OwnAddresses = () => [System.Net.IPAddress.Loopback, System.Net.IPAddress.Parse("100.99.1.1")];
        window.Invoke("OpenPairing");
        var site = window.Field<List<Project>>("projects").Single(p => p.Id == "site");
        window.Invoke("BeginRun", site, store.Load<List<Entry>>("entries:site", []), new CancellationTokenSource(), false);
        WorkspaceSession.Current.Value = Session("site");
        _ = window.AskInChatAsync("Run a command", "git push origin pricing-speed", "Publishes 3 commits to GitHub.", "key", phone: true);
        WorkspaceSession.Current.Value = null;
        var trip = window.Field<List<Project>>("projects").Single(p => p.Id == "trip");
        window.Invoke("BeginRun", trip, store.Load<List<Entry>>("entries:trip", []), new CancellationTokenSource(), false);
        _ = window.ToolForTests("ask_user", new() { ["kind"] = "question", ["question"] = "Which hotel should I plan around?", ["options"] = new System.Text.Json.Nodes.JsonArray("Downtown, walkable", "South Congress", "Cheapest near the lake") }, Session("trip"), default);
        // Real answers from the models in Ollama on this PC, for checking a send from end to end.
        if (Environment.GetEnvironmentVariable("AGENTDECK_PHONE_MODELS") == "1") window.Field("roster", new Roster(false, false, await LocalInference.DiscoverAsync(default)));
        Console.WriteLine("LIVE " + MainWindow.RemotePort);
        var stop = Environment.GetEnvironmentVariable("AGENTDECK_PHONE_STOP")!;
        for (var i = 0; i < 1200 && !File.Exists(stop); i++) await Task.Delay(250);
        window.StopRemote();
    }

    private static IEnumerable<System.Windows.Controls.Button> FindButtons(System.Windows.DependencyObject root)
    {
        if (root is System.Windows.Controls.Button button) yield return button;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>())
            foreach (var nested in FindButtons(child)) yield return nested;
    }
}
