using System.IO;
using System.Windows.Media.Imaging;

namespace AgentDeck;

// What the phone page (Phone/index.html) shows and does: the chats, their messages, a new chat and Stop. MainWindow.Remote.cs decides who may ask.
// MainWindow.PhoneApprovals.cs has pairing, the cards that wait for the person and alerts. Everything here runs on the window's own thread.
public partial class MainWindow
{
    private readonly Dictionary<string, (string Preview, string Words, DateTimeOffset? At)> phoneLast = []; // each chat's last message, read again when the sidebar's preview changes
    private static readonly Lazy<string> PhonePage = new(() =>
    {
        using var reader = new StreamReader(typeof(MainWindow).Assembly.GetManifestResourceStream("AgentDeck.Phone.html")!);
        return reader.ReadToEnd();
    });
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
        return (object)new { id = c.Ask.Id, chat = from?.SidebarTitle, chatId = PhoneChat(from?.Id)?.Id, title = c.Ask.Title, phone = c.Ask.OnPhone, detail = c.Detail, note = c.Note, options = c.Options };
    }).ToArray();

    private object PhoneChats() => new
    {
        pc = Environment.MachineName,
        alerts = phone?.Push is not null,
        asks = PhoneAsks(),
        chats = projects.Where(p => PhoneChat(p.Id) is not null).Select(p =>
        {
            var run = live.GetValueOrDefault(p.Id);
            var preview = SidebarState.Preview.GetValueOrDefault(p.Id, "");
            // Only the open and running chats change without the sidebar's preview changing.
            if (run is not null || project?.Id == p.Id || !phoneLast.TryGetValue(p.Id, out var seen) || seen.Preview != preview)
            {
                var last = PhoneEntries(p.Id).LastOrDefault(e => e.Text.Trim().Length > 0);
                seen = phoneLast[p.Id] = (preview, last is null ? "" : PreviewOf(last), last?.At);
            }
            return new
            {
                id = p.Id, name = p.SidebarTitle, group = projects.FirstOrDefault(x => x.Id == p.Parent && !x.Hidden)?.SidebarTitle ?? "", last = seen.Words, at = seen.At,
                busy = run is not null, step = PhoneStep(run), asking = run is { Held: > 0 }, unread = SidebarState.Unread.Contains(p.Id), failed = SidebarState.Failed.Contains(p.Id),
            };
        }).OrderByDescending(c => c.asking).ThenByDescending(c => c.busy).ThenByDescending(c => c.at ?? DateTimeOffset.MinValue).ToArray(),
    };

    private object PhoneThread(string? id)
    {
        if (PhoneChat(id) is not { } chat) return new { missing = true };
        if (SidebarState.Unread.Contains(chat.Id) || SidebarState.Failed.Contains(chat.Id)) SeenChat(chat.Id); // read on the phone is read
        var run = live.GetValueOrDefault(chat.Id);
        return new
        {
            name = chat.SidebarTitle, agent = chat.Agents is [var only] ? agentProfiles.FirstOrDefault(a => a.Id == only)?.Name : null,
            busy = run is not null, held = run is { Held: > 0 }, step = PhoneStep(run),
            asks = PhoneAsks(chat.Id), elsewhere = openCards.Count(c => c.Ask.ChatId != chat.Id),
            entries = PhoneEntries(chat.Id).TakeLast(60).Select(e => new { author = e.Author, text = PhoneText(e), at = e.At, files = (e.Attachments ?? []).Select(a => a.Name) }).ToArray(),
        };
    }

    // The last step stays until the next one, so words that say the chat waits are left out once it no longer does.
    private static string? PhoneStep(LiveChat? run) => run?.Steps.LastOrDefault()?.Label is { } step
        && (run.Held > 0 || step is not ("Waiting for approval" or "Waiting for your answer" or "Waiting for you in the browser")) ? step : null;

    // Without what this PC leaves out too: a model's scratch work and the notes it keeps for itself.
    private static string PhoneText(Entry e) => Cap(e.Author == "You" ? e.Text : VisibleReply(MemoryBlocks().Replace(TextSafety.Answer(WorkspaceSession.DisplayReply(e.Text)), "")).Trim(), 20000);

    /// <summary>Opens a chat on this PC, where every message goes through the composer. Returns why it could not, or "".</summary>
    private string PhoneOpen(string? id)
    {
        if (PhoneChat(id) is not { } chat) return "That chat is no longer on your PC.";
        if (live.ContainsKey(chat.Id)) return "This chat is still working. Stop it or wait for it to finish.";
        if (project?.Id == chat.Id) return "";
        // What was typed in a hidden chat is not kept when another chat opens, so that chat stays open.
        var typing = project is { Hidden: true } && (Prompt.Text.Length > 0 || draft.Count > 0 || selectedSkills.Length > 0);
        if (typing || preparing || ChatListLocked || routineRunning || busyQuick || answerPrompt is not null) return PcBusy;
        return OpenListedChat(chat.Id) ? "" : "Could not open that chat on your PC.";
    }
}
