using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AgentDeck;

// The board: Needs you, Working, Done. Chat cards are worked out when drawn; only what other work posts, and which chats are unopened, is saved.
public partial class MainWindow
{
    internal readonly Board board = new();
    private readonly StackPanel boardView = new() { Margin = new Thickness(0, 0, 0, 16) };
    private readonly Dictionary<string, ObjectiveRun> boardTeams = []; // latest checkpoint per chat, for the team tasks running now
    private string boardDrawn = "", boardSaved = "";
    private int boardPending;
    private bool boardClosed;

    private void InitBoard()
    {
        // A damaged record starts empty: it must never stop the app from opening.
        try { board.Load(store.Load<List<BoardItem>>("board-items", []).Where(i => i?.Id is not null)); }
        catch (System.Text.Json.JsonException ex) { Log("The board's saved cards could not be read: " + ShortError(ex)); }
        try { SidebarState.Unread.UnionWith(store.Load<string[]>("unread-chats", [])); }
        catch (System.Text.Json.JsonException ex) { Log("The list of unopened chats could not be read: " + ShortError(ex)); }
        board.Changed = BoardChanged;
        ObjectiveChanged += (id, run) => { boardTeams[id] = run; BoardChanged(); };
        Activated += (_, _) => { if (project is { } open) SeenChat(open.Id); };
        Closed += (_, _) => boardClosed = true;
        boardView.SizeChanged += (_, e) => { if (e.WidthChanged) BoardChanged(); };
        BoardChanged();
    }

    private static int BoardColumns(double width) => width is > 0 and < 420 ? 1 : 3;

    // Any thread. Many changes in one moment save and draw once.
    private void BoardChanged()
    {
        if (Interlocked.Exchange(ref boardPending, 1) == 1) return;
        Dispatcher.BeginInvoke(() =>
        {
            boardPending = 0;
            if (boardClosed) return;
            SaveBoard();
            RefreshBoard();
        });
    }

    private bool OnBoard(string? chatId) => chatId is null || projects.Any(p => p.Id == chatId && !p.Hidden);

    // Never Working and never anything that can be answered. A hidden chat stays off disk.
    private void SaveBoard()
    {
        // shortcut: keeps the newest 60 posted cards, raise it if work posts more than that in a day
        var keep = board.All().Where(i => i.Column != BoardColumn.Working && i.Answer is null && OnBoard(i.ChatId)).OrderByDescending(i => i.At).Take(60).ToList();
        var json = JsonSerializer.Serialize(keep);
        if (json == boardSaved) return;
        try { store.Save("board-items", keep); boardSaved = json; }
        catch (InvalidOperationException ex) { Log(ShortError(ex)); } // a busy database: the next change saves again
    }

    private void SaveUnread() => store.Save("unread-chats", SidebarState.Unread.Where(id => projects.Any(p => p.Id == id && !p.Hidden)).ToArray());

    /// <summary>The person is looking at this chat: it is no longer news.</summary>
    private void SeenChat(string id)
    {
        if (SidebarState.Unread.Remove(id) | SidebarState.Failed.Remove(id)) { ProjectsList.Items.Refresh(); SaveUnread(); }
        board.Opened(i => i.ChatId == id);
        BoardChanged();
    }

    /// <summary>Records that a chat is waiting on the person. Call the result once it is not.</summary>
    private Action BoardWait(string? chatId, string line, string? id = null, string? detail = null, Func<bool, bool>? answer = null)
    {
        if (chatId is null || !live.TryGetValue(chatId, out var chat)) return () => { };
        var ask = new BoardItem(BoardColumn.NeedsYou, ChatTitle(chatId), TextSafety.Clean(line), BoardAgent(chat), chatId, null, DateTimeOffset.Now)
        { Id = id ?? Guid.NewGuid().ToString("N"), Detail = detail, Answer = answer };
        chat.Asks.Add(ask);
        BoardChanged();
        return () => { chat.Asks.Remove(ask); BoardChanged(); };
    }

    private string BoardAgent(LiveChat chat) => agentProfiles.FirstOrDefault(a => a.Id == chat.Session?.AgentId)?.Name ?? "";

    /// <summary>Every card, in the order shown. UI thread.</summary>
    internal BoardItem[] BoardItems()
    {
        var chats = projects.Where(p => !p.Hidden).ToDictionary(p => p.Id, p => p.Archived);
        var running = live.Where(l => chats.ContainsKey(l.Key)).ToArray();
        var cards = running.SelectMany(l => l.Value.Asks).ToList();
        cards.AddRange(running.Where(l => l.Value.Asks.Count == 0).Select(l => new BoardItem(BoardColumn.Working, ChatTitle(l.Key),
            BoardRules.Did(l.Value.Steps.TakeLast(1)) is { Length: > 0 } now ? "Working · " + now : "Working", BoardAgent(l.Value), l.Key, null, new DateTimeOffset(l.Value.Started)) { Id = "chat:" + l.Key }));
        cards.AddRange(running.Where(l => liveObjectives.ContainsKey(l.Key) && boardTeams.ContainsKey(l.Key)).SelectMany(l => boardTeams[l.Key].Steps
            .Where(s => s.Task.Status == "Running").Select(s => new BoardItem(BoardColumn.Working, TextSafety.Clean(s.Task.Title), "Team task in " + ChatTitle(l.Key),
                s.Assigned ?? "", l.Key, "Mission", s.Started) { Id = $"step:{l.Key}:{s.Task.Id}" })));
        // The newest run of each chat, and any older plan that still waits. Records saved before the board have no start time and are left alone.
        var ended = runs.Where(r => Listed(r.Project) && !live.ContainsKey(r.Project)).ToArray();
        cards.AddRange(ended.GroupBy(r => r.Project).Select(g => g.MaxBy(r => r.Updated)!)
            .Union(ended.Where(r => r.Started is not null && BoardRules.AwaitsApproval(r.Status)))
            .Select(r => BoardRules.Ended(r, SidebarState.Unread.Contains(r.Project), ChatTitle(r.Project))));
        cards.AddRange(board.All().Where(i => i.ChatId is null || Listed(i.ChatId) || i.Answer is not null && chats.ContainsKey(i.ChatId)));
        // Waits first, oldest first. Then results not yet opened, newest first. Done keeps the latest 20.
        return [.. cards.Where(i => i.Column == BoardColumn.NeedsYou && IsWait(i)).OrderBy(i => i.At),
            .. cards.Where(i => i.Column == BoardColumn.NeedsYou && !IsWait(i)).OrderByDescending(i => i.At),
            .. cards.Where(i => i.Column == BoardColumn.Working).OrderBy(i => i.At),
            .. cards.Where(i => i.Column == BoardColumn.Done).OrderByDescending(i => i.At).Take(20)];

        bool Listed(string id) => chats.TryGetValue(id, out var archived) && !archived;
        bool IsWait(BoardItem item) => item.Answer is not null || running.Any(l => l.Value.Asks.Contains(item));
    }

    internal void RefreshBoard()
    {
        var items = BoardItems();
        var waiting = items.Count(i => i.Column == BoardColumn.NeedsYou);
        BoardTab.Content = waiting == 0 ? "Board" : $"Board ({waiting})";
        if (tool != "Mission") return;
        var columns = BoardColumns(boardView.ActualWidth);
        var drawn = columns + "\n" + string.Join("\n", items.Select(i => $"{i.Id}|{i.Column}|{i.Title}|{i.Line}|{i.Agent}|{Ago(i.At)}"));
        if (drawn == boardDrawn && boardView.Children.Count > 0) return; // a redraw for nothing would move focus and flicker
        boardDrawn = drawn;
        var focused = Keyboard.FocusedElement is Button { Tag: string tag } held && boardView.IsAncestorOf(held) ? tag : null;
        var scroll = (boardView.Parent as FrameworkElement)?.Parent as ScrollViewer;
        var at = scroll?.VerticalOffset ?? 0;
        boardView.Children.Clear();
        boardView.Children.Add(new TextBlock { Text = "Board", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 2) });
        if (waiting == 0) boardView.Children.Add(MissionNote("Nothing is waiting for you."));
        // Narrow, the lists stack and each takes only its own height.
        Panel grid = columns == 1 ? new StackPanel() : new UniformGrid { Columns = columns, VerticalAlignment = VerticalAlignment.Top };
        foreach (var (column, name) in new[] { (BoardColumn.NeedsYou, "Needs you"), (BoardColumn.Working, "Working"), (BoardColumn.Done, "Done") })
        {
            var list = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
            list.Children.Add(Heading(name));
            foreach (var item in items.Where(i => i.Column == column))
            {
                var words = new StackPanel();
                words.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeights.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap });
                words.Children.Add(new TextBlock { Text = item.Line, FontSize = 12, TextWrapping = TextWrapping.Wrap });
                words.Children.Add(MissionNote(string.Join(" · ", new[] { item.Agent, Ago(item.At) }.Where(s => s.Length > 0))));
                var card = new Button { Content = words, Tag = item.Id, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 6, 8, 2), Margin = new Thickness(0, 0, 0, 6),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                System.Windows.Automation.AutomationProperties.SetName(card, $"{name}: {item.Title}. {item.Line}");
                card.Click += (_, _) => OpenBoardItem(item);
                list.Children.Add(card);
                // Focusing scrolls to the card, so put the panel back where the person had it.
                if (item.Id == focused) card.Loaded += (_, _) => { card.Focus(); scroll?.ScrollToVerticalOffset(at); };
                if (runs.Any(r => "run:" + r.Id == item.Id && BoardRules.AwaitsApproval(r.Status)))
                {
                    var dismiss = new MenuItem { Header = "Dismiss this plan" };
                    dismiss.Click += (_, _) => ClosePlans(r => "run:" + r.Id == item.Id, "Plan dismissed");
                    card.ContextMenu = new ContextMenu { Items = { dismiss } };
                    card.ToolTip = "Right-click to dismiss";
                }
            }
            if (list.Children.Count == 1) list.Children.Add(MissionNote("Nothing here."));
            grid.Children.Add(list);
        }
        boardView.Children.Add(grid);
    }

    // Takes waiting plans off Needs you. The plan itself stays where it was: in the chat or in Mission Control.
    private void ClosePlans(Func<RunRecord, bool> which, string status)
    {
        for (var i = 0; i < runs.Count; i++)
            if (which(runs[i])) runs[i] = runs[i] with { Status = status };
        SaveRuns();
        BoardChanged();
    }

    // A deleted chat's words leave the run records. The rest stays, so counts stay right.
    private void ForgetRunText(string chatId)
    {
        for (var i = 0; i < runs.Count; i++)
            if (runs[i].Project == chatId) runs[i] = runs[i] with { Objective = "", Proof = null }; // proof can name files
        SaveRuns();
        plans.RemoveAll(p => p.Project == chatId);
        SavePlans();
    }

    // Opens the place where the full text is. It never answers anything.
    private void OpenBoardItem(BoardItem item)
    {
        if (item.ChatId is { } id)
        {
            if (project?.Id != id && (preparing || ChatListLocked || routineRunning || answerPrompt != null))
            {
                ComposerStatus.Text = "Wait for the current step to finish before switching chats.";
                return;
            }
            if (!OpenListedChat(id)) { ComposerStatus.Text = "That chat is not in the list. It may be archived."; return; }
            SeenChat(id);
        }
        board.Opened(i => i.Id == item.Id);
        if (item.Tool is { } name) ShowTool(name);
    }
}
