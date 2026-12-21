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
        var dialog = new Window { Owner = LiveOwner(this), Title = $"{selected.Name} · Project", Width = 800, Height = 595,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var controls = new WrapPanel();
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var choose = new Button { Content = "Set project folder" };
        var review = new Button { Content = "Refresh Git review", IsEnabled = currentRoot is not null };
        var create = new Button { Content = "Create worktree", IsEnabled = false };
        var branches = new ComboBox { Width = 170, Height = 30, Margin = new Thickness(0, 0, 6, 4) };
        var open = new Button { Content = "Open new worktree as project", IsEnabled = false };
        foreach (var control in new UIElement[] { choose, review, branches, create, open }) controls.Children.Add(control);
        var validation = new TextBox { Width = 260, Height = 30, Margin = new Thickness(0, 0, 6, 4), Text = selected.Validation ?? "",
            ToolTip = "Command workers may run inside their worktree, for example: dotnet test. Leave empty for none." };
        var saveValidation = new Button { Content = "Save validation command" };
        controls.Children.Add(new TextBlock { Text = "Validation command", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
        controls.Children.Add(validation);
        controls.Children.Add(saveValidation);
        saveValidation.Click += (_, _) =>
        {
            var command = validation.Text.Trim();
            if (command.Length > 0 && DeckBox.Show(dialog, $"Allow local workers to run \"{command}\" inside their worktrees? Build and test commands can execute project code that workers wrote.",
                "Approve validation command", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            var current = projects.First(p => p.Id == selected.Id);
            var next = current with { Validation = command.Length == 0 ? null : command };
            projects[projects.IndexOf(current)] = next;
            store.Save("projects", projects);
            if (project?.Id == next.Id) project = next;
            Log($"Validation command for {next.Name}: {next.Validation ?? "none"}.");
        };
        var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = currentRoot ?? "Choose a folder to enable project and Git tools." };
        panel.Children.Add(output);
        dialog.Content = panel;
        string? lastWorktree = null;

        choose.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Choose the project directory" };
            if (picker.ShowDialog(dialog) != true) return;
            SetChatFolder(picker.FolderName);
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
            if (DeckBox.Show(dialog, $"Create an isolated worktree from {branch}? Git checkout can invoke filters configured in this repository.",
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
            var title = $"{selected.Name} / {Path.GetFileName(lastWorktree)[..8]}";
            var added = new Project(Guid.NewGuid().ToString("N"), title, lastWorktree, selected.Profile) { ProjectName = title }; // the button says "as project"
            projects.Add(added);
            store.Save("projects", projects);
            RefreshSidebar();
            ProjectsList.SelectedItem = Current(added.Id);
            dialog.Close();
        };
        dialog.Loaded += async (_, _) => await RefreshAsync();
        dialog.ShowDialog();

    }
}
