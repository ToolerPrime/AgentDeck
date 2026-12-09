using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentDeck;

public partial class MainWindow : Window
{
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
        GitHubConnector.Load(store);
        BrowserTool.Enabled = settings.BrowserAccess;
        projects = store.Load<List<Project>>("projects", [new("general", "General", null, "General")]);
        InitializeComponent();
        InitWorkspace();
        StartCliSync();
        InitializeRuntime();
        RunMode.ItemsSource = RunModes;
        RunMode.SelectedItem = RunModes.Contains(settings.PermissionMode) ? settings.PermissionMode : "Ask";
        LoadAgents();
        ProjectsList.ItemsSource = projects;
        ProjectsList.SelectedItem = projects.FirstOrDefault(p => p.Id == store.Load("selected-project", "general")) ?? projects[0];
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateHealth();
        if (!settings.SetupComplete)
            EditSettings(true);
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProjectsList.SelectedItem is not Project selected)
            return;
        if (project?.Id != selected.Id && settings.ClearBrowserWhenHidden && tools.ContainsKey("Browser"))
        {
            ResetBrowser();
            if (tool == "Browser") ShowTool("Activity", false);
        }
        project = selected;
        ObjectiveTasks.Text = "";
        ProjectTitle.Text = selected.Name;
        ProjectDetail.Text = selected.Root is null ? "No project folder" : Path.GetFileName(Path.TrimEndingDirectorySeparator(selected.Root));
        ProjectDetail.ToolTip = selected.Root;
        store.Save("selected-project", selected.Id);
        entries = store.Load<List<Entry>>($"entries:{selected.Id}", []);
        Conversation.Children.Clear();
        WelcomePanel.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var entry in entries)
            RenderEntry(entry);
        ConversationScroll.ScrollToEnd();
        selectedSkills = [];
        RefreshSkillsLabel();
        draft.Clear();
        Prompt.Clear();
        RefreshDraft();
        RefreshTool();
    }

    private void AddProject(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a development project" };
        if (activeRun is not null || dialog.ShowDialog(this) != true)
            return;
        OpenProjectFolder(dialog.FolderName);
    }

    private void OpenProjectFolder(string root)
    {
        var added = projects.FirstOrDefault(p => string.Equals(p.Root, root, StringComparison.OrdinalIgnoreCase));
        if (added is null)
        {
            added = new Project(Guid.NewGuid().ToString("N"), Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)), root, "General");
            projects.Add(added);
            store.Save("projects", projects);
            ProjectsList.Items.Refresh();
        }
        ProjectsList.SelectedItem = added;
    }

    private void ToggleProjects(object sender, RoutedEventArgs e) => TogglePanel(ProjectsColumn, ProjectsPanel, ProjectsSplitter, 225);
    private void ToggleMonitor(object sender, RoutedEventArgs e)
    {
        var closingBrowser = MonitorPanel.Visibility == Visibility.Visible && tool == "Browser" && settings.ClearBrowserWhenHidden;
        if (closingBrowser) ShowTool("Activity", false);
        TogglePanel(MonitorColumn, MonitorPanel, MonitorSplitter, 330);
    }

    private static void TogglePanel(ColumnDefinition column, UIElement panel, UIElement splitter, double width)
    {
        var visible = panel.Visibility == Visibility.Visible;
        panel.Visibility = splitter.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (visible)
            panel.SetValue(FrameworkElement.TagProperty, column.Width.Value);
        column.Width = new GridLength(visible ? 0 : ((FrameworkElement)panel).Tag as double? ?? width);
    }

    private void ShowSettings(object sender, RoutedEventArgs e) => EditSettings(false);

    private void EditSettings(bool setup)
    {
        SettingsTitle.Text = setup ? "Set up AgentDeck" : "Settings";
        var body = SettingsBody;
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = "Provider credentials stay with their installed CLI. Claude starts paused. Projects and conversations are stored on this PC.",
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, LineHeight = 18, Margin = new Thickness(0, 0, 0, 8) });
        var codex = new CheckBox { Content = "Pause Codex", IsChecked = settings.CodexPaused };
        var claude = new CheckBox { Content = "Pause Claude Code", IsChecked = settings.ClaudePaused };
        var local = new CheckBox { Content = "Pause local models", IsChecked = settings.LocalPaused };
        var credits = new CheckBox { Content = new TextBlock { Text = "I confirmed usage credits are off in Claude Code", TextWrapping = TextWrapping.Wrap }, IsChecked = settings.ClaudeCreditsOff,
            ToolTip = "Check /usage in the Claude Code CLI before enabling AgentDeck runs." };
        var browser = new CheckBox { Content = new TextBlock { Text = "Allow agents to request external Chrome access", TextWrapping = TextWrapping.Wrap },
            IsChecked = settings.BrowserAccess, ToolTip = "Turn on remote debugging once at chrome://inspect/#remote-debugging. Needs Node.js for npx." };
        var clearBrowser = new CheckBox
        {
            Content = "Clear browser session when leaving Browser",
            IsChecked = settings.ClearBrowserWhenHidden,
            ToolTip = "Use private tabs and close them when you change tools, switch projects, or hide the workspace."
        };
        var ggufFolder = new Button { Content = "Open GGUF model folder", ToolTip = "Add a GGUF file here, then refresh local models." };
        ggufFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(LocalInference.ModelDirectory);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LocalInference.ModelDirectory) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(ex.Message, "GGUF model folder");
            }
        };
        Section(body, "Models", codex, claude, credits, local, ggufFolder);
        var handoff = new CheckBox { Content = "Switch providers near usage limits", IsChecked = settings.LimitHandoff };
        var embeddedBrowser = new CheckBox
        {
            Content = "Let agents read the visible browser tab",
            IsChecked = settings.EmbeddedBrowserAccess,
            ToolTip = "Codex and Claude Code can read page text while the Browser tool is open during a run."
        };
        Section(body, "Workspace", embeddedBrowser, browser, clearBrowser, handoff);
        ComboBox Pick(object items, object? selected) => new() { ItemsSource = (System.Collections.IEnumerable)items, SelectedItem = selected,
            Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 12) };
        var vault = WorkspaceButton("Manage credentials", "Open the credential vault");
        vault.Click += (_, _) => EditVault();
        Section(body, "Connections", Caption(GitHubConnector.Configured ? "GitHub · Token saved" : "GitHub · Not configured"), vault);
        var mode = Pick(Coordinator.Modes, settings.Mode);
        var manual = Pick(Enum.GetValues<Agent>(), settings.ManualAgent);
        var model = Pick(roster.Models.Select(x => x.Name).Prepend("Automatic").ToArray(), settings.LocalModel ?? "Automatic");
        model.ItemTemplate = (DataTemplate)FindResource("ModelPickerItem");
        manual.ItemTemplate = (DataTemplate)FindResource("ModelPickerItem");
        var concurrency = Pick(new[] { 1, 2, 3 }, Math.Clamp(settings.ObjectiveConcurrency, 1, 3));
        Section(body, "Routing", new TextBlock { Text = "Routing mode" }, mode, new TextBlock { Text = "Model for the Manual assignment mode" }, manual,
            new TextBlock { Text = "Local model" }, model, new TextBlock { Text = "Orchestrate parallel tasks" }, concurrency);
        var save = new Button { Content = setup ? "Finish setup" : "Save settings", Background = (Brush)FindResource("Mint"),
            Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
        save.Click += (_, _) =>
        {
            if (settings.ClearBrowserWhenHidden != (clearBrowser.IsChecked == true) && tools.ContainsKey("Browser"))
            {
                ResetBrowser();
                if (tool == "Browser") ShowTool("Activity", false);
            }
            settings = settings with { EmbeddedBrowserAccess = embeddedBrowser.IsChecked == true, LimitHandoff = handoff.IsChecked == true, ClearBrowserWhenHidden = clearBrowser.IsChecked == true, CodexPaused = codex.IsChecked == true, ClaudePaused = claude.IsChecked == true, ClaudeCreditsOff = credits.IsChecked == true,
                LocalPaused = local.IsChecked == true, BrowserAccess = browser.IsChecked == true, SetupComplete = true, Mode = mode.SelectedItem as string ?? settings.Mode,
                ObjectiveConcurrency = concurrency.SelectedItem is int count ? count : settings.ObjectiveConcurrency,
                ManualAgent = manual.SelectedItem is Agent choice ? choice : settings.ManualAgent,
                LocalModel = model.SelectedItem is string name ? name == "Automatic" ? null : name : settings.LocalModel };
            store.Save("settings", settings);
            BrowserTool.Enabled = settings.BrowserAccess;
            UpdateEmbeddedBrowserAccess();
            CloseSettings(this, new RoutedEventArgs());
            UpdateHealth();
        };
        body.Children.Add(save);
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        codex.Focus();
    }

    private void EditVault()
    {
        SettingsTitle.Text = "Credential vault";
        var body = SettingsBody;
        body.Children.Clear();
        var back = WorkspaceButton("← Settings", "Return to Settings");
        back.Click += (_, _) => EditSettings(false);
        body.Children.Add(back);
        var status = Caption(GitHubConnector.VaultError ??
            (GitHubConnector.Configured ? "Token saved for Codex and Claude Code." : "No GitHub token saved."));
        status.TextWrapping = TextWrapping.Wrap;
        var password = new PasswordBox
        {
            Background = (Brush)FindResource("Control"), Foreground = (Brush)FindResource("Text"),
            BorderBrush = (Brush)FindResource("Line"), Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 8)
        };
        System.Windows.Automation.AutomationProperties.SetName(password, "GitHub fine-grained personal access token");
        var description = new TextBlock
        {
            Text = "Use a fine-grained token scoped to your repositories with read access to contents, issues, and pull requests.",
            Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap
        };
        var save = WorkspaceButton("Save token", "Save the GitHub credential");
        var remove = WorkspaceButton("Remove", "Remove the saved GitHub token");
        remove.IsEnabled = GitHubConnector.Configured || GitHubConnector.VaultError is not null;
        save.Click += (_, _) => UpdateCredential(password.Password.Trim());
        remove.Click += (_, _) => UpdateCredential(null);
        Section(body, "GitHub · Read only", status, description, password,
            new StackPanel { Orientation = Orientation.Horizontal, Children = { save, remove } });

        void UpdateCredential(string? value)
        {
            try
            {
                GitHubConnector.Save(store, value);
                password.Clear();
                remove.IsEnabled = GitHubConnector.Configured;
                status.Text = value is null ? "GitHub token removed." : "Token saved for new Codex and Claude Code runs.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                status.Text = ShortError(ex);
            }
        }
    }

    private void Section(Panel body, string title, params UIElement[] items)
    {
        body.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource("Muted"), FontSize = 13, Margin = new Thickness(4, 12, 0, 8) });
        var stack = new StackPanel();
        foreach (var item in items)
            stack.Children.Add(item);
        body.Children.Add(new Border { Child = stack, Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12, 16, 8) });
    }

    private void CloseSettings(object sender, RoutedEventArgs e) => SettingsPanel.Visibility = Visibility.Collapsed;

    private void SettingsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        CloseSettings(sender, e);
        e.Handled = true;
    }

    private void RefreshHealth(object sender, RoutedEventArgs e) => UpdateHealth();

    private static string HealthText(string label, string command, bool paused) =>
        $"{label} · {(paused ? "Paused" : ToolPath.Find(command) is null ? "CLI missing" : "CLI found")}";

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
        DropOverlay.Visibility = Visibility.Visible;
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
        ImportFiles(paths);
        e.Handled = true;
    }

    private void ImportFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                draft.Add(Media.Import(path, data));
                ComposerStatus.Text = "";
            }
            catch (Exception ex) { ComposerStatus.Text = ex.Message; break; }
        }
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

    private Button AttachmentButton(Attachment attachment)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new Border { Width = 32, Height = 36, CornerRadius = new CornerRadius(8), Background = (Brush)FindResource("Line"), Margin = new Thickness(0, 0, 12, 0),
            Child = new TextBlock { Text = attachment.IsImage ? "IMG" : "FILE", FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Muted"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = attachment.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 });
        name.Children.Add(new TextBlock { Text = attachment.Detail, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
        label.Children.Add(name);
        var button = new Button { Content = label, ToolTip = attachment.Path, MaxWidth = 300, Padding = new Thickness(10, 8, 14, 8), Margin = new Thickness(0, 8, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(button, attachment.Name);
        if (attachment.IsImage)
            button.Click += (_, _) => ShowImages([attachment]);
        else
            button.Click += (_, _) =>
            {
                try { Process.Start("explorer.exe", $"/select,\"{attachment.Path}\""); }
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
        if (project is null)
            return;
        entries.Add(entry);
        store.Save($"entries:{project.Id}", entries);
        RenderEntry(entry);
        Motion.Enter(Conversation.Children[^1]);
        ConversationScroll.ScrollToEnd();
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

    [System.Text.RegularExpressions.GeneratedRegex(@"```powershell-admin[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex AdminBlocks();

    [System.Text.RegularExpressions.GeneratedRegex(@"```tasks[^\n]*\n([\s\S]*?)```")]
    private static partial System.Text.RegularExpressions.Regex TaskBlocks();

    // The answer stays readable; thinking, code, sources and images go into collapsible sections under it.
    private void ShowAnswer(TextBox content, string raw)
    {
        var code = new List<(string Language, string Body)>();
        var images = new List<(string Alt, Uri Source)>();
        var sources = new List<(string Title, Uri Url)>();
        Question? question = null;
        var admin = new List<string>();
        (string Text, string Status)[]? tasks = null;
        var answer = TaskBlocks().Replace(MemoryBlocks().Replace(TextSafety.Answer(raw), ""), match =>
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
        text = CodeBlocks().Replace(text, match =>
        {
            code.Add((match.Groups[1].Value, match.Groups[2].Value.TrimEnd()));
            return $"[code {code.Count}]";
        });
        text = Images().Replace(text, match =>
        {
            var source = match.Groups[2].Value;
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "file"))
                return match.Value;
            images.Add((match.Groups[1].Value, uri));
            return $"[image {images.Count}]";
        });
        content.Text = Links().Replace(text, match =>
        {
            var url = match.Groups[2].Success ? match.Groups[2].Value : match.Value.TrimEnd('.', ',', ';', ':');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return match.Value;
            var label = match.Groups[1].Success ? match.Groups[1].Value : uri.Host.Replace("www.", "");
            var index = sources.FindIndex(x => x.Url == uri);
            if (index < 0)
            {
                sources.Add((label, uri));
                index = sources.Count - 1;
            }
            return match.Groups[2].Success ? $"{label} [{index + 1}]" : $"{label} [{index + 1}]{match.Value[url.Length..]}";
        });
        content.Visibility = content.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var card = (Panel)content.Parent;
        var open = card.Children.OfType<FrameworkElement>().Where(x => (string?)x.Tag == "details").SelectMany(x => ((Panel)x).Children.OfType<FrameworkElement>())
            .Where(x => x.Visibility == Visibility.Visible && x.Tag is string).Select(x => (string)x.Tag).ToHashSet();
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => (string?)x.Tag == "details").ToArray())
            card.Children.Remove(old);
        var details = new StackPanel { Tag = "details", Margin = new Thickness(0, content.Text.Length > 0 ? 10 : 0, 0, 0) };

        if (TextSafety.Thinking(raw) is { Length: > 0 } thinking)
            AddSection(details, "thinking", "Thinking", $"{thinking.Split(' ', '\n').Length} words", open,
                new TextBox { Text = thinking, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = (Brush)FindResource("Muted"),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        for (var i = 0; i < code.Count; i++)
        {
            var (language, body) = code[i];
            AddSection(details, $"code{i}", $"Code {i + 1}", $"{(language.Length > 0 ? language + " · " : "")}{body.Split('\n').Length} line{(body.Contains('\n') ? "s" : "")}", open,
                new TextBox { Text = body, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Padding = new Thickness(12, 10, 12, 10),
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
                var picture = new BitmapImage();
                picture.BeginInit();
                picture.UriSource = source;
                picture.DecodePixelWidth = 480;
                picture.CacheOption = BitmapCacheOption.OnLoad;
                picture.EndInit();
                var image = new Image { Source = picture, MaxHeight = 220, MaxWidth = 320, Stretch = Stretch.Uniform, ToolTip = alt.Length > 0 ? alt : source.ToString() };
                System.Windows.Automation.AutomationProperties.SetName(image, alt.Length > 0 ? alt : "Image");
                strip.Children.Add(new Border { Child = image, CornerRadius = new CornerRadius(8), ClipToBounds = true, Margin = new Thickness(0, 0, 8, 8) });
            }
            AddSection(details, "images", "Images", images.Count.ToString(), open, strip);
        }
        if (details.Children.Count > 0)
            card.Children.Add(details);
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => (string?)x.Tag == "question").ToArray())
            card.Children.Remove(old);
        if (question is { Text.Length: > 0 })
            card.Children.Add(QuestionCard(question));
        foreach (var old in card.Children.OfType<FrameworkElement>().Where(x => (string?)x.Tag is "admin" or "tasks").ToArray())
            card.Children.Remove(old);
        if (tasks is { Length: > 0 })
            card.Children.Insert(card.Children.IndexOf(content) + 1, TaskList(tasks));
        foreach (var command in admin.Where(x => x.Length > 0))
            card.Children.Add(AdminCard(command));
    }

    private Border TaskList((string Text, string Status)[] tasks)
    {
        var list = new StackPanel();
        foreach (var (text, status) in tasks)
        {
            var done = status.Equals("done", StringComparison.OrdinalIgnoreCase) || status.Equals("completed", StringComparison.OrdinalIgnoreCase);
            var active = status.Equals("active", StringComparison.OrdinalIgnoreCase) || status.Equals("in_progress", StringComparison.OrdinalIgnoreCase);
            var line = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            FrameworkElement icon;
            if (done)
                icon = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 1,6 L 5,10 13,2"), Stroke = (Brush)FindResource("Mint"), StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Width = 14, Height = 12 };
            else if (active)
            {
                var ring = new System.Windows.Shapes.Ellipse { Width = 14, Height = 14, Stroke = (Brush)FindResource("Mint"), StrokeThickness = 1.8, StrokeDashArray = [5, 3], RenderTransformOrigin = new Point(0.5, 0.5) };
                var spin = new RotateTransform();
                ring.RenderTransform = spin;
                if (SystemParameters.ClientAreaAnimation)
                    spin.BeginAnimation(RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
                icon = ring;
            }
            else
                icon = new System.Windows.Shapes.Ellipse { Width = 14, Height = 14, Stroke = (Brush)FindResource("Muted"), StrokeThickness = 1.2, StrokeDashArray = [2, 2.4] };
            icon.Margin = new Thickness(0, 3, 12, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(icon, Dock.Left);
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Foreground = (Brush)FindResource(done || !active ? "Muted" : "Text"), TextDecorations = done ? TextDecorations.Strikethrough : null });
            System.Windows.Automation.AutomationProperties.SetName(line, $"{(done ? "Done" : active ? "In progress" : "Pending")}: {text}");
            list.Children.Add(line);
        }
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
        body.Children.Add(new TextBox { Text = command, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Padding = new Thickness(12, 10, 12, 10),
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
            var choice = new Button { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap }, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 0, 0, 6), Background = (Brush)FindResource("Canvas"), MinHeight = 36 };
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
        var hint = new TextBlock { Text = question.Multi ? "Anything to add? (optional)" : "Or type your own answer…", Foreground = (Brush)FindResource("Muted"),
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
        return new Border { Tag = "question", Child = body, MinWidth = 380, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(14),
            BorderBrush = (Brush)FindResource("Mint"), BorderThickness = new Thickness(1), Background = (Brush)FindResource("Control") };
    }

    private void AddSection(Panel details, string key, string title, string summary, HashSet<string> open, UIElement body)
    {
        var holder = new Border { Child = body, Tag = key, Margin = new Thickness(22, 4, 0, 8), Visibility = open.Contains(key) ? Visibility.Visible : Visibility.Collapsed };
        var chevron = new TextBlock { Text = holder.Visibility == Visibility.Visible ? "⌄" : "›", Width = 14, Foreground = (Brush)FindResource("Muted"), FontSize = 14 };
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
        row.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) { ComposerStatus.Text = ex.Message; }
        };
        return row;
    }

    // A reply bubble stays hidden until it has answer text; the thinking indicator covers the wait.
    private static void ShowWhenText(TextBox content)
    {
        var card = (Panel)content.Parent;
        var empty = content.Text.Length == 0 && card.Children.Count == 2 && ((Panel)card.Children[1]).Children.Count == 0;
        ((UIElement)((FrameworkElement)card.Parent).Parent).Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private TextBox RenderEntry(Entry entry)
    {
        WelcomePanel.Visibility = Visibility.Collapsed;
        var mine = entry.Author == "You";
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 16), HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (!mine)
        {
            var author = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 6) };
            if (ModelBadges.Icon(entry.Author, 19) is { } icon)
            {
                icon.Margin = new Thickness(0, 0, 6, 0);
                author.Children.Add(icon);
            }
            author.Children.Add(new TextBlock { Text = entry.Author, Foreground = (Brush)FindResource("Muted"),
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(author);
        }
        var card = new StackPanel();
        var content = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 15,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0) };
        TextBlock.SetLineHeight(content, 24);
        card.Children.Add(content);
        var files = new WrapPanel();
        foreach (var attachment in entry.Attachments)
            files.Children.Add(AttachmentButton(attachment));
        card.Children.Add(files);
        row.Children.Add(new Border { Child = card, MaxWidth = 680, Padding = new Thickness(16, 12, 16, 12),
            Background = (Brush)FindResource(mine ? "Control" : "Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(mine ? 0 : 1),
            CornerRadius = new CornerRadius(mine ? 22 : 18), HorizontalAlignment = row.HorizontalAlignment });
        Conversation.Children.Add(row);
        ShowAnswer(content, entry.Text);
        ShowWhenText(content);
        return content;
    }



}
