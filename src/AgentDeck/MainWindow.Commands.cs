using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

// The composer's shortcuts: "/" commands, "@" connectors with a Connect card, the goal question at the start of
// a chat, and compaction so long chats stay cheap. One-off chats end with "finished?" and archive themselves.
internal sealed record ChatGoal(string Kind, string? EndGoal);

public partial class MainWindow
{
    internal static readonly (string Name, string What)[] Commands =
    [
        ("/ponytail", "Ponytail coding mode for this chat · off, lite, full, ultra"),
        ("/distill", "Teach a local Ollama model from a good text reply and compare three trials"),
        ("/compact", "Summarize older messages to save context"),
        ("/clear", "Start fresh: the next message ignores earlier ones"),
        ("/fork", "Copy this chat into a new session and keep going there"),
        ("/finish", "Wrap up this task, compact and archive the chat"),
        ("/goal", "Set or change this chat's end goal"),
        ("/routine", "Add a routine with Smart routing or the selected agent"),
        ("/workers", "Open the shared mesh job queue"),
        ("/connectors", "Open Connectors"),
        ("/settings", "Open Settings"),
        ("/routing", "See why the last message went where it did · /routing auto, /routing local"),
        ("/delegate", "Give one task to one agent: /delegate codex fix the failing test"),
        ("/switch", "Change who answers in this chat: /switch claude"),
        ("/review", "Have another agent check the last answer: /review gemini"),
        ("/watch", "Prepare timestamped frames and audio from a social video URL or local clip"),
        ("/image", "Write your own positive and negative prompts for ComfyUI"),
        ("/model", "Suggest a local model for what you are doing"),
    ];

    private Popup? suggest;
    private const int AutoCompactAt = 40, KeepRecent = 8;

    // ---------- "/" and "@" suggestions ----------

    private async void PromptChanged(object sender, TextChangedEventArgs e)
    {
        if (PackChip is not null) PackChip.Content = StoreCatalog.SuggestPack(Prompt.Text) is { } kit ? $"{kit} pack" : "Packs";
        var token = CurrentToken();
        var slash = token.StartsWith('/') && Prompt.Text.TrimStart().StartsWith(token);
        Capability[] shortcuts = [];
        if (slash)
        {
            var root = Root;
            try { shortcuts = await AutoSkills.CatalogAsync(root, SkillVault); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ComposerStatus.Text = ShortError(ex); }
            if (root != Root || token != CurrentToken() || !Prompt.Text.TrimStart().StartsWith(token)) return;
        }
        var items = slash
            ? Commands.Where(c => c.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase)).Select(c => (Key: c.Name, Title: c.Name, Detail: c.What, Glyph: "/", On: true))
                .Concat(shortcuts.Where(s => s.Portable && s.Name != "ponytail" && s.Name.Contains(token[1..], StringComparison.OrdinalIgnoreCase)).Take(12)
                    .Select(s => (Key: "skill:" + s.Path, Title: s.Name, Detail: "Skill · " + (s.Description.Length > 70 ? s.Description[..70] + "…" : s.Description), Glyph: "S", On: true))).ToList()
            : token.StartsWith('@')
                ? Connectors.All.Where(c => c.Name.StartsWith(token[1..], StringComparison.OrdinalIgnoreCase))
                    .Select(c => (Key: "@" + c.Name, Title: c.Name, Detail: Connectors.Active.Any(a => a.Id == c.Id) ? "Connected" : "Not connected yet", Glyph: c.Name[..1], On: Connectors.Active.Any(a => a.Id == c.Id)))
                    .Concat(projects.Where(p => p.Id != project?.Id && !p.Archived && !p.Hidden && p.Name.Contains(token[1..], StringComparison.OrdinalIgnoreCase)).Take(10)
                        .Select(p => (Key: "@" + p.Name, Title: p.Name, Detail: MentionDetail(p), Glyph: "#", On: MentionSkipped(p) is null))).ToList()
                : [];
        if (items.Count == 0) { CloseSuggest(); return; }
        var list = new StackPanel();
        foreach (var item in items)
        {
            var row = new DockPanel();
            var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = (Brush)FindResource(item.On ? "Line" : "Control"), Margin = new Thickness(0, 0, 10, 0),
                Child = new TextBlock { Text = item.Glyph, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            DockPanel.SetDock(badge, Dock.Left);
            row.Children.Add(badge);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeights.SemiBold, FontSize = 13 });
            words.Children.Add(new TextBlock { Text = item.Detail, Foreground = (Brush)FindResource(item.On ? "Muted" : "Blue"), FontSize = 12 });
            row.Children.Add(words);
            var button = new Button { Content = row, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 6, 8, 6) };
            System.Windows.Automation.AutomationProperties.SetName(button, item.Title);
            var key = item.Key;
            button.Click += (_, _) => PickSuggestion(key);
            list.Children.Add(button);
        }
        suggest ??= new Popup { PlacementTarget = Prompt, Placement = PlacementMode.Top, AllowsTransparency = true, StaysOpen = false, VerticalOffset = -10 };
        suggest.Child = new Border { Child = list, Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(4), MinWidth = 300, Margin = new Thickness(0, 0, 10, 12) };
        suggest.IsOpen = true;
    }

    private string CurrentToken()
    {
        var before = Prompt.Text[..Math.Min(Prompt.CaretIndex, Prompt.Text.Length)];
        var start = before.LastIndexOfAny([' ', '\n', '\r', '\t']) + 1;
        return before[start..];
    }

    private void CloseSuggest()
    {
        if (suggest is not null) suggest.IsOpen = false;
    }

    internal void PickSuggestion(string key)
    {
        var token = CurrentToken();
        var caret = Prompt.CaretIndex;
        if (key.StartsWith("skill:") && AttachableSkills().FirstOrDefault(s => s.Path == key[6..]) is { } skill)
        {
            // "/" + skill attaches it to this message, like the Skills picker.
            selectedSkills = [.. selectedSkills.Where(s => s.Path != skill.Path), skill];
            RefreshSkillsLabel();
            Prompt.Text = Prompt.Text[..(caret - token.Length)] + Prompt.Text[caret..];
            Prompt.CaretIndex = caret - token.Length;
            CloseSuggest();
            Prompt.Focus();
            return;
        }
        Prompt.Text = Prompt.Text[..(caret - token.Length)] + key + " " + Prompt.Text[caret..];
        Prompt.CaretIndex = caret - token.Length + key.Length + 1;
        CloseSuggest();
        Prompt.Focus();
        if (key.StartsWith('@') && Connectors.All.FirstOrDefault(c => "@" + c.Name == key) is { } def && Connectors.Active.All(a => a.Id != def.Id))
            Conversation.Children.Add(ConnectCard(def));
    }

    private bool SuggestKey(KeyEventArgs e)
    {
        if (suggest is not { IsOpen: true, Child: Border { Child: StackPanel list } }) return false;
        if (e.Key == Key.Escape) { CloseSuggest(); return true; }
        if (e.Key is Key.Tab or Key.Enter && list.Children.OfType<Button>().FirstOrDefault() is { } first)
        {
            first.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            return true;
        }
        return false;
    }

    // "Let your agents use AgentMail  [Connect]", like Grok's connector cards.
    internal FrameworkElement ConnectCard(ConnectorDef def)
    {
        var row = new DockPanel();
        var connect = new Button { Content = "Connect", Background = (Brush)FindResource("Text"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(16, 6, 16, 6), VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(connect, "Connect " + def.Name);
        var status = new TextBlock { Text = $"Let your agents use {def.Name}", Foreground = (Brush)FindResource("Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap };
        // A connector with browser sign-in connects right here; one that needs a key opens Connectors.
        connect.Click += async (_, _) =>
        {
            if (def.SignIn is not { } url) { ShowConnectors(this, new RoutedEventArgs()); return; }
            await SignInConnector(def.Id, url, connect, status, null);
            if (Connectors.Active.Any(a => a.Id == def.Id)) connect.Content = "Connected";
        };
        DockPanel.SetDock(connect, Dock.Right);
        row.Children.Add(connect);
        var badge = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(10), Background = (Brush)FindResource("Text"), Margin = new Thickness(0, 0, 14, 0),
            Child = new TextBlock { Text = def.Name[..1], FontSize = 20, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Canvas"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        DockPanel.SetDock(badge, Dock.Left);
        row.Children.Add(badge);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = def.Name, FontWeight = FontWeights.SemiBold, FontSize = 15 });
        words.Children.Add(status);
        row.Children.Add(words);
        return new Border { Child = row, Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 16), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    }

    // ---------- "/" commands ----------

    // Returns true when the prompt was a command and nothing should be sent to an agent.
    internal bool RunCommand(string prompt)
    {
        if (ConnectGitPhrase().IsMatch(prompt.Trim())) { Prompt.Clear(); _ = ConnectGitFromChatAsync(prompt.Trim()); return true; }
        var name = prompt.Split(' ', 2)[0].ToLowerInvariant();
        var rest = prompt.Length > name.Length ? prompt[name.Length..].Trim() : "";
        if (prompt.Trim().Equals("stop ponytail", StringComparison.OrdinalIgnoreCase)) { name = "/ponytail"; rest = "off"; }
        if (Commands.All(c => c.Name != name)) return false;
        Prompt.Clear();
        CloseSuggest();
        switch (name)
        {
            case "/ponytail": SetPony(rest.Length == 0 ? "full" : rest.ToLowerInvariant()); break;
            case "/distill": ShowDistill(); break;
            case "/compact": Compact(0); break;
            case "/fork": ForkChat(); break;
            case "/clear":
                freshContext = true;
                Note("The next message starts fresh; earlier messages stay here but are not sent.");
                break;
            case "/finish": Finish(); break;
            case "/goal":
                if (rest.Length > 0) SetGoal(new ChatGoal("one-off", rest));
                else AskGoal();
                break;
            case "/routine":
                AddRoutine(ActiveAgent is { Id: not "model" } saved ? saved : null);
                break;
            case "/workers":
                _ = Dispatcher.InvokeAsync(ShowTeamWorkers);
                break;
            case "/connectors": ShowConnectors(this, new RoutedEventArgs()); break;
            case "/settings": ShowSettings(this, new RoutedEventArgs()); break;
            case "/routing": ShowRouting(); break;
            case "/image": EditImagePrompts(new ImagePrompts(rest)); break;
            case "/model":
            {
                var last = rest.Length > 0 ? rest : entries.LastOrDefault(e => e.Author == "You")?.Text ?? "";
                _ = SuggestModelAsync(TaskNeeds.Analyze(last, null, false), last, asked: true);
                break;
            }
        }
        return true;
    }

    private void Note(string text)
    {
        WelcomePanel.Visibility = Visibility.Collapsed;
        Conversation.Children.Add(new TextBlock { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 0, 0, 14) });
        ConversationScroll.ScrollToEnd();
    }

    // ---------- compaction ----------

    internal string CompactedSummary() => project is null ? "" :
        store.Load($"summary:{project.Id}", "") is { Length: > 0 } summary ? "Summary of earlier messages in this chat:\n" + summary + "\n" : "";

    // ponytail: extractive summary (first lines of each message), free and instant; swap in a local-model summary if it reads too thin.
    internal void Compact(int keep = KeepRecent)
    {
        if (project is null || entries.Count <= keep) { Note("Nothing to compact yet."); return; }
        CaptureChat(project, entries); // into the second brain before the old messages leave the chat
        var old = entries.Take(entries.Count - keep).ToList();
        var lines = old.Where(e => e.Text.Trim().Length > 0)
            .Select(e => $"- {e.Author}: {Cap(TextSafety.Answer(e.Text).Replace('\n', ' ').Trim(), 220)}");
        var summary = (store.Load($"summary:{project.Id}", "") + "\n" + string.Join("\n", lines)).Trim();
        store.Save($"summary:{project.Id}", summary.Length > 6000 ? summary[^6000..] : summary);
        Directory.CreateDirectory(Path.Combine(data, "archive"));
        var archived = old.Select(e => JsonSerializer.Serialize(e));
        File.AppendAllLines(ArchiveFile(project.Id), project.Hidden ? archived.Select(DeckStore.SealLine) : archived);
        if (project.Team is { Length: > 0 } team && !IsCloud(team))
            store.Save($"compacted:{project.Id}", Compacted(project.Id).Concat(old.Where(e => e.Id is not null && e.Origin != machine).Select(e => e.Id!)).ToHashSet());
        entries = entries.Skip(old.Count).ToList();
        store.Save($"entries:{project.Id}", entries);
        Conversation.Children.Clear();
        Note($"Compacted {old.Count} earlier {(old.Count == 1 ? "message" : "messages")} into a summary. The full text is archived.");
        foreach (var entry in entries) RenderEntry(entry);
        RefreshOverview();
    }

    private string ArchiveFile(string id) => Path.Combine(data, "archive", id + ".jsonl");

    // Teammates' messages already compacted here; merging the shared folder must not bring them back.
    private HashSet<string> Compacted(string id) => store.Load<HashSet<string>>($"compacted:{id}", []);

    private void AutoCompact()
    {
        if (entries.Count > AutoCompactAt) Compact();
    }

    // ---------- goal at the start of a chat ----------

    internal ChatGoal? Goal => project is null ? null : store.Load<ChatGoal?>($"goal:{project.Id}", null);

    private void SetGoal(ChatGoal goal)
    {
        if (project is null) return;
        store.Save($"goal:{project.Id}", goal);
        WelcomeGoal.Children.Clear();
        AddEntry(new Entry("AgentDeck", goal.Kind == "recurring" ? "Recurring agent: it keeps this chat and can run routines on a schedule." : $"End goal: {goal.EndGoal}", []));
        RefreshOverview();
        // The agent opens the conversation about the goal right away instead of waiting for a first message.
        if (goal is { Kind: "one-off", EndGoal: { Length: > 0 } end } && activeRun is null)
        {
            Prompt.Text = end;
            Dispatcher.BeginInvoke(async () => await SubmitAsync(), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    internal string GoalContext() => Goal is { Kind: "one-off", EndGoal: { Length: > 0 } end } ? $"The user's end goal for this chat: {end}. Work toward it and say plainly when it is done. On your first reply, say in a line how you will approach it, then ask the few questions you need answered before doing long work.\n" : "";

    // Asked once per new chat: one-off task (with an end goal) or a recurring agent.
    internal void AskGoal()
    {
        var card = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        card.Children.Add(new TextBlock { Text = "What is this chat for?", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 10) });
        var choices = new WrapPanel();
        Button Choice(string text, Action act)
        {
            var b = new Button { Content = text, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => { choices.IsEnabled = false; act(); };
            return b;
        }
        choices.Children.Add(Choice("One-off task", () =>
        {
            var end = new TextBox { MinHeight = 60, MaxHeight = 120, MaxLength = 2000, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(end, "End goal");
            var save = new Button { Content = "Set goal", Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 6, 14, 6) };
            void Save() { if (end.Text.Trim().Length > 0) { SetGoal(new ChatGoal("one-off", end.Text.Trim())); save.IsEnabled = false; Prompt.Focus(); } }
            save.Click += (_, _) => Save();
            end.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { e.Handled = true; Save(); } };
            card.Children.Add(new TextBlock { Text = "What's your end goal? Say what done looks like. Enter saves; Shift+Enter adds a line.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 12, 0, 0) });
            card.Children.Add(end);
            card.Children.Add(save);
            end.Focus();
        }));
        choices.Children.Add(Choice("Recurring agent", () =>
        {
            SetGoal(new ChatGoal("recurring", null));
            AddRoutine(ActiveAgent is { Id: not "model" } saved ? saved : null);
        }));
        card.Children.Add(choices);
        var box = new Border { Child = card, Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 12, 16, 12), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        // A new chat asks inside the welcome screen; an existing one asks in the conversation.
        WelcomeGoal.Children.Clear();
        if (WelcomePanel.Visibility == Visibility.Visible) WelcomeGoal.Children.Add(box);
        else Conversation.Children.Add(box);
    }

    // After a one-off run: anything to add or change, or finished?
    private void AskFinished()
    {
        if (Goal is not { Kind: "one-off" }) return;
        var row = new WrapPanel { Margin = new Thickness(14, 0, 0, 16) };
        row.Children.Add(new TextBlock { Text = "Anything to add, remove or change?", Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var more = new Button { Content = "Change something", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        more.Click += (_, _) => { row.Visibility = Visibility.Collapsed; Prompt.Focus(); };
        var done = new Button { Content = "I'm finished", Padding = new Thickness(12, 6, 12, 6) };
        done.Click += (_, _) => Finish();
        row.Children.Add(more);
        row.Children.Add(done);
        Conversation.Children.Add(row);
    }

    // Compacts the chat, archives it and starts the project's chat clean, so one-off tasks don't pile up.
    internal void Finish()
    {
        if (project is null) return;
        Compact(0);
        store.Save<ChatGoal?>($"goal:{project.Id}", null);
        Conversation.Children.Clear();
        Note("Finished and archived. The summary stays available to the next chat here.");
        Log($"Archived chat in {project.Name}");
        Notify(NotifyEvent.Finished, $"{project.Name}: task finished and archived");
    }

    // "connect to git", "connect this to github", "link my repo": answered by AgentDeck at once, no model call.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(please\s+)?(connect|link|hook up|sync)\s+(this|it|me|my|the)?\s*(chat|folder|project|repo|repository)?\s*(up\s+)?(to|with)?\s*(git|github)(\s+(repo|repository))?\s*[.!]?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    internal static partial System.Text.RegularExpressions.Regex ConnectGitPhrase();

    private async Task ConnectGitFromChatAsync(string typed)
    {
        AddEntry(new Entry("You", typed, []));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (link, note) = await ConnectChatGitAsync(cts.Token);
            if (link is not null) { var state = await GitHubSync.State(link, cts.Token); note += " " + state.Summary; }
            AddEntry(new Entry("AgentDeck", note, []));
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.IO.IOException or UnauthorizedAccessException)
        {
            AddEntry(new Entry("AgentDeck", "Could not connect to GitHub: " + ShortError(ex), []));
        }
    }
}
