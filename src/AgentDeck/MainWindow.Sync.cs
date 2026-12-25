using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

public partial class MainWindow
{
    private CliState[] cliStates = [];
    private DispatcherTimer? syncTimer;

    // Looks for Codex and Claude Code on startup and every 15 seconds, so one opened later is picked up without a restart.
    private void StartSync()
    {
        RefreshSync();
        syncTimer = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Background, (_, _) => RefreshSync(), Dispatcher);
    }

    private async void RefreshSync()
    {
        var found = await Task.Run(ExternalCli.Scan);
        if (closed) return;
        var appeared = found.Where(n => n.Running > 0 && !cliStates.Any(o => o.Name == n.Name && o.Running > 0)).Select(n => n.Name).ToArray();
        cliStates = found;
        SyncStatus.Text = "Sync: " + string.Join("\n" + new string(' ', 6), found.Select(x => x.Status));
        if (appeared.Length > 0 && cliStates.Length > 0) Log("Attached to " + string.Join(" and ", appeared) + " (already open). No second copy started.");
    }

    // Lists recent sessions from both tools. Choosing one follows that folder: it is added as a project if new, then selected.
    private void ShowSync(object sender, RoutedEventArgs e)
    {
        var body = new StackPanel { Margin = new Thickness(16) };
        var dialog = new Window { Owner = LiveOwner(this), Title = "Codex and Claude Code on this PC", Width = 640, Height = 520, Background = (Brush)FindResource("Canvas"),
            Foreground = (Brush)FindResource("Text"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = body } };
        foreach (var cli in cliStates)
        {
            body.Children.Add(new TextBlock { Text = cli.Status, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 6) });
            body.Children.Add(new TextBlock { Text = "Sign-in and history stay in their own folders. AgentDeck uses the same installed program and login and never copies credentials.",
                Foreground = (Brush)FindResource("Muted"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            foreach (var session in cli.Recent)
            {
                var row = new Button { Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 2),
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{session.Title}\n{session.Folder}  ·  {Ago(new DateTimeOffset(session.When))}" } };
                row.Click += (_, _) => { FollowFolder(session.Folder); dialog.Close(); };
                body.Children.Add(row);
            }
            if (cli.Recent.Length == 0) body.Children.Add(new TextBlock { Text = "No sessions found.", Foreground = (Brush)FindResource("Muted") });
        }
        dialog.ShowDialog();
    }

    private void FollowFolder(string root)
    {
        if (activeRun is not null || !Directory.Exists(root)) return;
        var project = ProjectFor(root); // the folder's project, not whichever chat happens to use that folder
        if (project is null)
        {
            var name = Path.GetFileName(root.TrimEnd('\\', '/'));
            project = new Project(Guid.NewGuid().ToString("N"), name, root, "General") { ProjectName = name };
            projects.Add(project);
            store.Save("projects", projects);
            RefreshSidebar();
        }
        ProjectsList.SelectedItem = Current(project.Id);
    }
}

// Team projects, who sent what, and per-project settings.
public partial class MainWindow
{
    private string machine = "";
    private DispatcherTimer? teamTimer;

    private void StartTeam()
    {
        machine = store.Load("machine-id", "");
        if (machine.Length == 0) store.Save("machine-id", machine = Guid.NewGuid().ToString("N")[..8]);
        teamTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, async (_, _) =>
        {
            PollTeam();
            await PollMeshAsync();
        }, Dispatcher);
    }

    internal bool IsTeam => project?.Team is { Length: > 0 };

    // Adds who sent it, when, and which PC it came from. Messages typed here always carry the name set in Settings.
    private Entry Stamp(Entry entry)
    {
        if (machine.Length == 0) machine = store.Load("machine-id", "") is { Length: > 0 } id ? id : "local";
        return entry with
        {
            At = entry.At ?? DateTimeOffset.Now, Id = entry.Id ?? Guid.NewGuid().ToString("N"), Origin = entry.Origin ?? machine,
            Sender = entry.Sender ?? (entry.Author == "You" ? settings.UserName : null), Phone = entry.Phone || entry.Author == "You" && FromPhone.Value
        };
    }

    private void SaveEntries(string? projectId = null)
    {
        var id = projectId ?? project?.Id;
        if (id is null) return;
        var list = id == project?.Id ? entries : live.TryGetValue(id, out var chat) ? chat.Entries : null;
        if (list is null) return;
        store.Save($"entries:{id}", list);
        var saved = projects.FirstOrDefault(p => p.Id == id);
        if (saved is null or { Hidden: true }) return; // hidden chats never leave this PC
        if (saved.Team is { } space && IsCloud(space)) PushSpace(space, list);
        else if (saved.Team is { Length: > 0 } folder) // also a chat that finished in the background: teammates must see its reply
        {
            try { TeamChat.Write(folder, machine, list); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Team folder is not writable: " + ex.Message); }
        }
    }

    private bool teamReading;
    private string lastTeamError = "";

    // Read off the UI thread: an offline Windows share takes the whole network timeout to answer.
    private async void PollTeam()
    {
        if (teamReading || project is not { Team: { Length: > 0 } folder } current || IsCloud(folder) || activeRun is not null) return;
        teamReading = true;
        try
        {
            var others = await Task.Run(() => TeamChat.ReadOthers(folder, machine));
            lastTeamError = "";
            if (closed || project?.Id != current.Id || project.Team != folder || activeRun is not null) return;
            if (!TeamChat.Merge(entries, others, Compacted(current.Id))) return;
            store.Save($"entries:{current.Id}", entries);
            RenderAll();
            Log("Team chat updated from the shared folder.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!closed && ex.Message != lastTeamError) Log("Team folder is not readable: " + (lastTeamError = ex.Message));
        }
        finally { teamReading = false; }
    }

    private void RenderAll()
    {
        Conversation.Children.Clear();
        lastQuestion = null;
        liveRow = null;
        WelcomePanel.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var entry in entries) RenderEntry(entry);
        if (project is { } p && live.TryGetValue(p.Id, out var chat))
        {
            if (chat.Row is { } row) Conversation.Children.Add(liveRow = row);
            foreach (var card in chat.PendingCards) { Conversation.Children.Add(card); WelcomePanel.Visibility = Visibility.Collapsed; }
        }
        ConversationScroll.ScrollToEnd();
    }

    // A running chat's row and cards sit outside the window while another chat is open, and come back as they are.
    private DependencyObject[] LiveViews() => live.Values.SelectMany(c => c.PendingCards.Append(c.Row)).OfType<DependencyObject>().ToArray();

    internal void ApplyAppearance() => Appearance.Apply(this, settings.GoingDark ? GoingDark.Theme : settings.Theme, project?.Background, LiveViews()); // Going Dark shows dark; the chosen theme comes back when it is off

    private void ShowProjectSettings(object sender, RoutedEventArgs e)
    {
        if (project is not { } current || activeRun is not null) return;
        var name = new TextBox { Text = current.Name, Margin = new Thickness(0, 4, 0, 12) };
        var cloud = IsCloud(current.Team); // shared online: this dialog leaves that sharing as it is
        var team = new CheckBox { Content = cloud ? "Shared online through your AgentDeck account" : "Team project (shared with other computers)", IsChecked = current.Team is { Length: > 0 }, IsEnabled = !cloud };
        var folder = new TextBox { Text = (cloud ? null : current.Team) ?? current.Root ?? "", Margin = new Thickness(0, 4, 0, 6), IsEnabled = !cloud && team.IsChecked == true };
        var pickFolder = new Button { Content = "Choose shared folder", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = !cloud && team.IsChecked == true };
        team.Click += (_, _) => folder.IsEnabled = pickFolder.IsEnabled = team.IsChecked == true;
        pickFolder.Click += (_, _) =>
        {
            var pick = new Microsoft.Win32.OpenFolderDialog { Title = "Folder that Syncthing shares between your computers" };
            if (pick.ShowDialog(this) == true) folder.Text = pick.FolderName;
        };
        var background = new TextBox { Text = current.Background ?? "", Margin = new Thickness(0, 4, 0, 6) };
        var pickImage = new Button { Content = "Choose picture", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        pickImage.Click += (_, _) =>
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Filter = "Pictures|*.png;*.jpg;*.jpeg;*.bmp;*.webp|All files|*.*" };
            if (pick.ShowDialog(this) == true) background.Text = pick.FileName;
        };
        var save = new Button { Content = "Save project settings", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) };
        var body = new StackPanel { Margin = new Thickness(20) };
        void Note(string text) => body.Children.Add(new TextBlock { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        body.Children.Add(new TextBlock { Text = "Project name" });
        body.Children.Add(name);
        body.Children.Add(team);
        Note("Private projects stay on this PC. A team project keeps its chat in agentdeck-chat inside the shared folder, one file per computer, so Syncthing never hits a conflict.");
        body.Children.Add(folder);
        body.Children.Add(pickFolder);
        body.Children.Add(new TextBlock { Text = "Background picture for this project's window", Margin = new Thickness(0, 14, 0, 0) });
        body.Children.Add(background);
        body.Children.Add(pickImage);
        body.Children.Add(save);
        var dialog = new Window { Owner = LiveOwner(this), Title = "Project settings", Width = 520, SizeToContent = SizeToContent.Height, Background = (Brush)FindResource("Canvas"),
            Foreground = (Brush)FindResource("Text"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body, ResizeMode = ResizeMode.NoResize };
        save.Click += (_, _) =>
        {
            var shared = !cloud && team.IsChecked == true && Directory.Exists(folder.Text.Trim()) ? folder.Text.Trim() : null;
            if (!cloud && team.IsChecked == true && shared is null) { DeckBox.Show(dialog, "Choose an existing folder for the team project.", "Project settings"); return; }
            var image = background.Text.Trim().Length > 0 && File.Exists(background.Text.Trim()) ? background.Text.Trim() : null;
            var updated = current with { Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : current.Name, Team = cloud ? current.Team : shared, Background = image };
            projects[projects.FindIndex(p => p.Id == current.Id)] = updated;
            store.Save("projects", projects);
            project = updated;
            ProjectTitle.Text = updated.Name;
            ProjectsList.Items.Refresh();
            KeepProjectSelected();
            ApplyAppearance();
            if (shared is not null)
            {
                entries = entries.Select(x => Stamp(x)).ToList();
                TeamChat.Merge(entries, TeamChat.ReadOthers(shared, machine), Compacted(current.Id));
                SaveEntries();
                RenderAll();
            }
            dialog.Close();
        };
        dialog.ShowDialog();
    }
}
