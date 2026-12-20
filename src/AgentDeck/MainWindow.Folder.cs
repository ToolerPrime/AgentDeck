using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace AgentDeck;

// Setting a chat's folder is always your click or your yes; nothing picks a folder for you.
public partial class MainWindow
{
    private readonly HashSet<string> askedFolder = [];

    internal bool ChooseFolder()
    {
        if (project is null) return false;
        if (activeRun is not null) { ComposerStatus.Text = "Stop or finish the running task, then choose a folder."; return false; }
        var picker = new OpenFolderDialog { Title = "Choose the folder this chat works in", InitialDirectory = project.Root };
        if (picker.ShowDialog(this) != true) return false;
        SetChatFolder(picker.FolderName);
        return true;
    }

    /// <summary>Points this chat at a folder and updates the chip at once. It never goes through the list's selection, which a
    /// grouped or filtered sidebar could drop, so the old folder stayed. A new folder's GitHub checkout connects by itself.</summary>
    internal void SetChatFolder(string root)
    {
        if (project is null) return;
        var current = projects.First(p => p.Id == project.Id);
        var next = current with { Root = root, Repository = current.Root == root ? current.Repository : null };
        projects[projects.IndexOf(current)] = next;
        store.Save("projects", projects);
        project = next;
        ProjectsList.Items.Refresh();
        KeepProjectSelected();
        ProjectDetail.Text = $"{next.Profile}  ·  {next.Root}";
        RefreshChips(); RefreshOverview(); RefreshModeHint(); // Full said "Ask mode until you choose a folder" after one was chosen
        if (next.Repository is null) _ = ConnectChatGitAsync(CancellationToken.None);
    }

    private void PickFolder(object sender, RoutedEventArgs e) => ChooseFolder();

    // A task about an existing codebase or GitHub project in a chat with no folder gets one question, once, before the agent starts.
    // Everyday words (file, folder, project, script, build) never ask: "download this to my Downloads folder" must just run.
    internal static readonly Regex NeedsFolder = new(@"\b(github|repo|repository|codebase|branch|commit|pull request|refactor)\b", RegexOptions.IgnoreCase);

    internal static bool RequestsProject(string prompt) =>
        NeedsFolder.IsMatch(Regex.Replace(prompt, @"https?://\S+", "", RegexOptions.IgnoreCase));

    private bool AskForFolder(string prompt)
    {
        if (project is null || project.Root is not null || !RequestsProject(prompt) || !askedFolder.Add(project.Id)) return true;
        if (routineRunning) { ComposerStatus.Text = "Routine needs a project folder. Choose it before the next run."; return false; }
        // One click picks the project: a connected repository, a folder, or GitHub sign-in when nothing is connected yet.
        var links = GitLinks;
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = links.Count > 0 ? "Which project is this about?" : "Connect your project so the agent can read it.", TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(0, 0, 0, 12) });
        var dialog = new Window { Owner = LiveOwner(this), Title = "Choose a project", Content = body, Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var go = true;
        void Choice(string label, Action picked)
        {
            var button = new Button { Content = label, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
            // A choice can be refused (a task is running in this chat): say why instead of crashing the dialog.
            button.Click += (_, _) => { try { picked(); } catch (InvalidOperationException ex) { ComposerStatus.Text = ex.Message; } dialog.Close(); };
            body.Children.Add(button);
        }
        foreach (var link in links) Choice(link.Repo, () => LinkChatRepository(link));
        Choice(links.Count > 0 ? "Connect another GitHub repository…" : "Connect GitHub…", () => { go = false; ShowGitHub(this, new RoutedEventArgs()); });
        Choice("Choose a folder on this PC…", () => ChooseFolder());
        Choice("Continue without a project", () => { });
        dialog.ShowDialog();
        return go;
    }
}
