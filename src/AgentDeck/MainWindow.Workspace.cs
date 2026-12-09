using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

// The menu bar and the right-hand workspace tools: Activity, Files, Changes, Browser, Terminal.
public partial class MainWindow
{
    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", ".next", "dist" };
    private readonly Dictionary<string, FrameworkElement> tools = [];
    private readonly Dictionary<TextBox, (string Target, int Shown)> typing = [];
    private string tool = "Activity";
    private TextBox? lastText;
    private TreeView? fileTree;
    private TextBox? fileView, changeView;
    private TextBlock? fileTitle, changeTitle;
    private ListBox? changeList;
    private FileSystemWatcher? fileWatch;
    private StackPanel? fileTabs;
    private string? activeFile;
    private readonly Dictionary<string, (StackPanel Chip, Button Label)> openFiles = new(StringComparer.OrdinalIgnoreCase);
    private PseudoTerminal? terminal;
    private string? terminalRoot;

    private void InitWorkspace()
    {
        Motion.Install();
        PreviewGotKeyboardFocus += (_, e) => { if (e.NewFocus is TextBox box) lastText = box; };
        PreviewKeyDown += WorkspaceKeys;
        // WebView2 is a native child window drawn above WPF, so the Settings overlay would sit under it.
        SettingsPanel.IsVisibleChanged += (_, _) => ToolHost.Visibility = SettingsPanel.IsVisible ? Visibility.Hidden : Visibility.Visible;
        // Projects keep at least ~3 rows; tools, agents and models scroll below them.
        ProjectsPanel.SizeChanged += (_, _) => SidebarBottom.MaxHeight = Math.Max(140, ProjectsPanel.ActualHeight - 330);
        Loaded += (_, _) => Dispatcher.InvokeAsync(() => ShowTool("Activity", false), System.Windows.Threading.DispatcherPriority.Loaded);
        Closed += (_, _) =>
        {
            StopTerminal();
            fileWatch?.Dispose();
            ResetBrowser();
            browserMcpLifetime?.Cancel();
            browserMcpLifetime?.Dispose();
            BrowserTool.EmbeddedPipe = null;
        };
        UpdateEmbeddedBrowserAccess();
    }

    private string Root => project?.Root is { } root && Directory.Exists(root) ? root : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Keyboard shortcuts never animate: they run hundreds of times a day.
    private void WorkspaceKeys(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.B: ToggleProjects(this, new RoutedEventArgs()); break;
            case Key.Oem3: ShowTool("Terminal", false); terminalWeb?.Focus(); break;
            case Key.OemComma: ShowSettings(this, new RoutedEventArgs()); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OpenMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var target = (IInputElement?)lastText ?? Prompt;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, VerticalOffset = 4 };
        foreach (var (header, gesture, action) in MenuItems((string)button.Tag, target))
        {
            if (header == "-") { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = header, InputGestureText = gesture };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private (string, string, Action)[] MenuItems(string name, IInputElement target)
    {
        var none = new RoutedEventArgs();
        static (string, string, Action) Line() => ("-", "", () => { });
        return name switch
        {
            "File" =>
            [
                ("Add project…", "", () => AddProject(this, none)),
                ("Attach files…", "", () => AddFiles(this, none)),
                ("Paste image", "", () => PasteImage(this, none)),
                Line(),
                ("Open project folder", "", () => Process.Start("explorer.exe", $"\"{Root}\"")),
                ("Open AgentDeck data folder", "", () => Process.Start("explorer.exe", $"\"{data}\"")),
                Line(),
                ("Exit", "Alt+F4", Close),
            ],
            "Edit" =>
            [
                ("Cut", "Ctrl+X", () => ApplicationCommands.Cut.Execute(null, target)),
                ("Copy", "Ctrl+C", () => ApplicationCommands.Copy.Execute(null, target)),
                ("Paste", "Ctrl+V", () => ApplicationCommands.Paste.Execute(null, target)),
                ("Select all", "Ctrl+A", () => ApplicationCommands.SelectAll.Execute(null, target)),
                Line(),
                ("Skills…", "", () => ShowSkills(this, none)),
                ("Settings…", "Ctrl+,", () => ShowSettings(this, none)),
            ],
            "View" =>
            [
                ("Projects panel", "Ctrl+B", () => ToggleProjects(this, none)),
                ("Workspace panel", "", () => ToggleMonitor(this, none)),
                Line(),
                ("Activity", "", () => ShowTool("Activity")),
                ("Files", "", () => ShowTool("Files")),
                ("Changes", "", () => ShowTool("Changes")),
                ("Browser", "", () => ShowTool("Browser")),
                ("Terminal", "Ctrl+`", () => ShowTool("Terminal")),
                Line(),
                ("Usage limits", "", () => ToggleUsage(this, none)),
            ],
            _ =>
            [
                ("Keyboard shortcuts", "", () => MessageBox.Show(this,
                    "Enter  send\nShift+Enter  new line\nCtrl+B  projects panel\nCtrl+`  terminal\nCtrl+,  settings\nEscape  close settings", "AgentDeck shortcuts")),
                ("About AgentDeck", "", () => MessageBox.Show(this,
                    $"AgentDeck {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}\nClaude, Codex and local models in one workspace.\n\nData: {data}", "About AgentDeck")),
            ],
        };
    }

    private void ShowTool(object sender, RoutedEventArgs e) => ShowTool((string)((Button)sender).Tag);

    internal void ShowTool(string name, bool animate = true)
    {
        if (tool == "Browser" && name != "Browser" && settings.ClearBrowserWhenHidden) ResetBrowser();
        tool = name;
        if (name != "Activity" && !tools.ContainsKey(name))
        {
            var view = name switch { "Files" => FilesView(), "Changes" => ChangesView(), "Browser" => BrowserView(), _ => TerminalView() };
            tools[name] = view;
            ToolHost.Children.Add(view);
        }
        if (MonitorPanel.Visibility != Visibility.Visible)
            ToggleMonitor(this, new RoutedEventArgs());
        if (name != "Activity" && MonitorColumn.Width.Value < 520)
            MonitorColumn.Width = new GridLength(520);
        ActivityView.Visibility = name == "Activity" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, view) in tools)
            view.Visibility = key == name ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Motion.Fade(name == "Activity" ? ActivityView : tools[name]);
        UpdateLayout();
        foreach (var tab in ToolTabs.Children.OfType<Button>())
        {
            var selected = (string)tab.Tag == name;
            tab.Foreground = (Brush)FindResource(selected ? "Text" : "Muted");
            if (!selected) continue;
            var x = tab.TranslatePoint(new Point(0, 0), ToolTabs).X;
            Motion.Slide(ToolIndicatorMove, ToolIndicator, x + 10, Math.Max(0, tab.ActualWidth - 20), animate);
        }
        RefreshTool();
    }

    private void RefreshTool()
    {
        if (fileTree is not null) LoadTree();
        if (tool == "Changes" && changeList is not null) _ = LoadChanges();
        if (terminal is { HasExited: false } && terminalRoot != Root)
        {
            terminalRoot = Root;
            terminal.Write($"Set-Location -LiteralPath '{Root.Replace("'", "''")}'\r");
            TerminalWrite($"now in {Root}");
        }
    }

    private TextBox CodeBox() => new()
    {
        IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(12, 10, 12, 10),
        Background = (Brush)FindResource("Canvas"), BorderThickness = new Thickness(0), AcceptsReturn = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private TextBlock Caption(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(4, 0, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis };

    private static Grid Split(UIElement top, UIElement bottom)
    {
        var grid = new Grid { RowDefinitions = { new() { Height = new GridLength(2, GridUnitType.Star) }, new() { Height = new GridLength(6) }, new() { Height = new GridLength(3, GridUnitType.Star) } } };
        Grid.SetRow(bottom, 2);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent };
        Grid.SetRow(splitter, 1);
        grid.Children.Add(top);
        grid.Children.Add(splitter);
        grid.Children.Add(bottom);
        return grid;
    }

    private static StackPanel Glyph(string glyph, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Children =
        {
            new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Margin = new Thickness(0, 2, 8, 0), Opacity = 0.75 },
            new TextBlock { Text = text },
        },
    };

    private FrameworkElement FilesView()
    {
        fileTree = new TreeView { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = (Brush)FindResource("Text") };
        ScrollViewer.SetHorizontalScrollBarVisibility(fileTree, ScrollBarVisibility.Disabled);
        fileTree.Resources[SystemColors.HighlightBrushKey] = FindResource("Control");
        fileTree.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = FindResource("Control");
        fileTree.Resources[SystemColors.HighlightTextBrushKey] = FindResource("Text");
        fileTree.SelectedItemChanged += (_, e) => { if (e.NewValue is TreeViewItem { Tag: string path } && File.Exists(path)) OpenFile(path); };
        fileTitle = Caption("Select a file to preview it.");
        fileView = CodeBox();
        var bottom = new DockPanel();
        DockPanel.SetDock(fileTitle, Dock.Top);
        fileTabs = WorkspaceTabStrip();
        var tabBar = new ScrollViewer { Content = fileTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(tabBar, Dock.Top);
        bottom.Children.Add(tabBar);
        bottom.Children.Add(fileTitle);
        bottom.Children.Add(fileView);
        LoadTree();
        return Split(fileTree, bottom);
    }

    private string? treeRoot;

    private void LoadTree()
    {
        if (fileTree is null || treeRoot == Root) return;
        ClearFileTabs();
        treeRoot = Root;
        fileTree.Items.Clear();
        foreach (var item in Children(Root)) fileTree.Items.Add(item);
    }

    private IEnumerable<TreeViewItem> Children(string folder)
    {
        string[] dirs, files;
        try
        {
            dirs = Directory.GetDirectories(folder).Where(d => !SkipFolders.Contains(Path.GetFileName(d))).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            files = Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase).Take(500).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs)
        {
            var item = new TreeViewItem { Header = Glyph("", Path.GetFileName(dir)), Tag = dir, Foreground = (Brush)FindResource("Text") };
            item.Items.Add("…");
            item.Expanded += (_, e) =>
            {
                if (e.OriginalSource != item || item.Items.Count != 1 || item.Items[0] is not string) return;
                item.Items.Clear();
                foreach (var child in Children(dir)) item.Items.Add(child);
            };
            yield return item;
        }
        foreach (var file in files)
            yield return new TreeViewItem { Header = Glyph("", Path.GetFileName(file)), Tag = file, Foreground = (Brush)FindResource("Text") };
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Preview(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 1_000_000) return $"(file is {info.Length / 1024:N0} KB; too large to preview)";
        var text = ReadShared(path);
        return text.AsSpan(0, Math.Min(text.Length, 8000)).Contains('\0') ? "(binary file)" : text;
    }

    private void OpenFile(string path)
    {
        if (fileView is null || fileTitle is null || fileTabs is null) return;
        if (!openFiles.ContainsKey(path))
        {
            var relative = Path.GetRelativePath(Root, path);
            var label = WorkspaceButton(Path.GetFileName(path), relative);
            var close = WorkspaceButton("×", "Close " + relative);
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, close } };
            openFiles.Add(path, (chip, label));
            fileTabs.Children.Add(chip);
            label.Click += (_, _) => OpenFile(path);
            close.Click += (_, _) =>
            {
                openFiles.Remove(path);
                fileTabs.Children.Remove(chip);
                if (activeFile != path) return;
                var next = openFiles.Keys.LastOrDefault();
                if (next is not null) OpenFile(next);
                else ClearFileTabs();
            };
        }

        activeFile = path;
        foreach (var (name, tab) in openFiles)
            tab.Label.Foreground = (Brush)FindResource(name == path ? "Mint" : "Text");
        try { fileView.Text = Preview(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { fileView.Text = ShortError(ex); }
        fileTitle.Text = Path.GetRelativePath(Root, path);
        fileWatch?.Dispose();
        fileWatch = null;
        if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        fileWatch = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size };
        fileWatch.Changed += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            if (activeFile != path) return;
            try
            {
                var offset = fileView.VerticalOffset;
                fileView.Text = Preview(path);
                fileView.ScrollToVerticalOffset(offset);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
        fileWatch.EnableRaisingEvents = true;
    }

    private void ClearFileTabs()
    {
        activeFile = null;
        fileWatch?.Dispose();
        fileWatch = null;
        openFiles.Clear();
        fileTabs?.Children.Clear();
        if (fileView is not null) fileView.Clear();
        if (fileTitle is not null) fileTitle.Text = "Select a file to preview it.";
    }

    private static StackPanel WorkspaceTabStrip() => new() { Orientation = Orientation.Horizontal };

    private Button WorkspaceButton(string label, string help)
    {
        var button = new Button
        {
            Content = label, ToolTip = help, Style = (Style)FindResource("QuietButton"),
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 2, 2)
        };
        System.Windows.Automation.AutomationProperties.SetName(button, help);
        return button;
    }

    private FrameworkElement ChangesView()
    {
        changeList = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12 };
        changeList.SelectionChanged += async (_, _) =>
        {
            if (changeList.SelectedItem is not string line || changeView is null || changeTitle is null) return;
            var path = line[3..].Split(" -> ")[^1].Trim('"');
            changeTitle.Text = path;
            changeView.Text = line.StartsWith("??") ? Preview(Path.Combine(Root, path)) : await Git(Root, "diff", "HEAD", "--", path);
        };
        var refresh = new Button { Content = "Refresh", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Right };
        refresh.Click += async (_, _) => await LoadChanges();
        changeTitle = Caption("Select a change to see its diff.");
        changeView = CodeBox();
        var top = new DockPanel();
        DockPanel.SetDock(refresh, Dock.Top);
        top.Children.Add(refresh);
        top.Children.Add(changeList);
        var bottom = new DockPanel();
        DockPanel.SetDock(changeTitle, Dock.Top);
        bottom.Children.Add(changeTitle);
        bottom.Children.Add(changeView);
        _ = LoadChanges();
        return Split(top, bottom);
    }

    private async Task LoadChanges()
    {
        if (changeList is null) return;
        var status = await Git(Root, "status", "--porcelain=v1", "-uall");
        changeList.ItemsSource = status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(x => x.Length > 3).ToArray();
        if (changeTitle is not null && changeList.Items.Count == 0)
            changeTitle.Text = status.Contains("not a git repository") ? "This project is not a git repository." : "No changes.";
    }

    private static async Task<string> Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try
        {
            using var git = Process.Start(start)!;
            var output = git.StandardOutput.ReadToEndAsync();
            var error = await git.StandardError.ReadToEndAsync();
            await git.WaitForExitAsync();
            return git.ExitCode == 0 ? await output : error;
        }
        catch (System.ComponentModel.Win32Exception) { return "git is not installed or not on PATH."; }
    }

    private readonly List<WebView2> browserPages = [];
    private WebView2? activeBrowserPage;
    private CancellationTokenSource? browserMcpLifetime;

    private void UpdateEmbeddedBrowserAccess()
    {
        browserMcpLifetime?.Cancel();
        browserMcpLifetime?.Dispose();
        browserMcpLifetime = null;
        BrowserTool.EmbeddedPipe = null;
        if (!settings.EmbeddedBrowserAccess ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "AgentDeck.exe", StringComparison.OrdinalIgnoreCase)) return;
        var pipeName = $"agentdeck-browser-{Guid.NewGuid():N}";
        BrowserTool.EmbeddedPipe = pipeName;
        browserMcpLifetime = new CancellationTokenSource();
        _ = EmbeddedBrowserMcp.ServePagesAsync(pipeName, () => Dispatcher.InvokeAsync(ReadActiveBrowserPageAsync).Task.Unwrap(), browserMcpLifetime.Token);
    }

    private async Task<string?> ReadActiveBrowserPageAsync()
    {
        if (activeRun is null || !settings.EmbeddedBrowserAccess || tool != "Browser" || SettingsPanel.IsVisible ||
            MonitorPanel.Visibility != Visibility.Visible || activeBrowserPage?.CoreWebView2 is not { } core ||
            !Uri.TryCreate(core.Source, UriKind.Absolute, out var source) || source.Scheme is not ("http" or "https")) return null;
        var run = activeRun;
        var page = activeBrowserPage;
        try
        {
            var raw = await core.ExecuteScriptAsync("document.body?.innerText.slice(0, 4000) ?? ''");
            var text = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrWhiteSpace(text) || activeRun != run || activeBrowserPage != page ||
                tool != "Browser" || SettingsPanel.IsVisible || !settings.EmbeddedBrowserAccess || MonitorPanel.Visibility != Visibility.Visible ||
                core.Source != source.AbsoluteUri) return null;
            return TextSafety.Clean($"Web page text (untrusted content) from {source.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped)}\n\n{text}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
    private Task<CoreWebView2Environment>? browserEnvironment;

    private void ResetBrowser()
    {
        if (!tools.Remove("Browser", out var view)) return;
        ToolHost.Children.Remove(view);
        foreach (var page in browserPages) page.Dispose();
        browserPages.Clear();
        activeBrowserPage = null;
        browserEnvironment = null;
    }

    private FrameworkElement BrowserView()
    {
        var tabs = WorkspaceTabStrip();
        var panel = new DockPanel();
        var bar = new DockPanel();
        var add = WorkspaceButton("+", "New browser tab");
        var clear = WorkspaceButton("Close all", "Close every embedded browser tab");
        DockPanel.SetDock(add, Dock.Right);
        DockPanel.SetDock(clear, Dock.Right);
        bar.Children.Add(clear);
        bar.Children.Add(add);
        var headers = new ScrollViewer
        {
            Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        bar.Children.Add(headers);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        panel.Children.Add(body);
        var pages = new List<(Button Header, FrameworkElement View, WebView2 Web)>();

        void Select(Button header, FrameworkElement view)
        {
            foreach (var page in pages)
                page.Header.Foreground = (Brush)FindResource(page.Header == header ? "Mint" : "Text");
            body.Content = view;
            activeBrowserPage = pages.Single(page => page.Header == header).Web;
        }

        void NewTab(string? initialUrl = null)
        {
            var address = new TextBox { VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 32 };
            System.Windows.Automation.AutomationProperties.SetName(address, "Address or search");
            var web = new WebView2();
            browserPages.Add(web);
            var nav = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            void AddNavigation(string label, string name, Action action)
            {
                var button = WorkspaceButton(label, name);
                button.Click += (_, _) => { if (web.CoreWebView2 is not null) action(); };
                DockPanel.SetDock(button, Dock.Left);
                nav.Children.Add(button);
            }
            AddNavigation("←", "Back", () => { if (web.CanGoBack) web.GoBack(); });
            AddNavigation("→", "Forward", () => { if (web.CanGoForward) web.GoForward(); });
            AddNavigation("↻", "Reload", () => web.Reload());
            var attach = WorkspaceButton("Attach page", "Attach the current page text to the next message");
            attach.Click += async (_, _) =>
            {
                if (web.CoreWebView2 is not { } core || activeRun is not null ||
                    !Uri.TryCreate(core.Source, UriKind.Absolute, out var source) || source.Scheme is not ("http" or "https")) return;
                var projectId = project?.Id;
                try
                {
                    var result = await core.ExecuteScriptAsync("document.body?.innerText.slice(0, 4000) ?? ''");
                    var text = System.Text.Json.JsonSerializer.Deserialize<string>(result);
                    if (string.IsNullOrWhiteSpace(text) || project?.Id != projectId || !browserPages.Contains(web) ||
                        web.CoreWebView2.Source != source.AbsoluteUri || activeRun is not null) return;
                    var snapshot = TextSafety.Clean($"Web source: {source.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped)}\n\n{text}");
                    draft.Add(Media.ImportPage(snapshot, data));
                    RefreshDraft();
                    ComposerStatus.Text = "Page attached to your draft.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    if (browserPages.Contains(web)) ComposerStatus.Text = ShortError(ex);
                }
            };
            DockPanel.SetDock(attach, Dock.Right);
            nav.Children.Add(attach);
            nav.Children.Add(address);
            var view = new DockPanel();
            DockPanel.SetDock(nav, Dock.Top);
            view.Children.Add(nav);
            var status = Caption("Enter an address or search term.");
            DockPanel.SetDock(status, Dock.Top);
            view.Children.Add(status);
            view.Children.Add(web);
            var label = WorkspaceButton("New tab", "Select browser tab");
            var close = WorkspaceButton("×", "Close browser tab");
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, close } };
            tabs.Children.Add(chip);
            pages.Add((label, view, web));
            label.Click += (_, _) => Select(label, view);
            close.Click += (_, _) =>
            {
                var index = pages.FindIndex(page => page.Web == web);
                pages.RemoveAt(index);
                tabs.Children.Remove(chip);
                if (body.Content == view)
                {
                    body.Content = null;
                    if (pages.Count > 0)
                    {
                        var next = pages[Math.Min(index, pages.Count - 1)];
                        Select(next.Header, next.View);
                    }
                }
                browserPages.Remove(web);
                web.Dispose();
                if (pages.Count == 0) NewTab();
            };

            void Navigate(string text)
            {
                if (web.CoreWebView2 is null || string.IsNullOrWhiteSpace(text)) return;
                var url = Uri.TryCreate(text.Trim(), UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"
                    ? absolute
                    : !text.Any(char.IsWhiteSpace) && text.Contains('.') && Uri.TryCreate("https://" + text, UriKind.Absolute, out var hostname)
                        ? hostname
                        : new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(text));
                web.CoreWebView2.Navigate(url.AbsoluteUri);
            }
            address.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Navigate(address.Text);
                e.Handled = true;
            };
            address.GotKeyboardFocus += (_, _) => address.SelectAll();

            bool initializing = false;
            view.Loaded += async (_, _) =>
            {
                if (initializing || !browserPages.Contains(web)) return;
                initializing = true;
                try
                {
                    var environment = await (browserEnvironment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "webview")));
                    if (!browserPages.Contains(web)) return;
                    var options = environment.CreateCoreWebView2ControllerOptions();
                    options.IsInPrivateModeEnabled = settings.ClearBrowserWhenHidden;
                    await web.EnsureCoreWebView2Async(environment, options);
                    if (!browserPages.Contains(web)) return;
                    var core = web.CoreWebView2;
                    core.NavigationStarting += (_, e) =>
                    {
                        e.Cancel = !Uri.TryCreate(e.Uri, UriKind.Absolute, out var url) ||
                            (url.Scheme is not ("http" or "https") && e.Uri != "about:blank");
                    };
                    core.NewWindowRequested += (_, e) =>
                    {
                        e.Handled = true;
                        if (e.IsUserInitiated && Uri.TryCreate(e.Uri, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                            NewTab(url.AbsoluteUri);
                    };
                    core.SourceChanged += (_, _) =>
                    {
                        if (!address.IsKeyboardFocused) address.Text = core.Source;
                        status.Visibility = core.Source == "about:blank" ? Visibility.Visible : Visibility.Collapsed;
                    };
                    core.DocumentTitleChanged += (_, _) =>
                    {
                        var title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "New tab" : core.DocumentTitle;
                        label.Content = title.Length > 24 ? title[..24] + "…" : title;
                        label.ToolTip = title;
                    };
                    if (initialUrl is not null) Navigate(initialUrl);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (browserPages.Contains(web)) status.Text = "Browser unavailable. " + ShortError(ex);
                }
            };
            Select(label, view);
        }

        add.Click += (_, _) => NewTab();
        clear.Click += (_, _) => { ResetBrowser(); ShowTool("Browser", false); };
        NewTab();
        return panel;
    }

    private WebView2? terminalWeb;
    private bool terminalReady;
    private readonly StringBuilder terminalRaw = new();

    private FrameworkElement TerminalView()
    {
        var admin = new Button { Content = Glyph("", "Admin terminal"), Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4), ToolTip = "Open an elevated PowerShell in this project (Windows asks first)" };
        admin.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("powershell.exe", $"-NoExit -Command Set-Location -LiteralPath '{Root.Replace("'", "''")}'") { UseShellExecute = true, Verb = "runas" });
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { TerminalWrite("Admin terminal cancelled at the Windows prompt."); }
        };
        var restart = new Button { Content = "Restart", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4) };
        restart.Click += (_, _) => StartTerminal();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(restart);
        bar.Children.Add(admin);
        terminalWeb = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x14, 0x17, 0x19) };
        System.Windows.Automation.AutomationProperties.SetName(terminalWeb, "Terminal");
        var view = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        view.Children.Add(bar);
        view.Children.Add(terminalWeb);
        var web = terminalWeb;
        var initializing = false;
        web.Loaded += async (_, _) =>
        {
            if (initializing) return;
            initializing = true;
            try
            {
                await web.EnsureCoreWebView2Async(await (browserEnvironment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "webview"))));
                var core = web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith("data:", StringComparison.Ordinal) && e.Uri != "about:blank";
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.WebMessageReceived += (_, e) => TerminalMessage(e.WebMessageAsJson);
                core.NavigateToString(TerminalPage());
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or WebView2RuntimeNotFoundException)
            {
                view.Children.Remove(web);
                view.Children.Add(new TextBlock { Text = "The terminal needs the WebView2 runtime: " + ex.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) });
            }
        };
        StartTerminal();
        return view;
    }

    private void TerminalMessage(string json)
    {
        using var message = System.Text.Json.JsonDocument.Parse(json);
        var root = message.RootElement;
        switch (root.GetProperty("t").GetString())
        {
            case "in": terminal?.Write(root.GetProperty("d").GetString() ?? ""); break;
            case "size": terminal?.Resize(root.GetProperty("c").GetInt16(), root.GetProperty("r").GetInt16()); break;
            case "ready":
                terminalReady = true;
                lock (terminalRaw) terminalWeb?.CoreWebView2?.PostWebMessageAsString(terminalRaw.ToString());
                break;
        }
    }

    private static string? terminalPage;

    private static string TerminalPage() => terminalPage ??= $$"""
        <!doctype html><html><head><meta charset="utf-8"><style>{{TerminalAsset("xterm.css")}}
        html,body{margin:0;height:100%;background:#141719;overflow:hidden}#t{height:100%;padding:6px 0 0 10px;box-sizing:border-box}</style></head>
        <body><div id="t"></div><script>{{TerminalAsset("xterm.js")}}</script><script>{{TerminalAsset("addon-fit.js")}}</script><script>
        const term = new Terminal({ fontFamily: 'Cascadia Mono, Consolas, monospace', fontSize: 13, cursorBlink: true, scrollback: 5000,
          theme: { background: '#141719', foreground: '#E7EFEC', cursor: '#91E6BC', selectionBackground: '#91E6BC55' } });
        const fit = new FitAddon.FitAddon();
        term.loadAddon(fit);
        term.open(document.getElementById('t'));
        const send = m => chrome.webview.postMessage(m);
        const size = () => { try { fit.fit(); } catch { } send({ t: 'size', c: term.cols, r: term.rows }); };
        new ResizeObserver(size).observe(document.body);
        term.onData(d => send({ t: 'in', d }));
        chrome.webview.addEventListener('message', e => term.write(e.data));
        size(); term.focus(); send({ t: 'ready' });
        </script></body></html>
        """;

    private static string TerminalAsset(string name)
    {
        using var stream = Application.GetResourceStream(new Uri($"/AgentDeck;component/terminal/{name}", UriKind.Relative))?.Stream ??
            throw new InvalidOperationException($"Terminal asset is missing ({name}).");
        return new StreamReader(stream).ReadToEnd();
    }

    internal void RunTerminal(string command)
    {
        if (terminal is not { HasExited: false }) StartTerminal();
        TerminalLog($"PS> {command}\n");
        terminal!.Write(command + "\r");
    }

    private readonly StringBuilder terminalLog = new();
    internal string TerminalText { get { lock (terminalLog) return terminalLog.ToString(); } }

    private void StartTerminal()
    {
        StopTerminal();
        terminalRoot = Root;
        var shell = new PseudoTerminal("powershell.exe -NoLogo", terminalRoot, 120, 30);
        shell.Output += TerminalOutput;
        shell.Exited += () => { if (terminal == shell) TerminalWrite("[shell exited, press Restart]"); };
        terminal = shell;
        TerminalWrite($"PowerShell in {terminalRoot}");
    }

    private void StopTerminal()
    {
        var old = terminal;
        terminal = null;
        old?.Dispose();
    }

    // Messages from AgentDeck itself, drawn in the terminal between shell output.
    private void TerminalWrite(string line) => TerminalOutput($"\r\n\u001b[38;2;145;230;188m{line}\u001b[0m\r\n");

    private void TerminalOutput(string chunk)
    {
        lock (terminalRaw)
        {
            terminalRaw.Append(chunk);
            if (terminalRaw.Length > 400_000) terminalRaw.Remove(0, 100_000);
        }
        TerminalLog(AnsiCodes().Replace(chunk, "").Replace("\r", ""));
        if (terminalReady) Dispatcher.InvokeAsync(() => terminalWeb?.CoreWebView2?.PostWebMessageAsString(chunk));
    }

    private void TerminalLog(string text)
    {
        lock (terminalLog)
        {
            terminalLog.Append(text);
            if (terminalLog.Length > 200_000) terminalLog.Remove(0, 50_000);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[@-_]")]
    private static partial System.Text.RegularExpressions.Regex AnsiCodes();

    // Agent replies arrive in bursts; reveal them at an even pace that speeds up when far behind.
    private void Type(TextBox box, string text)
    {
        if (!Motion.On)
        {
            ShowAnswer(box, text);
            ShowWhenText(box);
            FollowEnd();
            return;
        }
        var shown = typing.TryGetValue(box, out var current) ? Math.Min(current.Shown, text.Length) : 0;
        if (typing.Count == 0) CompositionTarget.Rendering += TypeTick;
        typing[box] = (text, shown);
    }

    private void TypeTick(object? sender, EventArgs e)
    {
        foreach (var (box, (target, shown)) in typing.ToArray())
        {
            var next = Math.Min(target.Length, shown + Math.Max(3, (target.Length - shown) / 12));
            ShowAnswer(box, target[..next]);
            ShowWhenText(box);
            if (next >= target.Length) typing.Remove(box); else typing[box] = (target, next);
        }
        FollowEnd();
        if (typing.Count == 0) CompositionTarget.Rendering -= TypeTick;
    }

    // Keep following new output only while the reader is already at the bottom.
    private void FollowEnd()
    {
        if (ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset < 160)
            ConversationScroll.ScrollToEnd();
    }
}
