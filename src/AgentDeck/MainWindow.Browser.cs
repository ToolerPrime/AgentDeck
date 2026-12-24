using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

public partial class MainWindow
{
    private sealed class BrowserTab
    {
        public WebView2 Web { get; } = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(20, 23, 25) };
        public string Title { get; set; } = "New tab";
        public string? Error { get; set; }
        public Task<bool>? Initialization { get; set; }
        /// <summary>The task working in this tab. While it runs, no other task is given the tab.</summary>
        public object? Owner { get; set; }
        /// <summary>Order of claims: a task's newest tab is the one it works in (a click that opens a new tab moves it there).</summary>
        public long Claimed { get; set; }
        public string? Chat { get; set; }
        /// <summary>Opened for a task, not by the person, so another task may reuse it once it is free.</summary>
        public bool ForAgent { get; init; }
        public DownloadWatch? Watch { get; set; }
        /// <summary>Where the finder pointed in this tab's pages. A press there needs the person.</summary>
        public List<PageGuess> Guesses { get; } = [];
        /// <summary>The page and the description last looked for, so asking again gets a look at the picture although the page has a control with a fitting name.</summary>
        public (string Page, string What)? NotNamed { get; set; }
        /// <summary>A click or Enter whose page had not answered when the tool replied. Nothing else is clicked until it is settled, so a slow form is not sent twice.</summary>
        public (string What, NavigationWatch Page)? Unsettled { get; set; }
        /// <summary>An agent's script ran in the page now loaded. It can leave a listener behind, so no password or code is typed there. Kept here, not in the page, where a script could clear it.</summary>
        public bool Scripted { get; set; }
        /// <summary>A saved password or a one-time code was typed into the page now loaded. No agent script runs there.</summary>
        public bool SecretTyped { get; set; }
        // Back and Forward can bring an earlier page back just as it was, so those remember what ever happened in this tab.
        public bool EverScripted { get; set; }
        public bool EverSecret { get; set; }
        /// <summary>One-time codes typed in this tab. The next task that gets the tab scrubs them too. In memory only.</summary>
        public List<string> Codes { get; } = [];
        /// <summary>Shared by a tab and the tabs its pages opened: those pages can reach into each other.</summary>
        public object Group { get; set; } = new();
        public bool Leased => Owner is WorkspaceSession { Active: true } or BrowserOwner { Active: true };
    }

    private readonly List<BrowserTab> browserTabs = [];
    private BrowserTab? selectedBrowserTab;
    private Grid? browserPages;
    private StackPanel? browserTabStrip;
    private TextBox? browserAddress;
    private TextBlock? browserNotice;
    internal WebView2? BrowserWeb => selectedBrowserTab?.Web;
    internal int BrowserTabCount => browserTabs.Count;

    private FrameworkElement BrowserView()
    {
        var tabs = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var add = BrowserButton("", "New browser tab", () => AddBrowserTab(focusAddress: true));
        DockPanel.SetDock(add, Dock.Right);
        tabs.Children.Add(add);
        browserTabStrip = new StackPanel { Orientation = Orientation.Horizontal };
        tabs.Children.Add(new ScrollViewer { Content = browserTabStrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });

        browserAddress = new TextBox { Style = (Style)FindResource("PillBox"), Margin = new Thickness(6, 0, 6, 0) };
        AutomationProperties.SetName(browserAddress, "Browser address");
        browserAddress.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            var text = browserAddress.Text.Trim();
            if (text.Length == 0) return;
            var tab = selectedBrowserTab ?? AddBrowserTab();
            if (await StartBrowserTabAsync(tab))
                tab.Web.CoreWebView2.Navigate(BrowserAddress(text).AbsoluteUri);
        };
        browserAddress.GotKeyboardFocus += (_, _) => browserAddress.SelectAll();

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var button in new[]
        {
            BrowserButton("", "Back", () => { if (BrowserWeb is { CanGoBack: true } web) web.GoBack(); }),
            BrowserButton("", "Forward", () => { if (BrowserWeb is { CanGoForward: true } web) web.GoForward(); }),
            BrowserButton("", "Reload", () => BrowserWeb?.CoreWebView2?.Reload())
        })
        {
            DockPanel.SetDock(button, Dock.Left);
            bar.Children.Add(button);
        }
        var outside = BrowserButton("\uE774", "Open in your own browser", () =>
        {
            if (BrowserWeb?.Source is { Scheme: "http" or "https" } url)
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        });
        DockPanel.SetDock(outside, Dock.Right);
        bar.Children.Add(outside);
        var popOut = BrowserButton("\uE8A7", "Pop out or dock the browser", ToggleBrowserWindow);
        DockPanel.SetDock(popOut, Dock.Right);
        bar.Children.Add(popOut);
        var done = new Button { Content = "I'm done", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4), BorderBrush = (Brush)FindResource("Mint"),
            Foreground = (Brush)FindResource("Mint"), Background = Brushes.Transparent, ToolTip = "Tell the agent you finished in the browser so it takes back over" };
        done.Click += (_, _) => HandBrowserBack();
        DockPanel.SetDock(done, Dock.Right);
        bar.Children.Add(done);
        teachButton = new Button { Content = "Teach", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4),
            ToolTip = "Show AgentDeck a task in the browser once and keep it as a skill" };
        teachButton.Click += (_, _) => ToggleTeach();
        DockPanel.SetDock(teachButton, Dock.Right);
        bar.Children.Add(teachButton);
        var point = BrowserButton("\uE7C9", "Point at an element so the chat knows exactly which one you mean", PickElement);
        DockPanel.SetDock(point, Dock.Right);
        bar.Children.Add(point);
        bar.Children.Add(browserAddress);

        browserPages = new Grid { Background = (Brush)FindResource("Canvas") };
        browserNotice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12),
            Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center };
        browserPages.Children.Add(browserNotice);
        var view = new DockPanel();
        DockPanel.SetDock(tabs, Dock.Top);
        DockPanel.SetDock(bar, Dock.Top);
        view.Children.Add(tabs);
        view.Children.Add(bar);
        view.Children.Add(browserPages);
        AddBrowserTab();
        Closed += (_, _) =>
        {
            var tabsToClose = browserTabs.ToArray();
            browserTabs.Clear();
            selectedBrowserTab = null;
            foreach (var tab in tabsToClose) tab.Web.Dispose();
        };
        return view;
    }

    private Button BrowserButton(string glyph, string name, Action click, double size = 30)
    {
        var button = new Button { Style = (Style)FindResource("RoundIcon"), Width = size, Height = size, ToolTip = name,
            Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12 } };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    internal void NewBrowserTab()
    {
        if (browserPages is null)
        {
            ShowTool("Browser", false);
            browserAddress!.Focus();
            return;
        }
        AddBrowserTab(focusAddress: true);
    }

    private BrowserTab AddBrowserTab(bool focusAddress = false, bool popup = false, object? owner = null, bool select = true)
    {
        var tab = new BrowserTab { ForAgent = owner is not null };
        if (owner is not null) Claim(tab, owner);
        if (!popup) tab.Web.Loaded += async (_, _) => await StartBrowserTabAsync(tab);
        browserTabs.Add(tab);
        if (!select) ShowBrowserTabs(); // off screen before it joins the page, so it never flashes over the tab in view
        browserPages!.Children.Add(tab.Web);
        if (select) SelectBrowserTab(tab); else RefreshBrowserTabs();
        if (focusAddress) browserAddress!.Focus();
        return tab;
    }

    internal bool SwitchBrowserTab(int index)
    {
        if (index < 0 || index >= browserTabs.Count) return false;
        var tab = browserTabs[index];
        if (BrowserUser is { } user)
        {
            if (tab.Leased && !ReferenceEquals(tab.Owner, user)) throw new InvalidOperationException($"Tab {index} is in use by another task. Use a tab of your own, or navigate in the one you have.");
            var inView = selectedBrowserTab is null || ReferenceEquals(selectedBrowserTab.Owner, user);
            Claim(tab, user);
            if (!inView) { ShowBrowserTabs(); return true; } // someone else's tab is in view; leave it there
        }
        SelectBrowserTab(tab);
        return true;
    }

    private long browserClaims;
    /// <summary>Who is asking for the browser: the task whose tool call this is, or a run that has no tool session.</summary>
    private static object? BrowserUser => (object?)WorkspaceSession.Current.Value ?? BrowserOwner.Current.Value;
    private void Claim(BrowserTab tab, object owner)
    {
        tab.Owner = owner;
        tab.Chat = (owner as WorkspaceSession)?.ProjectId;
        tab.Claimed = ++browserClaims;
        if (owner is WorkspaceSession session) foreach (var code in tab.Codes) session.RememberCode(code);
    }

    private BrowserTab[] TabGroup(BrowserTab tab) => browserTabs.Where(t => ReferenceEquals(t.Group, tab.Group)).Append(tab).Distinct().ToArray();
    private static void RememberCode(BrowserTab tab, WorkspaceSession? session, string code) { tab.Codes.Add(code); session?.RememberCode(code); }
    private void MarkScripted(BrowserTab tab) { foreach (var t in TabGroup(tab)) t.Scripted = t.EverScripted = true; }
    /// <summary>Why no password or code may be typed into this tab now, or null.</summary>
    private string? FillRefusal(BrowserTab tab) => TabGroup(tab).Any(t => t.Scripted)
        ? "Error: a page script ran on this page, so AgentDeck does not type a password or code into it. Load the page again with browser_open, do not use browser_run_js on it, and try again. If it cannot be loaded again, ask the person to type it in the Browser tab themselves."
        : null;

    internal void CloseBrowserTab(int index)
    {
        if (index < 0 || index >= browserTabs.Count) return;
        var tab = browserTabs[index];
        browserTabs.RemoveAt(index);
        browserPages!.Children.Remove(tab.Web);
        // A window that closes itself before any file started was only a step on the way; the page that opened it may still start the file.
        if (tab.Watch is { } watch && !(watch.Popups.Remove(tab) && !watch.Seen.Task.IsCompleted)) watch.Closed();
        tab.Web.Dispose();
        if (selectedBrowserTab == tab)
            SelectBrowserTab(browserTabs.Count == 0 ? null : browserTabs[Math.Min(index, browserTabs.Count - 1)]);
        else RefreshBrowserTabs();
    }

    private void SelectBrowserTab(BrowserTab? selected)
    {
        selectedBrowserTab = selected;
        ShowBrowserTabs();
        RefreshBrowserTabs();
        UpdateBrowserAddress(true);
    }

    // A tab a running task works in stays laid out at full size, moved out of view: a collapsed page stops its timers and gets no clicks or screenshots.
    private void ShowBrowserTabs()
    {
        foreach (var tab in browserTabs)
        {
            var working = tab != selectedBrowserTab && tab.Leased;
            tab.Web.Margin = working ? new Thickness(-20000, 0, 20000, 0) : default;
            tab.Web.Visibility = tab.Error is null && (working || tab == selectedBrowserTab) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RefreshBrowserTabs()
    {
        if (browserTabStrip is null) return;
        browserTabStrip.Children.Clear();
        foreach (var tab in browserTabs)
        {
            var index = browserTabs.IndexOf(tab);
            var title = new TextBlock { Text = tab.Title, MaxWidth = 128, TextTrimming = TextTrimming.CharacterEllipsis };
            var select = new Button { Content = title, ToolTip = tab.Title, Padding = new Thickness(8, 3, 3, 3),
                Style = (Style)FindResource("QuietButton") };
            AutomationProperties.SetName(select, $"Browser tab {index + 1}: {tab.Title}");
            AutomationProperties.SetItemStatus(select, tab == selectedBrowserTab ? "Active" : "Inactive");
            select.Click += (_, _) => SelectBrowserTab(tab);
            var close = BrowserButton("", $"Close browser tab {index + 1}: {tab.Title}", () => CloseBrowserTab(browserTabs.IndexOf(tab)), 24);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Children = { select, close } };
            browserTabStrip.Children.Add(new Border { Child = header, CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource(tab == selectedBrowserTab ? "GlassRim" : "Line") is var rim && tab == selectedBrowserTab ? rim : Brushes.Transparent,
                Background = (Brush)FindResource(tab == selectedBrowserTab ? "Control" : "GlassCard"), Margin = new Thickness(0, 0, 6, 0) });
        }
    }

    private void UpdateBrowserAddress(bool replaceDraft)
    {
        if (browserAddress is null || browserNotice is null) return;
        if (replaceDraft || !browserAddress.IsKeyboardFocused)
            browserAddress.Text = selectedBrowserTab?.Web.Source is { Scheme: "http" or "https" } url ? url.AbsoluteUri : "";
        browserNotice.Text = selectedBrowserTab?.Error ?? (selectedBrowserTab is null ? "Open a tab to browse." : "");
        browserNotice.Visibility = browserNotice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task<bool> StartBrowserTabAsync(BrowserTab tab) => tab.Initialization ??= InitializeBrowserTabAsync(tab);

    private async Task<bool> InitializeBrowserTabAsync(BrowserTab tab)
    {
        try
        {
            var environment = await BrowserEnvironment();
            if (!browserTabs.Contains(tab)) return false;
            await tab.Web.EnsureCoreWebView2Async(environment);
            if (!browserTabs.Contains(tab)) return false;
            var core = tab.Web.CoreWebView2!;
            // Brave-like privacy: Strict tracking prevention blocks trackers and the ad networks that ride on them. Persists in the profile.
            if (core.Profile is { } profile) profile.PreferredTrackingPreventionLevel = Microsoft.Web.WebView2.Core.CoreWebView2TrackingPreventionLevel.Strict;
            // Real ad blocking (cosmetic ads, YouTube): load uBlock Origin into the profile. First run downloads it; failures leave browsing intact.
            _ = AdBlock.EnsureAsync(core).ContinueWith(t => Log("Ad blocker: " + ShortError(t.Exception!.InnerException ?? t.Exception!)), TaskContinuationOptions.OnlyOnFaulted);
            if (!KeepWindowOnPageClose(tab.Web, core)) Log("Browser: this WebView2 version may close AgentDeck when a page closes its window");
            core.SourceChanged += (_, _) => { if (tab == selectedBrowserTab) UpdateBrowserAddress(false); };
            core.DocumentTitleChanged += (_, _) =>
            {
                tab.Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "New tab" : core.DocumentTitle;
                RefreshBrowserTabs();
            };
            var history = 0UL;
            core.NavigationStarting += (_, e) =>
            {
                if (e.NavigationKind != CoreWebView2NavigationKind.BackOrForward) return;
                history = e.NavigationId;
                tab.Scripted |= tab.EverScripted; tab.SecretTyped |= tab.EverSecret;
            };
            // Raised for a new document only, not for a page that changes its own address.
            core.ContentLoading += (_, e) => { if (e.NavigationId != history) tab.Scripted = tab.SecretTyped = false; };
            core.NewWindowRequested += (_, e) => BrowserPopup(tab, e);
            core.WindowCloseRequested += (_, _) => Dispatcher.InvokeAsync(async () =>
            {
                if (tab.Watch is { Refuse: false } watch)
                {
                    // A popup can request close while WebView2 is still dispatching DownloadStarting.
                    // Only defer scripted closes for the original task's download popup.
                    if (watch.Popups.Contains(tab) && !watch.Seen.Task.IsCompleted)
                        await Task.WhenAny(watch.Seen.Task, watch.Result.Task, Task.Delay(TimeSpan.FromSeconds(2), watch.Stop));
                    if (!browserTabs.Contains(tab) || tab.Watch is { } current && current != watch) return;
                    if (watch.Seen.Task.IsCompleted) await watch.Result.Task;
                }
                CloseBrowserTab(browserTabs.IndexOf(tab));
            });
            core.DownloadStarting += (_, e) => BrowserDownloadStarting(tab, e);
            // Chromium blocks a site's second scripted download in a tab ("tried to download multiple files"). While the agent is downloading,
            // that is the point; each file still goes through the approval.
            core.PermissionRequested += (_, e) =>
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads && tab.Watch is { Refuse: false }) e.State = CoreWebView2PermissionState.Allow;
            };
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException
            or WebView2RuntimeNotFoundException or System.IO.IOException)
        {
            if (browserTabs.Contains(tab))
            {
                tab.Error = "Could not start the browser. " + ShortError(ex);
                if (tab == selectedBrowserTab) SelectBrowserTab(tab);
            }
            return false;
        }
    }

    /// <summary>The WebView2 WPF control answers a page's window.close() by closing the whole WPF window it sits in (WebView2Base,
    /// SDK 1.0.4370). In AgentDeck that is the main window: it closed the app, or with a task running cancelled every task.
    /// Only the tab closes (WindowCloseRequested above), so the control's own handler is taken off. Returns false if the SDK no longer has it.</summary>
    internal static bool KeepWindowOnPageClose(Microsoft.Web.WebView2.Wpf.WebView2 web, CoreWebView2 core)
    {
        const System.Reflection.BindingFlags Own = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
        // The handler lives on the control's inner WebView2Base (its field m_webview2Base in this SDK), not on the control itself.
        foreach (var field in typeof(Microsoft.Web.WebView2.Wpf.WebView2).GetFields(Own))
            if (field.FieldType.GetMethod("CoreWebView2_WindowCloseRequested", Own) is { } closes && field.GetValue(web) is { } inner)
            {
                core.WindowCloseRequested -= (EventHandler<object>)Delegate.CreateDelegate(typeof(EventHandler<object>), inner, closes);
                return true;
            }
        return false;
    }

    private async void BrowserPopup(BrowserTab opener, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        // A download page that counts down first opens its window without a click of its own; the task asked for that download.
        if (!e.IsUserInitiated && opener.Watch is not { Refuse: false } || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https" or "about")) return;
        var deferral = e.GetDeferral();
        try
        {
            // The task follows its page into the new tab, as a person would; the tab it came from stays its own.
            var tab = AddBrowserTab(popup: true, owner: opener.Leased ? opener.Owner : null, select: opener == selectedBrowserTab);
            tab.Group = opener.Group;
            tab.Watch = opener.Watch;
            opener.Watch?.Popups.Add(tab);
            if (await StartBrowserTabAsync(tab)) e.NewWindow = tab.Web.CoreWebView2;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log("Browser could not open a new tab: " + ShortError(ex));
        }
        finally { deferral.Complete(); }
    }

    private string ListBrowserTabs() => browserTabs.Count == 0 ? "No browser tabs are open." :
        string.Join("\n", browserTabs.Select((tab, index) =>
            $"[{index}] " + (tab.Leased && !ReferenceEquals(tab.Owner, BrowserUser) ? "(in use by another task)" : $"{tab.Title} {tab.Web.Source}{(tab == (OwnTab() ?? selectedBrowserTab) ? " (active)" : "")}")));

    private BrowserTab? OwnTab() => BrowserUser is { } user ? browserTabs.Where(t => ReferenceEquals(t.Owner, user)).MaxBy(t => t.Claimed) : null;

    /// <summary>The tab the asking task works in. It keeps its own tab for its whole run, so tasks running side by side never act on each
    /// other's page: the first one takes the tab in view, the next gets a free one or a new one behind it.</summary>
    private async Task<BrowserTab> AgentTabAsync(bool show = false)
    {
        if (tool != "Browser" || MonitorPanel.Visibility != Visibility.Visible)
            ShowTool("Browser", false);
        var user = BrowserUser;
        var tab = OwnTab();
        if (tab is null)
        {
            var chat = (user as WorkspaceSession)?.ProjectId;
            tab = selectedBrowserTab is { Leased: false } inView ? inView
                : browserTabs.FirstOrDefault(t => t.ForAgent && !t.Leased && t.Chat == chat) ?? browserTabs.FirstOrDefault(t => t.ForAgent && !t.Leased)
                ?? AddBrowserTab(owner: user, select: selectedBrowserTab is null);
            if (user is not null) Claim(tab, user);
            ShowBrowserTabs();
        }
        if (show && tab != selectedBrowserTab) SelectBrowserTab(tab);
        return await StartBrowserTabAsync(tab) ? tab
            : throw new InvalidOperationException(tab.Error ?? "The browser tab was closed.");
    }

    private async Task<WebView2> OpenBrowserForAgentAsync(bool show = false) => (await AgentTabAsync(show)).Web;

    /// <summary>After the person worked in the browser for a task, it goes on from the page they left in view.</summary>
    private string FollowPerson(string reply)
    {
        if (BrowserUser is { } user && selectedBrowserTab is { } tab && (!tab.Leased || ReferenceEquals(tab.Owner, user))) Claim(tab, user);
        return reply;
    }

    private Uri BrowserAddress(string text) => GoingDark.Address(text, GoingDark.BrowserTor(settings));

    private Window? browserWindow;

    // Moves the browser into its own resizable window (maximize, minimize, snap) and back into the side panel.
    private void ToggleBrowserWindow()
    {
        if (!tools.TryGetValue("Browser", out var view)) return;
        if (browserWindow is { } open) { open.Close(); return; }
        ToolHost.Children.Remove(view);
        view.Visibility = Visibility.Visible;
        var host = new Border { Background = (Brush)FindResource("Panel"), Padding = new Thickness(12), Child = view };
        browserWindow = new Window { Title = "AgentDeck browser", Owner = LiveOwner(this), Width = Math.Max(900, ActualWidth * 0.7), Height = Math.Max(640, ActualHeight * 0.8),
            Content = host, Background = (Brush)FindResource("Panel"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icon };
        browserWindow.Closed += (_, _) =>
        {
            host.Child = null;
            browserWindow = null;
            if (!ToolHost.Children.Contains(view)) ToolHost.Children.Add(view);
            view.Visibility = tool == "Browser" ? Visibility.Visible : Visibility.Collapsed;
        };
        browserWindow.Show();
        ShowTool("Activity", false);
    }

    // "I'm done": the person finished a step in the browser (a sign-in, a captcha, a choice); the agent continues from the page as it is now.
    // Sent silently (no chat bubble); if the agent is still finishing its step, it goes as soon as that step ends.
    private async void HandBrowserBack()
    {
        // The chat whose agent used this tab, which is not always the one on screen. The message waits until that chat is open.
        var chat = projects.FirstOrDefault(p => p.Id == selectedBrowserTab?.Chat) ?? project;
        if (chat is null || !handingBack.Add(chat.Id)) return;
        try
        {
            var page = BrowserWeb?.Source?.AbsoluteUri;
            ComposerStatus.Text = project?.Id == chat.Id ? "Handing control back to the agent…" : $"Open \u201c{chat.SidebarTitle}\u201d to hand the browser back to its agent.";
            while (project?.Id != chat.Id || activeRun is not null || preparing)
            {
                if (!projects.Any(p => p.Id == chat.Id)) return;
                await Task.Delay(250);
            }
            var typed = Prompt.Text;
            Prompt.Text = page is null ? "I'm done in the browser. Take back over and continue." : $"I'm done in the browser (now on {page}). Take back over and continue.";
            if (browserWindow is { } window) window.WindowState = WindowState.Minimized;
            silentPrompt = true;
            try { await SubmitAsync(); }
            finally
            {
                silentPrompt = false;
                Prompt.Text = typed; // keep whatever the person had typed in the composer
            }
        }
        finally { handingBack.Remove(chat.Id); }
    }
    private readonly HashSet<string> handingBack = [];
    private bool silentPrompt;
}
