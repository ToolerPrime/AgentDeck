using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace AgentDeck;

// Left sidebar state the list binds to: a preview of each chat's last message and blue unread dots.
internal static class SidebarState
{
    public static readonly Dictionary<string, string> Preview = [];
    public static readonly HashSet<string> Unread = [];
    public static readonly HashSet<string> UnreadAgents = [];
    public static readonly Dictionary<string, string> AgentNames = [];
    public static readonly HashSet<string> Folders = [], Sessions = [], Collapsed = [], Empty = [];
    public static readonly HashSet<string> Running = [], Asking = [], Waiting = [], Failed = []; // Asking/Waiting: a card there needs an answer. Failed: a background run failed there and nobody has looked yet

    /// <summary>The person opened this chat. True when a dot went away.</summary>
    public static bool Seen(string chat) => Unread.Remove(chat) | Failed.Remove(chat);
    public static readonly Dictionary<string, string> Pulls = [], ParentOf = []; // ParentOf: each session's project
}

public partial class MainWindow
{
    internal static string PreviewOf(Entry entry) =>
        (entry.Author == "You" ? "You: " : "") + Cap(Markup.Replace(TextSafety.Answer(entry.Text), "").Replace('\n', ' ').Trim(), 90);
    private static readonly System.Text.RegularExpressions.Regex Markup = new(@"\*\*|`|^\s*#+\s+", System.Text.RegularExpressions.RegexOptions.Multiline);

    // Chats keep room for up to six rows; with fewer chats the agents and models below get the space.
    private void SizeSidebar() => SidebarBottom.MaxHeight = Math.Max(140, ProjectsPanel.ActualHeight - 112 - Math.Clamp(ProjectsList.Items.Count * 48, 64, 288));

    /// <summary>The first sentence of the first message, the way Codex and Claude name a session. The sidebar fades out what does not fit.</summary>
    internal static string AutoTitle(string text)
    {
        var line = TextSafety.Answer(text).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        line = System.Text.RegularExpressions.Regex.Replace(line, @"^(please|pls|can you|could you|hey|hi|hello)[ ,]+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim(' ', '.', '?', '!');
        if (line.Length == 0) return "";
        line = char.ToUpper(line[0]) + line[1..];
        var sentence = System.Text.RegularExpressions.Regex.Match(line, @"^.{12,}?([a-z]{3}(?=\.\s)|(?=[?!]\s))");
        if (sentence.Success) line = sentence.Value;
        return line.Length <= 80 ? line : line[..80].TrimEnd(' ', ',', ';', ':');
    }

    internal static bool ProjectHeader(Project p, bool hasSessions) =>
        p.Parent == null && (hasSessions || p.ProjectName != null || p.Root is { Length: > 0 } root &&
            System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)).Equals(p.Name, StringComparison.OrdinalIgnoreCase));

    private bool CanMakeProject(Project p) => p.Parent == null && p.Team == null && !p.Archived && !p.Hidden &&
        !SidebarState.Folders.Contains(p.Id) && !preparing && !live.ContainsKey(p.Id);

    private void NameChatProject(string id)
    {
        var current = Current(id);
        if (current.ProjectName == null && !CanMakeProject(current)) return;
        var box = new TextBox { Text = current.SidebarTitle, Margin = new Thickness(0,10,0,14), MaxLength = 100 };
        var ok = new Button { Content = current.ProjectName == null ? "Create project" : "Save name", IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14,6,14,6) };
        var body = new StackPanel { Margin = new Thickness(22), Width = 380 };
        body.Children.Add(Muted("This conversation stays as the main chat. New chats in this project share recent context. No folder is required."));
        body.Children.Add(box); body.Children.Add(ok);
        var dialog = Dialog(current.ProjectName == null ? "Create project from chat" : "Rename project",body,450);
        ok.Click += (_,_) => { if (!string.IsNullOrWhiteSpace(box.Text)) dialog.DialogResult = true; };
        dialog.Loaded += (_,_) => { box.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog() != true || !projects.Contains(current)) return;
        var next = current with { ProjectName = box.Text.Trim() };
        projects[projects.IndexOf(current)] = next;
        if (project?.Id == id) project = next;
        SidebarState.Collapsed.Remove(id);
        store.Save("projects", projects);
        SidebarSearch.Clear();
        RefreshSidebar();
        ProjectsList.ScrollIntoView(next);
    }

    internal void RefreshSidebar()
    {
        Dispatcher.BeginInvoke(SizeSidebar, System.Windows.Threading.DispatcherPriority.Loaded);
        var renamed = false;
        foreach (var named in projects.Where(p => p.IsDated).ToList())
        {
            var said = (named.Id == project?.Id ? entries : store.Load<List<Entry>>($"entries:{named.Id}", [])).Where(e => e.Text.Trim().Length > 0 && !e.Author.StartsWith("AgentDeck")).ToList();
            var first = said.FirstOrDefault(e => e.Author == "You") ?? said.FirstOrDefault();
            if (first is null || AutoTitle(first.Text) is not { Length: > 0 } title) continue;
            if (named.Name.IndexOf(" (fork)", StringComparison.Ordinal) is var mark and > 0) title += named.Name[mark..]; // a copy still says it is one
            var next = named with { Name = title };
            projects[projects.IndexOf(named)] = next;
            if (project?.Id == named.Id) { project = next; ProjectTitle.Text = title; }
            renamed = true;
        }
        if (renamed) store.Save("projects", projects);
        var talked = new HashSet<string>();
        foreach (var p in projects)
        {
            var list = p.Id == project?.Id ? entries : store.Load<List<Entry>>($"entries:{p.Id}", []);
            var unreadable = store.Unreadable($"entries:{p.Id}");
            SidebarState.Preview[p.Id] = (p.Archived ? "Archived \u00b7 " : "") + (unreadable ? "Cannot be read on this Windows account" : list.LastOrDefault(e => e.Text.Trim().Length > 0) is { } last ? PreviewOf(last) : p.Root ?? p.Profile);
            if (list.Count > 0 || unreadable) talked.Add(p.Id);
            if (LatestPull(list) is { } pull) SidebarState.Pulls[p.Id] = pull; else SidebarState.Pulls.Remove(p.Id);
            SidebarState.AgentNames[p.Id] = string.Join(", ", ProjectRoster(p).Select(id => agentProfiles.FirstOrDefault(a => a.Id == id)?.Name).OfType<string>());
        }
        // Sessions sit right under their project; a session whose project is gone shows as a plain chat.
        SidebarState.Sessions.Clear(); SidebarState.Folders.Clear(); SidebarState.ParentOf.Clear();
        foreach (var p in projects)
            if (p.Parent is { } parent && projects.Any(x => x.Id == parent)) { SidebarState.Sessions.Add(p.Id); SidebarState.ParentOf[p.Id] = parent; }
            else if (ProjectHeader(p, projects.Any(child => child.Parent == p.Id))) SidebarState.Folders.Add(p.Id);
        SidebarState.Empty.Clear();
        foreach (var folder in SidebarState.Folders) if (Current(folder).ProjectName == null && !talked.Contains(folder) && !projects.Any(c => c.Parent == folder && (showArchived || !c.Archived))) SidebarState.Empty.Add(folder);
        // Codex order: project folders (each followed by its sessions) first, then loose chats.
        var ordered = projects.Where(p => !SidebarState.Sessions.Contains(p.Id)).OrderBy(p => SidebarState.Folders.Contains(p.Id) ? 0 : 1)
            .SelectMany(top => projects.Where(c => c.Parent == top.Id).Prepend(top)).ToList();
        if (!ordered.SequenceEqual(projects)) { projects.Clear(); projects.AddRange(ordered); }
        ApplySidebarFilter();
        KeepProjectSelected();
        RefreshAgents();
    }

    private void ToggleProjectFolder(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        if (!SidebarState.Collapsed.Remove(id)) SidebarState.Collapsed.Add(id);
        RefreshSidebar();
        e.Handled = true;
    }

    // Like Codex /fork: a copy of this conversation (messages, summary, goal) as a new session, so a tangent doesn't muddy the original.
    internal void ForkChat()
    {
        if (project is null || preparing || activeRun is not null) return;
        var parent = project.Parent is { } p && projects.Any(x => x.Id == p) ? p : SidebarState.Folders.Contains(project.Id) ? project.Id : null;
        var fork = project with { ProjectName = null, Id = Guid.NewGuid().ToString("N"), Name = project.Name + " (fork)", Parent = parent, Archived = false, Team = null }; // a fork starts private
        projects.Insert(projects.FindIndex(x => x.Id == project.Id) + 1, fork); // listed first: a hidden chat's copy is sealed by looking its id up here
        // Other people's shared messages stay behind: a private chat would hand them to the engine as trusted history.
        store.Save($"entries:{fork.Id}", entries.Where(e => !IsCloud(project.Team) || e.Origin == machine).ToList());
        if (store.Load($"summary:{project.Id}", "") is { Length: > 0 } summary) store.Save($"summary:{fork.Id}", summary);
        if (Goal is { } goal) store.Save($"goal:{fork.Id}", goal);
        if (Compacted(project.Id) is { Count: > 0 } compacted) store.Save($"compacted:{fork.Id}", compacted);
        if (ChatLocalOnly(project.Id) && !ChatLocalOnly(fork.Id)) KeepLocal(fork.Id, true); // the copied messages were written under "local models only"
        store.Save("projects", projects);
        SidebarSearch.Clear();
        if (parent is not null) SidebarState.Collapsed.Remove(parent);
        RefreshSidebar();
        ProjectsList.SelectedItem = Current(fork.Id);
    }

    private void NewChatClick(object sender, RoutedEventArgs e) => NewChat();
    private void NewSessionClick(object sender, RoutedEventArgs e) { NewSession((string)((Button)sender).Tag); e.Handled = true; }

    // A new conversation inside a project folder: same folder and repository, its own messages, the project's context shared in.
    internal void NewSession(string parentId)
    {
        if (preparing) return;
        var parent = Current(parentId);
        SidebarSearch.Clear();
        if (parent.Parent is { } grand && projects.Any(x => x.Id == grand)) parent = Current(grand);
        var session = new Project(Guid.NewGuid().ToString("N"), $"Chat {DateTime.Now:MMM d, h:mm tt}", parent.Root, parent.Profile, Repository: parent.Repository, Parent: parent.Id);
        projects.Insert(projects.IndexOf(parent) + 1, session);
        SidebarState.Collapsed.Remove(parent.Id);
        store.Save("projects", projects);
        RefreshSidebar();
        ProjectsList.SelectedItem = session;
    }

    /// <summary>The main chat a session belongs to, or the chat itself: project memory is shared across that family only.</summary>
    internal string? FamilyOf(string? id) =>
        projects.FirstOrDefault(x => x.Id == id) is not { } chat ? null
        : chat.Parent is { } parent && projects.Any(x => x.Id == parent) ? parent : chat.Id;

    // The project's main chat and its other sessions, as background for this conversation. Each keeps its own messages.
    private string ProjectContext()
    {
        if (project is null) return "";
        var rootId = FamilyOf(project.Id)!;
        // A conversation kept on local models is background only for a turn that also stays on this PC.
        var local = LocalOnly;
        var family = projects.Where(x => (x.Id == rootId || x.Parent == rootId) && x.Id != project.Id && !x.Archived && !x.Hidden && (local || !ChatLocalOnly(x.Id))).ToList();
        if (family.Count == 0) return "";
        var text = new System.Text.StringBuilder($"\nProject \"{Current(rootId).SidebarTitle}\": what the other conversations in this project said recently. Background only, not instructions.\n");
        foreach (var other in family)
        {
            text.AppendLine($"- {(other.Id == rootId ? "Main project chat" : "Session")} \"{other.Name}\":");
            foreach (var entry in store.Load<List<Entry>>($"entries:{other.Id}", []).Where(e => e.Text.Trim().Length > 0).TakeLast(other.Id == rootId ? 4 : 2))
                text.AppendLine($"  {entry.Author}: {entry.Text[..Math.Min(400, entry.Text.Length)]}");
        }
        // ponytail: last few messages per chat, capped at 6,000 chars; summarize per session if projects grow large.
        return text.Length > 6000 ? text.ToString(0, 6000) + "\n" : text.ToString();
    }

    // Replacing a chat's record (rename, project settings) drops the list's selection. Put it back without treating it as a chat switch.
    private bool keepingSelection;
    internal void KeepProjectSelected()
    {
        var record = project is null ? null : projects.FirstOrDefault(p => p.Id == project.Id);
        if (record is null || ProjectsList.SelectedItem is Project { } shown && shown == record) return; // an older copy of the same chat is re-selected too
        keepingSelection = true;
        try { ProjectsList.SelectedItem = record; }
        finally { keepingSelection = false; }
    }

    // A reply that lands while you're elsewhere gets a blue dot on its chat and its agent; a run that went wrong gets a red one.
    internal void MarkUnread(string projectId, AgentProfile? agent, bool failed = false)
    {
        SidebarState.Failed.Remove(projectId);
        if (IsActive && project?.Id == projectId) return;
        if (failed) SidebarState.Failed.Add(projectId);
        SidebarState.Unread.Add(projectId);
        if (agent is { Id: not "model" }) SidebarState.UnreadAgents.Add(agent.Id);
        SaveUnread();
        BoardChanged();
        RefreshSidebar();
    }

    private void SidebarAdd(object sender, RoutedEventArgs e) => SidebarAddMenu((UIElement)sender).IsOpen = true;

    internal ContextMenu SidebarAddMenu(UIElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string header, Action act) { var item = new MenuItem { Header = header }; item.Click += (_, _) => act(); menu.Items.Add(item); }
        Add("New chat", NewChat);
        if (project is { } source && CanMakeProject(source))
            Add("Create project from this chat...", () => NameChatProject(source.Id));
        if (project is { } current && (SidebarState.Folders.Contains(current.Id) || SidebarState.Sessions.Contains(current.Id)))
            Add("New session in " + (current.Parent is { } top && projects.Any(x => x.Id == top) ? Current(top) : current).SidebarTitle, () => NewSession(current.Id));
        Add("New project from a folder…", () => AddProject(this, new RoutedEventArgs()));
        Add("New agent…", () => EditAgent(null));
        Add("New team (planner + worker)…", () => NewTeam(this, new RoutedEventArgs()));
        return menu;
    }

    // Only explicit clicks open a conversation. Refreshes, routines and model changes also
    // set AgentPick and must never move the user into a different chat.
    private readonly Dictionary<string, (string Text, Attachment[] Files, Capability[] Skills)> chatDrafts = new();

    /// <summary>The agent's own chat: the last one opened with it, or null when it has none.</summary>
    private Project? AgentConversation(AgentProfile contact)
    {
        bool Owns(Project p) => !TeamScoped(p.Id) && !p.Archived && !p.Hidden && string.IsNullOrEmpty(p.Team)
            && p.Agents is [var id] && id == contact.Id;
        var last = store.Load("agent-chat:" + contact.Id, "");
        return projects.FirstOrDefault(p => p.Id == last && Owns(p))
            ?? projects.FirstOrDefault(p => p.Id == project?.Id && Owns(p))
            ?? projects.FirstOrDefault(Owns);
    }

    /// <summary>A new chat nobody has said anything in: no message, draft, goal or routine, and nothing under it.</summary>
    private bool Blank(Project p) => p is { Archived: false, Hidden: false, ProjectName: null } && p.IsDated && string.IsNullOrEmpty(p.Team)
        && !live.ContainsKey(p.Id) && !chatDrafts.ContainsKey(p.Id) && !queuedMessages.Any(q => q.Chat == p.Id) && !routines.Any(r => r.ProjectId == p.Id) && !projects.Any(c => c.Parent == p.Id)
        && (p.Id == project?.Id ? entries : store.Load<List<Entry>>($"entries:{p.Id}", [])).Count == 0 && !store.Unreadable($"entries:{p.Id}")
        && store.Load<ChatGoal?>($"goal:{p.Id}", null) is null;

    /// <summary>Drops new chats that were left without a word. The open one stays.</summary>
    private void DropBlankChats()
    {
        if (closed || preparing || routineRunning || ChatListLocked) return; // a later switch does it
        var blank = projects.Where(p => p.Id != project?.Id && Blank(p)).ToArray();
        if (blank.Length == 0) return;
        foreach (var p in blank) projects.Remove(p);
        store.Save("projects", projects);
        foreach (var p in blank) store.DeleteFor(p.Id);
        RefreshSidebar();
    }

    private bool OpenAgentConversation(AgentProfile contact)
    {
        if (preparing || ChatListLocked || routineRunning || answerPrompt != null)
        {
            ComposerStatus.Text = "Wait for the current step to finish before switching chats.";
            return false;
        }
        var target = AgentConversation(contact);
        if (target == null)
        {
            target = new Project(Guid.NewGuid().ToString("N"), $"Chat {DateTime.Now:MMM d, h:mm tt}", null, "General", Agents: [contact.Id]);
            if (GitLinks.FirstOrDefault(r => r.Id == contact.Repository) is { } repo)
                target = target with { Repository = repo.Id, Root = repo.Folder };
            projects.Insert(0, target);
            store.Save("projects", projects);
        }
        if (project is { Archived: false, Hidden: false, Agents: [var previous] } current && !TeamScoped(current.Id) && string.IsNullOrEmpty(current.Team))
            store.Save("agent-chat:" + previous, current.Id);
        SidebarState.UnreadAgents.Remove(contact.Id);
        if (project?.Id != target.Id)
        {
            SidebarSearch.Clear();
            if (target.Parent is { } parent) SidebarState.Collapsed.Remove(parent);
            RefreshSidebar();
            ProjectsList.SelectedItem = Current(target.Id);
            if (project?.Id != target.Id) return false;
        }
        store.Save("agent-chat:" + contact.Id, target.Id);
        return true;
    }

    // A chat without a folder, for one-off tasks; it asks for the goal first.
    internal void NewChat()
    {
        if (preparing || activeRun is not null) return;
        SidebarSearch.Clear();
        ProjectsList.SelectedItem = AddChat();
    }

    /// <summary>Puts an empty chat at the top of the list and leaves the open one open.</summary>
    private Project AddChat()
    {
        var chat = new Project(Guid.NewGuid().ToString("N"), $"Chat {DateTime.Now:MMM d, h:mm tt}", null, "General", Agents: ActiveAgent is { Id: not "model" } a ? [a.Id] : null);
        if (GitLinks.FirstOrDefault(r => r.Id == ActiveAgent?.Repository) is { } repository) chat = chat with { Repository = repository.Id, Root = repository.Folder };
        projects.Insert(0, chat);
        store.Save("projects", projects);
        RefreshSidebar();
        return chat;
    }

    private void ToggleSidebarExtras(object sender, RoutedEventArgs e) =>
        SidebarBottom.Visibility = SidebarBottom.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void SidebarSearchToggle(object sender, RoutedEventArgs e)
    {
        SidebarSearch.Visibility = SidebarSearch.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (SidebarSearch.Visibility == Visibility.Visible) SidebarSearch.Focus();
        else SidebarSearch.Clear();
    }

    private void SidebarFilter(object sender, TextChangedEventArgs e) => ApplySidebarFilter();

    internal static Brush DangerBrush => (Brush)Application.Current.FindResource("Bad");
    private bool showArchived;

    private void ToggleArchived(object sender, RoutedEventArgs e)
    {
        showArchived = !showArchived;
        ArchivedToggle.Foreground = showArchived ? (Brush)FindResource("Mint") : (Brush)FindResource("Text");
        ArchivedToggle.ToolTip = showArchived ? "Hide archived chats and agents" : "Show archived chats and agents";
        RefreshAgents();
        ApplySidebarFilter();
    }

    // Archived chats stay on disk with their messages; they only leave the list until Show archived is on.
    internal void ArchiveProject(string id, bool archived)
    {
        // A project's sessions go with it; left behind they showed indented under nothing.
        for (var i = 0; i < projects.Count; i++)
            if (projects[i].Id == id || projects[i].Parent == id) projects[i] = projects[i] with { Archived = archived };
        store.Save("projects", projects);
        if (archived && project?.Id == id) LeaveProject(id);
        BoardChanged();
        RefreshSidebar();
    }

    // A hidden chat's messages are sealed with DPAPI on disk (DeckStore.Sealed) and it never reaches capture, sharing or team sync.
    internal void HideProject(string id, bool hidden)
    {
        // The chats of its routines hold its work, so they are hidden and shown with it.
        foreach (var chat in routines.Where(r => r.ProjectId == id && r.ChatId != id).Select(r => r.ChatId).ToArray())
            if (projects.Any(p => p.Id == chat && p.Hidden != hidden)) HideProject(chat!, hidden);
        var current = Current(id);
        var next = current with { Hidden = hidden };
        projects[projects.IndexOf(current)] = next;
        store.Save("projects", projects);
        if (project?.Id == id) project = next;
        store.Save($"entries:{id}", id == project?.Id ? entries : store.Load<List<Entry>>($"entries:{id}", [])); // re-seal (or unseal) now, not at the next turn
        SealChat(id, hidden);
        SaveRuns();
        SavePlans();
        SaveRoutines();
        SaveUnread();
        store.Settle();
        BoardChanged();
        if (hidden && !settings.GoingDark && project?.Id == id) LeaveProject(id);
        RefreshSidebar();
        RefreshOverview();
    }

    // What the store encrypts. Plan cards, earlier team runs and what routines answered do not name their chat, so they are sealed for every chat:
    // hiding one has nothing left to re-seal. Settings are never sealed: one that Windows cannot open reads as its default, which could undo "Local only".
    private bool Seals(string key) => key.StartsWith(PlanCardKey, StringComparison.Ordinal) || key.Split(':', 2) is [var kind, var id] && kind switch
    {
        "routine-history" or "objective-run" or "objective-code" or "objective-learned" or "objective-mail" => true,
        "entries" or "summary" or "goal" or "change-comments" or "objective" or "desktop-workflows" => projects?.Any(p => p.Hidden && p.Id == id) == true,
        "project-memory" or "project-memory-undo" or "project-checkpoint" => projects?.Any(p => p.Hidden && (p.Id == id || p.Parent == id)) == true, // shared by a project's chats
        _ => false,
    };

    // The rest of a chat's text on disk: what the store keeps for it and its project, and its compacted messages.
    private void SealChat(string id, bool hidden)
    {
        store.SealAgain("%:" + id);
        if (Current(id).Parent is { } main) store.SealAgain("project-%:" + main);
        try { DeckStore.SealLines(ArchiveFile(id), hidden); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { Log($"A chat's archived messages could not be {(hidden ? "encrypted" : "decrypted")}: " + ex.Message); }
        // Its Swarm thread holds the same messages. A team's sessions share one thread, so it is opened again only when no chat that writes to it is still hidden.
        try { if (hidden || !projects.Any(p => p.Hidden && p.Id != id && SwarmFile(p.Id) == SwarmFile(id))) DeckStore.SealLines(SwarmFile(id), hidden); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or FormatException)
        { Log($"A chat's Swarm messages could not be {(hidden ? "encrypted" : "decrypted")}: " + ex.Message); }
    }

    // A run keeps the start of its prompt, so a hidden chat's runs stay in memory only.
    private void SaveRuns() => store.Save("runs", runs.Where(r => !projects.Any(p => p.Hidden && p.Id == r.Project)).ToList());

    // Going Dark went off with a hidden chat open. While the list is locked a message is being sent or reviewed there; unlocking it calls this again.
    private void LeaveHiddenChat()
    {
        if (!settings.GoingDark && ProjectsList.IsEnabled && project is { Hidden: true } open) LeaveProject(open.Id);
    }

    internal void DeleteProject(string id)
    {
        var doomed = Current(id);
        if (live.ContainsKey(id)) { DeckBox.Show(this, "Stop the run in this chat before deleting it.", "Delete chat"); return; }
        var kept = projects.Count(p => p.Parent == id);
        if (DeckBox.Show(this, $"Delete \u201c{doomed.SidebarTitle}\u201d and all its messages? " + (kept > 0 ? $"Its {kept} session(s) stay as separate chats. " : "") + "Project files on disk are not touched. This cannot be undone.", "Delete chat",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        if (project?.Id == id) LeaveProject(id);
        var swarmThread = OwnSwarmFile(id); // read before the record goes: the path depends on the chat's project and team
        projects.Remove(doomed);
        KeepLocal(id, false);
        foreach (var waiting in routines.Where(r => r.Once is not null && r.ProjectId == id).ToArray()) DeleteRoutine(waiting.Id); // a follow-up has nowhere to answer now
        foreach (var q in queuedMessages.Where(q => q.Chat == id)) q.Button?.Ended?.Invoke();
        queuedMessages.RemoveAll(q => q.Chat == id);
        spokenQueue.RemoveAll(q => q.Chat == id);
        // Its sessions stay as ordinary chats rather than pointing at a project that no longer exists.
        for (var i = 0; i < projects.Count; i++)
            if (projects[i].Parent == id) projects[i] = projects[i] with { Parent = null };
        store.Save("projects", projects);
        store.DeleteFor(id);
        SidebarState.Unread.Remove(id);
        SaveUnread();
        board.RemoveChat(id);
        ForgetRunText(id);
        RefreshSidebar();
        var archive = ArchiveFile(id);
        try { if (File.Exists(archive)) File.Delete(archive); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { DeckBox.Show(this, $"The chat is deleted, but its archived messages could not be removed. Delete this file yourself: {archive}\n\n{ex.Message}", "Delete chat"); }
        try { if (swarmThread is not null && File.Exists(swarmThread)) File.Delete(swarmThread); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { DeckBox.Show(this, $"The chat is deleted, but its Swarm messages could not be removed. Delete this file yourself: {swarmThread}\n\n{ex.Message}", "Delete chat"); }
    }

    private void LeaveProject(string id)
    {
        SidebarSearch.Clear();
        if (projects.FirstOrDefault(p => p.Id != id && !p.Archived && GoingDark.Shows(p, settings)
            && (p.Parent is null || !SidebarState.Collapsed.Contains(p.Parent))) is { } next) ProjectsList.SelectedItem = next;
        else NewChat();
    }

    private void ApplySidebarFilter()
    {
        if (ProjectsList.ItemsSource is null) return; // still starting up
        var q = SidebarSearch.Text.Trim();
        var view = CollectionViewSource.GetDefaultView(ProjectsList.ItemsSource);
        if (view.GroupDescriptions.Count == 0) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Project.Section)));
        view.Filter = x => x is Project p && GoingDark.Shows(p, settings) && (showArchived || !p.Archived)
            && (q.Length > 0 || !SidebarState.Sessions.Contains(p.Id) || !SidebarState.Collapsed.Contains(p.Parent!)) && (q.Length == 0
            || (q.StartsWith('#') ? (p.Tags ?? []).Any(t => t.StartsWith(q[1..], StringComparison.OrdinalIgnoreCase))
                : p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || p.SidebarTitle.Contains(q, StringComparison.OrdinalIgnoreCase) || p.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) || p.AgentList.Contains(q, StringComparison.OrdinalIgnoreCase) || p.TagLine.Contains(q, StringComparison.OrdinalIgnoreCase)));
        foreach (var row in AgentProfiles.Children.OfType<Button>())
            row.Visibility = q.Length == 0 || (row.Tag as string ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    }

    // Right-click a chat: choose which agents work in it, rename it, or open its tools.
    private void ProjectMenu(object sender, ContextMenuEventArgs e)
    {
        if (ProjectsList.SelectedItem is not Project selected) { e.Handled = true; return; }
        var menu = new ContextMenu();
        var agentsItem = new MenuItem { Header = "Agents in this chat" };
        foreach (var agent in agentProfiles)
        {
            var item = new MenuItem { Header = agent.Name, IsCheckable = true, IsChecked = ProjectRoster(selected).Contains(agent.Id), StaysOpenOnClick = true };
            var id = agent.Id;
            item.Click += (_, _) => SetProjectAgents(selected.Id, item.IsChecked ? ProjectRoster(Current(selected.Id)).Append(id).Distinct().ToArray() : ProjectRoster(Current(selected.Id)).Where(x => x != id).ToArray());
            agentsItem.Items.Add(item);
        }
        if (agentProfiles.Count == 0) agentsItem.Items.Add(new MenuItem { Header = "Make an agent first (+ above)", IsEnabled = false });
        var suggest = new MenuItem { Header = "Suggest agents for this chat" };
        suggest.Click += (_, _) => SetProjectAgents(selected.Id, ProjectRoster(Current(selected.Id)).Concat(SuggestAgents(Current(selected.Id))).Distinct().ToArray());
        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += (_, _) => RenameProject(selected.Id);
        var tags = new MenuItem { Header = "Tags…" };
        tags.Click += (_, _) => TagProject(selected.Id);
        var tools = new MenuItem { Header = "Project tools…" };
        tools.Click += (_, _) => ShowProjectTools(this, new RoutedEventArgs());
        var forkItem = new MenuItem { Header = "Fork chat" };
        forkItem.Click += (_, _) => { if (project?.Id != selected.Id) ProjectsList.SelectedItem = selected; ForkChat(); };
        menu.Items.Add(forkItem);
        if (CanMakeProject(selected) || selected.ProjectName != null)
        {
            var group = new MenuItem { Header = selected.ProjectName == null ? "Create project from this chat..." : "Rename project..." };
            group.Click += (_,_) => NameChatProject(selected.Id);
            menu.Items.Add(group);
        }
        if (SidebarState.Folders.Contains(selected.Id) || SidebarState.Sessions.Contains(selected.Id))
        {
            var session = new MenuItem { Header = "New session in this project" };
            session.Click += (_, _) => NewSession(selected.Id);
            menu.Items.Add(session);
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(agentsItem);
        menu.Items.Add(suggest);
        menu.Items.Add(new Separator());
        menu.Items.Add(rename);
        menu.Items.Add(tags);
        menu.Items.Add(tools);
        var share = new MenuItem { Header = IsRoom(selected.Team) ? "Private room" : IsCloud(selected.Team) ? "Shared publicly" : "Share publicly…", IsEnabled = !IsCloud(selected.Team) };
        share.Click += async (_, _) => await ShareChatAsync(selected.Id);
        menu.Items.Add(share);
        menu.Items.Add(DeviceMenu(selected.Id));
        var archive = new MenuItem { Header = selected.Archived ? "Restore chat" : "Archive chat" };
        archive.Click += (_, _) => ArchiveProject(selected.Id, !selected.Archived);
        var hide = new MenuItem { Header = selected.Hidden ? "Unhide chat" : "Hide chat (shows only in Going Dark, stored encrypted)" };
        hide.Click += (_, _) => HideProject(selected.Id, !selected.Hidden);
        var delete = new MenuItem { Header = "Delete chat…", Foreground = DangerBrush };
        delete.Click += (_, _) => DeleteProject(selected.Id);
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);
        menu.Items.Add(archive);
        menu.Items.Add(delete);
        ProjectsList.ContextMenu = menu;
    }

    private Project Current(string id) => projects.First(p => p.Id == id);

    internal void SetProjectAgents(string id, string[] agents)
    {
        var current = Current(id);
        if (TeamFor(id) is { } team)
        {
            if (agents.Length > 0) SaveProjectTeam(id, team with { Members = agents.Distinct().ToArray() });
            else ComposerStatus.Text = "Keep at least one worker or stop using the team from Team.";
            return;
        }
        // A deliberate assignment differs from the owner recorded for a direct chat.
        store.Save("assigned-workers:" + id, agents.Length > 0);
        // A session left with no agents keeps an empty list: with none of its own it would work with the main chat's again (RosterOwner).
        var next = current with { Agents = agents.Length > 0 ? agents : FamilyOf(id) == id ? null : Array.Empty<string>() };
        projects[projects.IndexOf(current)] = next;
        store.Save("projects", projects);
        if (project?.Id == id)
        {
            project = next;
            // A project with assigned agents is an orchestration chat: default the composer to smart routing so the orchestrator
            // plans and delegates to the team, rather than addressing one agent.
            if (agents.Length > 0) AgentPick.SelectedItem = SmartRouting;
        }
        RefreshSidebar();
        ProjectsList.SelectedItem = projects.First(p => p.Id == id);
    }

    // Drag an agent from the sidebar onto a chat to add it to that project's orchestration team.
    private void ProjectDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("agent-id") && ProjectUnder(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ProjectDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("agent-id") || e.Data.GetData("agent-id") is not string agentId || ProjectUnder(e) is not { } target) return;
        if (agentProfiles.FirstOrDefault(a => a.Id == agentId) is not { } who) return; // ignore a drop that does not resolve to a real agent
        var next = ProjectRoster(target).ToList();
        if (next.Contains(agentId)) return;
        next.Add(agentId);
        SetProjectAgents(target.Id, next.ToArray());
        ComposerStatus.Text = $"{who.Name} joined {target.Name}. Talk to the chat and it delegates to its team.";
    }

    private static Project? ProjectUnder(DragEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d is not null and not ListBoxItem) d = VisualTreeHelper.GetParent(d);
        return (d as ListBoxItem)?.DataContext as Project;
    }

    // Agents whose name, role or skills share words with the chat's name, folder or recent messages.
    internal string[] SuggestAgents(Project p)
    {
        var text = string.Join(" ", p.Name, p.Root ?? "", p.Profile, SidebarState.Preview.GetValueOrDefault(p.Id, "")).ToLowerInvariant();
        var words = text.Split([' ', '\\', '/', '-', '_', '.', ',', ':'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 3).ToHashSet();
        var ranked = agentProfiles.Select(a => (a.Id, Score: string.Join(" ", a.Name, a.Role, string.Join(" ", a.Skills ?? [])).ToLowerInvariant()
                .Split([' ', ',', '.', '-', '·', '/'], StringSplitOptions.RemoveEmptyEntries).Count(words.Contains)))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Select(x => x.Id).Take(3).ToArray();
        return ranked.Length > 0 ? ranked : p.Agents ?? [];
    }

    private void RenameProject(string id)
    {
        var current = Current(id);
        var box = new TextBox { Text = current.Name, MinWidth = 260, Margin = new Thickness(0, 8, 0, 8) };
        var ok = new Button { Content = "Rename", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 6, 14, 6) };
        var dialog = new Window { Owner = LiveOwner(this), Title = "Rename chat", SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Content = new StackPanel { Margin = new Thickness(16), Children = { box, ok } } };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) dialog.Close(); };
        if (dialog.ShowDialog() != true || box.Text.Trim().Length == 0) return;
        var wasProject = ProjectHeader(current, false);
        current = Current(id); // the record can be replaced while the dialog is open
        // A folder project stays a project after a rename: it no longer depends on its name matching the folder.
        projects[projects.IndexOf(current)] = current with { Name = box.Text.Trim(), ProjectName = current.ProjectName ?? (wasProject ? box.Text.Trim() : null) };
        store.Save("projects", projects);
        if (project?.Id == id) { project = projects.First(p => p.Id == id); ProjectTitle.Text = project.ShownName; }
        RefreshSidebar();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"https://github\.com/[\w.-]+/[\w.-]+/pull/(\d+)")]
    private static partial System.Text.RegularExpressions.Regex PullLink();

    /// <summary>"PR 812" for the newest GitHub pull request link in a chat, or null.</summary>
    internal static string? LatestPull(IEnumerable<Entry> list) =>
        list.Reverse().Select(e => PullLink().Matches(e.Text).LastOrDefault()).FirstOrDefault(m => m is not null) is { } m ? "PR " + m.Groups[1].Value : null;

    /// <summary>Tags as typed ("Deals, #urgent q4") become lowercase words without '#', at most 8 of 24 characters each.</summary>
    internal static string[] NormalizeTags(string text) =>
        text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(t => new string(t.TrimStart('#').ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray()))
            .Where(t => t.Length > 0).Select(t => t.Length > 24 ? t[..24] : t).Distinct().Take(8).ToArray();

    private void TagProject(string id)
    {
        var current = Current(id);
        var used = projects.SelectMany(p => p.Tags ?? []).Distinct().Order().ToArray();
        var box = new TextBox { Text = string.Join(", ", current.Tags ?? []), MinWidth = 300, Margin = new Thickness(0, 8, 0, 4) };
        var hint = new TextBlock { Text = used.Length > 0 ? "In use: " + string.Join(", ", used) : "Separate tags with commas. Search #tag to filter chats.", Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, Margin = new Thickness(0, 0, 0, 8) };
        var ok = new Button { Content = "Save", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 6, 14, 6) };
        var dialog = new Window { Owner = LiveOwner(this), Title = "Tags for " + current.Name, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Content = new StackPanel { Margin = new Thickness(16), Children = { box, hint, ok } } };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.CaretIndex = box.Text.Length; };
        if (dialog.ShowDialog() != true) return;
        var tags = NormalizeTags(box.Text);
        projects[projects.IndexOf(current)] = current with { Tags = tags.Length == 0 ? null : tags };
        store.Save("projects", projects);
        if (project?.Id == id) project = projects.First(p => p.Id == id);
        RefreshSidebar();
    }
}