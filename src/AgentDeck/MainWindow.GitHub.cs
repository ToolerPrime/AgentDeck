using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private List<GitHubAccount> GitAccounts => store.Load<List<GitHubAccount>>("github-accounts", []);
    private List<GitHubLink> GitLinks => store.Load<List<GitHubLink>>("github-repositories", []);
    // Logins the person disconnected here: automatic imports leave them out until Import, Sign in or a token connects them again.
    private List<string> GitDisconnected => store.Load<List<string>>("github-disconnected", []);
    private void SaveGitAccount(GitHubAccount account)
    {
        store.Save("github-accounts", GitAccounts.Where(a => !a.Login.Equals(account.Login, StringComparison.OrdinalIgnoreCase)).Append(account).ToList());
        store.Save("github-disconnected", GitDisconnected.Where(l => !l.Equals(account.Login, StringComparison.OrdinalIgnoreCase)).ToList());
    }
    private GitHubLink? ChatRepository => GitLinks.FirstOrDefault(r => r.Id == project?.Repository);

    private async Task ImportGitLoginsAsync(CancellationToken ct)
    {
        if (GitAccounts.Count > 0 || ToolPath.Find("gh") is null) return;
        try { foreach (var saved in await GitHubSync.Import(ct)) if (!GitDisconnected.Contains(saved.Login, StringComparer.OrdinalIgnoreCase)) SaveGitAccount(saved); } catch (InvalidOperationException) { }
    }

    /// <summary>One step from a chat to GitHub, no panel: reuse the gh login on this PC, read the folder's origin remote and link it.
    /// Used when a folder is chosen, when you type "connect to git", and by the GitHub tools when nothing is linked yet.</summary>
    internal async Task<(GitHubLink? Link, string Note)> ConnectChatGitAsync(CancellationToken ct)
    {
        // The chat that asked, which is not always the one on screen: an agent in a background chat calls this too, and the person can switch chats while git runs.
        var id = WorkspaceSession.Current.Value?.ProjectId ?? project?.Id;
        if (projects.FirstOrDefault(p => p.Id == id)?.Root is not { } root) return (null, "This chat has no folder yet. Click the folder chip under the message box, choose the project folder, then say \"connect to git\".");
        await ImportGitLoginsAsync(ct);
        var full = Path.GetFullPath(root);
        var name = Path.GetFileName(full.TrimEnd('\\', '/'));
        if (await GitHubSync.OriginRepo(full, ct) is not { } repoName)
        {
            // Not a checkout itself, but one connected repository lives inside it (a clone made from here): use that one.
            var inside = GitLinks.Where(r => r.Folder.StartsWith(full.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (inside.Length == 1 && activeRun is null && project?.Id == id) { LinkChatRepository(inside[0]); return (inside[0], $"{inside[0].Repo} is connected."); }
            return (null, $"{name} is not a GitHub checkout (it has no github.com origin remote). Open GitHub in the sidebar to clone a repository here.");
        }
        var existing = GitLinks.FirstOrDefault(r => r.Folder.Equals(full, StringComparison.OrdinalIgnoreCase));
        var owner = GitAccounts.FirstOrDefault(a => a.Login.Equals(existing?.Account, StringComparison.OrdinalIgnoreCase))
            ?? GitAccounts.FirstOrDefault(a => repoName.StartsWith(a.Login + "/", StringComparison.OrdinalIgnoreCase)) ?? GitAccounts.FirstOrDefault();
        if (owner is null) return (null, "No GitHub login on this PC yet. Open GitHub in the sidebar and choose Sign in with browser, then say \"connect to git\" again.");
        var link = existing ?? new GitHubLink(Guid.NewGuid().ToString("N"), owner.Login, repoName, full);
        if (existing is null) store.Save("github-repositories", GitLinks.Append(link).ToList());
        if (projects.FirstOrDefault(p => p.Id == id) is { } current && current.Repository != link.Id)
        {
            // Same folder, so only the link changes: safe even while a task runs (the agent's own GitHub tool can call this).
            var next = current with { Repository = link.Id };
            projects[projects.IndexOf(current)] = next;
            store.Save("projects", projects);
            if (project?.Id == id) { project = next; KeepProjectSelected(); RefreshOverview(); }
        }
        return (link, $"{repoName} is connected as {owner.Login}.");
    }

    internal void LinkChatRepository(GitHubLink? link)
    {
        // Block only a live run: changing Root under a running agent is unsafe. `preparing` is the transient submit phase, and the "Choose a project" dialog that first sets a folder runs inside it, so it must be allowed.
        if (project is null || activeRun is not null) throw new InvalidOperationException("Finish the active task before changing this chat's repository.");
        var next = project with { Repository = link?.Id, Root = link?.Folder ?? project.Root };
        projects[projects.FindIndex(p => p.Id == next.Id)] = next;
        store.Save("projects", projects);
        ProjectsList.ItemsSource = null; ProjectsList.ItemsSource = projects; ProjectsList.SelectedItem = next;
        RefreshSidebar(); RefreshOverview();
    }
    private void ShowGitHub(object sender, RoutedEventArgs e)
    {
        SettingsTitle.Text = "GitHub"; SettingsBody.Children.Clear();
        var body = SettingsBody;
        TextBlock Words(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8) };
        ComboBox Pick(string name) { var pick = new ComboBox { Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 8) }; System.Windows.Automation.AutomationProperties.SetName(pick, name); return pick; }
        var status = Words("Choose an account and repository. Account keys are encrypted for your Windows user. Chat history and credentials stay in AgentDeck's local database.");
        var actions = new List<Button>();
        CancellationTokenSource? pending = null;
        var cancel = new Button { Content = "Cancel operation", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        cancel.Click += (_, _) => pending?.Cancel();
        body.Children.Add(status); body.Children.Add(cancel);
        async Task Work(Func<CancellationToken, Task> work)
        {
            if (pending is not null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)); pending = timeout;
            foreach (var action in actions) action.IsEnabled = false;
            foreach (var section in body.Children.OfType<Border>()) section.IsEnabled = false;
            cancel.Visibility = Visibility.Visible;
            status.BringIntoView();
            try { await work(timeout.Token); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = ex is OperationCanceledException ? "Operation canceled or timed out. Check repository status before retrying." : ShortError(ex); }
            finally { pending = null; foreach (var action in actions) action.IsEnabled = true; foreach (var section in body.Children.OfType<Border>()) section.IsEnabled = true; cancel.Visibility = Visibility.Collapsed; }
        }
        Button Action(string label, Func<CancellationToken, Task> handler)
        {
            var button = new Button { Content = label, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 6), HorizontalAlignment = HorizontalAlignment.Left };
            actions.Add(button); button.Click += async (_, _) => await Work(handler); return button;
        }
        WrapPanel Row(params UIElement[] elements) { var row = new WrapPanel(); foreach (var element in elements) row.Children.Add(element); return row; }
        var account = Pick("GitHub account");
        var accountsPill = StatusPill.Make(ConnState.NotConnected, "Not connected", "GitHub");
        accountsPill.Margin = new Thickness(0, 0, 0, 6);
        Action paintButtons = () => { };
        void Accounts(string? login = null)
        {
            var saved = GitAccounts;
            account.ItemsSource = saved; account.SelectedItem = saved.FirstOrDefault(a => a.Login == login) ?? saved.FirstOrDefault();
            StatusPill.Set(accountsPill, saved.Count == 0 ? new ConnStatus(ConnState.NotConnected, "Not connected")
                : new(ConnState.Connected, saved.Count == 1 ? "Connected as " + saved[0].Login : $"{saved.Count} accounts connected"), "GitHub");
            paintButtons();
        }
        Accounts();
        var token = new PasswordBox { MinHeight = 34, Margin = new Thickness(0, 4, 0, 8) }; System.Windows.Automation.AutomationProperties.SetName(token, "GitHub access token");
        var import = Action("Use saved GitHub logins", async ct =>
        {
            status.Text = "Checking saved GitHub CLI accounts…";
            var failed = new List<string>(); var found = await GitHubSync.Import(ct, failed); foreach (var saved in found) SaveGitAccount(saved);
            Accounts(); status.Text = found.Length == 0 ? "No saved GitHub.com accounts found. Sign in or add a token." : $"Connected {found.Length} account(s). Select one to browse repositories.";
            if (failed.Count > 0) status.Text += $" Could not use {string.Join(", ", failed)}; sign in to it again.";
        });
        Func<CancellationToken, Task> afterSignIn = _ => Task.CompletedTask; // set to AutoLink once the repository controls exist
        var signIn = Action("Sign in with browser", async ct =>
        {
            // Already signed in to GitHub on this PC (GitHub CLI): use that, no code to type. A second account still goes through the browser.
            try
            {
                var known = GitAccounts.Select(a => a.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = (await GitHubSync.Import(ct)).Where(a => !known.Contains(a.Login)).ToArray();
                if (fresh.Length > 0)
                {
                    foreach (var saved in fresh) SaveGitAccount(saved);
                    Accounts(fresh[0].Login); status.Text = $"Connected {string.Join(", ", fresh.Select(a => a.Login))} from this PC's GitHub login. No code needed.";
                    await afterSignIn(ct); return;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception) { /* no usable saved login: sign in below */ }
            var start = new ProcessStartInfo(ToolPath.Find("gh") ?? throw new InvalidOperationException("Browser sign-in needs the GitHub CLI (winget install GitHub.cli). Or paste an access token below. GitHub is optional: chats, agents and the second brain work without it."))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST" }) start.Environment.Remove(key);
            foreach (var arg in new[] { "auth", "login", "--hostname", "github.com", "--git-protocol", "https", "--web", "--skip-ssh-key" }) start.ArgumentList.Add(arg);
            using var cli = Process.Start(start) ?? throw new InvalidOperationException("Could not start GitHub sign-in.");
            using var stop = ct.Register(() => { try { if (!cli.HasExited) cli.Kill(true); } catch (InvalidOperationException) { } });
            Window? codeWindow = null;
            using var closeCode = new Disposer(() => codeWindow?.Close());
            cli.StandardInput.Close();
            var output = cli.StandardOutput.ReadToEndAsync(ct);
            status.Text = "Starting GitHub sign-in…";
            // Without a terminal gh never opens the browser: it prints a one-time code and the device URL, then waits. Show the code, copy it, open the page.
            string? code = null;
            while (await cli.StandardError.ReadLineAsync(ct) is { } line)
            {
                if (System.Text.RegularExpressions.Regex.Match(line, @"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b") is { Success: true } found) code = found.Value;
                if (line.Contains("https://github.com/login/device", StringComparison.Ordinal) && code is not null)
                {
                    var copied = TryCopy(code);
                    status.Text = $"Your code: {code}{(copied ? "  (copied)" : "")}\nEnter it on the GitHub page and approve. This screen updates when you finish.";
                    // The browser covers AgentDeck, so the code also sits in a small window that stays on top until sign-in ends.
                    var shown = code;
                    var copy = new Button { Content = "Copy code", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 12, 8, 0) };
                    copy.Click += (_, _) => copy.Content = TryCopy(shown) ? "Copied" : "Copy failed, type it";
                    var open = new Button { Content = "Open GitHub", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 12, 0, 0), IsDefault = true };
                    open.Click += (_, _) => Process.Start(new ProcessStartInfo("https://github.com/login/device") { UseShellExecute = true });
                    codeWindow = new Window
                    {
                        Title = "GitHub sign-in code", Topmost = true, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                        Owner = LiveOwner(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("Panel"),
                        Content = new StackPanel { Margin = new Thickness(24), Children = {
                            new TextBlock { Text = "Type this code on the GitHub page", Foreground = (Brush)FindResource("Muted") },
                            new TextBox { Text = shown, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = (Brush)FindResource("Text"), FontFamily = new FontFamily("Consolas"), FontSize = 34, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                            new TextBlock { Text = (copied ? "It is copied, so you can paste it. " : "Copying did not work, so type it in. ") + "This closes when you finish.", Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 6, 0, 0) },
                            new StackPanel { Orientation = Orientation.Horizontal, Children = { copy, open } } } },
                    };
                    codeWindow.Show();
                    Process.Start(new ProcessStartInfo("https://github.com/login/device") { UseShellExecute = true });
                }
            }
            await cli.WaitForExitAsync(ct); await output;
            if (cli.ExitCode != 0) throw new InvalidOperationException("GitHub sign-in did not complete. Retry or add a token.");
            foreach (var saved in await GitHubSync.Import(ct)) SaveGitAccount(saved);
            Accounts(); status.Text = "GitHub sign-in saved.";
            await afterSignIn(ct);
        });
        var add = Action("Connect token", async ct =>
        {
            var value = token.Password; token.Clear(); var saved = await GitHubSync.Account(value, ct); SaveGitAccount(saved); Accounts(saved.Login); status.Text = "Connected " + saved.Login + ". Load repositories to check repository access.";
        });
        var help = new Button { Content = "Create a GitHub token…", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        help.Click += (_, _) => Process.Start(new ProcessStartInfo("https://github.com/settings/personal-access-tokens/new") { UseShellExecute = true });
        var disconnect = Action("Disconnect account", _ =>
        {
            var owner = account.SelectedItem as GitHubAccount ?? throw new InvalidOperationException("Choose an account first.");
            store.Save("github-accounts", GitAccounts.Where(a => a.Login != owner.Login).ToList()); Accounts();
            store.Save("github-disconnected", GitDisconnected.Append(owner.Login).ToList());
            status.Text = "Disconnected from AgentDeck. Repository links and local files are preserved. GitHub CLI's own login is unchanged."; return Task.CompletedTask;
        });
        paintButtons = () =>
        {
            signIn.Content = GitAccounts.Count == 0 ? "Sign in with browser" : "Add another account";
            disconnect.Visibility = GitAccounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        paintButtons();
        Section(body, "Accounts", accountsPill, Words("Connect personal and work accounts. Each repository keeps its selected account."), account, Row(import, signIn, disconnect),
            new Expander { Header = "Or use an access token", Foreground = (Brush)FindResource("Text"), Content = new StackPanel { Children = { Words("Choose the repositories you need. Contents read permission supports fetch; Contents write is needed to push. To see check results, also allow Actions read and Commit statuses read. Organization SSO may need separate approval."), token, Row(add, help) } } });
        var repo = Pick("GitHub repository");
        var search = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Filter repositories", Margin = new Thickness(0, 4, 0, 8), ToolTip = "Filter loaded repositories" }; System.Windows.Automation.AutomationProperties.SetName(search, "Filter GitHub repositories");
        GitHubRepo[] available = [];
        search.TextChanged += (_, _) => { repo.ItemsSource = available.Where(r => r.FullName.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray(); repo.SelectedIndex = 0; };
        account.SelectionChanged += (_, _) => { available = []; repo.ItemsSource = available; };
        var load = Action("Load repositories", async ct =>
        {
            var owner = account.SelectedItem as GitHubAccount ?? throw new InvalidOperationException("Connect and select an account first.");
            status.Text = "Loading repositories for " + owner.Login + "…"; var found = await GitHubSync.Repos(owner, ct);
            if ((account.SelectedItem as GitHubAccount)?.Login != owner.Login) { status.Text = "Account changed. Load repositories for the selected account."; return; }
            available = found; search.Clear(); repo.ItemsSource = available; repo.SelectedIndex = 0;
            status.Text = $"Loaded {available.Length} repositories. Choose one, then connect an existing checkout or clone a new copy.";
        });
        var folder = new TextBox { Text = project?.Root ?? "", MinHeight = 34, Margin = new Thickness(0, 4, 0, 8) }; System.Windows.Automation.AutomationProperties.SetName(folder, "Local repository folder");
        var browse = Action("Choose folder…", _ => { var dialog = new OpenFolderDialog { Title = "Choose repository root, or a parent folder for a new clone" }; if (dialog.ShowDialog(this) == true) folder.Text = dialog.FolderName; return Task.CompletedTask; });
        var linked = Pick("Connected repository");
        void Links(string? id = null) { linked.ItemsSource = GitLinks; linked.SelectedItem = GitLinks.FirstOrDefault(r => r.Id == (id ?? project?.Repository)) ?? GitLinks.FirstOrDefault(); }
        Links();
        async Task Connect(bool clone, CancellationToken ct)
        {
            var owner = account.SelectedItem as GitHubAccount ?? throw new InvalidOperationException("Choose a GitHub account.");
            var chosen = repo.SelectedItem as GitHubRepo ?? throw new InvalidOperationException("Load and choose a repository first.");
            if (string.IsNullOrWhiteSpace(folder.Text)) throw new InvalidOperationException("Choose a local folder first.");
            var path = Path.GetFullPath(clone ? Path.Combine(folder.Text.Trim(), chosen.FullName.Split('/')[1]) : folder.Text.Trim());
            var link = new GitHubLink(Guid.NewGuid().ToString("N"), owner.Login, chosen.FullName, path);
            status.Text = clone ? "Cloning repository…" : "Checking repository folder…";
            if (clone) await GitHubSync.Clone(link, owner, ct);
            await GitHubSync.State(link, ct);
            var existing = GitLinks.FirstOrDefault(r => r.Folder.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) link = link with { Id = existing.Id };
            store.Save("github-repositories", GitLinks.Where(r => r.Id != link.Id).Append(link).ToList()); Links(link.Id);
            // Connecting from a chat means "use it here": link it unless this chat already has a repository.
            var here = project is not null && project.Repository is null && !preparing && activeRun is null;
            if (here) LinkChatRepository(link);
            status.Text = "Connected " + chosen.FullName + (here ? " and linked it to this chat." : ". Use Link to this chat below to switch this chat to it."); RefreshOverview();
        }
        Section(body, "Add repository", Row(load), Words("Filter loaded repositories"), search, Words("Repository"), repo, Words("Local folder. For a clone, choose its parent; AgentDeck creates a new folder named after the repository."), folder,
            Row(browse, Action("Connect existing folder", ct => Connect(false, ct)), Action("Clone new copy", ct => Connect(true, ct))));
        var syncState = Words("Choose a connected repository to check its branch and local changes.");
        var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(output, "Repository status details");
        var changed = new StackPanel();
        GitCommitReview? reviewed = null; string[] selected = []; string? reviewedFolder = null;
        var message = new TextBox { Tag = "Commit message", MinHeight = 34, Margin = new Thickness(0, 6, 0, 8), ToolTip = "Commit message" }; System.Windows.Automation.AutomationProperties.SetName(message, "Commit message");
        var preview = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 240, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12 };
        System.Windows.Automation.AutomationProperties.SetName(preview, "Selected file changes for commit");
        async Task Inspect(CancellationToken ct)
        {
            reviewed = null; changed.Children.Clear(); preview.Clear();
            var link = linked.SelectedItem as GitHubLink ?? throw new InvalidOperationException("Connect a repository first."); var state = await GitHubSync.State(link, ct); syncState.Text = state.Summary; output.Text = string.Join("\n", state.Dirty);
            foreach (var file in (await GitChanges.ReadAsync(link.Folder, false, ct)).Files)
            {
                var choice = new CheckBox { Content = new TextBlock { Text = file.Status + "  " + file.Path, TextWrapping = TextWrapping.Wrap }, Tag = file.Path, Margin = new Thickness(0, 3, 0, 3) };
                choice.Click += (_, _) => { reviewed = null; preview.Clear(); }; changed.Children.Add(choice);
            }
        }
        linked.SelectionChanged += (_, _) => { reviewed = null; changed.Children.Clear(); preview.Clear(); syncState.Text = "Check status to load this repository's files."; output.Clear(); };
        async Task Sync(string operation, CancellationToken ct)
        {
            var link = linked.SelectedItem as GitHubLink ?? throw new InvalidOperationException("Choose a connected repository.");
            var owner = GitAccounts.FirstOrDefault(a => a.Login == link.Account) ?? throw new InvalidOperationException("Reconnect " + link.Account + " first.");
            status.Text = operation + " in progress…"; var state = await GitHubSync.Sync(link, owner, operation, ct); syncState.Text = state.Summary; output.Text = string.Join("\n", state.Dirty); status.Text = operation + " completed for " + link.Repo + "."; RefreshOverview(); _ = WatchChecksAsync(link);
        }
        var linkChat = Action("Link to this chat", async ct => { var link = linked.SelectedItem as GitHubLink ?? throw new InvalidOperationException("Choose a connected repository."); await GitHubSync.State(link, ct); LinkChatRepository(link); status.Text = "This chat now works in " + link.Folder + "."; });
        Section(body, "Sync and chat", linked, Row(Action("Check status", Inspect), Action("Fetch", ct => Sync("fetch", ct)), Action("Pull safely", ct => Sync("pull", ct)), Action("Push commits", ct => Sync("push", ct))), syncState, output,
            Words("Fetch compares with GitHub. Pull requires a clean checkout and fast-forward history. Push publishes existing commits. Review selected file changes below to make a commit."), Row(linkChat, Action("Unlink this chat", _ => { LinkChatRepository(null); status.Text = "Chat unlinked. Its local folder and files are preserved."; return Task.CompletedTask; })));
        Section(body, "Review and commit", Words("Check status, select files, then review the exact changes. Files are never selected automatically. Commit saves locally; Push commits publishes to GitHub."),
            new ScrollViewer { Content = changed, MaxHeight = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Action("Review selected files", async ct =>
            {
                var link = linked.SelectedItem as GitHubLink ?? throw new InvalidOperationException("Choose a connected repository.");
                selected = changed.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
                reviewed = await GitHubSync.Review(link.Folder, selected, ct); reviewedFolder = link.Folder; preview.Text = reviewed.Diff; status.Text = "Review these changes and enter a commit message."; preview.BringIntoView();
            }), preview, message, Action("Commit reviewed changes", async ct =>
            {
                var link = linked.SelectedItem as GitHubLink ?? throw new InvalidOperationException("Choose a connected repository.");
                if (reviewed is null || reviewedFolder != link.Folder) throw new InvalidOperationException("Review selected files before committing.");
                var commit = await GitHubSync.Commit(link.Folder, selected, reviewed, message.Text, ct); reviewed = null; message.Clear(); await Inspect(ct); status.Text = "Saved commit " + commit + " locally. Push commits when ready to publish.";
            }));
        SettingsPanel.Visibility = Visibility.Visible; Motion.SlideIn(SettingsPanel);

        // Like Codex and Claude Code: reuse the gh login already on this PC and connect the project's own checkout, so Sync works with no setup.
        async Task AutoLink(CancellationToken ct)
        {
            var (link, note) = await ConnectChatGitAsync(ct);
            if (link is null) { if (project?.Root is not null) status.Text = note; return; }
            Links(link.Id);
            await Inspect(ct);
            status.Text = note + " Fetch, Pull and Push below work on it.";
        }
        afterSignIn = AutoLink;
        _ = Work(async ct =>
        {
            if (GitAccounts.Count == 0) status.Text = "Looking for GitHub logins on this PC…";
            await ImportGitLoginsAsync(ct); Accounts();
            if (GitAccounts.Count == 0) { status.Text = "Sign in with browser to connect GitHub."; return; }
            await AutoLink(ct);
        });
    }

    /// <summary>Copies text and says whether it really landed. The clipboard is often held by another app for a moment, and the old code said "copied" either way.</summary>
    internal static bool TryCopy(string text)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try { Clipboard.SetDataObject(text, true); if (Clipboard.GetText() == text) return true; }
            catch (System.Runtime.InteropServices.ExternalException) { }
            Thread.Sleep(60);
        }
        return false;
    }

    private sealed class Disposer(Action done) : IDisposable { public void Dispose() => done(); }
}
