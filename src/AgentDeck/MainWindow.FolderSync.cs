using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AgentDeck;

public partial class MainWindow
{
    private void ShowFolderSync(object sender, RoutedEventArgs e)
    {
        if (project is not { } current || preparing || activeRun is not null) return;

        string[] choices = ["Shared folder", "Google Drive for desktop", "Dropbox", "Windows share on the composing PC"];
        var saved = store.Load($"folder-sync:{current.Id}", "");
        var provider = new ComboBox { ItemsSource = choices, SelectedIndex = Math.Max(0, Array.IndexOf(choices, saved)) };
        var folder = new TextBox { Text = current.Root ?? "" };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) };
        var team = new CheckBox { Content = "Use this folder for team chat and mesh jobs too", Margin = new Thickness(0, 12, 0, 0), IsEnabled = !IsCloud(current.Team) }; // never replaces online sharing
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var choose = new Button { Content = "Choose folder", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var save = new Button { Content = "Use this folder", Margin = new Thickness(0, 12, 8, 0) };
        var gitHub = new Button { Content = "Open GitHub sync", Margin = new Thickness(0, 12, 0, 0) };
        var body = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = LiveOwner(this), Title = "Project file sync", Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground,
            Content = body
        };

        AutomationProperties.SetName(provider, "Folder sync provider");
        AutomationProperties.SetName(folder, "Working project folder");
        body.Children.Add(new TextBlock { Text = "Folder sync provider" });
        body.Children.Add(provider);
        body.Children.Add(hint);
        body.Children.Add(new TextBlock { Text = "Working project folder" });
        body.Children.Add(folder);
        body.Children.Add(choose);
        body.Children.Add(team);
        body.Children.Add(new WrapPanel { Children = { save, gitHub } });
        body.Children.Add(status);

        void UpdateHint() => hint.Text = provider.SelectedIndex switch
        {
            1 => "Choose the folder maintained by Google Drive for desktop.",
            2 => "Choose the folder maintained by the Dropbox desktop app.",
            3 => "On the composing PC, choose the local project folder. On the other PC, choose the same folder's existing Windows share, such as \\\\HOST\\Project.",
            _ => "Choose the shared project folder, or its local copy in your sync client."
        };
        provider.SelectionChanged += (_, _) => UpdateHint();
        choose.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Choose the working project folder", InitialDirectory = folder.Text };
            if (picker.ShowDialog(dialog) == true) folder.Text = picker.FolderName;
        };
        gitHub.Click += (_, _) =>
        {
            dialog.Close();
            ShowGitHub(this, new RoutedEventArgs());
        };
        save.Click += (_, _) =>
        {
            try
            {
                var path = folder.Text.Trim();
                if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
                    throw new InvalidOperationException("Choose an existing working project folder.");
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (preparing || activeRun is not null || project?.Id != current.Id)
                    throw new InvalidOperationException("Finish the active task before changing this project's folder.");
                var latest = projects.First(p => p.Id == current.Id);
                var updated = latest with
                {
                    Root = path,
                    Repository = string.Equals(path, latest.Root, StringComparison.OrdinalIgnoreCase) ? latest.Repository : null,
                    Team = team.IsChecked == true ? path : latest.Team,
                };
                projects[projects.IndexOf(latest)] = updated;
                store.Save("projects", projects);
                store.Save($"folder-sync:{updated.Id}", choices[provider.SelectedIndex]);
                ProjectsList.ItemsSource = null;
                ProjectsList.ItemsSource = projects;
                ProjectsList.SelectedItem = updated;
                if (team.IsChecked == true)
                {
                    entries = entries.Select(entry => Stamp(entry)).ToList();
                    SaveEntries();
                    RenderAll();
                }
                RefreshSidebar();
                RefreshOverview();
                ComposerStatus.Text = "Working folder saved.";
                dialog.Close();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                status.Text = ShortError(ex);
            }
        };
        UpdateHint();
        dialog.ShowDialog();
    }
}
