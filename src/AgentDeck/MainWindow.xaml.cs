using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using iNKORE.UI.WPF.Emojis;

namespace AgentDeck;

public partial class MainWindow : Window
{
    private const double ProjectsMinimumWidth = 200;
    private readonly DeckStore store;
    private readonly string data;
    private readonly List<Project> projects;
    private readonly List<Attachment> draft = [];
    private List<Entry> entries = [];
    private Settings settings;
    private Project? project;

    internal MainWindow(DeckStore store, string data)
    {
        this.store = store;
        this.data = data;
        settings = store.Load("settings", new Settings());
        CapabilityProbe.Load(store);
        CapabilityProbe.QuickCheck = () => settings.VerifyToolCalls;
        CapabilityProbe.Enabled = () => settings.ProbeLocalModels;
        WebSearch.Configured = () => settings.SearxngUrl;
        // The name used to default to "Trevor Rice", and first-run setup saved it on every PC. Use this Windows account's name instead.
        // ponytail: name heuristic; anyone else named Trevor Rice keeps it.
        if (Environment.UserName is { Length: > 0 } account && (settings.UserName.Length == 0 || settings.UserName == "Trevor Rice" && !account.StartsWith("trev", StringComparison.OrdinalIgnoreCase)))
            settings = settings with { UserName = char.ToUpper(account[0]) + account[1..] };
        BrowserTool.Enabled = settings.BrowserAccess;
        BrowserDriver.Control = BrowserTool.Control = settings.BrowserControl;
        CliAgent.GrokTools = settings.GrokTools;
        Dispatcher.BeginInvoke(ApplyGoingDark, System.Windows.Threading.DispatcherPriority.Loaded);
        // Plan cards are sealed for every chat, so hiding one has nothing left to re-seal.
        store.Sealed = key => key.StartsWith(PlanCardKey, StringComparison.Ordinal) || key.Split(':', 2) is ["entries" or "summary" or "goal", var id] && projects?.Any(p => p.Hidden && p.Id == id) == true;
        // A copy of the saved folder, not a read of this window's store: routing runs on any thread and may outlive the window.
        var comfySetting = store.Load("comfyui-folder", "");
        VideoGeneration.LocalReady = () => ComfyUi.Folder(comfySetting) is not null;
        BrowserDriver.Open = () => OpenBrowserForAgentAsync();
        BrowserDriver.Agent = async (name, args, ct) => Vault.Scrub(await AgentTool(name, args, ct), Vault.Secrets(store));
        BrowserDriver.Hide = text => Vault.Scrub(text, Vault.Secrets(store));
        BrowserDriver.ListTabs = ListBrowserTabs;
        BrowserDriver.SwitchTab = SwitchBrowserTab;
        BrowserTool.VaultEntries = Vault.Load(store).Count;
        Vault.ReloadKeys(store);
        projects = store.Load<List<Project>>("projects", [new("general", "General", null, "General")]);
        InitializeComponent();
        ProjectsColumn.MinWidth = ProjectsMinimumWidth;
        InitWorkspace();
        InitCompute();
        LoadConnectors();
        InitChat();
        StartTeam();
        InitComposer();
        StartUpdateWatch();
        InitializeRuntime();
        Activated += (_, _) => { if (project is { } shown && SidebarState.Seen(shown.Id)) ProjectsList.Items.Refresh(); }; // back at the window with this chat open
        RunMode.ItemsSource = RunModes;
        RunMode.SelectedItem = RunModes.Contains(settings.PermissionMode) ? settings.PermissionMode : "Ask";
        LoadAgents();
        ProjectsList.ItemsSource = projects;
        foreach (var hidden in projects.Where(p => p.Hidden)) SealChat(hidden.Id, true); // chats hidden by a version that left these in plain text
        ProjectsList.SelectedItem = projects.FirstOrDefault(p => p.Id == store.Load("selected-project", "general") && GoingDark.Shows(p, settings))
            ?? projects.FirstOrDefault(p => !p.Archived && GoingDark.Shows(p, settings)) ?? projects[0];
        ProjectsList.IsEnabledChanged += (_, _) => Dispatcher.BeginInvoke(LeaveHiddenChat);
        InitOverview();
        LoadNotify();
        RefreshSidebar();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyAppearance();
        Log("AgentDeck " + BuildInfo.Describe() + " started"); // the installed build's commit, for checking a deployment
        var recorder = Flight; // Flight Recorder retention: 30 days, at most 500 runs
        _ = Task.Run(() => { try { recorder.Prune(TimeSpan.FromDays(30), 500); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } });
        UpdateHealth();
        StartModelUpdates();
        StartSync();
        // First run: the setup window. Older installs that finished the tour but never setup see it once too.
        Dispatcher.BeginInvoke(() =>
        {
            if (!store.Load("tour-done", false) || !settings.SetupComplete) ShowSetup();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (keepingSelection || ProjectsList.SelectedItem is not Project selected)
            return;
        if (offeredWorker is { } previous && (previous.ProjectId != selected.Id || previous.Folder != selected.Team))
        {
            offeredWorker = null;
            try { TeamWorkers.Withdraw(previous.Folder, machine); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ShortError(ex)); }
        }
        var changing = project?.Id != selected.Id;
        if (changing && project is { Hidden: false } previousChat && !routineRunning && !silentPrompt &&
            (Prompt.Text.Length > 0 || draft.Count > 0 || selectedSkills.Length > 0))
            chatDrafts[previousChat.Id] = (Prompt.Text, [.. draft], [.. selectedSkills]);
        if (changing) routeTrace = null;
        project = selected;
        if (SidebarState.Seen(selected.Id)) ProjectsList.Items.Refresh();
        RefreshTeamHeader();
        // A direct conversation restores its owner. Team projects keep their orchestrator.
        if (TeamScoped(selected.Id)) AgentPick.SelectedItem = SmartRouting;
        else if (string.IsNullOrEmpty(selected.Team) && !routineRunning && !jarvisWorking &&
            SavedChatChoice(store.Load("chat-choice:" + selected.Id, ""), AgentPick.Items.OfType<string>()) is { } savedChoice)
        {
            if (!AgentPick.Items.Contains(savedChoice)) RefreshAgents(savedChoice);
            else AgentPick.SelectedItem = savedChoice;
        }
        else if (selected is { Archived: false, Hidden: false, Agents: [var owner] } && string.IsNullOrEmpty(selected.Team) &&
            agentProfiles.FirstOrDefault(a => !a.Archived && a.Id == owner) is { } contact &&
            (selected.Root == null || store.Load("agent-chat:" + owner, "") == selected.Id || ActiveAgent is { Id: not "model" }))
        {
            store.Save("agent-chat:" + owner, selected.Id);
            AgentPick.SelectedItem = contact.Name;
        }
        else if (IsCloud(selected.Team) && selected is { Archived: false, Hidden: false, Agents: [var sharedAgent] } &&
            agentProfiles.FirstOrDefault(a => !a.Archived && a.Id == sharedAgent) is { } hostAgent)
            AgentPick.SelectedItem = hostAgent.Name;
        else if (selected.Agents is { Length: > 0 } && ActiveAgent?.Id is { } active && !selected.Agents.Contains(active))
            AgentPick.SelectedItem = SmartRouting;
        ObjectiveTasks.Text = "";
        ProjectTitle.Text = selected.ShownName;
        ShowPony(store.Load("pony-open:" + selected.Id, ActiveAgent?.Skills?.Any(PonyPath) == true || GlobalSkillPaths.Any(PonyPath)), false);
        RefreshChips();
        RefreshModeHint();
        ProjectDetail.Text = selected.Root is null ? selected.Profile : $"{selected.Profile}  ·  {selected.Root}";
        store.Save("selected-project", selected.Id);
        entries = live.TryGetValue(selected.Id, out var running) ? running.Entries : store.Load<List<Entry>>($"entries:{selected.Id}", []);
        if (selected.Team is { Length: > 0 } shared && !IsCloud(shared)) TeamChat.Merge(entries, TeamChat.ReadOthers(shared, machine), Compacted(selected.Id));
        ApplyAppearance();
        RenderAll();
        if (store.Unreadable($"entries:{selected.Id}")) Note("This chat cannot be read on this Windows account. Its saved messages are kept, and new messages here are not saved.");
        SetBusy(activeRun is not null);
        if (activeRun is null) { routeLine = ""; ComposerStatus.Text = ""; } // the last chat's route line is not this chat's
        if (changing)
        {
            selectedSkills = [];
            draft.Clear();
            Prompt.Clear();
            if (chatDrafts.Remove(selected.Id, out var saved))
            {
                Prompt.Text = saved.Text;
                draft.AddRange(saved.Files);
                selectedSkills = saved.Skills;
            }
        }
        RefreshSkillsLabel();
        RefreshDraft();
        RefreshTool();
        _ = RefreshEnvironmentAsync();
    }

    private Project? ProjectFor(string root) => projects.FirstOrDefault(p => p.Parent == null && !p.Archived && !p.Hidden && SidebarState.Folders.Contains(p.Id) && string.Equals(p.Root, root, StringComparison.OrdinalIgnoreCase));

    private void AddProject(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a development project" };
        if (preparing || activeRun is not null || dialog.ShowDialog(this) != true)
            return;
        var root = dialog.FolderName;
        var added = ProjectFor(root);
        if (added is null)
        {
            added = new Project(Guid.NewGuid().ToString("N"), Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)), root, "General");
            added = added with { Agents = SuggestAgents(added) is { Length: > 0 } fit ? fit : null, ProjectName = added.Name };
            projects.Add(added);
            store.Save("projects", projects);
        }
        SidebarSearch.Clear();
        RefreshSidebar();
        ProjectsList.SelectedItem = Current(added.Id);
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    // A borderless window maximizes past the screen edge by its resize border; pad it back in.
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        var max = WindowState == WindowState.Maximized;
        BorderThickness = max ? new Thickness(7) : new Thickness(0);
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, max ? "Restore" : "Maximize");
        MaxGlyph.Text = max ? "" : "";
    }

    private void ToggleProjects(object sender, RoutedEventArgs e)
    {
        ProjectsColumn.MinWidth = ProjectsPanel.Visibility == Visibility.Visible ? 0 : ProjectsMinimumWidth;
        TogglePanel(ProjectsColumn, ProjectsPanel, ProjectsSplitter, 264);
        FitWorkspace(((FrameworkElement)Content).ActualWidth);
    }
    internal void ToggleMonitor(object sender, RoutedEventArgs e)
    {
        TogglePanel(MonitorColumn, MonitorPanel, MonitorSplitter, 340);
        FitWorkspace(((FrameworkElement)Content).ActualWidth);
    }

    private static void TogglePanel(ColumnDefinition column, UIElement panel, UIElement splitter, double width)
    {
        var visible = panel.Visibility == Visibility.Visible;
        panel.Visibility = splitter.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (visible)
            panel.SetValue(FrameworkElement.TagProperty, column.Width.Value);
        column.Width = new GridLength(visible ? 0 : ((FrameworkElement)panel).Tag as double? ?? width);
    }

    private void ToggleToolbarPanel(object sender, RoutedEventArgs e)
    {
        var title = ((Button)sender).Tag as string ?? (string)((Button)sender).Content;
        if (SettingsPanel.Visibility == Visibility.Visible && SettingsTitle.Text == title)
        {
            CloseSettings(sender, e);
            return;
        }
        switch (title)
        {
            case "Connections": ShowConnections(); break;
            case "Settings": ShowSettings(sender, e); break;
        }
    }

    private void RefreshHealth(object sender, RoutedEventArgs e) { UpdateHealth(); if (UsagePopup.IsOpen) { _ = RefreshClaudeLimitsAsync(true); _ = RefreshBalancesAsync(true); } }

    private static string HealthText(string label, string command, bool paused) =>
        $"{label} · {(paused ? "Paused" : ToolPath.Find(command) is null ? "CLI missing" : StatusPill.Checking)}";

    private void AddFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Attach files" };
        if (dialog.ShowDialog(this) == true)
            ImportFiles(dialog.FileNames);
    }

    private void DragAttachment(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        DropOverlay.Visibility = agentMarkdownTarget?.IsDescendantOf(SettingsBody) == true && SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void DragLeft(object sender, DragEventArgs e)
    {
        var point = e.GetPosition(this);
        if (point.X <= 0 || point.Y <= 0 || point.X >= ActualWidth || point.Y >= ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void DropAttachment(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return;
        if (!ImportAgentDrop(paths)) ImportFiles(paths);
        e.Handled = true;
    }

    private void ImportFiles(IEnumerable<string> paths)
    {
        // Like Grok Bot's drop zone: every file that can come in does, and the rest are listed with the reason.
        var skipped = new List<string>();
        foreach (var path in paths)
        {
            try { draft.Add(Media.Import(path, data)); }
            catch (Exception ex) { skipped.Add(ex.Message); }
        }
        ComposerStatus.Text = skipped.Count == 0 ? "" : $"Skipped {skipped.Count}: {string.Join(" ", skipped.Take(3))}{(skipped.Count > 3 ? " …" : "")}";
        RefreshDraft();
    }

    private void PasteImage(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.GetImage() is not BitmapSource image)
            {
                ComposerStatus.Text = "Copy an image or use Win+Shift+S to capture a screenshot, then paste it here.";
                return;
            }
            draft.Add(Media.ImportClipboard(image, data));
            ComposerStatus.Text = "";
            RefreshDraft();
        }
        catch (Exception ex) { ComposerStatus.Text = ex.Message; }
    }

    private void PromptKeyDown(object sender, KeyEventArgs e)
    {
        if (SuggestKey(e))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && Clipboard.ContainsImage())
        {
            e.Handled = true;
            PasteImage(sender, e);
        }
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            Submit(sender, e);
        }
    }

    private void RefreshDraft()
    {
        DraftAttachments.Children.Clear();
        foreach (var attachment in draft)
        {
            var remove = new Button { Content = "×", ToolTip = $"Remove {attachment.Name}", Style = (Style)FindResource("RemoveBadge"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, -2, 0) };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove {attachment.Name}");
            remove.Click += (_, _) => { draft.Remove(attachment); RefreshDraft(); };
            DraftAttachments.Children.Add(new Grid { Children = { AttachmentButton(attachment), remove } });
        }
    }

    private Button AttachmentButton(Attachment attachment, bool featured = false)
    {
        var media = attachment.IsImage || attachment.IsVideo;
        var label = new StackPanel { Orientation = media ? Orientation.Vertical : Orientation.Horizontal };
        var image = new Image { Stretch = Stretch.Uniform };
        var placeholder = new TextBlock { Text = "Loading preview…", Foreground = (Brush)FindResource("Muted"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (media)
        {
            var preview = new Grid { Height = attachment.IsImage ? (featured ? 400 : 240) : 128, Background = (Brush)FindResource("Canvas"), Margin = attachment.IsImage ? new Thickness(0) : new Thickness(0, 0, 0, 8) };
            preview.Children.Add(image); preview.Children.Add(placeholder);
            if (attachment.IsVideo)
                preview.Children.Add(new Border { Background = (Brush)FindResource("Panel"), CornerRadius = new CornerRadius(22), Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Child = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L0,16 L13,8 Z"), Fill = (Brush)FindResource("Text"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) } });
            label.Children.Add(preview);
        }
        else
        {
            var (badge, color) = FileBadge(attachment.Name);
            label.Children.Add(new Border { Width = 36, Height = 40, CornerRadius = new CornerRadius(8), Background = (Brush)new BrushConverter().ConvertFromString(color)!, Margin = new Thickness(0, 0, 12, 0),
                Child = new TextBlock { Text = badge, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Appearance.ReadableOn((Color)ColorConverter.ConvertFromString(color)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        }
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = attachment.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        name.Children.Add(new TextBlock { Text = attachment.Detail, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        if (!attachment.IsImage) label.Children.Add(name); // a picture speaks for itself: no file name or pixel size under it
        var button = new Button { Content = label, Tag = attachment, ToolTip = attachment.IsImage ? null : attachment.Name, MaxWidth = Math.Min(attachment.IsImage ? (featured ? 620 : 440) : 280, BubbleText), Padding = attachment.IsImage ? new Thickness(4) : new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 8, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        System.Windows.Automation.AutomationProperties.SetName(button, attachment.Name);
        if (media)
        {
            var started = false;
            button.Loaded += async (_, _) =>
            {
                if (started) return;
                started = true;
                image.Source = await Media.ThumbnailAsync(attachment);
                placeholder.Text = "Preview unavailable";
                placeholder.Visibility = image.Source is null ? Visibility.Visible : Visibility.Collapsed;
            };
        }
        if (attachment.IsImage)
            button.Click += (_, _) => ShowImages([attachment]);
        else if (attachment.IsVideo)
            button.Click += (_, _) => Media.PreviewVideo(this, attachment);
        else
            button.Click += (_, _) =>
            {
                try { if (FileViewer.Supports(attachment.Path) && File.Exists(attachment.Path)) FileViewer.Show(this, attachment.Path); else Process.Start("explorer.exe", $"/select,\"{attachment.Path}\""); }
                catch (Exception ex) { ComposerStatus.Text = ex.Message; }
            };
        return button;
    }

    private void CompareImages(object sender, RoutedEventArgs e)
    {
        var images = draft.Where(a => a.IsImage).Concat(entries.AsEnumerable().Reverse().SelectMany(x => x.Attachments).Where(a => a.IsImage))
            .DistinctBy(a => a.Path).Take(2).ToArray();
        if (images.Length != 2)
            ComposerStatus.Text = "Attach two images to compare them.";
        else
            ShowImages(images);
    }

    private void ShowImages(Attachment[] attachments)
    {
        try { Media.Preview(this, attachments); }
        catch (Exception ex) { ComposerStatus.Text = ex.Message; }
    }

    private void AddEntry(Entry entry)
    {
        // A run in a chat you have left keeps writing to that chat, not the one on screen.
        if (RunChat.Value is { } owner && owner != project?.Id && live.TryGetValue(owner, out var background))
        {
            background.Entries.Add(Stamp(entry));
            store.Save($"entries:{owner}", background.Entries);
            return;
        }
        if (project is null)
            return;
        entry = Stamp(entry);
        entries.Add(entry);
        SaveEntries();
        // Someone reading earlier messages stays there: only their own message, or already being at the end, follows the new entry.
        var follow = entry.Author == "You" || AtEnd;
        if (project.IsDated && entry.Author == "You") RefreshSidebar(); // the first message names the chat
        RenderEntry(entry);
        Motion.Enter(Conversation.Children[^1]);
        if (follow) ConversationScroll.ScrollToEnd();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[([^\]\r\n]{1,200})\]\((https?://[^\s)]+)\)|(?<![(\[])\bhttps?://[^\s<>()\]]+")]
    private static partial System.Text.RegularExpressions.Regex Links();

    [System.Text.RegularExpressions.GeneratedRegex(@"```([\w+#.-]*)[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex CodeBlocks();

    [System.Text.RegularExpressions.GeneratedRegex(@"!\[([^\]\r\n]{0,200})\]\(([^)\s]+)\)")]
    private static partial System.Text.RegularExpressions.Regex Images();

    [System.Text.RegularExpressions.GeneratedRegex(@"```question[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex Questions();

    internal sealed record Question(string Text, string[] Options, bool Multi);

    // Normalize display only. Learning still consumes the original answer.
    internal static string VisibleReply(string text)
    {
        var clean = CodeBlocks().Replace(text, block =>
        {
            var language = block.Groups[1].Value.ToLowerInvariant();
            if (language is "field_guide" or "field-guide" or "decision" or "finding" or "issue") return "";
            var body = block.Groups[2].Value;
            return (language is "" or "text" or "plaintext") && NamedChoices(body.Split('\n')) is not null
                ? body.TrimEnd() : block.Value;
        });
        return clean.Trim().Length > 0 ? clean : CodeBlocks().Replace(text, block => block.Groups[2].Value.TrimEnd());
    }

    // Explicit labels ("Option A (Lease): ...") suffice even without a question.
    // Leave code examples and multiple unrelated sets alone.
    private static (Question, string)? NamedChoices(string[] lines)
    {
        var options = new List<string>();
        var fenced = false;
        var first = -1;
        var last = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced || line.Length == 0) continue;
            var match = NamedOption().Match(line);
            if (!match.Success) continue;
            if (options.Count == 6 || char.ToUpperInvariant(match.Groups[1].Value[0]) != 'A' + options.Count) return null;
            if (first < 0) first = i;
            else if (lines[(last + 1)..i].Any(l => !string.IsNullOrWhiteSpace(l))) return null;
            var title = match.Groups[2].Value.Trim();
            var description = match.Groups[3].Value.Trim().Trim('*').Trim();
            if (description.Length == 0) return null;
            options.Add(title.Length == 0 ? description : $"{title}: {description}");
            last = i;
        }
        if (options.Count < 2 || options.Distinct().Count() != options.Count) return null;
        var ask = first - 1;
        while (ask >= 0 && string.IsNullOrWhiteSpace(lines[ask])) ask--;
        var question = "Which option would you like to explore?";
        if (ask >= 0 && lines[ask].Trim().Trim('*').EndsWith('?'))
        {
            question = lines[ask].Trim().Trim('*');
            first = ask;
        }
        var rest = string.Join('\n', lines.Take(first).Concat(lines.Skip(last + 1))).Trim();
        return (new Question(question, options.ToArray(), false), rest);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:[-*]\s+)?\*{0,2}Option\s+([A-Z])\*{0,2}(?:\s+\(([^()\r\n]+)\))?\*{0,2}\s*[:.)-]\*{0,2}\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex NamedOption();

    // Bare letters still need a preceding question.
    internal static (Question, string)? PlainChoices(string text)
    {
        var lines = text.TrimEnd().Split('\n');
        if (NamedChoices(lines) is { } named) return named;
        var end = lines.Length;
        if (end > 0 && !LetterOption().IsMatch(lines[end - 1]) && lines[end - 1].Trim().Length is > 0 and < 40) end--; // a closing "(Pick one!)"
        while (end > 0 && lines[end - 1].Trim().Length == 0) end--;
        var start = end;
        while (start > 0 && LetterOption().IsMatch(lines[start - 1])) start--;
        var options = lines[start..end].Select(l => LetterOption().Match(l)).ToArray();
        if (options.Length < 2 || options.Where((m, i) => char.ToUpperInvariant(m.Groups[1].Value[0]) != 'A' + i).Any()) return null;
        var ask = start - 1;
        while (ask >= 0 && lines[ask].Trim().Length == 0) ask--;
        if (ask < 0 || !lines[ask].Trim().TrimEnd('*').EndsWith('?')) return null;
        return (new Question(lines[ask].Trim().Trim('*').Trim(), [.. options.Select(m => m.Groups[2].Value)], false), string.Join('\n', lines[..ask]).TrimEnd());
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*\**([A-Fa-f])[\).:]\**\s+(.+?)\s*$")]
    private static partial System.Text.RegularExpressions.Regex LetterOption();

    [System.Text.RegularExpressions.GeneratedRegex(@"```powershell-admin[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex AdminBlocks();

    [System.Text.RegularExpressions.GeneratedRegex(@"```tasks[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex TaskBlocks();

    // The answer stays readable; thinking, code, sources and images go into collapsible sections under it.
    // New text since the last paint gets a mark; each mark fades from clear to solid over Fade.Millis, so words appear like ChatGPT's instead of popping in.
    private static Fade? FadeFor(Reveal reveal, string text, RichTextBox rich)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var same = 0;
        while (same < Math.Min(text.Length, reveal.Rendered.Length) && text[same] == reveal.Rendered[same]) same++;
        reveal.Marks.RemoveAll(m => m.At >= same);
        if (text.Length > same) reveal.Marks.Add((same, now));
        reveal.Rendered = text;
        double Age(long ticks) => Math.Min(1, (now - ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Fade.Millis);
        while (reveal.Marks.Count > 0 && Age(reveal.Marks[0].Ticks) >= 1) reveal.Marks.RemoveAt(0);
        if (reveal.Marks.Count == 0 || rich.Foreground is not SolidColorBrush color) return null;
        return new Fade(reveal.Marks.Select(m => m.At).ToArray(), reveal.Marks.Select(m => Age(m.Ticks)).ToArray(), color.Color);
    }

    private void ShowAnswer(TextBox content, string raw, Reveal? reveal = null, bool human = false)
    {
        if (!human) raw = WorkspaceSession.DisplayReply(raw);
        // While a reply streams, an opened code fence is held back until it closes, so raw backticks never flash and then jump into a card.
        if (reveal is not null && raw.Split("```").Length % 2 == 0) raw = raw[..raw.LastIndexOf("```", StringComparison.Ordinal)];
        var plan = ReadPlan(raw);
        if (plan is not null) raw = "";
        var code = new List<(string Language, string Body)>();
        var inlined = new HashSet<int>(); // blocks shown in place as copy boxes; the rest keep the collapsed Code section
        var images = new List<(string Alt, Uri Source)>();
        var sources = new List<(string Title, Uri Url)>();
        Question? question = null;
        var admin = new List<string>();
        (string Text, string Status)[]? tasks = null;
        var visible = MemoryBlocks().Replace(TextSafety.Answer(raw), "");
        var answer = TaskBlocks().Replace(human ? visible : VisibleReply(visible), match =>
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(match.Groups[1].Value);
                tasks = json.RootElement.EnumerateArray().Take(20)
                    .Select(x => (x.GetProperty("text").GetString() ?? "", x.TryGetProperty("status", out var s) ? s.GetString() ?? "pending" : "pending")).ToArray();
                return "";
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { return match.Value; }
        });
        var cards = new List<RichCard>();
        answer = CardBlocks().Replace(answer, match => { var found = ReadCards(match.Groups[1].Value); if (found.Length == 0) return match.Value; cards.AddRange(found); return ""; });
        var visuals = new List<Visual>();
        answer = ReadVisuals(answer, visuals);
        var learned = reveal is null ? MemoryFacts(TextSafety.Answer(raw)) : [];
        answer = AdminBlocks().Replace(answer, match =>
        {
            admin.Add(match.Groups[1].Value.Trim());
            return "";
        });
        var text = Questions().Replace(answer, match =>
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(match.Groups[1].Value);
                var root = json.RootElement;
                var options = root.TryGetProperty("options", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? list.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(x => x.Length > 0).Take(6).ToArray() : [];
                question = new(root.GetProperty("question").GetString() ?? "", options, root.TryGetProperty("multi", out var multi) && multi.ValueKind == System.Text.Json.JsonValueKind.True);
                return "";
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { return match.Value; }
        }).TrimEnd();
        if (!human && question is null && reveal is null && PlainChoices(text) is { } plain) (question, text) = plain;
        text = CodeBlocks().Replace(text, match =>
        {
            var body = match.Groups[2].Value.Trim();
            // A link fenced as code is still a link: show it as a source, not a collapsed "[code 1]" card.
            if (!body.Contains('\n') && Uri.TryCreate(body, UriKind.Absolute, out var link) && link.Scheme is "http" or "https") return body;
            code.Add((match.Groups[1].Value, match.Groups[2].Value.TrimEnd()));
            return $"[code {code.Count}]";
        });
        text = Images().Replace(text, match =>
        {
            var source = match.Groups[2].Value;
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "file") || uri.IsFile && (uri.IsUnc || uri.Host.Length > 0)) // a file link to another computer would offer it this Windows sign-in
                return match.Value;
            images.Add((match.Groups[1].Value, uri));
            return $"[image {images.Count}]";
        });
        var displayed = Links().Replace(text, match =>
        {
            var url = match.Groups[2].Success ? match.Groups[2].Value : match.Value.TrimEnd('.', ',', ';', ':');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return match.Value;
            var label = match.Groups[1].Success ? match.Groups[1].Value : uri.Host.Replace("www.", "");
            var index = sources.FindIndex(x => x.Url.AbsoluteUri == uri.AbsoluteUri);
            if (index < 0)
            {
                sources.Add((label, uri));
                index = sources.Count - 1;
            }
            return match.Groups[2].Success ? $"{label} [{index + 1}]" : $"{label} [{index + 1}]{match.Value[url.Length..]}";
        });
        // Do not tear down and recreate the document for a withheld fence or reasoning token.
        if (reveal is not null && displayed == content.Text) return;
        content.Text = displayed;
        content.Visibility = Visibility.Collapsed; // the TextBox keeps the plain text; the rich view below shows it formatted
        if (content.Tag is RichTextBox rich)
        {
            // Inline code sits on a faint tint of the text colour, so it stays readable on any bubble (the fixed dark chip hid dark text on the blue one).
            var codeChip = rich.Foreground is SolidColorBrush ink ? new SolidColorBrush(Color.FromArgb(0x26, ink.Color.R, ink.Color.G, ink.Color.B)) : (Brush)FindResource("Control");
            rich.Document = Markdown.Render(content.Text, codeChip, reveal is null || !Motion.On ? null : FadeFor(reveal, content.Text, rich), sources: sources, openSource: OpenSource);
            if (reveal is null) rich.Document.SubstituteGlyphs(); // color emoji from the system Segoe UI Emoji font, like Grok
            rich.Visibility = content.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            // Build buttons, images, file previews and questions once, on the final event.
            if (reveal is not null) return;
            // A fenced block on its own line shows where it was written, as a box with a Copy button, like Claude and ChatGPT.
            foreach (var para in rich.Document.Blocks.OfType<System.Windows.Documents.Paragraph>().ToArray())
                if (System.Text.RegularExpressions.Regex.Match(new System.Windows.Documents.TextRange(para.ContentStart, para.ContentEnd).Text.Trim(), @"^\[code (\d+)\]$") is { Success: true } at
                    && int.TryParse(at.Groups[1].Value, out var n) && n >= 1 && n <= code.Count && inlined.Add(n - 1))
                {
                    rich.Document.Blocks.InsertBefore(para, new System.Windows.Documents.BlockUIContainer(CopyBox(code[n - 1].Language, code[n - 1].Body)) { Margin = new Thickness(0, 6, 0, 6) });
                    rich.Document.Blocks.Remove(para);
                }
        }

        var card = (Panel)content.Parent;
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string == "work-plan").ToArray()) card.Children.Remove(old);
        if (plan is not null) card.Children.Add(WorkPlanCard(plan));
        var open = card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string == "details").SelectMany(x => ((Panel)(x is Border { Child: Panel inside } ? inside : x)).Children.OfType<FrameworkElement>())
            .Where(x => x.Visibility == Visibility.Visible && x.Tag is string).Select(x => (string)x.Tag).ToHashSet();
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string == "details").ToArray())
            card.Children.Remove(old);
        var details = new StackPanel { Tag = "details", Margin = new Thickness(0, content.Text.Length > 0 ? 10 : 0, 0, 0) };

        if (TextSafety.Thinking(raw) is { Length: > 0 } thinking)
            AddSection(details, "thinking", "Thinking", $"{thinking.Split(' ', '\n').Length} words", open,
                new TextBox { Text = thinking, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = (Brush)FindResource("Muted"),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        for (var i = 0; i < code.Count; i++)
        {
            if (inlined.Contains(i)) continue;
            var (language, body) = code[i];
            AddSection(details, $"code{i}", $"Code {i + 1}", $"{(language.Length > 0 ? language + " · " : "")}{body.Split('\n').Length} line{(body.Contains('\n') ? "s" : "")}", open,
                new TextBox { Text = body, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(12, 10, 12, 10),
                    Background = (Brush)FindResource("Canvas"), BorderThickness = new Thickness(0), MaxHeight = 360,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }
        if (sources.Count > 0)
        {
            var list = new StackPanel();
            for (var i = 0; i < sources.Count; i++)
                list.Children.Add(SourceRow(i + 1, sources[i].Title, sources[i].Url));
            AddSection(details, "sources", "Sources", sources.Count.ToString(), open, list);
        }
        if (images.Count > 0)
        {
            var strip = new WrapPanel();
            foreach (var (alt, source) in images)
            {
              UIElement? Picture()
              {
                var picture = new BitmapImage();
                try
                {
                    picture.BeginInit();
                    picture.UriSource = source;
                    picture.DecodePixelWidth = 480;
                    picture.CacheOption = BitmapCacheOption.OnLoad;
                    picture.EndInit();
                }
                // A reply can point at a local picture that is missing or is not an image. Skip it; the saved chat must still open.
                catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or System.Net.WebException) { return null; }
                var image = new Image { Source = picture, MaxHeight = 220, MaxWidth = 320, Stretch = Stretch.Uniform, ToolTip = alt.Length > 0 ? alt : source.ToString() };
                System.Windows.Automation.AutomationProperties.SetName(image, alt.Length > 0 ? alt : "Image");
                return new Border { Child = image, CornerRadius = new CornerRadius(8), ClipToBounds = true, Margin = new Thickness(0, 0, 8, 8) };
              }
                if (source.IsFile) { if (Picture() is { } local) strip.Children.Add(local); continue; }
                // A web picture loads only on a click: the address is written by the model, so fetching it unasked could carry chat text to any site a page told it to name.
                var show = new Button { Content = "Show image from " + source.Host, Style = (Style)FindResource("QuietButton"), ToolTip = source.ToString(), Margin = new Thickness(0, 0, 8, 8) };
                show.Click += (_, _) => { var at = strip.Children.IndexOf(show); if (at >= 0 && Picture() is { } loaded) { strip.Children.RemoveAt(at); strip.Children.Insert(at, loaded); } };
                strip.Children.Add(show);
            }
            AddSection(details, "images", "Images", images.Count.ToString(), open, strip);
        }
        // In your own bubble the sections sit on the normal surface: their text is in theme colors, which a solid bubble would hide.
        if (details.Children.Count > 0)
            card.Children.Add(content.Tag is RichTextBox own && own.Resources.Contains("Mint")
                ? new Border { Tag = "details", Child = details, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 0, 10, 6), Margin = new Thickness(0, 10, 0, 0), Background = (Brush)FindResource("Control") }
                : details);
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string == "question").ToArray())
            card.Children.Remove(old);
        if (question is { Text.Length: > 0 })
            card.Children.Add(QuestionCard(question));
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string is "admin" or "tasks").ToArray())
            card.Children.Remove(old);
        if (tasks is { Length: > 0 })
            card.Children.Insert(card.Children.IndexOf((UIElement?)(content.Tag as RichTextBox) ?? content) + 1, TaskList(tasks));
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => x.Tag as string is "rich-cards" or "learned").ToArray())
            card.Children.Remove(old);
        if (cards.Count > 0)
            card.Children.Insert(card.Children.IndexOf((UIElement?)(content.Tag as RichTextBox) ?? content) + 1, CardsPanel(cards.Take(12).ToArray()));
        // Previews are built once the reply is final, so streaming does not start a web view per update.
        if (reveal is null && !card.Children.OfType<FrameworkElement>().Any(x => x.Tag as string == "visuals"))
            foreach (var visual in visuals.AsEnumerable().Reverse())
                card.Children.Insert(card.Children.IndexOf((UIElement?)(content.Tag as RichTextBox) ?? content) + 1, VisualPanel(visual));
        foreach (var command in admin.Where(x => x.Length > 0))
            card.Children.Add(AdminCard(command));
        if (learned.Length > 0)
            card.Children.Add(LearnedCard(learned));
        AddFileCards(card, raw);
    }

    private Border TaskList((string Text, string Status)[] tasks)
    {
        var list = new StackPanel();
        list.Children.Add(new TextBlock { Text = "Suggested steps", FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text"), Margin = new Thickness(0, 0, 0, 4) });
        int index = 0;
        foreach (var (text, _) in tasks)
            list.Children.Add(new TextBlock { Text = $"{++index}.  {text}", TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 3, 0, 3) });
        return new Border { Tag = "tasks", Child = list, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(14),
            Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1) };
    }

    // Admin commands never run on their own: the user reads the exact script, clicks, and approves Windows UAC.
    private Border AdminCard(string command)
    {
        var body = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 7,0 L 14,3 14,8 C 14,12 11,15 7,16 C 3,15 0,12 0,8 L 0,3 Z"), Stroke = (Brush)FindResource("Mint"), StrokeThickness = 1.4, Width = 14, Height = 16, Margin = new Thickness(0, 0, 10, 0) });
        head.Children.Add(new TextBlock { Text = "Administrator command", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(head);
        body.Children.Add(new TextBox { Text = command, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(12, 10, 12, 10),
            Background = (Brush)FindResource("Canvas"), BorderThickness = new Thickness(0), MaxHeight = 260, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(new TextBlock { Text = "Runs in an elevated PowerShell only after you approve the Windows prompt. Read it first.", Foreground = (Brush)FindResource("Muted"),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        var status = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var run = new Button { Content = "Run as administrator", BorderBrush = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Mint"), Background = Brushes.Transparent, Margin = new Thickness(0) };
        var output = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(12, 10, 12, 10), Visibility = Visibility.Collapsed,
            Background = (Brush)FindResource("Canvas"), BorderThickness = new Thickness(0), MaxHeight = 260, Margin = new Thickness(0, 10, 0, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var share = new Button { Content = "Send output to agent", Style = (Style)FindResource("QuietButton"), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(run);
        actions.Children.Add(status);
        body.Children.Add(actions);
        body.Children.Add(output);
        body.Children.Add(share);
        var exitCode = 0;
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            status.Text = "Waiting for Windows approval…";
            try
            {
                (exitCode, var text) = await AdminShell.RunAsync(command, Path.Combine(data, "admin"));
                output.Text = text.Length > 0 ? text : "(no output)";
                output.Visibility = share.Visibility = Visibility.Visible;
                status.Text = exitCode == 0 ? "Finished" : $"Finished with exit code {exitCode}";
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { status.Text = "Cancelled at the Windows prompt"; }
            catch (Exception ex) { status.Text = ex.Message; }
            run.IsEnabled = true;
        };
        share.Click += (_, _) =>
        {
            Prompt.Text = $"Output of the administrator command (exit code {exitCode}):\n```\n{TextSafety.Clean(output.Text)}\n```";
            Prompt.Focus();
            Prompt.CaretIndex = Prompt.Text.Length;
        };
        return new Border { Tag = "admin", Child = body, MinWidth = 380, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(14),
            BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), Background = (Brush)FindResource("Control") };
    }

    private Border? lastQuestion;

    // An answered card keeps the question, marks your choice and drops the inputs.
    private void MarkAnswered(Border card, string answer)
    {
        if (card.Child is not StackPanel body) return;
        foreach (var child in body.Children.OfType<FrameworkElement>().ToArray())
        {
            if (child is Button choice)
            {
                choice.IsHitTestVisible = false; choice.Focusable = false;
                var chosen = answer.Split("; ").Contains(System.Windows.Automation.AutomationProperties.GetName(choice));
                choice.Opacity = chosen ? 1 : 0.45;
                if (chosen) { choice.BorderBrush = (Brush)FindResource("Mint"); choice.BorderThickness = new Thickness(2); }
            }
            else if (child is CheckBox or DockPanel or TextBlock { Tag: "not-sent" }) body.Children.Remove(child);
        }
        if (!body.Children.OfType<Button>().Any(b => b.Opacity == 1))
            body.Children.Add(new TextBlock { Text = "You answered: " + answer, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 6, 0, 0) }.Themed(TextBlock.ForegroundProperty, "Muted"));
        card.BorderBrush = (Brush)FindResource("Line");
        lastQuestion = null;
    }

    private Border QuestionCard(Question question)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = question.Text, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var fresh = new CheckBox { Content = "Fresh context (skip chat history)", FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
            ToolTip = "Send only the question and your answer, without earlier messages, so the agent is not steered by them." };
        var picked = new List<CheckBox>();
        void Send(string answer)
        {
            if (answer.Trim().Length == 0) return;
            if (!ReferenceEquals(body.Parent, lastQuestion)) return;
            AnswerQuestion(question.Text, answer.Trim(), fresh.IsChecked == true);
        }
        foreach (var option in question.Options)
        {
            if (question.Multi)
            {
                var box = new CheckBox { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 0, 0, 6) };
                picked.Add(box);
                body.Children.Add(box);
                continue;
            }
            var choice = LetterChoice(Array.IndexOf(question.Options, option), option);
            System.Windows.Automation.AutomationProperties.SetName(choice, option);
            choice.Click += (_, _) => Send(option);
            body.Children.Add(choice);
        }
        var own = new TextBox { MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(10, 0, 10, 0), TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        var field = new Border { CornerRadius = new CornerRadius(18), Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1) };
        own.GotKeyboardFocus += (_, _) => field.BorderBrush = (Brush)FindResource("Mint");
        own.LostKeyboardFocus += (_, _) => field.BorderBrush = (Brush)FindResource("Line");
        System.Windows.Automation.AutomationProperties.SetName(own, "Your own answer");
        var hint = new TextBlock { Text = question.Multi ? "Anything to add? (optional)" : question.Options.Length == 0 ? "Type your answer…" : "Or type your own answer…", Foreground = (Brush)FindResource("Muted"),
            Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        void Hint() => hint.Visibility = own.Text.Length == 0 && !own.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
        own.TextChanged += (_, _) => Hint();
        own.GotKeyboardFocus += (_, _) => Hint();
        own.LostKeyboardFocus += (_, _) => Hint();
        var send = new Button { Style = (Style)FindResource("SendButton"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, ToolTip = "Send answer" };
        System.Windows.Automation.AutomationProperties.SetName(send, "Send answer");
        string Compose() => string.Join("; ", picked.Where(x => x.IsChecked == true).Select(x => ((TextBlock)x.Content).Text).Append(own.Text.Trim()).Where(x => x.Length > 0));
        send.Click += (_, _) => Send(Compose());
        own.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
            e.Handled = true;
            Send(Compose());
        };
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(send, Dock.Right);
        row.Children.Add(send);
        field.Child = new Grid { Children = { own, hint } };
        row.Children.Add(field);
        body.Children.Add(row);
        body.Children.Add(fresh);
        if (lastQuestion is { } previous) previous.IsEnabled = false;
        return lastQuestion = new Border { Tag = "question", Child = body, MinWidth = 240, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(14),
            BorderBrush = (Brush)FindResource("Mint"), BorderThickness = new Thickness(1), Background = (Brush)FindResource("Control") };
    }

    private Border CopyBox(string language, string body)
    {
        var copy = new Button { Content = "Copy", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 2, 10, 2), MinHeight = 26, FontSize = 12 };
        System.Windows.Automation.AutomationProperties.SetName(copy, "Copy " + (language.Length > 0 ? language : "text"));
        copy.Click += async (_, _) =>
        {
            try { Clipboard.SetText(body); } catch (System.Runtime.InteropServices.COMException) { copy.Content = "Try again"; return; } // another app holds the clipboard
            copy.Content = "Copied"; await Task.Delay(1500); copy.Content = "Copy";
        };
        var top = new DockPanel { Margin = new Thickness(12, 4, 4, 0) };
        DockPanel.SetDock(copy, Dock.Right); top.Children.Add(copy);
        top.Children.Add(new TextBlock { Text = language, FontSize = 12, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center });
        var text = new TextBox { Text = body, IsReadOnly = true, TextWrapping = language.Length == 0 ? TextWrapping.Wrap : TextWrapping.NoWrap, // prose like lyrics wraps; code scrolls
            FontFamily = language.Length == 0 ? FontFamily : new FontFamily("Cascadia Mono, Consolas"), FontSize = language.Length == 0 ? ChatSize : 12, Padding = new Thickness(12, 4, 12, 10),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var box = new StackPanel(); box.Children.Add(top); box.Children.Add(text);
        return new Border { Child = box, Background = (Brush)FindResource("Canvas"), CornerRadius = new CornerRadius(8) };
    }

    private void AddSection(Panel details, string key, string title, string summary, HashSet<string> open, UIElement body)
    {
        var holder = new Border { Child = body, Tag = key, Margin = new Thickness(22, 4, 0, 8), Visibility = open.Contains(key) ? Visibility.Visible : Visibility.Collapsed };
        var chevron = new TextBlock { Text = holder.Visibility == Visibility.Visible ? "⌄" : "›", Width = 14, Foreground = (Brush)FindResource("Muted"), FontSize = 13 };
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(chevron);
        header.Children.Add(new TextBlock { Text = title, FontSize = 13, Foreground = (Brush)FindResource("Text") });
        header.Children.Add(new TextBlock { Text = summary, FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8, 1, 0, 0) });
        var toggle = new Button { Content = header, Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 4, 8, 4), MinHeight = 28, Margin = new Thickness(0) };
        System.Windows.Automation.AutomationProperties.SetName(toggle, $"{title}, {summary}");
        toggle.Click += (_, _) =>
        {
            holder.Visibility = holder.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            chevron.Text = holder.Visibility == Visibility.Visible ? "⌄" : "›";
        };
        details.Children.Add(toggle);
        details.Children.Add(holder);
    }

    private Button SourceRow(int number, string title, Uri url)
    {
        var line = new DockPanel();
        line.Children.Add(new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = (Brush)FindResource("Control"), Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock { Text = number.ToString(), FontSize = 11, Foreground = (Brush)FindResource("Mint"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold, FontSize = 13 });
        text.Children.Add(new TextBlock { Text = (url.Host.Replace("www.", "") + url.AbsolutePath).TrimEnd('/'), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
        line.Children.Add(text);
        var row = new Button { Content = line, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 6, 10, 6), ToolTip = url.AbsoluteUri };
        System.Windows.Automation.AutomationProperties.SetName(row, $"Open source {number}: {title}");
        row.Click += (_, _) => OpenSource(url);
        return row;
    }

    private void OpenSource(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http")) return;
        try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { ComposerStatus.Text = ex.Message; }
    }

    // A reply bubble stays hidden until it has answer text; the thinking indicator covers the wait.
    private void ShowWhenText(TextBox content)
    {
        var card = (Panel)content.Parent;
        var empty = content.Text.Length == 0 && card.Children.Count == 3 && ((Panel)card.Children[2]).Children.Count == 0;
        ((UIElement)((FrameworkElement)card.Parent).Parent).Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (empty) return;
        if (content.Tag is RichTextBox { Visibility: Visibility.Visible } rich)
        {
            // Do not repeatedly shrink and grow a wrapping paragraph while words arrive.
            if (card.Parent is Border { Padding.Left: 0 } reply) rich.Width = Math.Max(40, reply.MaxWidth - 4);
            else if (typing.ContainsKey(content) && content.Text.Length > 100) { rich.Width = 966; rich.MaxWidth = BubbleText; }
            else HugRich(rich);
        }
        else Hug(content);
    }

    private void HugRich(RichTextBox rich)
    {
        // Only plain paragraphs shrink; lists, tables and code keep the full width they need.
        if (!rich.Document.Blocks.All(b => b is System.Windows.Documents.Paragraph)) { rich.ClearValue(FrameworkElement.WidthProperty); return; }
        var plain = new System.Windows.Documents.TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text.Trim();
        if (plain.Length == 0) return;
        var text = Measured(plain, rich, FontWeights.SemiBold);
        rich.Document.PageWidth = double.NaN;
        rich.Document.PagePadding = new Thickness(0);
        rich.MaxWidth = BubbleText;
        rich.Width = Math.Ceiling(text.Width) + 12;
        rich.HorizontalAlignment = HorizontalAlignment.Left;
    }

    // A short message gets a short bubble: the text box is sized to its wrapped text instead of stretching to the maximum width.
    private void Hug(TextBox content)
    {
        if (content.Text.Length == 0) return;
        content.MaxWidth = BubbleText;
        content.Width = Math.Ceiling(Measured(content.Text, content, content.FontWeight).Width) + 12;
        content.HorizontalAlignment = HorizontalAlignment.Left;
    }

    // Measures the way the screen draws: the app uses Display text formatting, whose pixel-snapped glyphs are wider than the default
    // Ideal mode, so an Ideal measurement came up short and "hello" wrapped as "hell" + "o".
    private FormattedText Measured(string text, Control box, FontWeight weight) => new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
        new Typeface(box.FontFamily, box.FontStyle, weight, box.FontStretch), box.FontSize, Brushes.Black, null, TextOptions.GetTextFormattingMode(box),
        VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxTextWidth = 966 }; // maximum bubble width minus padding

    internal const double ChatSize = 15;   // one size and one font for every message
    private double bubbleMax = 520;
    private double ReplyWidth => Math.Min(940, Math.Max(80, ConversationContent.MaxWidth - 12));
    private double BubbleText => Math.Max(40, bubbleMax - 34);

    private TextBox RenderEntry(Entry entry)
    {
        WelcomePanel.Visibility = Visibility.Collapsed;
        var human = entry.Author == "You";
        var shared = project?.Team is { Length: > 0 };
        var mine = human && (shared && entry.Origin is { Length: > 0 }
            ? entry.Origin == machine : entry.Sender is null || entry.Sender == settings.UserName);
        if (mine && entry.Answer && lastQuestion is { } asked) { MarkAnswered(asked, AnswerOf(entry.Text) ?? entry.Text); return new TextBox(); } // no bubble: the card shows it
        if (mine && entry.At is not null && lastQuestion is { } superseded) // a temporary send preview must not retire the question
        {
            superseded.IsEnabled = false;
            lastQuestion = null;
        }
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 16), HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (human)
            row.Children.Add(HumanHeader(entry, mine));
        else
            row.Children.Add(CopyOnDoubleClick(new TextBlock { Text = DisplayAuthor(entry.Author), FontSize = 12, MaxWidth = bubbleMax, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) }.Themed(TextBlock.ForegroundProperty, "Muted"), t => t.Text));
        if (!human && entry.Checklist is { Length: > 0 } checklist) row.Children.Add(ChecklistCard(checklist));
        if (!human && entry.Checklist is not { Length: > 0 } && entry.Steps is { Length: > 0 } steps) row.Children.Add(StepSummary(steps));
        if (!human && entry.Author.Contains("Ollama", StringComparison.OrdinalIgnoreCase) &&
            entry.Steps is not { Length: > 0 } && entry.Attachments.Length == 0 && WorkspaceSession.SimulatedReceipt(entry.Text))
        {
            var warning = new TextBlock { Text = "Unverified output    /    No recorded tool step or attachment for this reply.",
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = bubbleMax };
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var banner = new Border { Child = warning, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 2, 0, 10), Background = new SolidColorBrush(Color.FromArgb(42, 242, 165, 53)) };
            row.Children.Add(banner);
        }
        var card = new StackPanel();
        var content = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = ChatSize,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0) };
        TextBlock.SetLineHeight(content, ChatSize * 1.5);
        // Preserve personal colors and distinguish other people and named agents in shared conversations.
        var custom = mine ? Appearance.Parse(settings.UserBubble) : Appearance.Parse(settings.AgentBubble);
        if (shared && !mine)
        {
            if (human) custom = Appearance.ParticipantBubble(entry.Sender is { Length: > 0 } name ? name : entry.Origin ?? "Participant");
            else if (custom is null && entry.Author.Contains(" · "))
                custom = Appearance.ParticipantBubble("agent:" + entry.Author.Split(" · ", 2)[0]);
        }
        Brush? bubble = custom is { } own ? new SolidColorBrush(own) : null;
        if (custom is { } fixedColor) content.Foreground = Appearance.ReadableOn(fixedColor);
        else content.SetResourceReference(Control.ForegroundProperty, mine ? "BubbleText" : "Text");
        card.Children.Add(content);
        var rich = new RichTextBox { IsReadOnly = true, IsDocumentEnabled = true, FontSize = ChatSize, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(0), Visibility = Visibility.Collapsed, Focusable = true };
        System.Windows.Documents.Block.SetLineHeight(rich, ChatSize * 1.5);
        content.Tag = rich;
        CopyOnDoubleClick(content, t => t.Text);
        CopyOnDoubleClick(rich, r => new System.Windows.Documents.TextRange(r.Document.ContentStart, r.Document.ContentEnd).Text);
        card.Children.Add(rich);
        var files = new WrapPanel();
        foreach (var attachment in entry.Attachments)
            files.Children.Add(AttachmentButton(attachment, !human && entry.Attachments.Length == 1 && attachment.IsImage));
        card.Children.Add(files);
        var openReply = !human && custom is null && !Appearance.IsGrok(ShownTheme); // Grok Bot puts replies in a bubble too
        var bubbleBox = new Border { Child = card, Tag = content, MaxWidth = openReply ? ReplyWidth : bubbleMax,
            Padding = openReply ? new Thickness(0, 4, 0, 4) : new Thickness(16, 12, 16, 12),
            Background = bubble, BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(mine && !Appearance.IsGrok(ShownTheme) ? 22 : 18), HorizontalAlignment = row.HorizontalAlignment };
        if (bubble is null && !openReply) bubbleBox.SetResourceReference(Border.BackgroundProperty, mine ? "Bubble" : "Control");
        // Formatted replies use the rich box; it must follow the same live text color, or a theme switch left dark text on a dark bubble.
        if (custom is { } richColor) rich.Foreground = Appearance.ReadableOn(richColor); else rich.SetResourceReference(Control.ForegroundProperty, mine ? "BubbleText" : "Text");
        if (mine && custom is null) rich.Resources["Mint"] = FindResource("BubbleLink"); // links use the accent, which can be the bubble itself
        // Copy, reply and the rest sit under the bubble and appear on hover or keyboard focus.
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = row.HorizontalAlignment, Margin = new Thickness(8, 2, 8, 0), Opacity = 0 };
        actions.Children.Add(MessageActions(entry));
        if (entry.At is { } sentAt) actions.Children.Add(new TextBlock { Text = Ago(sentAt), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) }.Themed(TextBlock.ForegroundProperty, "Muted"));
        if (!human) actions.Children.Add(EntryToolbar(row, entry, content));
        var line = new StackPanel { HorizontalAlignment = row.HorizontalAlignment };
        line.Children.Add(bubbleBox); line.Children.Add(actions);
        // Hover anywhere on a message to see exactly when it was sent, like Claude.
        if (entry.At is { } at) System.Windows.Controls.ToolTipService.SetToolTip(bubbleBox, at.ToLocalTime().ToString("MMM d, yyyy, h:mm tt"));
        row.Children.Add(line);
        void Show() => actions.Opacity = row.IsMouseOver || row.IsKeyboardFocusWithin ? 1 : 0;
        row.MouseEnter += (_, _) => Show();
        row.MouseLeave += (_, _) => Show();
        row.IsKeyboardFocusWithinChanged += (_, _) => Show();
        Conversation.Children.Add(row);
        ShowAnswer(content, entry.Text, human: human);
        ShowWhenText(content);
        AttachPlanCard(entry, card);
        return content;
    }

    // "Trevor Rice · 8:32 AM", with the day added when it was not today.
    internal static string Header(Entry entry)
    {
        var name = entry.Sender ?? "You";
        if (entry.At is not { } at) return name;
        var local = at.ToLocalTime();
        return $"{name} · {(local.Date == DateTime.Today ? "" : local.ToString("MMM d") + ", ")}{local:h:mm tt}";
    }

    private System.Speech.Synthesis.SpeechSynthesizer? speech;

    // Appears under an agent reply on hover or keyboard focus: copy, run again, pin, read aloud, quote into the composer, and when it was sent.
    private StackPanel EntryToolbar(StackPanel row, Entry entry, TextBox content)
    {
        var current = entry;
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        Button Tool(string path, string tip, Action act, bool active = false) => ActionButton(path, tip, act, active);
        string Text() => content.Text.Length > 0 ? content.Text : current.Text;
        bar.Children.Add(Tool("M4,12 A8,8 0 0 1 18,6 M18,2 V6 H14 M20,12 A8,8 0 0 1 6,18 M6,22 V18 H10", "Run this prompt again", () =>
        {
            var index = entries.FindIndex(e => ReferenceEquals(e, current) || e == current);
            var asked = entries.Take(Math.Max(index, 0)).LastOrDefault(e => e.Author == "You");
            if (asked is null || activeRun is not null) { ComposerStatus.Text = activeRun is not null ? "A run is already in progress." : "No earlier prompt to run again."; return; }
            Prompt.Text = asked.Text;
            Submit(this, new RoutedEventArgs());
        }));
        if (ComfyUi.Read(current) is { } prompts)
            bar.Children.Add(Tool("M4,20 L5,15 L16,4 L20,8 L9,19 Z M13,7 L17,11", "Edit the prompts and make it again", () => EditImagePrompts(prompts)));
        Button? pin = null;
        void PinIcon() => pin!.Content = Tool("M12,16 V22 M8,3 H16 L15,10 L18,13 H6 L9,10 Z", "", () => { }, current.Pinned).Content;
        pin = Tool("M12,16 V22 M8,3 H16 L15,10 L18,13 H6 L9,10 Z", "Pin or unpin", () =>
        {
            var index = entries.FindIndex(e => e == current);
            if (index < 0 || project is null) return;
            current = current with { Pinned = !current.Pinned };
            entries[index] = current;
            SaveEntries();
            PinIcon();
        }, current.Pinned);
        bar.Children.Add(pin);
        if (current.Route is not null)
        {
            Button? up = null, down = null;
            void Rate(int rating)
            {
                var index = entries.FindIndex(e => e == current);
                if (index < 0) return;
                var why = rating < 0 && current.Rating != rating ? AskWhy() : null;
                if (why is null && rating < 0 && current.Rating != rating) return; // closed the box: no rating
                rating = current.Rating == rating ? 0 : rating;
                current = current with { Rating = rating };
                entries[index] = current;
                SaveEntries();
                RateRoute(current.Route!, rating, why);
                up!.Content = Tool(ThumbUp, "", () => { }, rating > 0).Content;
                down!.Content = Tool(ThumbDown, "", () => { }, rating < 0).Content;
            }
            bar.Children.Add(up = Tool(ThumbUp, "Good answer (smart routing uses this)", () => Rate(1), current.Rating > 0));
            bar.Children.Add(down = Tool(ThumbDown, "Bad answer: say why (smart routing uses this)", () => Rate(-1), current.Rating < 0));
        }
        bar.Children.Add(Tool("M4,9 H8 L13,5 V19 L8,15 H4 Z M16,9 A4,4 0 0 1 16,15 M18.5,6 A8,8 0 0 1 18.5,18", "Read aloud (click again to stop)", () =>
        {
            if (speech is { State: System.Speech.Synthesis.SynthesizerState.Speaking }) { speech.SpeakAsyncCancelAll(); return; }
            try { (speech ??= new()).SpeakAsync(Smart.Compact(Text(), false)); }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { ComposerStatus.Text = "No Windows voice is available."; }
        }));
        return bar;
    }

    internal static string Ago(DateTimeOffset? at)
    {
        if (at is not { } time) return "";
        var age = DateTimeOffset.Now - time;
        return age.TotalSeconds < 60 ? "Just now" : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min ago" : age.TotalHours < 24 ? $"{(int)age.TotalHours} h ago" : time.ToLocalTime().ToString("MMM d, h:mm tt");
    }



}
