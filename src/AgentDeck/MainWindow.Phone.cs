using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace AgentDeck;

/// <summary>A card in a chat that the owner can also answer from the phone. Answer returns "" when it was taken, or why it was not.</summary>
internal sealed record PhoneCard(string Id, string Chat, string Kind, string Title, string Detail, string? Note, string[] Options, Func<string, string?, string> Answer);

// The phone app: chats, messages, approvals and questions over phone access (MainWindow.Remote.cs has the listener and who may use it).
public partial class MainWindow
{
    internal const int PhoneDetail = 20000; // an action longer than this cannot be allowed from the phone, which would not show all of it
    private readonly ConcurrentDictionary<string, PhoneCard> phoneCards = new();
    private readonly Dictionary<string, (string Preview, DateTimeOffset? At)> phoneTimes = [];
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

    /// <summary>Shows a waiting card on the phone too, until settled ends. Whichever place answers first settles both.</summary>
    private void OfferToPhone(string chat, string kind, string title, string detail, string? note, string[] options, Func<string, string?, string> answer, Task settled)
    {
        var card = new PhoneCard(Guid.NewGuid().ToString("N"), chat, kind, title, detail, note, options, answer);
        phoneCards[card.Id] = card;
        settled.ContinueWith(_ => phoneCards.TryRemove(card.Id, out var _), TaskScheduler.Default);
    }

    // Hidden chats never leave this PC's screen, also while they are shown there.
    private Project? PhoneChat(string? id) => projects.FirstOrDefault(p => p.Id == id && !p.Hidden && !p.Archived);
    private List<Entry> PhoneEntries(string id) => live.TryGetValue(id, out var run) ? run.Entries : project?.Id == id ? entries : store.Load<List<Entry>>($"entries:{id}", []);

    private object[] PhoneAsks(string? chat = null) => phoneCards.Values.Where(c => chat is null ? PhoneChat(c.Chat) is not null : c.Chat == chat).Select(c => (object)new
    {
        id = c.Id, chat = c.Chat, chatName = PhoneChat(c.Chat)?.ShownName, kind = c.Kind, title = c.Title, detail = Cap(c.Detail, PhoneDetail), options = c.Options,
        canAllow = c.Detail.Length <= PhoneDetail, note = c.Detail.Length > PhoneDetail ? "Too long to show in full. Read it on your PC to allow it." : c.Note,
    }).ToArray();

    internal string PhoneChats() => JsonSerializer.Serialize(new
    {
        pc = Environment.MachineName,
        asks = PhoneAsks(),
        chats = projects.Where(p => PhoneChat(p.Id) is not null).Select(p =>
        {
            var run = live.GetValueOrDefault(p.Id);
            var preview = SidebarState.Preview.GetValueOrDefault(p.Id, "");
            // Only the open and running chats change without the sidebar's preview changing, so the rest are read once per preview.
            if (run is not null || project?.Id == p.Id || !phoneTimes.TryGetValue(p.Id, out var seen) || seen.Preview != preview)
            {
                var last = PhoneEntries(p.Id).LastOrDefault(e => e.Text.Trim().Length > 0);
                if (last is not null) preview = PreviewOf(last);
                seen = phoneTimes[p.Id] = (SidebarState.Preview.GetValueOrDefault(p.Id, ""), last?.At);
            }
            return new
            {
                id = p.Id, name = p.SidebarTitle, group = projects.FirstOrDefault(x => x.Id == p.Parent)?.SidebarTitle ?? "", last = preview, at = seen.At,
                busy = run is not null, step = run?.Steps.LastOrDefault()?.Label, asking = run is { Held: > 0 }, unread = SidebarState.Unread.Contains(p.Id), failed = SidebarState.Failed.Contains(p.Id),
            };
        }).OrderByDescending(c => c.asking).ThenByDescending(c => c.busy).ThenByDescending(c => c.at ?? DateTimeOffset.MinValue).ToArray(),
    });

    internal string PhoneThread(string? id)
    {
        if (PhoneChat(id) is not { } chat) return """{"missing":true}""";
        if (SidebarState.Seen(chat.Id)) ProjectsList.Items.Refresh();
        var run = live.GetValueOrDefault(chat.Id);
        return JsonSerializer.Serialize(new
        {
            pc = Environment.MachineName, id = chat.Id, name = chat.SidebarTitle, busy = run is not null, held = run is { Held: > 0 }, step = run?.Steps.LastOrDefault()?.Label,
            agent = chat.Agents is [var only] ? agentProfiles.FirstOrDefault(a => a.Id == only)?.Name : null,
            asks = PhoneAsks(chat.Id),
            entries = PhoneEntries(chat.Id).TakeLast(60).Select(e => new { author = e.Author, text = Cap(e.Text, 20000), at = e.At, files = (e.Attachments ?? []).Select(a => a.Name) }),
        });
    }

    /// <summary>Opens a chat on this PC so a phone message can go through its composer. Returns why it could not, or "".</summary>
    private string PhoneOpen(string? id)
    {
        if (PhoneChat(id) is not { } chat) return "That chat is no longer on your PC.";
        if (project?.Id == chat.Id) return "";
        if (preparing || routineRunning || busyQuick || ChatListLocked) return "AgentDeck is busy with another task. Try again when it finishes.";
        SidebarSearch.Clear();
        if (chat.Parent is { } parent && SidebarState.Collapsed.Remove(parent)) RefreshSidebar();
        ProjectsList.SelectedItem = Current(chat.Id);
        return project?.Id == chat.Id ? "" : "Could not open that chat on your PC.";
    }

    internal async Task<string> PhoneSendAsync(string? chat, string text)
    {
        if (text.Trim().Length == 0) return "Type a message first.";
        if (chat is not null && live.ContainsKey(chat)) return "This chat is still working. Stop it or wait for it to finish.";
        if (PhoneOpen(chat) is { Length: > 0 } why) return why;
        return (await RemoteSendAsync(text)).Status;
    }

    private (string? Id, string Status) PhoneNewChat()
    {
        const string busy = "Your PC is busy in the open chat. Try again when it finishes.";
        if (preparing || activeRun is not null || routineRunning || busyQuick || ChatListLocked) return (null, busy);
        var before = project?.Id;
        NewChat();
        return project?.Id is { } id && id != before ? (id, "") : (null, busy);
    }

    internal string PhoneAnswer(string id, string choice, string? text) =>
        phoneCards.TryGetValue(id, out var card) && PhoneChat(card.Chat) is not null ? card.Answer(choice, text) : "This was already answered.";

    private async Task<(byte[] Body, string Type)> AnswerPhoneAsync(HttpListenerRequest request)
    {
        const string json = "application/json";
        var path = request.Url?.AbsolutePath;
        if (request.HttpMethod == "GET")
            return path switch
            {
                "/chats" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(PhoneChats)), json),
                "/thread" => (Encoding.UTF8.GetBytes(await Dispatcher.InvokeAsync(() => PhoneThread(request.QueryString["chat"]))), json),
                "/inter-400.ttf" => (PhoneFont("Regular"), "font/ttf"),
                "/inter-600.ttf" => (PhoneFont("SemiBold"), "font/ttf"),
                "/icon.png" => (PhoneIcon.Value, "image/png"),
                "/manifest.webmanifest" => (Encoding.UTF8.GetBytes("""{"name":"AgentDeck","short_name":"AgentDeck","start_url":"/","display":"standalone","background_color":"{canvas}","theme_color":"{canvas}","icons":[{"src":"/icon.png","sizes":"256x256","type":"image/png"}]}""".Replace("{canvas}", Appearance.Palette(ShownTheme)[0])), "application/manifest+json"),
                "/" => (Encoding.UTF8.GetBytes(PhonePage(ShownTheme)), "text/html; charset=utf-8"),
                _ => throw new InvalidOperationException("Unknown page."),
            };
        const int max = 256 * 1024;
        if (request.HttpMethod != "POST" || request.Headers["X-AgentDeck"] != "1" || request.ContentLength64 is < 0 or > max) throw new InvalidOperationException("Refused.");
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
        string? Text(string key) => body.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        object result = path switch
        {
            "/send" => new { status = await await Dispatcher.InvokeAsync(() => PhoneSendAsync(Text("chat"), Text("prompt") ?? "")) },
            "/stop" => new { status = await Dispatcher.InvokeAsync(() => PhoneChat(Text("chat")) is { } chat && StopRun(chat.Id) ? "" : "Nothing is running in this chat.") },
            "/answer" => new { status = await Dispatcher.InvokeAsync(() => PhoneAnswer(Text("id") ?? "", Text("choice") ?? "", Text("text"))) },
            "/new" => await Dispatcher.InvokeAsync(() => { var (id, status) = PhoneNewChat(); return new { id, status }; }),
            _ => throw new InvalidOperationException("Unknown action."),
        };
        return (JsonSerializer.SerializeToUtf8Bytes(result), json);
    }
}
