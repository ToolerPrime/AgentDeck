using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;

namespace AgentDeck;

// The phone app: chats, messages, approvals and questions over phone access. MainWindow.Remote.cs has the listener and who may use it,
// MainWindow.PhonePages.cs the other tabs, MainWindow.PhoneMessages.cs one message, MainWindow.PhoneApprovals.cs pairing, exact-word cards and alerts.
public partial class MainWindow
{
    internal const int PhoneDetail = 20000; // an action longer than this cannot be allowed from the phone, which would not show all of it
    private readonly Dictionary<string, (string Preview, string Words, DateTimeOffset? At)> phoneTimes = [];
    private static readonly Lazy<string> PhoneTemplate = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("AgentDeck.Phone.html")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    /// <summary>The page in the theme the PC shows. An open page takes a new theme when it reloads.</summary>
    internal static string PhonePage(string theme)
    {
        var c = Appearance.Palette(theme);
        var light = Appearance.ReadableOn(Appearance.Parse(c[0])!.Value) == System.Windows.Media.Brushes.Black;
        var ink = Appearance.ReadableOn(Appearance.Parse(c[6])!.Value) == System.Windows.Media.Brushes.Black ? "#000" : "#fff";
        var (bubble, bubbleInk) = Appearance.IsGrok(theme) ? (Appearance.Bubble(theme).Fill, Appearance.Bubble(theme).Text) : (Appearance.Parse(c[6])!.Value, Appearance.Parse(ink)!.Value);
        static string Hex(System.Windows.Media.Color x) => $"#{x.R:X2}{x.G:X2}{x.B:X2}";
        return PhoneTemplate.Value.Replace("/*theme*/", $"color-scheme:{(light ? "light" : "dark")};--canvas:{c[0]};--panel:{c[1]};--control:{c[2]};--line:{c[3]};--text:{c[4]};--muted:{c[5]};--mint:{c[6]};--ink:{ink};--bubble:{Hex(bubble)};--bubble-ink:{Hex(bubbleInk)};--font:{(Appearance.IsGrok(theme) ? "Inter," : "")}")
            .Replace("{canvas}", c[0]).Replace("{statusbar}", light ? "default" : "black-translucent");
    }
    private static byte[] PhoneFont(string weight)
    {
        using var font = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/AgentDeck;component/Fonts/Inter-{weight}.ttf")).Stream;
        using var copy = new MemoryStream();
        font.CopyTo(copy);
        return copy.ToArray();
    }
    private static readonly Lazy<byte[]> PhoneIcon = new(() =>
    {
        using var icon = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/AgentDeck;component/AgentDeck.ico")).Stream;
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapDecoder.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(f => f.PixelWidth)!);
        using var copy = new MemoryStream();
        png.Save(copy);
        return copy.ToArray();
    });

    /// <summary>A chat the phone may see. A hidden one never is, also while it is shown on this PC: to the phone it is the same as a chat that does not exist.</summary>
    private Project? PhoneChat(string? id) => projects.FirstOrDefault(p => p.Id == id && !p.Hidden && !p.Archived);
    private List<Entry> PhoneEntries(string id) => live.TryGetValue(id, out var run) ? run.Entries : project?.Id == id ? entries : store.Load<List<Entry>>($"entries:{id}", []);

    /// <summary>The cards that wait for the person, in one chat or everywhere. One in a hidden chat does not say which chat it is in.</summary>
    private object[] PhoneAsks(string? chat = null) => openCards.Where(c => chat is null || c.Ask.ChatId == chat).Select(c =>
    {
        var from = projects.FirstOrDefault(p => p.Id == c.Ask.ChatId && !p.Hidden);
        return (object)new
        {
            id = c.Ask.Id, chat = from?.Id, chatId = PhoneChat(from?.Id)?.Id, chatName = from is null ? null : PhoneName(from),
            title = c.Ask.Title, phone = c.Ask.OnPhone, detail = c.Detail, note = c.Note, options = c.Options ?? [],
            kind = c.Options is { Length: > 0 } ? "question" : "approval",
            canAllow = c.Ask.OnPhone && c.Detail.Length <= PhoneDetail,
        };
    }).ToArray();

    internal string PhoneChats() => JsonSerializer.Serialize(PhoneChatsData());
    private object PhoneChatsData() => new
    {
        pc = Environment.MachineName,
        alerts = phone?.Push is not null,
        asks = PhoneAsks(),
        chats = projects.Where(p => PhoneChat(p.Id) is not null && !Blank(p)).Select(p =>
        {
            var run = live.GetValueOrDefault(p.Id);
            var preview = SidebarState.Preview.GetValueOrDefault(p.Id, "");
            // Only the open and running chats change without the sidebar's preview changing, so the rest are read once per preview.
            if (run is not null || project?.Id == p.Id || !phoneTimes.TryGetValue(p.Id, out var seen) || seen.Preview != preview)
            {
                var last = PhoneEntries(p.Id).LastOrDefault(e => e.Text.Trim().Length > 0);
                seen = phoneTimes[p.Id] = (preview, last is null ? "" : PreviewOf(last), last?.At);
            }
            return new
            {
                id = p.Id, name = PhoneName(p), group = projects.FirstOrDefault(x => x.Id == p.Parent && !x.Hidden)?.SidebarTitle ?? "",
                last = seen.Words, at = seen.At,
                busy = run is not null, step = PhoneStep(run), asking = run is { Held: > 0 }, unread = SidebarState.Unread.Contains(p.Id), failed = SidebarState.Failed.Contains(p.Id),
            };
        }).OrderByDescending(c => c.asking).ThenByDescending(c => c.busy).ThenByDescending(c => c.at ?? DateTimeOffset.MinValue).ToArray(),
    };

    internal string PhoneThread(string? id) => JsonSerializer.Serialize(PhoneThreadData(id));
    private object PhoneThreadData(string? id)
    {
        if (PhoneChat(id) is not { } chat) return new { missing = true };
        if (SidebarState.Unread.Contains(chat.Id) || SidebarState.Failed.Contains(chat.Id)) SeenChat(chat.Id); // read on the phone is read
        var run = live.GetValueOrDefault(chat.Id);
        return new
        {
            pc = Environment.MachineName, id = chat.Id, name = PhoneName(chat), busy = run is not null, held = run is { Held: > 0 }, step = PhoneStep(run),
            agent = chat.Agents is [var only] ? agentProfiles.FirstOrDefault(a => a.Id == only)?.Name : null,
            choice = PhoneChoice(chat), asks = PhoneAsks(chat.Id), elsewhere = openCards.Count(c => c.Ask.ChatId != chat.Id),
            entries = PhoneMessages(chat.Id, run is not null),
        };
    }

    // The last step stays until the next one, so words that say the chat waits are left out once it no longer does.
    private static string? PhoneStep(LiveChat? run) => run?.Steps.LastOrDefault()?.Label is { } step
        && (run.Held > 0 || step is not ("Waiting for approval" or "Waiting for your answer" or "Waiting for you in the browser")) ? step : null;

    /// <summary>Opens a chat on this PC so a phone message can go through its composer. Returns why it could not, or "".</summary>
    private string PhoneOpen(string? id)
    {
        if (PhoneChat(id) is not { } chat) return "That chat is no longer on your PC.";
        if (live.ContainsKey(chat.Id)) return "This chat is still working. Stop it or wait for it to finish.";
        if (project?.Id == chat.Id) return "";
        // What was typed in a hidden chat is not kept when another chat opens, so that chat stays open.
        var typing = project is { Hidden: true } && (Prompt.Text.Length > 0 || draft.Count > 0 || selectedSkills.Length > 0);
        if (typing || preparing || routineRunning || busyQuick || ChatListLocked || answerPrompt is not null) return PcBusy;
        SidebarSearch.Clear();
        if (chat.Parent is { } parent && SidebarState.Collapsed.Remove(parent)) RefreshSidebar();
        return OpenListedChat(chat.Id) ? "" : "Could not open that chat on your PC.";
    }

    /// <summary>Sends a phone message. A new chat exists only from its first message: chat is "+" for one, or "+" and an agent's id for that agent's.</summary>
    internal async Task<(string? Id, string Status)> PhoneSendAsync(string? chat, string text, List<Attachment>? files = null, string? choice = null)
    {
        if (text.Trim().Length == 0) return (null, "Type a message first.");
        if (WorkspaceSession.SafetyTrigger(TextSafety.Clean(text)) || TaskNeeds.Analyze(TextSafety.Clean(text), null, false).SkipDownloadReview)
            return (chat, "Words that turn approvals off only work on the PC. Take them out and send the rest.");
        if (chat is not ['+', ..] && PhoneChat(chat) is null) return (null, "That chat is no longer on your PC.");
        if (chat is ['+', .. var agent])
        {
            (chat, var status) = agent.Length > 0 ? PhoneAgentChat(agent) : PhoneNewChat();
            if (chat is null) return (null, status);
        }
        if (chat is not null && live.ContainsKey(chat)) return (chat, "This chat is still working. Stop it or wait for it to finish.");
        if (PhoneOpen(chat) is { Length: > 0 } why) return (chat, why);
        if (choice is not null && chat is not null && PhoneChoose(chat, choice) is { Length: > 0 } refused) return (chat, refused);
        return (chat, (await RemoteSendAsync(text, files)).Status);
    }

    private (string? Id, string Status) PhoneNewChat()
    {
        const string busy = "Your PC is busy in the open chat. Try again when it finishes.";
        if (preparing || activeRun is not null || routineRunning || busyQuick || ChatListLocked) return (null, busy);
        var before = project?.Id;
        NewChat();
        return project?.Id is { } id && id != before ? (id, "") : (null, busy);
    }

    private async Task<(byte[] Body, string Type)> AnswerPhoneAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        const string json = "application/json";
        var path = request.Url?.AbsolutePath;
        if (request.HttpMethod == "GET")
            return path switch
            {
                "/chats" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneChats)), json),
                "/thread" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(() => PhoneThread(request.QueryString["chat"]))), json),
                "/file" => PhoneFile(request, response),
                "/models" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(() => PhoneModelsPage())), json),
                "/agents" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneAgentsPage)), json),
                "/routines" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneRoutinesPage)), json),
                "/usage" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneUsagePage)), json),
                "/settings" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneSettingsPage)), json),
                "/alerts" => await Dispatcher.InvokeAsync(() => { using var key = PushKey(); return (JsonSerializer.SerializeToUtf8Bytes(new { key = PhonePush.PublicKey(key) }), json); }),
                _ => throw new InvalidOperationException("Unknown page."),
            };
        var max = path == "/send" ? PhoneUploadMax : 256 * 1024;
        if (request.HttpMethod != "POST" || request.Headers["X-AgentDeck"] != "1" || request.ContentLength64 < 0 || request.ContentLength64 > max) throw new InvalidOperationException("Refused.");
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
        string? Text(string key) => body.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool? Flag(string key) => body.RootElement.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
        object result = path switch
        {
            "/send" => await await Dispatcher.InvokeAsync(async () =>
            {
                List<Attachment> files;
                try { files = PhoneUploads(body.RootElement); }
                catch (InvalidOperationException ex) { return new { id = (string?)null, started = false, status = ex.Message }; }
                if (Text("chat") is null) throw new InvalidOperationException("Name a chat.");
                var (id, status) = await PhoneSendAsync(Text("chat"), Text("prompt") ?? "", files, Text("choice"));
                return new { id, started = status.Length == 0, status };
            }),
            "/new" => new { id = await Dispatcher.InvokeAsync(() => AddChat().Id), status = "" },
            "/reply" => new { status = await await Dispatcher.InvokeAsync(() => PhoneReplyToQuestionAsync(Text("chat"), Text("text") ?? "")) },
            "/mark" => new { status = await Dispatcher.InvokeAsync(() => PhoneMark(Text("chat"), Text("entry"), Text("action"), Text("why"))) },
            "/choice" => new { status = await Dispatcher.InvokeAsync(() => PhoneChoose(Text("chat"), Text("choice"))) },
            "/stop" => await Dispatcher.InvokeAsync(() =>
            {
                if (Text("chat") is null) throw new InvalidOperationException("Name a chat.");
                return new { status = PhoneChat(Text("chat")) is { } chat && StopRun(chat.Id) ? "" : "Nothing is running in this chat." };
            }),
            "/answer" => await Dispatcher.InvokeAsync(() =>
            {
                var (code, why) = AnswerAsk(Text("id") ?? "", Text("seen") ?? "", Flag("allow") == true, Text("text"));
                response.StatusCode = code;
                return new { status = why };
            }),
            "/alerts" => await Dispatcher.InvokeAsync(() => { var refused = SetAlerts(Text("address")); response.StatusCode = refused.Length == 0 ? 200 : 422; return new { status = refused }; }),
            "/routine" => new { status = await Dispatcher.InvokeAsync(() => PhoneRoutineAction(Text("id"), Text("action"), JsonNode.Parse(body.RootElement.GetRawText())!.AsObject())) },
            "/setting" => new { status = await Dispatcher.InvokeAsync(() => PhoneChangeSetting(Text("name"), Text("value"))) },
            _ => throw new InvalidOperationException("Unknown action."),
        };
        return (JsonSerializer.SerializeToUtf8Bytes(result), json);
    }
}
