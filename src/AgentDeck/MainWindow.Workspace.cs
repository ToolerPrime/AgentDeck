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
    private sealed class Reveal { public string Target = ""; public double Shown; public int Drawn = -1; public long Painted; public List<(int At, long Ticks)> Marks = []; public string Rendered = ""; }
    private readonly Dictionary<TextBox, Reveal> typing = [];
    private long lastTick;
    private string tool = "Activity";
    private TextBox? lastText;
    private TreeView? fileTree;
    private TextBox? fileView;
    private TextBlock? fileTitle;
    private FileSystemWatcher? fileWatch;
    private string? terminalRoot;
    private string taskToolPipe = "";

    private void InitWorkspace()
    {
        Motion.Install();
        ((FrameworkElement)Content).SizeChanged += (_, e) => { if (e.WidthChanged) FitWorkspace(e.NewSize.Width); };
        ConversationScroll.SizeChanged += (_, e) => { if (e.WidthChanged) ResizeChat(e.NewSize.Width); };
        ConversationScroll.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource != ConversationScroll || (e.ViewportWidthChange == 0 && e.ViewportHeightChange == 0)) return;
            var previousEnd = e.ExtentHeight - e.ExtentHeightChange - (e.ViewportHeight - e.ViewportHeightChange);
            if (previousEnd > 0 && previousEnd - (e.VerticalOffset - e.VerticalChange) <= 2 && !Motion.Gliding(ConversationScroll))
                ConversationScroll.ScrollToEnd();
        };
        PreviewGotKeyboardFocus += (_, e) => { if (e.NewFocus is TextBox box) lastText = box; };
        PreviewKeyDown += WorkspaceKeys;
        var toolsStop = new CancellationTokenSource();
        Closed += (_, _) => toolsStop.Cancel();
        taskToolPipe = DeckTools.Host((name, args, session) => Dispatcher.InvokeAsync(() => SessionTool(name, args, session)).Task.Unwrap(), toolsStop.Token,
            (call, session, gone) => Dispatcher.InvokeAsync(() => ClaudeMcpApproval(call, session, gone)).Task.Unwrap());
        // Projects keep at least ~3 rows; tools, agents and models scroll below them.
        ProjectsPanel.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) SizeSidebar();
            if (e.WidthChanged) FitWorkspace(((FrameworkElement)Content).ActualWidth);
        };
        Loaded += (_, _) => Dispatcher.InvokeAsync(() => ShowTool("Activity", false), System.Windows.Threading.DispatcherPriority.Loaded);
        Closed += (_, _) =>
        {
            routineClock.Stop(); syncTimer?.Stop(); teamTimer?.Stop(); thinkingClock?.Stop(); gpuClock?.Stop(); idleGpuClock?.Stop(); cloudTimer?.Stop(); memoryClock?.Stop(); missionTimer?.Stop();
            CompositionTarget.Rendering -= TypeTick;
            typing.Clear(); tickOn = false;
            changeGeneration++; diffGeneration++;
            workspaceSession?.Dispose();
            screenControlStop?.Cancel();
            StopRemote(); StopMic(); StopTerminal(); UltronClient.Stop(); fileWatch?.Dispose();
        };
        SettingsPanel.IsVisibleChanged += (_, _) =>
        {
            if (SettingsPanel.IsVisible && ChangesOverlay.Visibility == Visibility.Visible) ToggleChangesExpanded();
            if (tools.TryGetValue("Browser", out var browser)) browser.Visibility = SettingsPanel.IsVisible ? Visibility.Hidden : tool == "Browser" ? Visibility.Visible : Visibility.Collapsed;
            // The terminal is a WebView2 too, and Windows draws those above every WPF panel.
            if (tools.TryGetValue("Terminal", out var terminal)) terminal.Visibility = SettingsPanel.IsVisible ? Visibility.Hidden : tool == "Terminal" ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    private void ResizeChat(double width)
    {
        if (width <= 0) return;
        var scale = Math.Clamp(1 + (width - 700) / 2400, 1, 1.3);
        ChatScale.ScaleX = ChatScale.ScaleY = scale;
        ConversationContent.MaxWidth = Math.Max(80, (width - 28) * 0.94 / scale);
        ComposerPanel.MaxWidth = Math.Max(80, width);
        Prompt.FontSize = ChatSize * scale;
        ThinkingLabel.MaxWidth = Math.Max(60, ConversationContent.MaxWidth - 142);
        bubbleMax = Math.Min(1000, Math.Max(80, Math.Max(Math.Min(ConversationContent.MaxWidth, 440), ConversationContent.MaxWidth * 0.8)));
        foreach (var attachment in DraftAttachments.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<Button>()).Where(b => b.Tag is Attachment))
            attachment.MaxWidth = Math.Min(280, BubbleText);
        foreach (var row in Conversation.Children.OfType<Panel>())
            foreach (var line in row.Children.OfType<Panel>())
                foreach (var bubble in line.Children.OfType<Border>())
                    if (bubble.Tag is TextBox content)
                    {
                        bubble.MaxWidth = bubble.Padding.Left == 0 ? ReplyWidth : bubbleMax;
                        if (content.Parent is Panel card)
                            foreach (var attachments in card.Children.OfType<WrapPanel>())
                                foreach (var button in attachments.Children.OfType<Button>()) button.MaxWidth = Math.Min(280, BubbleText);
                        // Only change constraints. Remeasuring each message or reading the entire rich
                        // document on every pixel of a drag blocks the UI thread on long conversations.
                        if (content.Tag is RichTextBox { Visibility: Visibility.Visible } rich)
                        {
                            if (bubble.Padding.Left == 0) rich.Width = Math.Max(40, ReplyWidth - 4);
                            else rich.MaxWidth = BubbleText;
                        }
                        else content.MaxWidth = BubbleText;
                    }
    }

    internal void FitWorkspace(double width)
    {
        if (width <= 0) return; // not measured yet
        var compact = true; // one slim header: the menu and the rest sit behind icons
        CompactMenu.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        UsageButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible; // the composer ring remains available
        // Keep the preferred pixel widths intact. A temporary constraint (restore, snap,
        // moving to a smaller display) must not overwrite a splitter choice.
        var available = width - 330 - 2 * 5; // chat minimum and splitters
        ProjectsColumn.MaxWidth = Math.Max(ProjectsMinimumWidth, available - (MonitorPanel.Visibility == Visibility.Visible ? 300 : 0));
        var left = ProjectsPanel.Visibility == Visibility.Visible
            ? Math.Clamp(ProjectsColumn.Width.Value, ProjectsColumn.MinWidth, ProjectsColumn.MaxWidth) : 0;
        MonitorColumn.MaxWidth = Math.Max(300, available - left);
    }

    private void OpenCompactMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = CompactMenu };
        foreach (var name in new[] { "File", "Edit", "View", "Help" })
        {
            var group = new MenuItem { Header = name };
            foreach (var (header, gesture, action) in MenuItems(name, (IInputElement?)lastText ?? Prompt))
            {
                if (header == "-") { group.Items.Add(new Separator()); continue; }
                var item = new MenuItem { Header = header, InputGestureText = gesture };
                item.Click += (_, _) => action();
                group.Items.Add(item);
            }
            menu.Items.Add(group);
        }
        // Settings and setup sit at the top level so they are one click from the menu.
        menu.Items.Add(new Separator());
        var settingsItem = new MenuItem { Header = "Settings", InputGestureText = "Ctrl+," };
        settingsItem.Click += (_, _) => ShowSettings(this, new RoutedEventArgs());
        var setupItem = new MenuItem { Header = "Run setup again" };
        setupItem.Click += (_, _) => ShowSetup();
        menu.Items.Add(settingsItem);
        menu.Items.Add(setupItem);
        menu.IsOpen = true;
    }

    private string Root => project?.Root is { } root && Directory.Exists(root) ? root : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Keyboard shortcuts never animate: they run hundreds of times a day.
    private void WorkspaceKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ChangesOverlay.Visibility == Visibility.Visible && Keyboard.FocusedElement is not TextBox { Tag: "change-comment" }) { ToggleChangesExpanded(); e.Handled = true; return; }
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
                ("Keyboard shortcuts", "", () => DeckBox.Show(this,
                    "Enter  send\nShift+Enter  new line\nCtrl+B  projects panel\nCtrl+`  terminal\nCtrl+,  settings\nEscape  close settings", "AgentDeck shortcuts")),
                ("About AgentDeck", "", () => DeckBox.Show(this,
                    $"AgentDeck {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}\nClaude, Codex and local models in one workspace.\n\nData: {data}", "About AgentDeck")),
            ],
        };
    }

    private void ShowTool(object sender, RoutedEventArgs e) => ShowTool((string)((Button)sender).Tag);

    private double? activityWidth;
    internal void ShowTool(string name, bool animate = true)
    {
        if (name != "Changes" && ChangesOverlay.Visibility == Visibility.Visible) ToggleChangesExpanded();
        tool = name;
        if (name != "Activity" && !tools.ContainsKey(name))
        {
            var view = name switch { "Files" => FilesView(), "Changes" => ChangesView(), "Browser" => BrowserView(), "Mission" => MissionView(), _ => TerminalView() };
            tools[name] = view;
            ToolHost.Children.Add(view);
        }
        if (MonitorPanel.Visibility != Visibility.Visible)
            ToggleMonitor(this, new RoutedEventArgs());
        // Files, Changes, Browser and Terminal take over about 60% of the space beside the sidebar (chat keeps at least 340);
        // switching back to Activity returns the panel to its narrow width.
        var room = ((FrameworkElement)Content).ActualWidth - ProjectsColumn.ActualWidth;
        if (name != "Activity") { activityWidth ??= MonitorColumn.Width.Value; MonitorColumn.Width = new GridLength(Math.Max(MonitorColumn.Width.Value, room > 860 ? Math.Clamp(room * 0.6, 520, room - 340) : 520)); }
        else if (name == "Activity" && activityWidth is { } narrow) { MonitorColumn.Width = new GridLength(narrow); activityWidth = null; }
        FitWorkspace(((FrameworkElement)Content).ActualWidth);
        ActivityView.Visibility = name == "Activity" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, view) in tools)
            if (view.Parent == ToolHost) view.Visibility = key == name ? Visibility.Visible : Visibility.Collapsed;
        if (name == "Browser" && browserWindow is { } popped) { popped.WindowState = WindowState.Normal; popped.Activate(); name = tool = "Activity"; ActivityView.Visibility = Visibility.Visible; }
        if (animate) Motion.Fade(name == "Activity" ? ActivityView : tools[name]);
        UpdateLayout();
        MarkToolTab(name, animate);
        RefreshTool();
    }

    private bool tabLayoutPending;
    private void FitToolTabs(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width >= 450 ? 6 : 3;
        if (ToolTabs.Columns != columns) ToolTabs.Columns = columns;
        if (tabLayoutPending) return;
        tabLayoutPending = true;
        Dispatcher.BeginInvoke(() => { tabLayoutPending = false; MarkToolTab(tool, false); }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void MarkToolTab(string name, bool animate)
    {
        foreach (var tab in ToolTabs.Children.OfType<Button>())
        {
            var selected = (string)tab.Tag == name;
            tab.Foreground = (Brush)FindResource(selected ? "Text" : "Muted");
            if (!selected) continue;
            var origin = tab.TranslatePoint(new Point(0, 0), ToolTabs);
            ToolIndicatorMove.Y = origin.Y + tab.ActualHeight - ToolTabs.ActualHeight;
            var x = origin.X;
            Motion.Slide(ToolIndicatorMove, ToolIndicator, x + 10, Math.Max(0, tab.ActualWidth - 20), animate);
        }
    }

    private void RefreshTool()
    {
        if (tool == "Files" && fileTree is not null) LoadTree();
        if (tool == "Changes" && changeList is not null) _ = LoadChanges();
        if (tool == "Mission") RefreshMission();
        if (pty is not null && terminalRoot != Root)
        {
            terminalRoot = Root;
            pty.Write($"Set-Location -LiteralPath '{Root.Replace("'", "''")}'\r");
        }
    }

    private TextBox CodeBox() => new()
    {
        IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(12, 10, 12, 10),
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), AcceptsReturn = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private TextBlock Caption(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(10, 8, 0, 6), TextTrimming = TextTrimming.CharacterEllipsis };

    private Border Card(UIElement child, Thickness padding) => new() { Child = child, Padding = padding, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
        Background = (Brush)FindResource("GlassCard"), BorderBrush = (Brush)FindResource("GlassRim"), SnapsToDevicePixels = true };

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
        fileTitle = Caption("Pick a file to view it. It updates live as agents edit it.");
        fileView = CodeBox();
        var bottom = new DockPanel();
        DockPanel.SetDock(fileTitle, Dock.Top);
        bottom.Children.Add(fileTitle);
        bottom.Children.Add(fileView);
        LoadTree();
        return Split(Card(fileTree, new Thickness(6)), Card(bottom, new Thickness(2)));
    }

    private string? treeRoot;

    private void LoadTree()
    {
        if (fileTree is null || treeRoot == Root) return;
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
        if (fileView is null || fileTitle is null) return;
        try { fileView.Text = Preview(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { fileView.Text = ex.Message; }
        fileTitle.Text = Path.GetRelativePath(Root, path) + "  ·  live";
        fileWatch?.Dispose();
        fileWatch = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size, EnableRaisingEvents = true };
        fileWatch.Changed += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var offset = fileView.VerticalOffset;
                fileView.Text = Preview(path);
                fileView.ScrollToVerticalOffset(offset);
            }
            catch (IOException) { } // mid-write; the next change event reloads it
        });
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

    // One environment for every WebView2 in the app (they must agree on options). It never opens a remote debugging port: a port reaches every
    // task's tab and any local process, so agents drive tabs only through AgentDeck's managed browser tools (CoreWebView2 calls, per-task tabs).
    private Task<CoreWebView2Environment>? webEnvironment;
    private Task<CoreWebView2Environment> WebEnvironment() => webEnvironment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "webview"),
        new CoreWebView2EnvironmentOptions(BrowserDriver.EnvironmentArguments) { AreBrowserExtensionsEnabled = true });
    // Going Dark's Tor browser tabs: their own profile folder, so no cookie or cache from the normal profile rides along.
    private Task<CoreWebView2Environment>? torEnvironment;
    private Task<CoreWebView2Environment> BrowserEnvironment() => GoingDark.BrowserTor(settings)
        ? torEnvironment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "webview-tor"), new CoreWebView2EnvironmentOptions(GoingDark.TorArguments(GoingDark.TorPort(settings))))
        : WebEnvironment();

    // Tool calls from agents (DeckTools): they run in the visible Terminal and Browser tabs.
    private async Task<string> AgentTool(string name, System.Text.Json.Nodes.JsonObject args, CancellationToken ct = default)
    {
        string Arg(string key) => args[key]?.GetValue<string>() ?? throw new InvalidOperationException($"{key} is required.");
        int Num(string key, int fallback, int max) => Math.Clamp(args[key]?.GetValue<int>() ?? fallback, 1, max);
        AgentActivity.Report(name.StartsWith("browser") ? ActivityKind.Browser : ActivityKind.Command,
            args["command"]?.ToString() ?? args["url"]?.ToString() ?? name);
        switch (name)
        {
            case "terminal_run":
            {
                var command = Arg("command");
                var permission = WorkspaceSession.Current.Value?.Permission ?? RunMode.SelectedItem as string ?? "Ask";
                var alone = WorkspaceSession.Current.Value is { Unattended: true };
                var root = WorkspaceSession.Current.Value?.Root ?? (alone ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : Root);
                if (await ApproveAsync("Run in the Terminal?", command, Approvals.AsksIn(permission), phone: true, shown: $"Folder: {root}\n{command}") is { Ok: false } no) return no.Why;
                // Runs in AgentDeck's own terminal without switching panels; the Terminal tab shows the command when you look.
                Log("Agent ran a command in the Terminal"); // never the command itself: the log is a file, and a command can hold a path, a name or a key
                var seconds = TimeSpan.FromSeconds(Num("timeout_seconds", 120, 600));
                if (alone) return await RunHiddenCommandAsync(command, root, seconds, ct);
                // Stop: when the folder on the card is gone, nothing runs in another one.
                return await RunTerminalForAgent("Set-Location -LiteralPath '" + root.Replace("'", "''") + "' -ErrorAction Stop; " + command, seconds, ct);
            }
            case "terminal_read":
                var all = TerminalText;
                return all[Math.Max(0, all.Length - Num("chars", 4000, 50_000))..];
            case "browser_open":
            {
                var text = Arg("url").Trim();
                var url = BrowserAddress(text);
                var tab = await AgentTabAsync();
                var web = tab.Web;
                var core = web.CoreWebView2;
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ulong? id = null; // only this navigation counts, not an earlier one that ends now because of it
                void Starting(object? s, CoreWebView2NavigationStartingEventArgs e) => id ??= e.NavigationId;
                void Loaded(object? s, CoreWebView2NavigationCompletedEventArgs e) { if (e.NavigationId == id) done.TrySetResult(e.IsSuccess); }
                core.NavigationStarting += Starting;
                core.NavigationCompleted += Loaded;
                // A link that is a file would be saved without the download approval, so it is stopped and the agent is told what to use.
                var guard = tab.Watch is null ? tab.Watch = new DownloadWatch { Refuse = true } : null;
                bool ok;
                try
                {
                    Log("Agent opened " + url.GetLeftPart(UriPartial.Path));
                    core.Navigate(url.AbsoluteUri);
                    for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < 30_000 && browserTabs.Contains(tab) && !ct.IsCancellationRequested;)
                        if (await Task.WhenAny(done.Task, Task.Delay(250, ct)) == done.Task) break;
                    if (!browserTabs.Contains(tab)) return "Error: that tab closed itself before the page opened, so nothing was loaded. Call browser_open again.";
                    ok = done.Task.IsCompleted && done.Task.Result;
                    if (!ok && guard is { Seen.Task.IsCompleted: false }) await Task.WhenAny(guard.Seen.Task, Task.Delay(500, ct));
                }
                finally
                {
                    if (guard is not null) Unwatch(guard);
                    if (browserTabs.Contains(tab) && web.CoreWebView2 is { } still) { still.NavigationStarting -= Starting; still.NavigationCompleted -= Loaded; }
                }
                if (guard?.Stopped is { Count: > 0 } files) return $"Error: that address is a file ({string.Join(", ", files)}), not a page, so nothing was opened or saved. Call browser_download with this url to save and verify it.";
                return $"{(ok ? "Loaded" : "Still loading or failed")}: {web.CoreWebView2.DocumentTitle}\n{web.Source}" + await SignInHint(web);
            }
            case "browser_download":
            {
                var permission = WorkspaceSession.Current.Value?.Permission ?? RunMode.SelectedItem as string ?? "Ask";
                if (Approvals.Of(agentProfiles.FirstOrDefault(a => a.Id == WorkspaceSession.Current.Value?.AgentId)) == Approvals.ReadOnly)
                    return "Error: this agent is read only, so it cannot download files.";
                // Trust goes by the site the agent downloads from (the page it clicked on, or a direct link's site), not the file server, which is often a CDN.
                var url = args["url"]?.GetValue<string>();
                var from = DownloadSite(string.IsNullOrWhiteSpace(url) ? (await AgentBrowser()).CoreWebView2.Source : url);
                // The approval runs in the browser's download event, which does not carry this task: decide and remember the chat now,
                // or the card loses its chat and becomes a separate dialog.
                var task = WorkspaceSession.Current.Value;
                async Task<bool> Approve(string question)
                {
                    if (task is { Active: false }) return false; // a slow site started the file after its task had ended
                    var unreviewed = Unreviewed(task); // asked when the file is there: the phone may have changed the run since
                    if (unreviewed || TrustedSite(from, settings.TrustedDownloadSites)) { Log(unreviewed ? "Download saved without review, as asked for this task" : "Download from a trusted site saved without asking"); return true; }
                    WorkspaceSession.Current.Value = task;
                    return (await ApproveAsync("Save this file?", question, Approvals.AsksIn(permission), also: from.Length == 0 ? null : ("Always allow from " + from, () => TrustDownloads(from)), phone: true)).Ok;
                }
                var sub = args["folder"]?.GetValue<string>() ?? "";
                if (sub.Length > 0 && !AssetRequest.SafeFolder(sub)) return "Error: folder must be a plain folder name inside the download folder.";
                var saved = await BrowserDownloadAsync(url, args["click"]?.GetValue<string>(), Approve, TimeSpan.FromSeconds(Num("timeout_seconds", 300, 1800)), sub.Length > 0 ? Path.Combine(DownloadFolder, sub) : null, RefArg(args["ref"]),
                    name: args["file_name"]?.GetValue<string>(), sha256: args["sha256"]?.GetValue<string>(), ct: ct);
                task?.RecordDownload(saved); // completed in WebView2, hashed on disk
                return saved;
            }
            case "web_search":
            {
                if (WebSearch.Instance(settings.SearxngUrl) is not { } instance) return "Error: no SearXNG instance is set up. Use browser_open to search instead.";
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                try { return await JevScreenAsync(name, WebSearch.Describe(await WebSearch.SearchAsync(http, instance, Arg("query"), args["language"]?.ToString(), args["time_range"]?.ToString(), Num("max_results", 8, 20), ct)), ct); }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
                { return "Error: search failed: " + TextSafety.Clean(ex.Message); }
            }
            case "web_read":
            {
                try { return await JevScreenAsync(name, WebSearch.Describe(await WebSearch.ReadAsync(Arg("url"), ct)), ct); }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
                { return "Error: " + TextSafety.Clean(ex.Message) + " Use browser_open for pages that need scripts or a sign-in."; }
            }
            case "browser_read":
            {
                var web = await AgentBrowser();
                // innerText has no URLs, so a model could not open a result it read about; the visible links go along with the text.
                var page = await PageTextAsync(web.CoreWebView2, RefArg(args["from"]) ?? 0, Num("max_chars", 12_000, 100_000));
                return await JevScreenAsync(name, page, ct) + await SignInHint(web);
            }
            case "browser_elements":
                return await BrowserElementsAsync(args["query"]?.GetValue<string>(), RefArg(args["from"]) ?? 0, args["wait_seconds"] is { } wait ? Num("wait_seconds", 3, 30) : 3, ct, args["find"]?.ToString());
            case "browser_run_js" or "browser_sign_in" or "browser_click" or "browser_type":
            {
                // Your own request asking for the browser is the permission; only saved-password sign-in still asks.
                // Consent is per site, like Grok Bot's page consent: a script on a new site asks again.
                var tab = await AgentTabAsync();
                var web = tab.Web;
                if (WorkspaceSession.Current.Value is { } scope)
                {
                    var site = SiteOf(web.Source?.ToString());
                    // Sign-in has its own consent: clicking around a site earlier is not a yes to typing its saved password.
                    var signIn = name == "browser_sign_in";
                    var consent = signIn ? "signin:" + site : site;
                    var wouldAsk = !scope.ApprovedSites.Contains(consent) && (signIn || !settings.BrowserControl && !scope.Needs.Browser);
                    if (await ApproveAsync(signIn ? $"Sign in on {site} with a saved login?" : $"Control pages on {site}?", scope.Goal, wouldAsk) is { Ok: false } no) return no.Why;
                    scope.ApprovedSites.Add(consent);
                }
                if (name == "browser_click") return await BrowserClickAsync(RefArg(args["ref"]), args["text"]?.GetValue<string>(),
                    args["x"] is { } x && args["y"] is { } y ? (x.GetValue<double>(), y.GetValue<double>()) : null);
                if (name == "browser_type") return await BrowserTypeAsync(RefArg(args["ref"]), args["field"]?.GetValue<string>(), Arg("text"), args["submit"]?.GetValue<bool>() == true);
                if (name == "browser_sign_in")
                {
                    var secret = Arg("field") is "password" or "code";
                    if (secret && FillRefusal(tab) is { } unsafePage) return unsafePage;
                    var typed = tab.SecretTyped;
                    if (secret) tab.SecretTyped = tab.EverSecret = true; // before the fill, so no script gets in between
                    var told = await SignInAsync(web, Arg("label"), Arg("field"), args["selector"]?.GetValue<string>(), Vault.Load(store), a => { try { store.Append("vault-audit", a); } catch (Exception) { } },
                        code => RememberCode(tab, WorkspaceSession.Current.Value, code));
                    // With a reason in the error nothing was typed; without one the page went away mid-fill, so the guard stays.
                    if (secret) tab.SecretTyped = typed || !told.StartsWith("Error: ", StringComparison.Ordinal) || told == "Error: .";
                    return told;
                }
                // A script could read the password or code out of its box and return it encoded, past the scrub.
                if (TabGroup(tab).Any(t => t.SecretTyped))
                    return "Error: page scripts are off while this page has had a password or one-time code typed into it. Use browser_click on its sign-in, verify or continue button; they work again on the next page. To go on without signing in, load the page again with browser_open.";
                Log("Agent ran a script in the Browser");
                MarkScripted(tab);
                try { return await RunPageScriptAsync(web.CoreWebView2, Arg("script")); }
                finally { MarkScripted(tab); } // the page may have changed while the script was on its way
            }
            case "computer_windows" or "computer_screenshot" or "computer_elements" or "computer_action" or "computer_wait" or "computer_workflow":
                return await ComputerToolAsync(name, args);
            default: return $"Error: unknown tool {name}.";
        }
    }

    /// <summary>Runs an agent's script and says when it failed; the plain call answers null for an error, which reads like success.</summary>
    private static async Task<string> RunPageScriptAsync(CoreWebView2 core, string script)
    {
        var result = await core.ExecuteScriptWithResultAsync(script);
        // Models write a function body with "return" in it. That is a syntax error, so nothing has run yet and it is safe to run it as one.
        if (!result.Succeeded && result.Exception?.Message.Contains("Illegal return", StringComparison.Ordinal) == true)
            result = await core.ExecuteScriptWithResultAsync("(() => {" + script + "\n})()");
        return result.Succeeded ? result.ResultAsJson : "Error: the script failed: " + (result.Exception?.Message is { Length: > 0 } why ? why[..Math.Min(why.Length, 300)] : "unknown error");
    }

    private Task<WebView2> AgentBrowser() => OpenBrowserForAgentAsync();

    /// <summary>The site a page belongs to, for per-site consent: its host without "www.", or "this page" for blank and local pages.</summary>
    internal static string SiteOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? (uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host).ToLowerInvariant() : "this page";

    /// <summary>browser_sign_in: AgentDeck reads the page's host itself (the model cannot claim a site), resolves the saved value, and types it. The reply never holds the value.</summary>
    internal static async Task<string> SignInAsync(WebView2 web, string label, string field, string? selector, IReadOnlyList<VaultEntry> entries, Action<VaultAudit> audit, Action<string>? remember = null)
    {
        if (field is not ("username" or "password" or "code")) return "Error: field must be username, password or code.";
        if (!System.Text.RegularExpressions.Regex.IsMatch(label, "^[A-Za-z0-9 _-]{1,40}$")) return $"Error: no saved login named '{label}'.";
        var host = web.Source is { Scheme: "http" or "https" } page ? page.IdnHost : null;
        string value;
        try { value = Vault.Resolve($"{{{{vault:{label}.{field}}}}}", entries, host, audit); }
        catch (InvalidOperationException ex) { return "Error: " + ex.Message.Replace("in " + BrowserTool.Own.Name, "in the Browser tab"); }
        if (field == "code") remember?.Invoke(value); // before it is typed, so no reply can carry it
        var result = System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync(Vault.FillScript(selector, field, value, host!)));
        return result == "ok" ? $"Filled the {(field == "code" ? "2FA code" : field)} for {label} on {host}." : "Error: " + result + ".";
    }

    // Runs in the visible terminal; output is teed to a temp file so the agent gets exactly that command's output.
    internal async Task<string> RunTerminalForAgent(string command, TimeSpan timeout, CancellationToken ct = default)
    {
        // Chats take turns: the time limit starts when the shell is this command's, so its Ctrl+C cannot hit another chat's command.
        await terminalGate.WaitAsync(ct);
        try { return await RunInSharedShellAsync(command, timeout, ct); }
        finally { terminalGate.Release(); }
    }

    private readonly SemaphoreSlim terminalGate = new(1, 1);

    /// <summary>The line typed into the shared shell for an agent's command. The command travels encoded, so a trailing comment or an open quote cannot
    /// swallow the done marker, and a parse error lands in the catch. Failure follows the result, not stderr: Windows PowerShell sets $? to false when a
    /// program writes to stderr (git push, npm warnings) even if it exits with code 0, so that alone is not a failure. A nonzero exit code, a failing
    /// cmdlet and an exception still are. Stderr lines reach the output as plain text, not as error records.</summary>
    internal static string TerminalLine(string command, string id, string file)
    {
        var failed = "AGENTDECK-FAILED-" + id;
        var script = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{command}\nif (!$? -and !($LASTEXITCODE -eq 0 -and \"$($Error[0].FullyQualifiedErrorId)\" -like 'NativeCommandError*')) {{ '{failed}' }}"));
        return $"& {{ try {{ & ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{script}')))) }} catch {{ '{failed}'; $_.Exception.Message }} }} *>&1 | " +
            "ForEach-Object { if ($_ -is [Management.Automation.ErrorRecord] -and $_.FullyQualifiedErrorId -like 'NativeCommandError*') { $_.Exception.Message } else { $_ } } | " +
            $"Tee-Object -FilePath '{file.Replace("'", "''")}'; 'AGENTDECK-DONE-' + '{id}'";
    }

    /// <summary>What terminal_run answers from a finished command's output. Long output keeps its end, where a build or a test prints its result, and
    /// the first line says how much of the start is missing, so the end is never read as the whole output.</summary>
    internal static string TerminalResult(string output, string id)
    {
        static string Tail(string text, int max) => text.Length <= max ? text
            : $"[Cut: this is the last {max:N0} of {text.Length:N0} characters. The start is missing, with any error it held. To see it, run the command again with less output or send the output to a file and read that.]\n" + text[^max..];
        var failed = "AGENTDECK-FAILED-" + id;
        if (!output.Contains(failed, StringComparison.Ordinal)) return output.Length == 0 ? "(no output)" : Tail(output, 30_000);
        return "Error: terminal command failed. " + Tail(output.Replace(failed, "").Trim(), 29_500);
    }

    private async Task<string> RunInSharedShellAsync(string command, TimeSpan timeout, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(Path.GetTempPath(), $"agentdeck-{id}.txt");
        TerminalWrite("> " + command);
        RunTerminal(TerminalLine(command, id, file));
        var shell = pty;
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            // The command closed the shell (exit, or a crash): its done marker will never print, so say so now and not after the whole wait.
            if (!ReferenceEquals(pty, shell) && !TerminalText.Contains("AGENTDECK-DONE-" + id))
            {
                try { File.Delete(file); } catch (IOException) { }
                return "Error: the shell closed before the command finished (it ran exit or crashed). The next terminal_run opens a new shell.";
            }
            if (TerminalText.Contains("AGENTDECK-DONE-" + id))
            {
                var output = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
                try { File.Delete(file); } catch (IOException) { }
                return TerminalResult(output, id);
            }
            try { await Task.Delay(150, ct).ConfigureAwait(false); } // polls a thread-safe log, so it never needs the UI thread
            catch (OperationCanceledException)
            {
                shell?.Write("\x03"); // Stop ends the command too, and frees the shell for other chats
                try { File.Delete(file); } catch (IOException) { }
                throw;
            }
        }
        // One shell serves every chat: a command left running would swallow whatever the next one types. Stop it and free the shell.
        shell?.Write("\x03");
        try { File.Delete(file); } catch (IOException) { }
        return $"Error: the command was still running after {timeout.TotalSeconds:0}s, so it was stopped (Ctrl+C). terminal_read shows what it printed. Start a program that should keep running, like a dev server, with Start-Process so it does not hold the shell.";
    }
    private Microsoft.Web.WebView2.Wpf.WebView2? terminalWeb;
    private Pty? pty;
    private bool terminalReady;
    private readonly List<byte[]> terminalPending = [];
    private short termCols = 100, termRows = 28;
    private readonly System.Text.Decoder terminalDecoder = new UTF8Encoding(false).GetDecoder();

    // A real terminal: xterm.js in WebView2 drawing a Windows pseudo console. Click in and type; colors, history, Tab completion and full-screen programs work.
    private FrameworkElement TerminalView()
    {
        terminalWeb = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(20, 23, 25) };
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
        restart.Click += (_, _) => { StartTerminal(); terminalWeb?.Focus(); };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(restart);
        bar.Children.Add(admin);
        var view = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        view.Children.Add(bar);
        view.Children.Add(new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = terminalWeb });
        view.Loaded += async (_, _) => await InitTerminalPageAsync(view);
        StartTerminal();
        return view;
    }

    private async Task InitTerminalPageAsync(DockPanel view)
    {
        if (terminalWeb is null || terminalWeb.CoreWebView2 is not null) return;
        try
        {
            await terminalWeb.EnsureCoreWebView2Async(await WebEnvironment());
            var core = terminalWeb.CoreWebView2!;
            core.SetVirtualHostNameToFolderMapping("agentdeck.terminal", Path.Combine(AppContext.BaseDirectory, "Terminal"), CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += (_, e) =>
            {
                using var message = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
                var root = message.RootElement;
                switch (root.Str("t"))
                {
                    case "data": if (root.Str("d") is string typed) pty?.Write(typed); break;
                    case "resize":
                        termCols = (short)Math.Clamp(root.Int("c") ?? 100, 2, 500);
                        termRows = (short)Math.Clamp(root.Int("r") ?? 28, 2, 200);
                        pty?.Resize(termCols, termRows);
                        break;
                    case "ready":
                        terminalReady = true;
                        foreach (var chunk in terminalPending) PostToTerminal(chunk);
                        terminalPending.Clear();
                        break;
                }
            };
            core.Navigate("https://agentdeck.terminal/index.html");
        }
        catch (Exception ex) { view.Children.Add(Caption("The terminal needs the Microsoft WebView2 runtime: " + ex.Message)); }
    }

    private void PostToTerminal(byte[] bytes)
    {
        if (terminalWeb?.CoreWebView2 is { } core) core.PostWebMessageAsJson("\"" + Convert.ToBase64String(bytes) + "\"");
    }

    /// <summary>Types a command into the terminal and presses Enter.</summary>
    internal void RunTerminal(string command)
    {
        if (pty is null) StartTerminal();
        pty!.Write(command + "\r");
    }

    private readonly StringBuilder terminalLog = new();
    internal string TerminalText { get { lock (terminalLog) return terminalLog.ToString(); } }

    [System.Text.RegularExpressions.GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[()][0-9A-B]|[=>])")]
    private static partial System.Text.RegularExpressions.Regex Escapes();

    private void StartTerminal()
    {
        StopTerminal();
        terminalRoot = Root;
        Directory.CreateDirectory(terminalRoot);
        var started = Pty.Start("powershell.exe -NoLogo", terminalRoot, termCols, termRows);
        started.Output += bytes =>
        {
            var chars = new char[terminalDecoder.GetCharCount(bytes, 0, bytes.Length)];
            terminalDecoder.GetChars(bytes, 0, bytes.Length, chars, 0);
            var text = new string(chars);
            // Windows asks the terminal where the cursor is before it shows anything. With no screen attached yet (or in tests) nobody would answer, so answer for it.
            if (!terminalReady && text.Contains("[6n")) started.Write("[1;1R");
            lock (terminalLog)
            {
                terminalLog.Append(Escapes().Replace(text, ""));
                if (terminalLog.Length > 200_000) terminalLog.Remove(0, 50_000);
            }
            Dispatcher.InvokeAsync(() => ShowInTerminal(bytes));
        };
        started.Exited += () => Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(pty, started)) return;
            TerminalWrite("[shell exited. The next command opens a new one.]");
            pty = null; // a dead shell swallows every later command: the next RunTerminal starts a fresh one
            started.Dispose();
        });
        pty = started;
        TerminalWrite($"PowerShell in {terminalRoot}");
    }

    private void StopTerminal()
    {
        var old = pty;
        pty = null;
        old?.Dispose();
    }

    // Host notes drawn in the terminal and kept in the log.
    private void TerminalWrite(string line)
    {
        lock (terminalLog) terminalLog.AppendLine(line);
        var bytes = Encoding.UTF8.GetBytes("\r\n\u001b[2m" + line + "\u001b[0m\r\n");
        Dispatcher.InvokeAsync(() => ShowInTerminal(bytes));
    }

    // Until the page is up output waits here, newest kept: a shell with no terminal view open would otherwise pile up without limit.
    private void ShowInTerminal(byte[] bytes)
    {
        if (terminalReady) { PostToTerminal(bytes); return; }
        terminalPending.Add(bytes);
        while (terminalPending.Count > 1 && terminalPending.Sum(c => c.Length) > 200_000) terminalPending.RemoveAt(0);
    }

    // Coalesce token bursts. Catching up with the network is not the same as receiving
    // a final answer. Only the provider's final event builds interactive content.
    private void Type(TextBox box, string text)
    {
        if (!typing.TryGetValue(box, out var reveal)) typing[box] = reveal = new Reveal();
        if (!text.StartsWith(reveal.Target, StringComparison.Ordinal)) reveal.Drawn = -1;
        reveal.Target = text;
        reveal.Shown = Math.Min(reveal.Shown, text.Length);
        if (!tickOn) { tickOn = true; lastTick = System.Diagnostics.Stopwatch.GetTimestamp(); CompositionTarget.Rendering += TypeTick; }
    }

    private void FinishAnswer(TextBox box, string text)
    {
        typing.Remove(box);
        StopIdleTyping();
        ShowAnswer(box, text);
        ShowWhenText(box);
        if (box.IsLoaded) FollowEnd();
    }

    private bool tickOn;

    private void StopIdleTyping()
    {
        if (tickOn && typing.Values.All(r => r.Drawn == r.Target.Length)) { CompositionTarget.Rendering -= TypeTick; tickOn = false; }
    }

    private void TypeTick(object? sender, EventArgs e)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - lastTick) / (double)System.Diagnostics.Stopwatch.Frequency, 0, 0.1);
        lastTick = now;
        var painted = false;
        foreach (var (box, reveal) in typing.ToArray())
        {
            var target = reveal.Target;
            var gap = target.Length - reveal.Shown;
            reveal.Shown = Motion.On ? Math.Min(target.Length, reveal.Shown + Math.Max(90, gap * 7) * dt) : target.Length;
            var whole = (int)reveal.Shown;
            if (Motion.On)
                while (whole > 0 && whole < target.Length && whole - (int)reveal.Shown < 8 && !char.IsWhiteSpace(target[whole - 1])) whole++;
            if (whole > 0 && whole < target.Length && char.IsHighSurrogate(target[whole - 1])) whole--;
            var due = (now - reveal.Painted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= (whole > 4000 ? 120 : 60);
            if (whole != reveal.Drawn && due)
            {
                ShowAnswer(box, target[..whole], reveal);
                ShowWhenText(box);
                reveal.Drawn = whole;
                reveal.Painted = now;
                painted |= box.IsLoaded;
            }
            // Keep the cursor between token bursts so a pause never restarts the whole paragraph.
            if (reveal.Drawn == target.Length && reveal.Target == target) reveal.Shown = target.Length;
        }
        if (painted) FollowEnd();
        StopIdleTyping();
    }

    // Keep following new output only while the reader is already at the bottom.
    private bool AtEnd => !Motion.Gliding(ConversationScroll) && ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset < 160;
    private void FollowEnd()
    {
        if (AtEnd) ConversationScroll.ScrollToEnd();
    }

    // Reasoning models whose template opens <think> for them stream their thinking with only the closing tag, so it showed as the answer and then vanished.
    // Learned per model: its next replies keep open thinking out of the answer until it closes.
    // shortcut: a learned model that answers without thinking shows its text only when the reply finishes; track think on/off per run if that bites.
    private HashSet<string>? bareThinkers;
    private string HideOpenThinking(string model, string text, bool final)
    {
        bareThinkers ??= store.Load<HashSet<string>>("bare-thinkers", []);
        var closes = text.Contains("</think>", StringComparison.OrdinalIgnoreCase);
        if (text.Contains("<think>", StringComparison.OrdinalIgnoreCase)) return text;
        if (closes) { if (bareThinkers.Add(model)) store.Save("bare-thinkers", bareThinkers); return text; }
        return !final && bareThinkers.Contains(model) ? "<think>" + text : text;
    }
}
