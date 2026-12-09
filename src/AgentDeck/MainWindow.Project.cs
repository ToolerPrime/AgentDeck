using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

public partial class MainWindow
{
    private void AttachProjectFile(object sender, RoutedEventArgs e)
    {
        if (project?.Root is not string root)
        {
            ComposerStatus.Text = "Add or configure a project folder first.";
            return;
        }
        var dialog = new OpenFileDialog { Title = "Choose a project text file", InitialDirectory = root };
        if (dialog.ShowDialog(this) != true) return;
        try { ImportFiles([ProjectFiles.VerifyTextFile(root, dialog.FileName)]); }
        catch (Exception ex) { ComposerStatus.Text = ShortError(ex); }
    }

    private void ShowProjectTools(object sender, RoutedEventArgs e)
    {
        if (activeRun is not null) return;
        if (project is not Project selected) return;
        var currentRoot = selected.Root;
        var dialog = new Window { Owner = this, Title = $"{selected.Name} · Project", Width = 800, Height = 595,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MinWidth = 590, MinHeight = 440, Background = (System.Windows.Media.Brush)FindResource("Canvas"), Foreground = (System.Windows.Media.Brush)FindResource("Text") };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var controls = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var choose = new Button { Content = currentRoot is null ? "Choose folder…" : "Change folder…" };
        var review = new Button { Content = "Refresh", IsEnabled = currentRoot is not null };
        var create = new Button { Content = "Create worktree", IsEnabled = false };
        var branches = new ComboBox { Width = 170, Height = 30, Margin = new Thickness(0, 0, 6, 4), Style = (Style)FindResource("DeckComboBox") };
        var open = new Button { Content = "Open worktree", IsEnabled = false };
        var folder = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(choose, Dock.Right);
        folder.Children.Add(choose);
        folder.Children.Add(Caption(currentRoot ?? "No project folder selected."));
        var git = new WrapPanel();
        foreach (var control in new UIElement[] { review, branches, create, open }) git.Children.Add(control);
        foreach (var button in new[] { choose, review, create, open })
            button.Style = (Style)FindResource("QuietButton");
        Section(controls, "Project folder", folder);
        Section(controls, "Git worktrees", git);
        var validation = new TextBox { Width = 260, Height = 30, Margin = new Thickness(0, 0, 6, 4), Text = selected.Validation ?? "",
            ToolTip = "Command workers may run inside their worktree, for example: dotnet test. Leave empty for none." };
        var saveValidation = new Button { Content = "Save", Style = (Style)FindResource("QuietButton") };
        var validationRow = new DockPanel();
        DockPanel.SetDock(saveValidation, Dock.Right);
        validationRow.Children.Add(saveValidation);
        validation.Width = double.NaN;
        validationRow.Children.Add(validation);
        Section(controls, "Validation command", validationRow);
        controls.Children.Add(Caption("Git status and diff"));
        saveValidation.Click += (_, _) =>
        {
            var command = validation.Text.Trim();
            if (command.Length > 0 && MessageBox.Show(dialog, $"Allow local workers to run \"{command}\" inside their worktrees? Build and test commands can execute project code that workers wrote.",
                "Approve validation command", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            var current = projects.First(p => p.Id == selected.Id);
            var next = current with { Validation = command.Length == 0 ? null : command };
            projects[projects.IndexOf(current)] = next;
            store.Save("projects", projects);
            if (project?.Id == next.Id) project = next;
            Log($"Validation command for {next.Name}: {next.Validation ?? "none"}.");
        };
        var output = CodeBox();
        output.Text = currentRoot is null ? "Choose a project folder to see Git status." : "Loading Git status…";
        panel.Children.Add(output);
        dialog.Content = panel;
        string? lastWorktree = null;

        choose.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Choose the project directory" };
            if (picker.ShowDialog(dialog) != true) return;
            var current = projects.First(p => p.Id == selected.Id);
            var next = current with { Root = picker.FolderName };
            projects[projects.IndexOf(current)] = next;
            store.Save("projects", projects);
            ProjectsList.Items.Refresh();
            ProjectsList.SelectedItem = next;
            dialog.Close();
        };
        async Task RefreshAsync()
        {
            if (currentRoot is null) return;
            choose.IsEnabled = review.IsEnabled = create.IsEnabled = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                branches.ItemsSource = await GitWorkspace.BranchesAsync(currentRoot, timeout.Token);
                branches.SelectedIndex = 0;
                output.Text = await GitWorkspace.ReviewAsync(currentRoot, timeout.Token);
                create.IsEnabled = branches.SelectedItem is string;
            }
            catch (Exception ex) { output.Text = ShortError(ex); }
            finally { choose.IsEnabled = review.IsEnabled = true; }
        }
        review.Click += async (_, _) => await RefreshAsync();
        create.Click += async (_, _) =>
        {
            if (currentRoot is null || branches.SelectedItem is not string branch) return;
            if (MessageBox.Show(dialog, $"Create an isolated worktree from {branch}? Git checkout can invoke filters configured in this repository.",
                "Approve Git worktree", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            choose.IsEnabled = review.IsEnabled = create.IsEnabled = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                lastWorktree = await GitWorkspace.CreateAsync(currentRoot, branch, Path.Combine(data, "worktrees"), timeout.Token);
                output.Text = $"Created {lastWorktree}\n\n" + await GitWorkspace.ReviewAsync(lastWorktree, timeout.Token);
                open.IsEnabled = true;
                Log($"Worktree created for {selected.Name}.");
            }
            catch (Exception ex) { output.Text = ShortError(ex); }
            finally { choose.IsEnabled = review.IsEnabled = create.IsEnabled = true; }
        };
        open.Click += (_, _) =>
        {
            if (lastWorktree is null) return;
            var added = new Project(Guid.NewGuid().ToString("N"), $"{selected.Name} / {Path.GetFileName(lastWorktree)[..8]}", lastWorktree, selected.Profile);
            projects.Add(added);
            store.Save("projects", projects);
            ProjectsList.Items.Refresh();
            ProjectsList.SelectedItem = added;
            dialog.Close();
        };
        dialog.Loaded += async (_, _) => await RefreshAsync();
        dialog.ShowDialog();

    }
}
