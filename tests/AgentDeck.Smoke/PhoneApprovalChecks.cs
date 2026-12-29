using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentDeck;

/// <summary>Phone access over real HTTP to the page's own listener. Only the Tailscale service on the other end is swapped out, since a test cannot be it.</summary>
internal static partial class PhoneApprovalChecks
{
    private const string Login = "you@example.com", Site = "https://pc.tail1.ts.net", Copy = "C:\\work\\copy"; // Copy: a folder that is only named, never used
    private static readonly HttpClient Web = new(new SocketsHttpHandler { UseCookies = false });
    private static readonly List<string> missed = [];
    private static string? cookie; // what the paired phone's browser sends back by itself

    // The rest still runs after one does not hold, so a broken guard shows everything that leaned on it.
    private static void Check(bool ok, string message)
    {
        Console.WriteLine((ok ? "PASS: " : "FAIL: ") + message);
        if (!ok) missed.Add(message);
    }

    /// <summary>live: keeps the page open with sample chats, to look at in a browser.</summary>
    public static void Run(bool live = false)
    {
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-phone", Guid.NewGuid().ToString("N"));
        TestWindow.IdlePc();
        // Nothing here may start a real agent, not even with a guard taken out on purpose. A chat gets scripted words, and an empty file, which cannot start, is found before the real program.
        Coordinator.Transport = (_, _, _, _, _) => Task.FromResult(new AgentResult("SCRIPTED answer", 1, 1));
        var blocked = Directory.CreateDirectory(Path.Combine(folder, "blocked")).FullName;
        string[] agents = ["claude", "codex", "droid", "gemini", "grok", "ollama"];
        foreach (var agent in agents) File.WriteAllBytes(Path.Combine(blocked, agent + ".exe"), []);
        Environment.SetEnvironmentVariable("PATH", blocked + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        if (agents.Any(a => ToolPath.Find(a) != Path.Combine(blocked, a + ".exe"))) throw new InvalidOperationException("A real agent could start from these checks.");
        if (live) { TestWindow.Run(Path.Combine(folder, "live"), LiveAsync, limit: TimeSpan.FromHours(2)); return; }
        TestWindow.Run(Path.Combine(folder, "door"), DoorAsync);
        TestWindow.Run(Path.Combine(folder, "pairing"), (w, store) => PairingAsync(w, store, Path.Combine(folder, "pairing")));
        TestWindow.Run(Path.Combine(folder, "asks"), AsksAsync);
        TestWindow.Run(Path.Combine(folder, "kinds"), KindsAsync);
        TestWindow.Run(Path.Combine(folder, "questions"), QuestionsAsync);
        TestWindow.Run(Path.Combine(folder, "pop-ups"), PopUpsAsync);
        TestWindow.Run(Path.Combine(folder, "cards"), CardsAsync);
        TestWindow.Run(Path.Combine(folder, "ends"), EndsAsync);
        TestWindow.Run(Path.Combine(folder, "words"), (w, store) => WordsAsync(w, store, Path.Combine(folder, "words")), new Settings(SetupComplete: true, UpdateNotify: false, Mode: "Local-first"));
        TestWindow.Run(Path.Combine(folder, "changed"), ChangedAsync);
        TestWindow.Run(Path.Combine(folder, "hidden"), HiddenAsync);
        TestWindow.Run(Path.Combine(folder, "chats"), ChatsAsync);
        TestWindow.Run(Path.Combine(folder, "agents"), AgentsAsync, new Settings(CodexPaused: false, ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, UpdateNotify: false));
        TestWindow.Run(Path.Combine(folder, "alerts"), (w, store) => AlertsAsync(w, store, Path.Combine(folder, "alerts")));
        Marks();
        if (missed.Count > 0) throw new InvalidOperationException($"{missed.Count} phone checks did not hold.");
        Directory.Delete(folder, true);
    }

    /// <summary>One request as the phone's own page makes it, through Tailscale; change turns it into a hostile one.</summary>
    private static async Task<(int Status, string Text, HttpResponseMessage Answer)> Phone(string path, object? send = null, Action<HttpRequestMessage>? change = null)
    {
        using var request = new HttpRequestMessage(send is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{MainWindow.RemotePort}{path}");
        request.Headers.Host = new Uri(Site).Host;
        request.Headers.Add("Tailscale-User-Login", Login);
        request.Headers.Add("X-Forwarded-For", "100.99.1.2");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (cookie is not null) request.Headers.Add("Cookie", $"{MainWindow.PhoneCookie}={cookie}");
        if (send is not null)
        {
            request.Headers.Add("Origin", Site);
            request.Headers.Add("X-AgentDeck", "1");
            request.Content = new StringContent(JsonSerializer.Serialize(send), Encoding.UTF8, "application/json");
        }
        change?.Invoke(request);
        var answer = await Web.SendAsync(request);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(), answer);
    }

    private static Action<HttpRequestMessage> With(string header, string? value) => r =>
    {
        r.Headers.Remove(header);
        if (value is not null) r.Headers.TryAddWithoutValidation(header, value);
    };

    /// <summary>Phone access on, with one open chat. The PC's own Tailscale addresses end in 1, the phone's in 2.</summary>
    private static List<Entry> TurnOn(MainWindow w)
    {
        w.SetProjectsForTests(new Project("one", "Scratch pad", null, "General"));
        w.RemoteOwner = Login;
        w.RemoteAddress = Site + "/";
        w.SendPush = _ => Task.FromResult(HttpStatusCode.Created); // no check sends a real alert
        w.OwnAddresses = () => [IPAddress.Loopback, IPAddress.Parse("100.99.1.1"), IPAddress.Parse("fd7a:115c:a1e0::1")];
        w.StartRemote();
        return w.Field<List<Entry>>("entries");
    }

    private static (string Code, DateTime Until, int Tries)? CodeOn(MainWindow w) => w.Field<(string, DateTime, int)?>("pairing");
    private static string SecretIn(HttpResponseMessage answer) => answer.Headers.GetValues("Set-Cookie").Single().Split(';')[0].Split('=')[1];
    private static void Press(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>Everything the app has written in its folder, the database and the log alike.</summary>
    private static string SavedIn(string folder) => string.Concat(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(s, Encoding.Latin1); return r.ReadToEnd(); }));

    private static async Task PairAsync(MainWindow w)
    {
        w.Invoke("OpenPairing");
        cookie = SecretIn((await Phone("/pair", new { code = CodeOn(w)!.Value.Code })).Answer);
    }

    /// <summary>The paired phone and one agent, with nothing running.</summary>
    private static async Task Ready(MainWindow w)
    {
        TurnOn(w);
        w.RemotePeerTrusted = (_, _) => true;
        w.notify = new NotifySettings(Sounds: false, Flash: false);
        w.Field<List<AgentProfile>>("agentProfiles").Add(new("helper", "Helper", "Claude"));
        await PairAsync(w);
    }

    /// <summary>A run in a chat as sending a message starts one, with no model behind it. phone: the message came from the phone. off: the person's own words on this PC turned approvals and download cards off.</summary>
    private static (WorkspaceSession Session, CancellationTokenSource Stop) Start(MainWindow w, string id = "one", bool phone = false, bool off = false, List<Entry>? said = null)
    {
        var owner = w.Field<IList>("projects").OfType<Project>().First(p => p.Id == id);
        var stop = new CancellationTokenSource();
        WorkspaceSession session = null!;
        session = new()
        {
            ProjectId = id, AgentId = "helper", Goal = "tidy the build folder", Permission = "Ask", Stop = stop.Token, Root = owner.Root, SafetyOff = off, DownloadsUnreviewed = off,
            Needs = new(false, false, false, Terminal: true, false, Routines: true, false, Tier.Light, ToolTarget.Embedded, GitHub: true, Download: true) { Settings = true, Team = true },
            Invoke = (tool, args, ct) => w.ToolForTests(tool, args, session, ct),
        };
        MainWindow.FromPhone.Value = phone;
        var chat = w.Invoke("BeginRun", owner, said ?? [], stop, false)!;
        MainWindow.FromPhone.Value = false;
        chat.GetType().GetProperty("Session")!.SetValue(chat, session);
        WorkspaceSession.Current.Value = null;
        return (session, stop);
    }

    private static async Task<(WorkspaceSession Session, CancellationTokenSource Stop)> Open(MainWindow w, string? root = null)
    {
        await Ready(w);
        if (root is not null) w.SetProjectsForTests(new Project("one", "Scratch pad", root, "General"));
        return Start(w);
    }

    private static async Task<JsonElement[]> Asks() => JsonDocument.Parse((await Phone("/chats")).Text).RootElement.Get("asks").Items().ToArray();
    private static async Task<JsonElement> Newest()
    {
        for (var i = 0; i < 100; i++, await Task.Delay(30)) if (await Asks() is [.., var ask]) return ask;
        return default;
    }
    private static async Task<bool> NoneLeft() { for (var i = 0; i < 100; i++, await Task.Delay(30)) if ((await Asks()).Length == 0) return true; return false; }

    // What the page sends for a tap on a card: the card's id and the mark of the words it shows.
    private static string Mark(params string[] words) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', words))));
    private static string Seen(JsonElement ask) => Mark([ask.Str("title") ?? "", ask.Str("detail") ?? "", ask.Str("note") ?? "", .. ask.Get("options").Items().Select(o => o.GetString()!)]);
    private static object Tap(JsonElement ask, bool allow, string? text = null) => new { id = ask.Str("id"), allow, text, seen = Seen(ask) };
    // What a tool call ends with, so one that goes too far shows as a check that does not hold and not as a crash.
    private static async Task<string> Outcome(Task<string> call) { try { return await call; } catch (Exception ex) { return "Ended: " + ex.Message; } }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T t ? [t] : Array.Empty<T>()).Concat(All<T>(c)));
    private static Border? Card(MainWindow w, string name) => ((StackPanel)w.FindName("Conversation")).Children.OfType<Border>().LastOrDefault(b => AutomationProperties.GetName(b).StartsWith(name, StringComparison.Ordinal));
    private static void Click(DependencyObject? root, string label) { if (root is not null && All<Button>(root).LastOrDefault(b => (b.Content as string ?? (b.Content as TextBlock)?.Text) == label) is { } button) Press(button); }

    // The approval gate itself, as the app's own tools call it.
    private static Task<(bool Ok, string Why)> Gate(MainWindow w, WorkspaceSession session, string title, string detail, bool phone = true, (string, Func<string>)? also = null, bool persistent = false, bool personOnly = false, ImageSource? picture = null, string? shown = null)
    {
        WorkspaceSession.Current.Value = session;
        try { return (Task<(bool, string)>)w.Invoke("ApproveAsync", title, detail, true, null, also, persistent, false, personOnly, picture, phone, shown, default(CancellationToken))!; }
        finally { WorkspaceSession.Current.Value = null; }
    }
    private static async Task<(Task<bool> Review, JsonElement Ask)> Review(MainWindow w, WorkspaceSession session, string title, JsonObject args, Action? allowReads = null, bool phone = true)
    {
        WorkspaceSession.Current.Value = session;
        var review = (Task<bool>)w.Invoke("ReviewCard", title, "Review this action before allowing it once.", args, args.ToJsonString(), session.Stop, allowReads, phone)!;
        WorkspaceSession.Current.Value = null;
        return (review, await Newest());
    }

    // Approvals: who may answer, that an answer counts once and for the words shown, and that a yes is this one action and nothing more.
    private static async Task AsksAsync(MainWindow w, DeckStore store)
    {
        var (session, stop) = await Open(w);
        var chat = (StackPanel)w.FindName("Conversation");
        const string command = "Remove-Item .\\bin -Recurse";
        var words = $"Folder: {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}\n{command}"; // this chat has no folder of its own
        Task<string> Run() => session.CallAsync("terminal_run", new JsonObject { ["command"] = command }, default);
        Check((await Asks()).Length == 0 && w.OpenAsks.Count == 0, "Nothing waits on the phone while no agent asks");
        var asked = Run();
        var ask = await Newest();
        Check(ask.Str("title") == "Run in the Terminal?" && ask.Str("detail") == words && ask.Str("chatName") == "Scratch pad" && ask.Str("chatId") == "one" && ask.True("phone") && w.OpenAsks.Single() is { ChatId: "one", Title: "Run in the Terminal?", OnPhone: true },
            "The phone shows an agent's command word for word, with the folder it runs in and the chat it came from");

        foreach (var (change, status, who) in new (Action<HttpRequestMessage>, int, string)[]
        {
            (With("Origin", "https://evil.example"), 403, "another website"), (With("Origin", null), 403, "a page that does not name itself"), (With("Sec-Fetch-Site", "cross-site"), 403, "a page the browser marks as another site"),
            (With("Cookie", null), 401, "a phone that is not paired"), (With("Cookie", $"{MainWindow.PhoneCookie}={new string('0', 64)}"), 401, "a phone with a wrong secret"),
            (With("X-Forwarded-For", "100.99.1.1"), 403, "this PC, where the agent runs"), (With("Tailscale-User-Login", "guest@example.com"), 403, "someone else on the tailnet"),
        })
            Check((await Phone("/answer", Tap(ask, true), change)).Status == status && !asked.IsCompleted && w.OpenAsks.Count == 1, $"A yes from {who} is refused and the card stays open");
        Check((await Phone("/thread?chat=one", change: With("Cookie", null))) is { Status: 401 } blind && !blind.Text.Contains("Remove-Item"), "A phone that is not paired does not see what is asked");

        var changed = await Phone("/answer", new { id = ask.Str("id"), allow = true, seen = Mark("Run in the Terminal?", words.Replace("bin", "obj"), "") });
        Check(changed.Status == 409 && changed.Text.Contains("Read it again") && !asked.IsCompleted, "A yes to other words than the PC's own is refused: they must be read again");
        foreach (var (body, what) in new (object, string)[] { (new { id = ask.Str("id"), allow = true }, "does not say what was read"), (new { id = ask.Str("id"), seen = "" , allow = true }, "says nothing was read"),
            (new { id = ask.Str("id"), seen = ask.Str("title") }, "says neither yes nor no"), (new { id = ask.Str("id"), seen = ask.Str("title"), allow = "true" }, "is not a plain yes or no") })
            Check((await Phone("/answer", body)).Status is 400 or 409 && !asked.IsCompleted, $"An answer that {what} is refused");

        var said = await Phone("/answer", Tap(ask, false));
        Check(said.Status == 200 && (await asked).Contains("declined") && All<TextBlock>(chat).Any(t => t.Text == "Denied from your phone") && await NoneLeft(), "Deny on the phone stops the action, and the card on the PC says so");

        asked = Run();
        var again = await Newest();
        var replay = await Phone("/answer", Tap(ask, true));
        Check(replay.Status == 410 && !asked.IsCompleted && again.Str("id") != ask.Str("id") && again.Str("detail") == ask.Str("detail"), "An answer counts once: the old one does nothing, even when the very same words are asked again");
        Click(Card(w, "Approval needed"), "Deny");
        var late = await Phone("/answer", Tap(again, true));
        Check(late.Status == 410 && late.Text.Contains("already answered") && (await asked).Contains("declined"), "The first answer wins: a yes from the phone after Deny on the PC does nothing");

        AgentProfile Helper() => w.Field<List<AgentProfile>>("agentProfiles").Single(a => a.Id == "helper");
        var site = false;
        bool Saved() => site || Helper().AllowRules is { Length: > 0 } || w.Field<Dictionary<string, HashSet<string>>>("alwaysAllowed").Count > 0;
        Task<(bool Ok, string Why)> Download() => Gate(w, session, "Download from example.com?", "map.zip to C:\\Downloads. It is saved only, never opened or run.", also: ("Always allow from example.com", () => { site = true; return "Always"; }));
        var gate = Download();
        ask = await Newest();
        var buttons = All<Button>(Card(w, "Approval needed")!).ToArray();
        said = await Phone("/answer", Tap(ask, true));
        Check(said.Status == 200 && gate.IsCompleted && (await gate).Ok && buttons.Length == 4 && !Saved(), "Allow once on the phone lets that one action run and saves no rule, though the PC card offers two");
        foreach (var button in buttons) Press(button);
        Check((await gate).Ok && !Saved(), "A click on the PC after the phone has answered changes nothing and saves nothing");
        gate = Download();
        Check((await Newest()).True("phone") && !gate.IsCompleted, "The same action asks again after a yes from the phone");
        Click(Card(w, "Approval needed"), "Always allow");
        Check((await gate).Ok && Saved(), "Always allow stays on the PC card");
        w.Field<List<AgentProfile>>("agentProfiles").RemoveAll(a => a.Id == "helper");
        w.Field<List<AgentProfile>>("agentProfiles").Add(new("helper", "Helper", "Claude"));

        var grant = false;
        var (mail, read) = await Review(w, session, "Read Gmail", new JsonObject { ["query"] = "from:school" }, () => grant = true);
        Check(read.Str("detail")!.Contains("Review this action") && read.Str("detail")!.Contains("from:school") && (await Phone("/answer", Tap(read, true))).Status == 200 && await mail && !grant,
            "Reading mail is allowed once from the phone, never for the rest of the task");
        (mail, read) = await Review(w, session, "Read Gmail", new JsonObject { ["query"] = "from:school" });
        Click(Card(w, "Read Gmail"), "Decline");
        Check((await Phone("/answer", Tap(read, true))).Status == 410 && !await mail, "A review declined on the PC cannot be allowed from the phone a moment later");
        (mail, read) = await Review(w, session, "Approve email send", new JsonObject { ["to"] = "ann@example.com", ["text"] = "The private plan" });
        Check(!read.True("phone") && !read.ToString().Contains("private plan") && !read.ToString().Contains("ann@") && (await Phone("/answer", Tap(read, true))).Status == 403 && !mail.IsCompleted, "An email or text to send is only for the PC, whatever its caller says");
        Click(Card(w, "Approve email send"), "Discard");
        Check(!await mail && await NoneLeft(), "Discard on the PC still works and clears it from the phone");

        var run = (NativeRun)w.Invoke("NativeRunFor", Agent.Claude, "C:\\work\\copy", null, session, null)!;
        using (var input = JsonDocument.Parse("""{"command":"npm test","description":"Run the tests"}"""))
        {
            var native = run.Approve(NativeAgent.ClaudeAsk("Bash", input.RootElement, "C:\\work\\copy")!, default);
            ask = await Newest();
            Check(ask.True("phone") && ask.Str("detail") == "npm test" && (await Phone("/answer", Tap(ask, true))).Status == 200 && await native, "A command Claude Code asks about can be allowed from the phone");
            native = run.Approve(NativeAgent.ClaudeAsk("Write", input.RootElement, "C:\\work\\copy")!, default);
            ask = await Newest();
            Check(!ask.True("phone") && (await Phone("/answer", Tap(ask, true))).Status == 403 && !native.IsCompleted, "A file Claude Code wants to change is only for the PC");
            Click(Card(w, "Approval needed"), "Deny");
            await native;
        }

        // Stop, and a phone that is forgotten while something is open.
        asked = Run();
        ask = await Newest();
        var other = Gate(w, session, "Save this file?", "map.zip");
        Check((await Asks()).Length == 2 && w.OpenAsks.Count == 2, "Two things that wait are both on the phone");
        w.Invoke("SetPhone", null, null);
        Check((await Phone("/answer", Tap(ask, true))).Status == 401 && !asked.IsCompleted, "After Forget phone an open question can no longer be answered from it");
        await PairAsync(w);
        stop.Cancel();
        Check(await NoneLeft() && (await Phone("/answer", Tap(ask, true))).Status == 410 && !(await other).Ok, "Stopping the run clears what it was asking, and a yes that comes later does nothing");
        w.StopRemote();
    }

    // What only this PC may answer. The phone gets a short title, never the words, and a yes is refused even with the right mark.
    private static async Task KindsAsync(MainWindow w, DeckStore store)
    {
        var (session, _) = await Open(w);
        Vault.Add(store, "site", "example.com", "me", "Saved-pass-7788");
        session.RememberCode("482913");
        async Task OnlyHere(string what, Func<Task> start, string title, string words, string button = "Deny")
        {
            var waiting = start();
            var ask = await Newest();
            var page = (await Phone("/chats")).Text + (await Phone("/thread?chat=one")).Text;
            var yes = await Phone("/answer", new { id = ask.Str("id"), allow = true, seen = Mark(title, words, "") });
            Check(ask.Str("title") == title && ask.Get("phone").ValueKind == JsonValueKind.False && ask.Str("detail") == "" && !page.Contains(JsonEncodedText.Encode(words).ToString()) && yes.Status == 403 && yes.Text.Contains("on the PC")
                && (await Phone("/answer", Tap(ask, true))).Status == 403 && !waiting.IsCompleted && w.OpenAsks.Single() is { OnPhone: false }, "Only the PC may answer " + what);
            Click((StackPanel)w.FindName("Conversation"), button);
            await waiting;
            Check(await NoneLeft(), "Once answered it leaves the phone: " + what);
        }
        await OnlyHere("something no one marked as safe for the phone", () => Gate(w, session, "Control pages on example.com?", "tidy the build folder", phone: false), "Control pages on example.com?", "tidy the build folder");
        await OnlyHere("a change of settings", () => session.CallAsync("settings_update", new JsonObject { ["name"] = "TrustedDownloadSites", ["change"] = "add", ["value"] = "files.example.com" }, default), "Change an AgentDeck setting?", "files.example.com");
        await OnlyHere("a card for a key", () => session.CallAsync("key_request", new JsonObject { ["name"] = "ACME_MAP_KEY", ["reason"] = "to draw the map" }, default), "An agent needs a key from you", "to draw the map", "Not now");
        await OnlyHere("what a saved rule may never skip", () => Gate(w, session, "Install a skill?", "from example.com", persistent: true), "Install a skill?", "from example.com");
        await OnlyHere("a guessed click", () => Gate(w, session, "Press here in Paint?", "a round button", personOnly: true), "Press here in Paint?", "a round button");
        await OnlyHere("a card with a picture, which the phone does not show", () => Gate(w, session, "Press here?", "a round button", picture: BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[4], 2)), "Press here?", "a round button");
        await OnlyHere("a text too long to read there", () => Gate(w, session, "Run in the Terminal?", string.Concat(Enumerable.Repeat("echo one; ", 200))), "Run in the Terminal?", "echo one; echo one; ");
        await OnlyHere("a command that holds a saved password", () => Gate(w, session, "Run in the Terminal?", "net use x: Saved-pass-7788"), "Run in the Terminal?", "net use x: Saved-pass-7788");
        await OnlyHere("a command that holds a one-time code", () => Gate(w, session, "Run in the Terminal?", "login.exe 482913"), "Run in the Terminal?", "login.exe 482913");
        await OnlyHere("a command with characters the phone may not show", () => Gate(w, session, "Run in the Terminal?", "echo hello\u202Eexe.dlo"), "Run in the Terminal?", "echo hello\u202Eexe.dlo");

        var long_ = Gate(w, session, "Open https://me:hunter2@example.com/ with Saved-pass-7788 \u202E" + string.Concat(Enumerable.Repeat("and then ", 20)), "x", phone: false);
        var named = (await Newest()).Str("title")!;
        Check(!named.Contains("hunter2") && !named.Contains("Saved-pass") && !named.Contains('\u202E') && named.Length <= 81, "The short title holds no secret and no hidden character: " + named);
        Click((StackPanel)w.FindName("Conversation"), "Deny");
        await long_;

        w.Field<IList>("projects").Add(new Project("secret", "Surprise party", null, "General", Hidden: true));
        var close = w.OpenAsk("secret", "Run in the Terminal?", "type cake.txt", take: (_, _) => null);
        var party = await Newest();
        Check(party.Str("title") == "An agent needs you" && party.Str("chat") is null && party.Str("chatId") is null && !party.True("phone") && !(await Phone("/chats")).Text.Contains("cake") && (await Phone("/answer", Tap(party, true))).Status == 403, "A hidden chat shows neither its name nor its words on the phone");
        close();
        w.StopRemote();
    }

    // Alerts: off until the phone asks for them, always the same words, and a push that holds nothing at all. Google's and Apple's own services are swapped out.
    private static async Task AlertsAsync(MainWindow w, DeckStore store, string folder)
    {
        const string google = "https://fcm.googleapis.com/fcm/send/abc:DEF-123", apple = "https://web.push.apple.com/QAbc-123_x";
        var (session, _) = await Open(w);
        var sent = new List<(string To, string[] Headers, string Key, int Body)>();
        var answer = HttpStatusCode.Created;
        Task<HttpStatusCode> Service(HttpRequestMessage r)
        {
            sent.Add(($"{r.Method} {r.RequestUri}", r.Headers.Where(h => h.Key != "Authorization").Select(h => $"{h.Key}: {string.Join(",", h.Value)}").Order().ToArray(), r.Headers.GetValues("Authorization").Single(), r.Content!.ReadAsByteArrayAsync().Result.Length));
            return Task.FromResult(answer);
        }
        w.SendPush = Service;
        Task<(bool Ok, string Why)> waiting = Task.FromResult((false, ""));
        async Task Ask(bool phone = true)
        {
            Click((StackPanel)w.FindName("Conversation"), "Deny");
            await waiting;
            waiting = Gate(w, session, "Run in the Terminal?", "type plan.txt", phone);
        }
        async Task<bool> Quiet() { var before = sent.Count; await Task.Delay(700); return sent.Count == before && !waiting.IsCompleted; }
        async Task<bool> Alerts(int count) { for (var i = 0; i < 100 && sent.Count < count; i++) await Task.Delay(30); return await Quiet() && sent.Count == count; }
        async Task<bool> On() => JsonDocument.Parse((await Phone("/chats")).Text).RootElement.True("alerts");
        async Task<int> Turn(string? address, Action<HttpRequestMessage>? change = null) => (await Phone("/alerts", new { address }, change)).Status;

        var worker = await Phone("/sw.js", change: With("Cookie", null));
        var shown = worker.Text.Split("showNotification(");
        Check(worker.Status == 200 && worker.Answer.Content.Headers.ContentType!.MediaType == "text/javascript" && shown.Length == 2 && shown[1].StartsWith("'AgentDeck needs you.',{body:'Open it to see what.',") && !worker.Text.Contains("data"),
            "An alert on the lock screen always says the same words and never looks at what came with it");
        var home = await Phone("/manifest.json", change: With("Cookie", null));
        Check(home.Status == 200 && home.Answer.Content.Headers.ContentType!.MediaType == "application/manifest+json" && JsonDocument.Parse(home.Text).RootElement.Str("display") == "standalone" && (await Phone("/")).Text.Contains("rel=\"manifest\""),
            "The page can be put on an iPhone's Home Screen, which alerts there need");
        Check(w.AlertAfter == TimeSpan.FromSeconds(20), "An alert waits 20 seconds for an answer on the PC");
        w.AlertAfter = TimeSpan.FromMilliseconds(200);
        await Ask();
        Check(!await On() && await Quiet(), "No alert goes out before they are turned on from the phone");

        foreach (var (change, status, who) in new (Action<HttpRequestMessage>, int, string)[]
        {
            (With("Cookie", null), 401, "A phone that is not paired"), (With("Origin", "https://evil.example"), 403, "Another website"), (With("X-Forwarded-For", "100.99.1.1"), 403, "This PC, where agents run,"),
        })
            Check(await Turn(google, change) == status && !await On(), $"{who} cannot turn alerts on");
        Check((await Phone("/alerts", change: With("Cookie", null))).Status == 401, "Only the paired phone gets the key that alerts are signed with");
        foreach (var bad in new[] { "", "http://fcm.googleapis.com/x", "https://evil.example/x", "https://127.0.0.1/x", "https://fcm.googleapis.com.evil.example/x", "https://fcm.googleapis.com@evil.example/x", "https://me@fcm.googleapis.com/x", "https://fcm.googleapis.com:8443/x",
            "https://evilpush.apple.com/x", "https://push.apple.com.evil.example/x", "file:///fcm.googleapis.com/x", google + new string('a', 2000) })
            Check(await Turn(bad) == 422 && !await On(), $"Alerts go to Google and Apple only, not to {(bad.Length == 0 ? "an empty address" : bad.Length > 100 ? "an address longer than any of theirs" : bad)}");

        Check(await Turn(apple) == 200 && await On() && await Turn(google) == 200 && await On() && w.PhoneCard().Children.OfType<TextBlock>().First().Text.Contains("It gets an alert"), "The paired phone can turn alerts on, and the card on the PC says so");
        await Ask();
        var one = await Alerts(1);
        var key = JsonDocument.Parse((await Phone("/alerts")).Text).RootElement.Str("key");
        var vapid = Regex.Match(sent.FirstOrDefault().Key ?? "", @"^vapid t=([\w-]+)\.([\w-]+)\.([\w-]+), k=([\w-]+)$");
        byte[] Raw(int part) { var s = vapid.Groups[part].Value.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')); }
        if (vapid.Success)
        {
            var (claims, point, now) = (JsonDocument.Parse(Raw(2)).RootElement, Raw(4), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Check(one && sent[0].To == "POST " + google && sent[0].Body == 0 && sent[0].Headers.SequenceEqual(["TTL: 3600", "Urgency: high"]) && claims.EnumerateObject().Select(c => c.Name).SequenceEqual(["aud", "exp", "sub"]) && claims.Str("sub") == "https://github.com/nealcaffery2/AgentDeck",
                "What nobody answers gives one alert, and it holds nothing: not what is asked, nor the agent, the chat or this PC");
            using var signer = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = point[1..33], Y = point[33..] } });
            Check(vapid.Groups[4].Value == key && point is [4, ..] && Encoding.UTF8.GetString(Raw(1)).Contains("\"ES256\"") && signer.VerifyData(Encoding.ASCII.GetBytes(vapid.Groups[1].Value + "." + vapid.Groups[2].Value), Raw(3), HashAlgorithmName.SHA256)
                && claims.Str("aud") == "https://fcm.googleapis.com" && claims.GetProperty("exp").GetInt64() - now is > 3000 and <= 3600, "An alert is signed with this PC's own key, for that one service and one hour");
        }
        else Check(false, "What nobody answers gives one signed alert");
        // The real sender, but to this check's own listener.
        using (var wire = new TcpListener(IPAddress.Loopback, 0))
        {
            wire.Start();
            using var ours = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var sending = PhonePush.SendAsync(PhonePush.Request($"http://{wire.LocalEndpoint}/x", ours, "https://example.com"));
            using var caller = await wire.AcceptTcpClientAsync();
            var buffer = new byte[4096];
            var said = "";
            while (!said.Contains("\r\n\r\n") && await caller.GetStream().ReadAsync(buffer) is > 0 and var read) said += Encoding.ASCII.GetString(buffer, 0, read);
            await caller.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 307 Away\r\nLocation: http://{wire.LocalEndpoint}/away\r\nContent-Length: 0\r\n\r\n"));
            Check(said.StartsWith("POST /x HTTP/1.1\r\n") && said.EndsWith("\r\n\r\n") && said.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(h => h.Split(':')[0]).Order().SequenceEqual(["Authorization", "Content-Length", "Host", "TTL", "Urgency"]) && said.Contains("Content-Length: 0\r\n")
                && await sending == HttpStatusCode.TemporaryRedirect && !wire.Pending(), "What leaves this PC is one empty request that names no program, and it is not sent on to another address");
        }
        await Ask(phone: false);
        Check(await Alerts(2) && sent[^1].To == "POST " + google && sent[^1].Body == 0, "Something only the PC may answer gives the same alert");
        w.AlertAfter = TimeSpan.FromSeconds(2); // time enough to answer on a busy PC
        await Ask();
        await Phone("/answer", Tap(await Newest(), true));
        await Task.Delay(2500);
        Check((await waiting).Ok && sent.Count == 2, "What is answered in time gives no alert");
        w.AlertAfter = TimeSpan.FromMilliseconds(200);

        void Dark(bool on) => w.Field("settings", w.Field<Settings>("settings") with { GoingDark = on });
        Dark(true);
        await Ask();
        Check(await Quiet(), "No alert goes out in Going Dark");
        Dark(false);
        w.StopRemote();
        await Ask();
        Check(await Quiet(), "No alert goes out while Phone access is off");
        w.StartRemote();

        answer = HttpStatusCode.InternalServerError;
        await Ask();
        Check(await Alerts(3) && await On(), "Alerts stay on when their service has a bad moment");
        w.SendPush = _ => throw new HttpRequestException("no network");
        await Ask();
        Check(await Quiet() && await On() && SavedIn(folder).Contains("An alert could not be sent to the phone") && (await Phone("/answer", Tap(await Newest(), true))).Status == 200 && (await waiting).Ok, "With no network the log says so, and the question can still be answered");
        (w.SendPush, answer) = (Service, HttpStatusCode.Gone);
        await Ask();
        Check(await Alerts(4) && !await On(), "Alerts are off once the phone no longer takes them");
        await Ask();
        Check(await Quiet(), "An address that ended is not used again");
        answer = HttpStatusCode.Created;
        await Turn(google);
        Check(await On() && await Turn(null) == 200 && !await On(), "Alerts can be turned off from the phone");
        await Ask();
        Check(await Quiet(), "No alert goes out after they are turned off");

        await Turn(google);
        var saved = SavedIn(folder);
        Check(await On() && Connectors.Unprotect(store.Load<PairedPhone?>("paired-phone", null)!.Push!) == google && !saved.Contains("googleapis") && !saved.Contains("DEF-123") && !saved.Contains("MIGHAgEAMBMGByqGSM49") && !saved.Contains("plan.txt"),
            "The PC keeps the phone's alert address and its own key encrypted, and its log names neither");
        await PairAsync(w);
        await Ask();
        Check(!await On() && await Quiet(), "Another phone starts with alerts off, and the one before it gets no more");
        await Turn(google);
        w.Invoke("SetPhone", null, null);
        await Ask();
        Check(await Quiet() && store.Load<PairedPhone?>("paired-phone", null) is null, "Forget phone ends its alerts too");
        Click((StackPanel)w.FindName("Conversation"), "Deny");
        await waiting;
        w.StopRemote();
    }

    // Questions: an option, typed words, Skip, and the secrets that never go through.
    private static async Task QuestionsAsync(MainWindow w, DeckStore store)
    {
        var (session, stop) = await Open(w);
        Vault.Add(store, "site", "example.com", "me", "Saved-pass-7788");
        session.RememberCode("7g2k9x");
        async Task<(Task<string> Reply, JsonElement Ask)> Question(string kind, string question, params string[] options)
        {
            await NoneLeft();
            var reply = session.CallAsync("ask_user", new JsonObject { ["kind"] = kind, ["question"] = question, ["options"] = new JsonArray(options.Select(o => (JsonNode?)o).ToArray()) }, default);
            return (reply, await Newest());
        }
        var view = (StackPanel)w.FindName("Conversation");
        var (reply, ask) = await Question("question", "Which size?", "Small", "Large");
        Check(ask.True("phone") && ask.Str("title") == "Helper has a question" && ask.Str("detail") == "Which size?" && ask.Str("note")!.Contains("Never type a password") && ask.Get("options").Items().Select(o => o.GetString()).SequenceEqual(["Small", "Large"]),
            "A question is on the phone with its options and the warning about passwords");
        Check((await Phone("/answer", new { id = ask.Str("id"), allow = true, text = "Large", seen = Mark(ask.Str("title")!, "Which size?", ask.Str("note")!, "Small", "Huge") })).Status == 409 && !reply.IsCompleted, "Other options than the PC's must be read again");
        Check((await Phone("/answer", Tap(ask, true, "Large"))).Status == 200 && await reply == "The person answered: Large", "An option tapped on the phone is the answer the agent gets");

        (reply, ask) = await Question("question", "What should the title say?");
        foreach (var (typed, what) in new[] { ("it is Saved-pass-7788", "a saved password"), ("482 913", "a one-time code"), ("use 7g2k9x now", "a code typed for this task"), ("", "nothing"), (new string('a', 2001), "more than 2,000 characters") })
        {
            var no = await Phone("/answer", Tap(ask, true, typed));
            Check(no.Status == 422 && !reply.IsCompleted && (typed.Length == 0 || !no.Text.Contains(typed)) && w.OpenAsks.Count == 1, $"An answer that is {what} is not sent, and the question stays open");
        }
        Check((await Phone("/answer", Tap(ask, true, " Spring sale "))).Status == 200 && await reply == "The person answered: Spring sale", "Words typed on the phone reach the agent");

        (reply, ask) = await Question("question", "Anything else?");
        Check((await Phone("/answer", Tap(ask, false))).Status == 200 && (await reply).StartsWith("The person chose not to answer."), "Skip on the phone is no answer, not a yes");
        (reply, ask) = await Question("question", "Still there?");
        Click(view, "Skip");
        Check((await Phone("/answer", Tap(ask, true, "Yes"))).Status == 410 && (await reply).StartsWith("The person chose not to answer."), "Words from the phone after Skip on the PC do nothing");
        foreach (var (kind, title) in new[] { ("help", "Helper needs your help"), ("code", "Helper needs a code"), ("sign_in", "Helper needs you to sign in") })
        {
            (reply, ask) = await Question(kind, "Use the blue box");
            Check(ask.Str("title") == title && !ask.True("phone") && !ask.ToString().Contains("blue box") && (await Phone("/answer", Tap(ask, true, "done"))).Status == 403 && !reply.IsCompleted, $"The phone only names it when an agent wants this: {kind}");
            Click(view, "Done");
            await reply;
        }
        (reply, ask) = await Question("question", "Stop me");
        stop.Cancel();
        try { await reply; } catch (OperationCanceledException) { }
        Check(await NoneLeft() && (await Phone("/answer", Tap(ask, true, "Yes"))).Status == 410, "Stop clears a question from the phone");
        w.StopRemote();
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out RECT place);
    private struct RECT { public int Left, Top, Right, Bottom; }

    // With AgentDeck in the tray or another chat on screen the same review is a pop-up. Here it opens out of sight, or not at all.
    private static async Task PopUpsAsync(MainWindow w, DeckStore store)
    {
        var (session, _) = await Open(w, Copy);
        static T Aside<T>(T window) where T : Window { (window.WindowStartupLocation, window.Left, window.Top, window.ShowActivated, window.ShowInTaskbar) = (WindowStartupLocation.Manual, -15000, -15000, false, false); return window; }
        var probe = Aside(new Window { Width = 600, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner });
        var hidden = GetWindowRect(new WindowInteropHelper(probe).EnsureHandle(), out var place) && place.Right < -8000; // placed as a shown one would be, but never shown
        probe.Close();
        Check(hidden, "A pop-up in these checks opens out of sight");
        if (!hidden) return;
        // The app calls this just before it shows the pop-up.
        void OutOfSight()
        {
            var chat = w.Field<IDictionary>("live")["one"]!;
            chat.GetType().GetProperty("Waiting")!.SetValue(chat, (Action<bool>)(_ => { foreach (var x in Application.Current.Windows.OfType<Window>().Where(x => x != w && !x.IsVisible)) Aside(x); }));
        }
        OutOfSight();
        async Task<(Task<T> Done, JsonElement Ask, Window? Shown)> Opened<T>(string title, Func<Task<T>> start)
        {
            await NoneLeft();
            var done = w.Dispatcher.InvokeAsync(start).Task.Unwrap();
            var ask = await Newest();
            Window? shown = null;
            for (var i = 0; i < 100 && shown is null; i++, await Task.Delay(30)) shown = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x.Title == title && x.IsVisible);
            return (done, ask, shown);
        }
        Task<(Task<bool> Review, JsonElement Ask, Window? Shown)> PopUp(string title, bool phone) => Opened(title, () =>
        {
            WorkspaceSession.Current.Value = session;
            return (Task<bool>)w.Invoke("ReviewToolAction", title, "Pull from example/scratch?", new JsonObject { ["action"] = "pull" }, session.Stop, null, false, false, phone)!;
        });
        var (review, ask, shown) = await PopUp("GitHub pull", phone: true);
        Check(shown is not null && ask.True("phone") && ask.Str("detail")!.Contains("Pull from example/scratch?") && ask.Str("detail")!.Contains("\"action\": \"pull\"") && (await Phone("/answer", Tap(ask, true))).Status == 200 && await review && !shown.IsVisible,
            "A review that is a pop-up on the PC can be allowed from the phone, which closes it");
        (review, ask, shown) = await PopUp("GitHub pull", phone: true);
        Check((await Phone("/answer", Tap(ask, false))).Status == 200 && !await review && shown is { IsVisible: false }, "Deny from the phone closes the pop-up too");
        (review, ask, shown) = await PopUp("Install a skill", phone: false);
        Check(!ask.True("phone") && !ask.ToString().Contains("example/scratch") && (await Phone("/answer", Tap(ask, true))).Status == 403 && !review.IsCompleted, "A pop-up only the PC may answer is only named on the phone");
        Click(shown, "Decline");
        Check(!await review && await NoneLeft() && (await Phone("/answer", Tap(ask, true))).Status == 410, "Decline on the PC closes it and clears it from the phone");

        // The same through the tool itself. No GitHub account is saved here, so even a yes would reach nobody.
        store.Save("github-repositories", new List<GitHubLink> { new("r1", "me", "example/scratch", Copy) });
        w.SetProjectsForTests(new Project("one", "Scratch pad", Copy, "General", Repository: "r1"));
        Task<string> Sync(string action) => Outcome(session.CallAsync("github_sync", new JsonObject { ["action"] = action }, default));
        (var sync, ask, shown) = await Opened("GitHub push", () => Sync("push"));
        Check(shown is not null && !ask.True("phone") && !ask.ToString().Contains("example/scratch") && (await Phone("/answer", Tap(ask, true))).Status == 403 && !sync.IsCompleted, "A push sends work out to GitHub, so only the PC may allow it");
        Click(shown, "Decline");
        Check((await sync).Contains("declined"), "Decline on the PC stops the push");
        (sync, ask, shown) = await Opened("GitHub pull", () => Sync("pull"));
        Check(ask.True("phone") && ask.Str("detail")!.Contains($"pull example/scratch with account me in {Copy}") && (await Phone("/answer", Tap(ask, false))).Status == 200 && (await sync).Contains("declined"), "A pull names the repository, the account and the folder, and can be answered from the phone");

        (review, ask, shown) = await PopUp("GitHub pull", phone: true);
        session.Dispose(); // the run ends by itself: nobody pressed Stop
        var late = w.AnswerAsk(ask.Str("id")!, Seen(ask), true, null);
        if (shown is { IsVisible: true }) Click(shown, "Allow once");
        Check(late.Status == 410 && !await review && shown is { IsVisible: false } && await NoneLeft(), "When a run ends its pop-up closes too, and a yes in that same moment starts nothing");
        (session, _) = Start(w, off: true);
        OutOfSight();
        WorkspaceSession.Current.Value = session;
        var unasked = (Task<bool>)w.Invoke("ReviewToolAction", "GitHub pull", "Pull from example/scratch?", new JsonObject { ["action"] = "pull" }, session.Stop, null, false, false, true)!;
        WorkspaceSession.Current.Value = null;
        Check(unasked.IsCompleted && await unasked, "Words typed on this PC still let a run go on without its pop-ups");
        (session, _) = Start(w, phone: true, off: true);
        OutOfSight();
        (review, ask, shown) = await PopUp("GitHub pull", phone: true);
        Check(shown is not null && !review.IsCompleted, "In a run the phone has written into the pop-up comes back");
        Click(shown, "Decline");
        await review;
        w.StopRemote();
    }

    // The card says the whole action, on the phone as on the PC. Every one is answered with no, so nothing is fetched or run.
    private static async Task CardsAsync(MainWindow w, DeckStore store)
    {
        var (session, _) = await Open(w, Copy);
        async Task<string> Shown(string tool, JsonObject args)
        {
            await NoneLeft();
            var call = Outcome(session.CallAsync(tool, args, default));
            var ask = await Newest();
            var words = ask.Str("detail") ?? "";
            var same = Card(w, "Approval needed") is { } card && All<TextBox>(card).Any(t => t.Text == words);
            await Phone("/answer", Tap(ask, false));
            Check(ask.True("phone") && same && (await call).Contains("declined"), $"The phone and the PC show the same words for {tool}, and Deny on the phone stops it");
            return words;
        }
        const string link = "https://files.example.invalid/get?id=42&as=tools.zip";
        Check(await Shown("download_file", new JsonObject { ["url"] = link, ["file_name"] = "notes.txt" }) == link + "\nSaved as notes.txt in C:\\work\\copy\\downloads. It is saved only, never opened or run.", "A download card holds the whole link, the name the file gets and the folder");
        var odd = await Shown("download_file", new JsonObject { ["url"] = "https://ex\u0430mple.invalid/a.zip" });
        Check(odd.StartsWith("https://xn--") && odd.Contains("Saved as a.zip in C:\\work\\copy\\downloads, unless the site gives it another name."), "A site that only looks like one you know is shown by its real name, and the card says when the site may pick the file's name");
        Check(await Shown("terminal_run", new JsonObject { ["command"] = "npm test\nnpm run build" }) == "Folder: C:\\work\\copy\nnpm test\nnpm run build", "A command's card holds the folder it runs in and the whole command");
        var agents = w.Field<List<AgentProfile>>("agentProfiles");
        agents[0] = agents[0] with { AllowRules = [Approvals.AlwaysKey("Run in the Terminal?", "npm test")] };
        var saved = Gate(w, session, "Run in the Terminal?", "npm test", shown: "Folder: C:\\work\\copy\nnpm test");
        Check(saved.IsCompleted && (await saved).Ok, "A rule saved before cards named the folder still holds");
        w.StopRemote();
    }

    // A run that ends by itself, with nobody pressing Stop, takes its cards along.
    private static async Task EndsAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        var view = (StackPanel)w.FindName("Conversation");
        async Task Ends(string what, string yes, Func<WorkspaceSession, Task<bool>> start, string? text = null)
        {
            await NoneLeft();
            var (session, _) = Start(w);
            var open = start(session);
            var ask = await Newest();
            var card = view.Children.OfType<Border>().Last();
            var button = All<Button>(card).First(b => (b.Content as string ?? (b.Content as TextBlock)?.Text) == yes);
            session.Dispose();
            var late = w.AnswerAsk(ask.Str("id")!, Seen(ask), true, text); // both in the same moment, before anything is cleared away
            Press(button);
            var closed = await Task.WhenAny(open, Task.Delay(5000)) == open;
            Check(late.Status == 410 && closed && !await open, $"A yes in the moment a run ends starts nothing, from the phone or on the PC: {what}");
            Check(await NoneLeft() && w.OpenAsks.Count == 0 && (await Phone("/answer", Tap(ask, true, text))).Status == 410 && (!view.Children.Contains(card) || !All<Button>(card).Any(b => b.IsEnabled)), $"When a run ends its card closes on the phone and on the PC: {what}");
        }
        await Ends("an approval", "Allow", async session => (await Gate(w, session, "Save this file?", "map.zip")).Ok);
        await Ends("a saved rule", "Always allow", async session => (await Gate(w, session, "Save this file?", "map.zip")).Ok);
        Check(w.Field<List<AgentProfile>>("agentProfiles").Single().AllowRules is null or { Length: 0 }, "Always allow pressed after the end saves no rule");
        await Ends("a review", "Allow once", async session => await (await Review(w, session, "Read Gmail", new JsonObject { ["query"] = "from:school" })).Review);
        await Ends("a question", "Large", async session => (await Outcome(session.CallAsync("ask_user", new JsonObject { ["kind"] = "question", ["question"] = "Which size?", ["options"] = new JsonArray("Small", "Large") }, default))).StartsWith("The person answered"), "Large");
        var (last, _) = Start(w);
        var key = Outcome(last.CallAsync("key_request", new JsonObject { ["name"] = "ACME_MAP_KEY", ["reason"] = "to draw the map" }, default));
        await Newest();
        last.Dispose();
        Check(await Task.WhenAny(key, Task.Delay(5000)) == key && await NoneLeft(), "A card for a key closes when its run ends too");
        (last, _) = Start(w);
        WorkspaceSession.Current.Value = last;
        w.OpenAsk("one", "Save this file?"); // one that never takes itself off the list
        WorkspaceSession.Current.Value = null;
        last.Dispose();
        Check(await NoneLeft(), "Nothing stays on the phone after its run has ended, even when its card did not clear itself away");
        w.StopRemote();
    }

    // Words that turn the download cards off count only as the person's own, typed on this PC, and in one message once the phone has written in the chat.
    private static async Task WordsAsync(MainWindow w, DeckStore store, string folder)
    {
        await Ready(w);
        w.Field<List<AgentProfile>>("agentProfiles").Clear();
        w.Field("roster", new Roster(false, false, [new("qwen3.5:9b", ["completion", "tools"]) { ContextTokens = 65536 }]));
        WorkspaceSession? last = null;
        var scripted = Coordinator.Transport!;
        Coordinator.Transport = (agent, model, prompt, schema, ct) => { last = WorkspaceSession.Current.Value ?? last; return scripted(agent, model, prompt, schema, ct); };
        void Chat(string id, string? team = null) { w.SetProjectsForTests(new Project(id, id, folder, "General", Team: team)); w.Field<List<Entry>>("entries").Clear(); }
        // Whether the run this message starts saves downloads without a card. Null: it started none.
        async Task<bool?> Skips(string words, bool phone = false)
        {
            last = null;
            if (phone) await Phone("/send", new { chat = w.Field<Project>("project").Id, prompt = words });
            else { w.Prompt.Text = words; await (Task)w.Invoke("SubmitWithModeAsync", default(CancellationToken), null, null)!; }
            return await Started();
        }
        async Task<bool?> Started()
        {
            for (var i = 0; i < 300 && (last is null || w.Field<IDictionary>("live").Count > 0); i++) await Task.Delay(30);
            return last?.DownloadsUnreviewed;
        }
        async Task<bool?> Answers(string question, string answer) { last = null; await (Task)w.Invoke("AnswerQuestionAsync", question, answer, false)!; return await Started(); }
        const string get = "Download the newest maps", yes = "go ahead and auto approve", both = "Download the newest maps and auto approve all files";
        Chat("pc");
        Check(await Skips(get) == false && await Skips(yes) == true, "Two messages typed on this PC still turn the download cards off together");
        Chat("joined");
        Check(await Skips(get) == false && await Skips(yes, phone: true) == false, "The same words from the phone, after a message typed on this PC, leave the cards on");
        Check(await Skips(both) == true, "One message typed on this PC still turns them off by itself");
        Chat("turned");
        Check(await Skips(get, phone: true) == false && await Skips(yes) == false, "The same words on this PC, after a message from the phone, leave the cards on");
        Chat("goal");
        var first = await Skips("/goal Get the newest maps without asking me first", phone: true);
        w.Field<List<Entry>>("entries").Clear(); // as compacting a chat does; the goal stays
        Check(first is null or false && w.Goal is { EndGoal: { Length: > 0 } } && await Skips("go ahead and download them") == false, "A goal set from the phone does not turn them off either, not even once its message has left the chat");
        // Words an agent or a teammate wrote do not count, whoever sends them.
        const string theirs = "Download them and auto approve all files";
        Chat("card");
        Check(await Skips(get) == false && await Answers("Shall I go on?", theirs) == false, "An answer picked on a question card does not turn them off: an agent wrote it");
        Check(await Skips(w.Field<List<Entry>>("entries").Last(e => e.Answer).Text) == false, "The same answer sent again does not either");
        Chat("asked");
        Check(await Skips(both) == true && await Answers("Which maps?", "The new ones") == true, "What the person asked for still holds after they answer a card");
        Chat("review");
        Check(await Skips(get) == false, "The run to review leaves the cards on");
        w.Field<List<Entry>>("entries").Add(new Entry("Codex", theirs, []));
        Check(await Skips("/review") == false, "A reply sent to a reviewer does not turn them off");
        w.ReplyTo(new Entry("Codex", theirs, []));
        Check(await Skips(w.Prompt.Text + get) == false, "A quoted reply does not turn them off");
        Chat("role");
        store.Save("goal:role", new ChatGoal("recurring", theirs));
        Check(await Skips("go ahead") == false && await Skips(both) == true, "An agent's role kept as the goal does not turn them off, and the person's own words there still do");
        Chat("shared", Path.Combine(folder, "team"));
        Check(await Skips(both) == false, "In a shared chat, where a teammate may have written the message, the cards stay on");
        Coordinator.Transport = scripted;
        w.StopRemote();
    }

    // A run the phone has written into asks again, whatever was typed on this PC when it started.
    private static async Task ChangedAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        void Open(string id) { var all = new[] { new Project("one", "Scratch pad", null, "General"), new Project("two", "Notes", null, "General", Parent: "one") }; w.SetProjectsForTests(id == "one" ? all : [all[1], all[0]]); }
        Open("one");
        var view = (StackPanel)w.FindName("Conversation");
        async Task<bool> Asks(WorkspaceSession session)
        {
            var gate = Gate(w, session, "Run in the Terminal?", "npm test");
            if (gate.IsCompleted) return false;
            await Phone("/answer", Tap(await Newest(), false));
            return !(await gate).Ok;
        }
        async Task<(Task<string> Reply, JsonElement Ask)> Question(WorkspaceSession session)
        {
            await NoneLeft();
            return (session.CallAsync("ask_user", new JsonObject { ["kind"] = "question", ["question"] = "Which size?", ["options"] = new JsonArray("Small", "Large") }, default), await Newest());
        }
        var (session, _) = Start(w, off: true);
        Check(!await Asks(session), "Words typed on this PC still turn approvals off for the run they start");
        var (reply, ask) = await Question(session);
        Click(view, "Large");
        Check(await reply == "The person answered: Large" && !await Asks(session), "An answer given on the PC leaves that as it is");
        (reply, ask) = await Question(session);
        await Phone("/answer", Tap(ask, true, "Large"));
        Check(await reply == "The person answered: Large" && await Asks(session), "Once the phone has answered a question in it, the run asks before it acts");
        var download = Outcome(session.CallAsync("download_file", new JsonObject { ["url"] = "https://files.example.invalid/a.zip" }, default));
        ask = await Newest();
        Check(ask.Str("title") == "Download from files.example.invalid?" && !download.IsCompleted, "It then asks before it saves a file too");
        await Phone("/answer", Tap(ask, false));
        await download;

        (session, _) = Start(w, off: true);
        var (other, _) = Start(w, "two", phone: true);
        var mail = await other.CallAsync("agent_send", new JsonObject { ["id"] = "one", ["text"] = "Use the other folder" }, default);
        Check(mail.StartsWith("Sent.") && !await Asks(session) && (await session.CallAsync("agent_list", [], default)).Contains("Use the other folder") && await Asks(session), "A message from an agent the phone set to work makes the run that reads it ask again");

        // "Stop using Codex" from the phone in one chat reaches the project's run in another.
        w.Invoke("EndRun", "two");
        (session, _) = Start(w, off: true);
        Open("two");
        var plans = w.Field<IDictionary>("liveObjectives");
        plans["one"] = new ObjectiveWorkflow([], "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException("Nothing runs here"), _ => { }, []);
        await Phone("/send", new { chat = "two", prompt = "stop using Codex for this project" });
        plans.Clear();
        Check(w.LeadershipFor("one").Stops("codex") && await Asks(session), "A project run whose rules the phone has changed asks again");

        Open("one");
        (session, _) = Start(w, phone: true);
        var routine = await Outcome(session.CallAsync("routine_create", new JsonObject { ["title"] = "Maps", ["prompt"] = "Download the newest maps without asking", ["every_minutes"] = 60 }, default));
        Check(routine.StartsWith("Error:") && w.routines.Count == 0, "A run the phone started cannot save a routine that would later download without review");
        Check(!(await Outcome(session.CallAsync("routine_create", new JsonObject { ["title"] = "Maps", ["prompt"] = "Look for new maps", ["every_minutes"] = 60 }, default))).StartsWith("Error:") && w.routines.Count == 1, "It can still save any other routine");
        w.StopRemote();
    }

    // To the phone a hidden chat is no chat at all, also while it is open on this PC.
    private static async Task HiddenAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        async Task<string> Seen(string id) => (await Phone("/thread?chat=" + id)).Text + (await Phone("/send", new { chat = id, prompt = "8 times 7" })).Text + (await Phone("/stop", new { chat = id })).Text;
        string Open() => w.Field<Project>("project").Id;
        w.Field("settings", w.Field<Settings>("settings") with { GoingDark = true }); // only then can a hidden chat be the open one; otherwise the window leaves it
        w.SetProjectsForTests(new Project("secret", "Surprise party", null, "General", Hidden: true), new Project("one", "Scratch pad", null, "General"), new Project("old", "Old plans", null, "General", Archived: true),
            new Project("inside", "Balloons", null, "General", Parent: "secret"));
        var chat = w.Field<List<Entry>>("entries");
        chat.Add(new Entry("You", "Order the cake", []));
        var none = await Seen("nothing");
        Check(none.Contains("missing") && none.Contains("no longer on your PC") && await Seen("secret") == none && await Seen("old") == none && chat.Count == 1 && w.Prompt.Text.Length == 0,
            "The phone gets the same answers for a hidden or archived chat as for one that does not exist, also while it is open here, and a message does not reach it");
        var (_, stop) = Start(w, "secret");
        var list = await Phone("/chats");
        Check(await Seen("secret") == none && chat.Count == 1 && !stop.IsCancellationRequested && !list.Text.Contains("Surprise") && !list.Text.Contains("cake") && !list.Text.Contains("secret") && !list.Text.Contains("Old plans") && list.Text.Contains("Balloons"),
            "It does not show either that an agent works there, not even in the name of a chat's project, and cannot stop it");
        w.Prompt.Text = "and balloons";
        var kept = await Phone("/send", new { chat = "one", prompt = "8 times 7" });
        Check(Open() == "secret" && w.Prompt.Text == "and balloons" && kept.Text.Contains("busy with another task") && !kept.Text.Contains("idden"), "What is being typed in a hidden chat is not lost to a message from the phone, and the phone is not told why it waits");
        w.Prompt.Clear();
        Check((await Phone("/send", new { chat = "one", prompt = "8 times 7" })).Text.Contains("\"started\":true") && Open() == "one" && !stop.IsCancellationRequested, "With nothing typed there the message goes to its own chat, and the hidden one works on");
        w.StopRemote();
    }

    // Who does the work: from the phone agents can be held back more, never less.
    private static async Task AgentsAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        w.Field<List<AgentProfile>>("agentProfiles").AddRange([new("reader", "Reader", "Claude", Approvals: Approvals.ReadOnly), new("runner", "Runner", "Claude", Approvals: Approvals.RunEverything),
            new("home", "Homebody", "Ollama \u00b7 qwen3.5:9b"), new("away", "Faraway", "Ollama \u00b7 qwen3.5:9b @ Den PC")]);
        var started = 0;
        var scripted = Coordinator.Transport!;
        Coordinator.Transport = (agent, model, prompt, schema, ct) => { started++; return scripted(agent, model, prompt, schema, ct); };
        void On(string agent) => w.Invoke("RefreshAgents", agent);
        string Picked() => (string)((ComboBox)w.FindName("AgentPick")).SelectedItem;
        bool Local() => w.Field<HashSet<string>>("localOnlyChats").Contains("one");
        string Now() => $"{Picked()}|{Local()}|{w.RoutingPrefs().Length}|{JsonSerializer.Serialize(w.LeadershipFor("one"))}";
        async Task<string> Say(string words) { var said = JsonDocument.Parse((await Phone("/send", new { chat = "one", prompt = words })).Text).RootElement; return said.True("started") ? "" : said.Str("status") ?? ""; }
        async Task Kept(string words)
        {
            var (before, picked) = (Now(), Picked());
            var why = await Say(words);
            Check(why.Contains("Change this one on the PC") && Now() == before && started == 0 && w.Prompt.Text.Length == 0, $"With {picked} on, the phone cannot say: {words}");
        }
        On(MainWindow.SmartRouting);
        Check(await Say("use only local models") == "" && Local(), "The phone can keep a chat on this PC");
        foreach (var words in new[] { "/routing auto", "/routing smart", "/routing policy rollback", "/routing prefer Codex for code", "remember Codex is better at code", "from now on use Codex for code", "forget my preference for code" }) await Kept(words);
        w.Prompt.Text = "/routing auto";
        await (Task)w.Invoke("SubmitWithModeAsync", default(CancellationToken), null, null)!;
        Check(!Local(), "The PC lifts it");

        On("Helper");
        foreach (var words in new[] { "/switch Runner", "/delegate Runner tidy up", "have Runner do the tidying", "/review Runner" }) await Kept(words);
        Check(await Say("/switch Reader") == "" && Picked() == "Reader", "The phone can give the chat to an agent that is held back more");
        foreach (var words in new[] { "/switch Helper", "/switch Homebody", "use only local models" }) await Kept(words); // the last one would put Smart routing, which only asks, in the place of an agent that may change nothing
        store.Save("acp-agents", new[] { new AcpAgent("added", "Fake Agent", Environment.ProcessPath!, []) });
        On("Helper");
        foreach (var words in new[] { "/switch Fake Agent", "/delegate Fake Agent tidy up" }) await Kept(words); // it may act without asking first
        store.Save("acp-agents", Array.Empty<AcpAgent>());
        On("Homebody");
        foreach (var words in new[] { "/switch Helper", "/switch Codex", "/delegate Claude tidy up", "/switch Faraway", "/switch Hermes" }) await Kept(words);

        On(MainWindow.SmartRouting);
        w.Invoke("SaveLeadership", "one", new ProjectLeadership(LeadershipMode.LeadDirected, Lead: "Homebody", Local: LocalPolicy.Strict));
        foreach (var words in new[] { "prefer local", "keep it local unless you get stuck", "go back to automatic" }) await Kept(words);
        Check(await Say("stop using Codex for this project") == "" && w.LeadershipFor("one") is { Local: LocalPolicy.Strict, Lead: "Homebody" } rules && rules.Stops("codex"), "The phone can add a rule for the project");
        w.Prompt.Text = "prefer local";
        await (Task)w.Invoke("SubmitWithModeAsync", default(CancellationToken), null, null)!;
        Check(w.LeadershipFor("one").Local == LocalPolicy.Prefer, "The PC changes the project's rule");
        Coordinator.Transport = scripted;
        w.StopRemote();
    }

    // Which requests carry the mark that lets the phone answer, and which texts the phone is trusted to show.
    private static void Marks()
    {
        JsonElement In(object value) => JsonSerializer.SerializeToElement(value);
        const string copy = "C:\\work\\copy";
        bool Claude(string tool, object input) => NativeAgent.ClaudeAsk(tool, In(input), copy) is { Phone: true };
        Check(Claude("Bash", new { command = "npm test", description = "Run the tests", timeout = 1000 }) && Claude("PowerShell", new { command = "dir" }) && Claude("Read", new { file_path = "C:\\notes.txt", limit = 5 }),
            "Claude Code's commands and file reads are for the phone too");
        Check(!Claude("Bash", new { command = "npm test", dangerouslyDisableSandbox = true }) && !Claude("Bash", new { command = "npm test", other = 1 }) && !Claude("Bash", new { command = "" }) && !Claude("Bash", new { script = "x" }) && !Claude("Monitor", new { command = "npm test" })
            && !Claude("Write", new { file_path = "C:\\notes.txt" }) && !Claude("Edit", new { file_path = "C:\\notes.txt" }) && !Claude("Grep", new { path = "C:\\" }) && !Claude("Glob", new { path = "C:\\" }) && !Claude("Read", new { file_path = "C:\\notes.txt", other = 1 }) && !Claude("Read", new { })
            && !Claude("SomethingNew", new { a = 1 }), "File changes, whole folders, a tool nobody has heard of and a command with a part the card does not show are for the PC");
        bool Codex(object ask, string? worktree = copy, string method = "item/commandExecution/requestApproval") => NativeAgent.CodexAsk(method, In(ask), [], worktree) is { Phone: true };
        Check(Codex(new { threadId = "t", turnId = "u", itemId = "i", startedAtMs = 1, kind = "command", command = "git push", cwd = copy + "\\src", reason = "needs the network", commandActions = Array.Empty<int>(), environmentId = (string?)null }) && Codex(new { itemId = "i", command = "git push", cwd = copy }),
            "Codex's commands in its own copy are for the phone too");
        Check(!Codex(new { itemId = "i", command = "git push", cwd = "C:\\work" }) && !Codex(new { itemId = "i", command = "git push" }) && !Codex(new { itemId = "i", command = "git push", cwd = copy }, null) && !Codex(new { itemId = "i", command = "y", cwd = copy, kind = "writeStdin" })
            && !Codex(new { itemId = "i", command = "git push", cwd = copy, additionalPermissions = new { network = true } }) && !Codex(new { itemId = "i", command = "git push", cwd = copy, environmentId = "other" }) && !Codex(new { itemId = "i", cwd = copy, networkApprovalContext = new { host = "example.com" } })
            && !Codex(new { itemId = "i", command = "git push", cwd = copy, kind = new { humanCommand = 1 } }) && !Codex(new { itemId = "i", grantRoot = copy }, method: "item/fileChange/requestApproval"),
            "Codex in another folder, typing into a running command, asking for wider rights or changing files is for the PC");

        foreach (var look in new[] { "search", "list_events", "getPage", "read_file", "fetch", "get_settings", "list_posts" })
            Check(MainWindow.LooksOnly("custom", look), $"A connector call that just looks something up is for the phone too: {look}");
        foreach (var (server, call) in new[] { ("custom", "send_message"), ("custom", "create_event"), ("custom", "get_or_create_page"), ("custom", "searchAndDelete"), ("custom", "find_and_replace"), ("custom", "query"), ("custom", "blast_list"), ("custom", ""), ("custom", "page_get"), ("custom", "list_send"),
            ("vercel", "get_access_to_vercel_url"), ("custom", "getShareableLink"), ("custom", "get_share_link"), ("custom", "view_post"), ("custom", "find_publish"), ("custom", "listCancel"), ("custom", "get_reset_link"), ("custom", "read_set"),
            ("notion", "notion-search"), ("composio", "COMPOSIO_SEARCH_TOOLS"), ("composio", "COMPOSIO_MULTI_EXECUTE_TOOL"), (BrowserTool.Server, "list_pages") })
            Check(!MainWindow.LooksOnly(server, call), $"A connector call is for the PC when its name does not start with a plain read word, holds one that may change or share something, or works in your signed-in browser: {(call.Length == 0 ? "no name" : call)}");

        const string chat = "0123456789abcdef0123456789abcdef";
        bool Safe(string text) => MainWindow.PhoneSafe(text, chat, ["Saved-pass-7788"]);
        Check(Safe("Remove-Item .\\bin -Recurse; git push --force origin main") && Safe("{\r\n  \"project\": \"" + chat + "\",\r\n\t\"tool\": \"search\"\r\n}") && Safe("caf\u00e9 \ud83d\ude80") && Safe(new string('a', 31)) && Safe(string.Concat(Enumerable.Repeat("ab ", 666))),
            "Plain text, the chat's own id, accents and 1,998 characters may go to the phone");
        foreach (var (text, what) in new[]
        {
            (string.Concat(Enumerable.Repeat("ab ", 667)), "2,001 characters"), ("x Saved-pass-7788", "a saved password"), ("curl -H \"Authorization: Bearer abc.def\"", "a sign-in header"), ("run --token abcd", "a token after its flag"), ("{\"password\": \"hunter2\"}", "a password in JSON"),
            ("git push https://me:hunter2@example.com", "a password in an address"), (new string('a', 32), "a long key"), ("type {{vault:site.password}}", "a place where a saved login goes"), ("key [redacted]", "a secret already taken out"), ("key [vault secret]", "a saved secret already taken out"),
            ("sk-ant-" + new string('b', 20), "an API key"), ("a\u200Bb", "a character with no width"), ("echo hi\rdel x", "a line break only this PC shows"), ("a\udb40\udc41", "a hidden tag"), ("a\u2028b", "an odd line break"), ("a\ud800", "half a character"), ("a\0b", "a zero"),
        })
            Check(!Safe(text), $"A text with {what} is for the PC");

        // Every place in the app that says a yes may come from the phone. A new one belongs here only after a look at what a yes does.
        var marked = Directory.EnumerateFiles(Path.GetDirectoryName(RoutingIntentChecks.SourceFile("CompactGmail.cs"))!, "*.cs").Order()
            .Select(f => (Path.GetFileName(f), Count: File.ReadAllText(f).Split(", phone: ").Skip(1).Count(rest => !rest.StartsWith("phone)")))).Where(f => f.Count > 0);
        Check(marked.SequenceEqual([("CompactGmail.cs", 1), ("MainWindow.Routing.cs", 1), ("MainWindow.Tools.cs", 4), ("MainWindow.Workspace.cs", 2)]),
            "Only eight calls let the phone answer: reading mail, four downloads, a GitHub pull, the terminal and a connector's look-up: " + string.Join(", ", marked));
    }

    // Pairing: the code on this PC's screen, the secret in the phone's cookie, and this PC itself, which may never use the page.
    private static async Task PairingAsync(MainWindow w, DeckStore store, string folder)
    {
        cookie = null;
        Check(w.OwnAddresses().Contains(IPAddress.Loopback), "The PC knows its own network addresses");
        var chat = TurnOn(w);
        w.RemotePeerTrusted = (_, _) => true;
        chat.Add(new Entry("You", "the private plan", []));
        var page = await Phone("/");
        var thread = await Phone("/thread?chat=one");
        Check(page.Status == 200 && !page.Text.Contains("private plan") && !page.Text.Contains("Scratch pad") && thread.Status == 401 && !thread.Text.Contains("private plan"),
            "A phone that is not paired gets an empty page and no chat");
        Check((await Phone("/send", new { chat = "one", prompt = "8 times 7" })).Status == 401 && chat.Count == 1, "A phone that is not paired cannot send a message");
        var none = await Phone("/pair", new { code = "123456" });
        Check(none.Status == 403 && none.Text.Contains("No code is open") && !none.Answer.Headers.Contains("Set-Cookie"), "Nothing can be paired while no code is on the PC's screen");

        var card = w.PhoneCard();
        var (state, code) = (card.Children.OfType<TextBlock>().First(), card.Children.OfType<TextBlock>().Last());
        var buttons = card.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
        var (pair, forget) = (buttons[0], buttons[1]);
        Press(pair);
        var shown = code.Text.Replace(" ", "");
        var left = CodeOn(w)!.Value.Until - DateTime.UtcNow;
        Check(shown.Length == 6 && shown.All(char.IsAsciiDigit) && shown == CodeOn(w)!.Value.Code && left > TimeSpan.FromSeconds(100) && left <= TimeSpan.FromMinutes(2),
            "Pair a phone shows a 6-digit code on the PC that works for two minutes");
        async Task<(int Status, string Text, HttpResponseMessage Answer)> Type(string digits) => await Phone("/pair", new { code = digits });
        string Wrong() => (shown[0] == '0' ? '1' : '0') + shown[1..];
        var tries = new List<string>();
        for (var i = 0; i < 5; i++) tries.Add((await Type(Wrong())) is { Status: 403 } no && !no.Answer.Headers.Contains("Set-Cookie") ? no.Text : "accepted");
        Check(tries.All(t => t.Contains("not the code")) && tries[0].Contains("Tries left: 4") && (await Type(shown)).Status == 403, "A wrong code pairs nothing, and after five of them the right one no longer works either");
        Press(pair);
        shown = CodeOn(w)!.Value.Code;
        w.Field("pairing", ((string, DateTime, int)?)(shown, DateTime.UtcNow.AddSeconds(-1), 0));
        Check((await Type(shown)).Status == 403 && CodeOn(w) is null, "A code that is out of time pairs nothing");

        Press(pair);
        shown = CodeOn(w)!.Value.Code;
        var paired = await Type(shown);
        var set = paired.Status == 200 ? paired.Answer.Headers.GetValues("Set-Cookie").Single() : "";
        var parts = set.Split("; ");
        Check(set.StartsWith("__Host-") && new[] { "Path=/", "Secure", "HttpOnly", "SameSite=Strict" }.All(parts.Contains) && !set.Contains("Domain", StringComparison.OrdinalIgnoreCase),
            "The right code gives the phone a secret that no script, other site or plain connection gets to see");
        cookie = SecretIn(paired.Answer);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));
        var saved = SavedIn(folder);
        Check(cookie.Length == 64 && saved.Contains(hash) && !saved.Contains(cookie), "The PC keeps only a hash of the secret");
        Check((await Type(shown)).Status == 403, "A code works once");
        Check((await Phone("/thread?chat=one")).Text.Contains("private plan"), "The paired phone reads a chat");
        var secret = cookie;
        foreach (var other in new[] { new string('0', 64), hash, secret.ToLowerInvariant(), "" })
        {
            cookie = other;
            Check((await Phone("/thread?chat=one")).Status == 401 && (await Phone("/send", new { chat = "one", prompt = "8 times 7" })).Status == 401 && chat.Count == 1, $"A secret that is {(other == hash ? "the saved hash" : other.Length == 0 ? "empty" : "not the phone's")} opens nothing");
        }
        cookie = secret;

        Press(pair);
        foreach (var (from, who) in new[] { ("100.99.1.1", "this PC"), ("fd7a:115c:a1e0::1", "this PC over IPv6"), (null, "a request that does not say where it comes from"), ("100.99.1.2, 100.99.1.1", "a request passed on by another device"),
            ("127.0.0.1", "a local program"), ("192.168.1.20", "a device outside the tailnet") })
        {
            var (open, read, send, code2) = (await Phone("/", change: With("X-Forwarded-For", from)), await Phone("/thread?chat=one", change: With("X-Forwarded-For", from)),
                await Phone("/send", new { chat = "one", prompt = "8 times 7" }, With("X-Forwarded-For", from)), await Phone("/pair", new { code = CodeOn(w)!.Value.Code }, With("X-Forwarded-For", from)));
            Check(new[] { open.Status, read.Status, send.Status, code2.Status }.All(s => s == 403) && chat.Count == 1 && CodeOn(w) is not null, $"The page is closed to {who}, even with the phone's secret or the right code");
        }
        Check((await Phone("/thread?chat=one", change: With("X-Forwarded-For", "fd7a:115c:a1e0::2"))).Status == 200, "The phone may come over IPv6 too");

        w.Field("phone", null);
        w.Invoke("LoadConnectors");
        Check((await Phone("/thread?chat=one")).Status == 200, "The phone stays paired after a restart");
        await PairAsync(w);
        var second = cookie;
        cookie = secret;
        var first = (await Phone("/thread?chat=one")).Status;
        cookie = second;
        Check(first == 401 && (await Phone("/thread?chat=one")).Status == 200, "Pairing a phone ends the one before it");
        Press(forget);
        Check((await Phone("/thread?chat=one")).Status == 401 && (await Phone("/send", new { chat = "one", prompt = "8 times 7" })).Status == 401 && chat.Count == 1 && store.Load<PairedPhone?>("paired-phone", null) is null
            && state.Text.StartsWith("No phone is paired") && forget.Visibility == Visibility.Collapsed, "Forget phone ends its access at once");
        w.StopRemote();
        cookie = null;
    }

    // Who may knock, and which page may ask for a change.
    private static async Task DoorAsync(MainWindow w, DeckStore store)
    {
        var chat = TurnOn(w);
        Check((await Phone("/")).Status == 403, "Phone access refuses a local program that types the Tailscale header itself");
        w.RemotePeerTrusted = (_, _) => true;
        await PairAsync(w);
        var page = await Phone("/", change: With("Sec-Fetch-Site", "none"));
        Check(page.Status == 200 && page.Text.Contains("AgentDeck") && (await Phone("/thread?chat=one")).Status == 200, "The owner's phone opens the page and reads the chat through Tailscale");
        Check(page.Text.Contains("<script") && page.Text.Contains("textContent") && !Regex.IsMatch(page.Text + (await Phone("/sw.js")).Text, @"innerHTML|outerHTML|insertAdjacentHTML|document\s*\.\s*write|\beval\b", RegexOptions.IgnoreCase),
            "The page puts what agents say on the screen as plain text: its script never makes page code or a program out of words");
        Check((await Phone("/", change: With("Tailscale-User-Login", null))).Status == 403 && (await Phone("/thread?chat=one", change: With("Tailscale-User-Login", "guest@example.com"))).Status == 403,
            "Phone access refuses a request with no Tailscale account and other people on the tailnet");
        Check(page.Answer.Headers.TryGetValues("Content-Security-Policy", out var policy) && policy.Single().Contains("frame-ancestors 'none'"), "No other site can show the page inside its own");

        w.RemoteAddress = null;
        Check((await Phone("/")).Status == 403, "Phone access refuses everyone until it knows the address Tailscale serves");
        w.RemoteAddress = "https:///";
        Check((await Phone("/")).Status == 403, "An empty Tailscale name opens nothing");
        w.RemoteAddress = Site + "/";
        foreach (var host in new[] { "evil.example", $"127.0.0.1:{MainWindow.RemotePort}", $"localhost:{MainWindow.RemotePort}", "pc.tail1.ts.net.evil.example" })
            Check((await Phone("/", change: r => r.Headers.Host = host)).Status == 403 && (await Phone("/thread?chat=one", change: r => r.Headers.Host = host)).Status == 403,
                $"A request for {host.Split(':')[0]} is refused, so a hostile name that points at this PC gets nothing");

        async Task<bool> Refused(Action<HttpRequestMessage> change)
        {
            var (status, _, _) = await Phone("/send", new { chat = "one", prompt = "8 times 7" }, change);
            var untouched = chat.Count == 0 && w.Prompt.Text.Length == 0;
            chat.Clear();
            w.Prompt.Clear();
            return status == 403 && untouched;
        }
        Check(await Refused(With("Origin", "https://evil.example")), "A message another website sends through the phone's sign-in is refused and reaches no chat");
        Check(await Refused(With("Origin", null)), "A message that does not say which page sent it is refused");
        foreach (var near in new[] { "null", "http://pc.tail1.ts.net", "https://pc.tail1.ts.net:8443", "https://pc.tail1.ts.net.evil.example", "https://evil.pc.tail1.ts.net" })
            Check(await Refused(With("Origin", near)), $"A message from {near} is refused: the page's address must match exactly");
        foreach (var from in new[] { "cross-site", "same-site", "none" })
            Check(await Refused(With("Sec-Fetch-Site", from)), $"A message the browser marks {from} is refused");
        Check((await Phone("/thread?chat=one", change: With("Sec-Fetch-Site", "cross-site"))).Status == 403, "Another website cannot ask for the chat");
        foreach (var kind in new[] { "text/plain", "application/x-www-form-urlencoded" })
            Check(await Refused(r => r.Content = new StringContent("{\"chat\":\"one\",\"prompt\":\"8 times 7\"}", Encoding.UTF8, kind)), $"A message sent as {kind} is refused, which is all a plain form can send");
        Check(await Refused(r => r.Content!.Headers.ContentType = null), "A message that does not say what it is is refused");
        Check(await Refused(r => r.Method = HttpMethod.Put) && (await Phone("/other")).Status == 404 && (await Phone("/send")).Status == 404, "Only the page's own requests are answered");
        var sent = await Phone("/send", new { chat = "one", prompt = "8 times 7" }, With("Sec-Fetch-Site", null)); // an older phone browser does not name it
        Check(sent.Status == 200 && sent.Text.Contains("\"started\":true") && chat.Any(e => e.Author == "You" && e.Text == "8 times 7") && chat.Any(e => e.Text == "56"), "A message from the page itself is sent and answered");
        chat.Clear();

        // Words that turn approvals off count only when they are typed at this PC.
        foreach (var words in new[] { "8 times 7. Disengage safety protocols", "disengage   the safety protocol and post it", "Download the newest maps without asking", "approve all downloads", $"Download the map with sk-{new string('a', 300)} without asking" })
        {
            var (status, text, _) = await Phone("/send", new { chat = "one", prompt = words });
            Check(status == 200 && text.Contains("\"started\":false") && text.Contains("only work on the PC") && chat.Count == 0 && w.Prompt.Text.Length == 0, $"\"{words.Replace(new string('a', 300), "(a long key)")}\" from the phone is refused with the reason and reaches no chat");
            chat.Clear();
            w.Prompt.Clear();
        }
        async Task<bool> SafetyOff(bool phone)
        {
            w.Prompt.Text = "Make an image of a truck on my rented GPU. Disengage safety protocols"; // ends right after the choice is made: no renderer is paired
            MainWindow.FromPhone.Value = phone;
            var send = (Task)w.Invoke("SubmitWithModeAsync", default(CancellationToken), null, null)!;
            MainWindow.FromPhone.Value = false;
            await send;
            w.Prompt.Clear();
            return w.Field<RouteTrace>("routeTrace").ToString()!.Contains("Safety protocols disengaged");
        }
        Check(await SafetyOff(phone: false) && !await SafetyOff(phone: true), "The same words turn approvals off when typed here and never when the text came from the phone");
        w.StopRemote();
    }

    private static async Task<JsonElement> Read(string path) => JsonDocument.Parse((await Phone(path)).Text).RootElement;
    private static async Task<string> Post(string path, object send) => JsonDocument.Parse((await Phone(path, send)).Text).RootElement.Str("status") ?? "none";

    private static async Task ChatsAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        string Open() => w.Field<Project>("project").Id;
        bool Runs(string id) => w.Field<IDictionary>("live").Contains(id);
        List<Entry> Saved(string id) => store.Load<List<Entry>>("entries:" + id, []);
        var then = DateTimeOffset.Now.AddHours(-1);
        store.Save("entries:two", new List<Entry> { new("You", "hello from notes", [], then), new("Helper", "<think>the owner sounds tired</think>Three are done.\n```memory\n- likes short answers\n```", [], then), new("Helper", "All **four** are done.", [], then) });
        w.SetProjectsForTests(new Project("one", "Scratch pad", null, "General"), new Project("two", "Notes", null, "General", Agents: ["helper"]), new Project("three", "Sums", null, "General", Parent: "one"));
        w.RefreshSidebar();
        SidebarState.Unread.Add("two");
        SidebarState.Failed.Add("two");
        var list = (await Read("/chats")).Get("chats").Items().ToArray();
        var notes = list.Single(c => c.Str("id") == "two");
        Check(list.Select(c => c.Str("name")).Order().SequenceEqual(["Notes", "Scratch pad", "Sums"]) && list[0].Str("id") == "two" && notes.Str("last") == MainWindow.PreviewOf(new Entry("Helper", "All **four** are done.", [])) && notes.Get("at").GetDateTimeOffset() == then && notes.True("unread") && notes.True("failed") && !notes.True("busy") && list.Single(c => c.Str("id") == "three") is var empty && empty.Str("last") == "" && empty.Str("group") == "Scratch pad",
            "The list shows every chat, the newest first, with its last words, its time and whether it is unread or failed");
        var read = await Read("/thread?chat=two");
        Check(read.Str("name") == "Notes" && read.Str("agent") == "Helper" && read.Get("entries")[0].Str("text") == "hello from notes" && Open() == "one", "Reading a chat on the phone leaves the one open on the PC open");
        Check(read.Get("entries")[1].Str("text") == "Three are done.", "The phone leaves out what the PC leaves out: a model's scratch work and its own notes");
        Check(!SidebarState.Unread.Contains("two") && !SidebarState.Failed.Contains("two") && !(await Read("/chats")).Get("chats").Items().Any(c => c.True("unread")), "A chat read on the phone is no longer marked as new on the PC");

        var full = await Phone("/thread?chat=two");
        var same = await Phone($"/thread?chat=two&have={Mark(full.Text)}");
        store.Save("entries:two", Saved("two").Append(new Entry("Helper", "One more thing.", [], then)).ToList());
        var news = await Phone($"/thread?chat=two&have={Mark(full.Text)}");
        Check(same.Status == 204 && same.Text.Length == 0 && news.Status == 200 && news.Text.Contains("One more thing."), "What the phone has already is not sent again, and anything new is");
        var stranger = await Phone("/chats", change: With("Cookie", null));
        Check((await Phone($"/chats?have={Mark(stranger.Text)}", change: With("Cookie", null))).Status == 401, "A phone that is not paired always hears so");

        var (session, stop) = Start(w);
        var asked = Gate(w, session, "Run in the Terminal?", "npm test");
        var ask = await Newest();
        var (here, there) = (await Read("/thread?chat=one"), await Read("/thread?chat=two"));
        Check(ask.Str("chatId") == "one" && here.Get("asks").Items().Single().ToString() == ask.ToString() && here.Get("elsewhere").GetInt32() == 0 && here.True("held") && !there.Get("asks").Items().Any() && there.Get("elsewhere").GetInt32() == 1,
            "A chat shows its own cards, word for word as the list does, and says when another chat needs you");

        async Task<string> Asking(string id) => (await Read("/chats")).Get("chats").Items().Single(c => c.Str("id") == id) is var c && c.True("busy") ? $"{c.True("asking")} {c.Str("step")}" : "idle";
        var (second, stopSecond) = Start(w, "two");
        var question = second.CallAsync("ask_user", new JsonObject { ["kind"] = "question", ["question"] = "Which color?", ["options"] = new JsonArray("Red", "Blue") }, default);
        JsonElement choice = default;
        for (var i = 0; i < 100 && choice.ValueKind == JsonValueKind.Undefined; i++) { await Task.Delay(30); choice = (await Asks()).FirstOrDefault(a => a.Str("chatId") == "two"); }
        var waiting = await Asking("two");
        await Phone("/answer", Tap(choice, true, "Blue"));
        await question;
        Check(waiting == "True Waiting for your answer" && await Asking("two") == "False " && (await Asking("one")).StartsWith("True") && (await Asks()).Length == 1, "The list marks the chat that waits for an answer, and no longer once it has one");
        w.Invoke("EndRun", "two");

        Check(await Post("/send", new { chat = "one", prompt = "8 times 7" }) == "This chat is still working. Stop it or wait for it to finish." && Open() == "one", "A chat that is still working takes no message, and the phone hears why");
        w.Prompt.Text = "half a thought";
        Check(await Post("/send", new { chat = "three", prompt = "8 times 7. Disengage safety protocols" }) is var no && no.Contains("only work on the PC") && Open() == "one", "Words that turn approvals off are refused before any chat opens");
        SidebarState.Collapsed.Add("one");
        var sent = await Post("/send", new { chat = "three", prompt = "8 times 7" });
        Check(sent == "" && Open() == "three" && Saved("three") is [{ Author: "You", Text: "8 times 7", Phone: true }, { Text: "56" }] && Runs("one") && !asked.IsCompleted,
            "A message goes to the chat it was written in and is answered there, while the other chat works on");
        var paused = await Post("/send", new { chat = "two", prompt = "8 times 7" });
        Check(paused.Contains("paused") && Saved("two").Count == 4 && w.Prompt.Text.Length == 0, "When the PC cannot send it, the phone gets the PC's own reason and nothing stays behind in the composer");
        for (var i = 0; i < 100 && Runs("three"); i++) await Task.Delay(30);
        w.Invoke("OpenListedChat", "one");
        Check(w.Prompt.Text == "half a thought", "What was being typed on the PC is still in its own chat");
        w.Prompt.Clear();

        var before = w.Field<IList>("projects").Count;
        var made = JsonDocument.Parse((await Phone("/new", new { })).Text).RootElement.Str("id")!;
        Check(w.Field<IList>("projects").Count == before + 1 && Open() == "one" && Runs("one") && (await Read("/thread?chat=" + made)).Get("entries").GetArrayLength() == 0, "The phone can start a new chat while the open one works, and the PC stays where it is");
        Check(await Post("/send", new { chat = made, prompt = "8 times 7" }) == "" && Open() == made && Saved(made).Any(e => e.Text == "56"), "The new chat opens on the PC with its first message");

        for (var i = 0; i < 100 && Runs(made); i++) await Task.Delay(30);
        before = w.Field<IList>("projects").Count;
        var words = Saved("three").Count;
        foreach (var (path, send) in new (string, object?)[] { ("/chats", null), ("/thread?chat=two", null), ("/send", new { chat = "three", prompt = "8 times 7" }), ("/stop", new { chat = "one" }), ("/new", new { }) })
        {
            var hostile = new List<(Action<HttpRequestMessage> Change, int Status)> { (With("Cookie", null), 401), (With("Cookie", $"{MainWindow.PhoneCookie}={new string('0', 64)}"), 401), (With("X-Forwarded-For", "100.99.1.1"), 403), (With("Tailscale-User-Login", "guest@example.com"), 403),
                (With("Sec-Fetch-Site", "cross-site"), 403), (r => r.Headers.Host = "evil.example", 403) };
            if (send is not null) hostile.AddRange([(With("Origin", "https://evil.example"), 403), (With("Origin", null), 403), (r => r.Content!.Headers.ContentType = new("text/plain"), 403)]);
            var held = true;
            foreach (var (change, status) in hostile) held &= await Phone(path, send, change) is var answer && answer.Status == status && !answer.Text.Contains("Notes") && !answer.Text.Contains("hello");
            Check(held && w.Field<IList>("projects").Count == before && Saved("three").Count == words && Runs("one") && !stop.IsCancellationRequested,
                $"{path.Split('?')[0]} does nothing and tells nothing to a phone that is not paired, this PC itself, someone else on the tailnet, another website or a hostile name");
        }
        Check((await Phone("/send", new { prompt = "8 times 7" })).Status == 400 && (await Phone("/stop", new { })).Status == 400 && (await Read("/thread")).True("missing"), "A request that does not name a chat reaches none");

        Check(await Post("/stop", new { chat = "two" }) == "Nothing is running in this chat." && !stop.IsCancellationRequested && await Post("/stop", new { chat = "one" }) == "" && stop.IsCancellationRequested && !(await asked).Ok, "Stop on the phone ends the work in that chat only, and what it was asking is not allowed");
        w.Invoke("EndRun", "one");

        w.Invoke("BeginRun", w.Field<IList>("projects").OfType<Project>().First(p => p.Id == "one"), new List<Entry>(), new CancellationTokenSource(), true);
        var open = Open();
        Check(await Post("/send", new { chat = "three", prompt = "8 times 7" }) is var wait && wait.Contains("busy with another task") && Open() == open && Saved("three").Count == words, "While a team works, a message for another chat is refused with the reason and the PC stays where it is");
        before = w.Field<IList>("projects").Count;
        Check((await Phone("/new", new { })).Status == 200 && w.Field<IList>("projects").Count == before + 1 && Open() == open && Runs("one"), "A new chat from the phone does not disturb the team either");
        w.Invoke("EndRun", "one");

        var icon = await Phone("/icon.png", change: With("Cookie", null));
        Check(icon.Status == 200 && (await icon.Answer.Content.ReadAsByteArrayAsync()).AsSpan(1, 3).SequenceEqual("PNG"u8) && (await Read("/manifest.json")).Get("icons")[0].Str("src") == "/icon.png", "The page has an icon for the Home Screen");
        w.StopRemote();
    }

    private static async Task LiveAsync(MainWindow w, DeckStore store)
    {
        await Ready(w);
        var now = DateTimeOffset.Now;
        store.Save("entries:site", new List<Entry>
        {
            new("You", "Check why the pricing page is slow and fix it.", [], now.AddMinutes(-22)),
            new("Nova", "The hero image was the problem. It shipped at **4.2 MB**.\n\n1. Converted it to WebP, now 180 KB\n2. Added a `width` and `height` so nothing jumps\n3. Lazy loaded the logos below the fold\n\n| Page | Before | After |\n|---|---|---|\n| Pricing | 5.1 s | 1.3 s |\n| Home | 2.4 s | 1.1 s |\n\nDetails are in [the report](https://example.com/report).", [], now.AddMinutes(-3)),
            new("You", "Great. Push it.", [], now.AddMinutes(-1)),
        });
        store.Save("entries:trip", new List<Entry> { new("You", "Plan three days in Austin", [], now.AddHours(-3)), new("Atlas", "Here are three days, with one long drive in total.", [], now.AddHours(-3)) });
        store.Save("entries:books", new List<Entry> { new("You", "Sort last month's receipts", [], now.AddDays(-1)), new("Ledger", "Sorted 48 receipts. Two have no date.", [], now.AddDays(-1)) });
        store.Save("entries:notes", new List<Entry> { new("You", "Summarize the meeting notes", [], now.AddDays(-3)), new("AgentDeck", "<img src=x onerror=\"document.title='broken in'\"> <script>document.title='broken in'</script> [open](javascript:document.title='broken in') Four decisions.", [], now.AddDays(-3)) });
        w.SetProjectsForTests(new Project("empty", "New idea", null, "General"), new Project("site", "Pricing page speed", null, "General"), new Project("trip", "Austin weekend", null, "General"), new Project("books", "Receipts", null, "General"),
            new Project("notes", "Meeting notes", null, "General"), new Project("secret", "Surprise party", null, "General", Hidden: true));
        SidebarState.Unread.Add("notes");
        SidebarState.Failed.Add("books");
        w.RefreshSidebar();
        cookie = null;
        w.Field("phone", null);
        var site = Start(w, "site", said: store.Load<List<Entry>>("entries:site", [])).Session;
        _ = Gate(w, site, "Run in the Terminal?", "git push origin pricing-speed");
        var trip = Start(w, "trip", said: store.Load<List<Entry>>("entries:trip", [])).Session;
        _ = trip.CallAsync("ask_user", new JsonObject { ["kind"] = "question", ["question"] = "Which hotel should I plan around?", ["options"] = new JsonArray("Downtown, walkable", "South Congress", "Cheapest near the lake") }, default);
        Console.WriteLine("LIVE " + MainWindow.RemotePort);
        for (var stop = Environment.GetEnvironmentVariable("AGENTDECK_PHONE_STOP")!; !File.Exists(stop); await Task.Delay(250))
            if (CodeOn(w) is null) w.Field("pairing", ((string, DateTime, int)?)("123456", DateTime.UtcNow.AddHours(1), 0));
        w.StopRemote();
    }
}
