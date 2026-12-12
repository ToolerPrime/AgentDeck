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

    private BrowserTab AddBrowserTab(bool focusAddress = false, bool popup = false)
    {
        var tab = new BrowserTab();
        if (!popup) tab.Web.Loaded += async (_, _) => await StartBrowserTabAsync(tab);
        browserTabs.Add(tab);
        browserPages!.Children.Add(tab.Web);
        SelectBrowserTab(tab);
        if (focusAddress) browserAddress!.Focus();
        return tab;
    }

    internal bool SwitchBrowserTab(int index)
    {
        if (index < 0 || index >= browserTabs.Count) return false;
        SelectBrowserTab(browserTabs[index]);
        return true;
    }

    internal void CloseBrowserTab(int index)
    {
        if (index < 0 || index >= browserTabs.Count) return;
        var tab = browserTabs[index];
        browserTabs.RemoveAt(index);
        browserPages!.Children.Remove(tab.Web);
        tab.Web.Dispose();
        if (selectedBrowserTab == tab)
            SelectBrowserTab(browserTabs.Count == 0 ? null : browserTabs[Math.Min(index, browserTabs.Count - 1)]);
        else RefreshBrowserTabs();
    }

    private void SelectBrowserTab(BrowserTab? selected)
    {
        selectedBrowserTab = selected;
        foreach (var tab in browserTabs)
            tab.Web.Visibility = tab == selected && tab.Error is null ? Visibility.Visible : Visibility.Collapsed;
        RefreshBrowserTabs();
        UpdateBrowserAddress(true);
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
            var environment = await WebEnvironment();
            if (!browserTabs.Contains(tab)) return false;
            await tab.Web.EnsureCoreWebView2Async(environment);
            if (!browserTabs.Contains(tab)) return false;
            var core = tab.Web.CoreWebView2!;
            core.SourceChanged += (_, _) => { if (tab == selectedBrowserTab) UpdateBrowserAddress(false); };
            core.DocumentTitleChanged += (_, _) =>
            {
                tab.Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "New tab" : core.DocumentTitle;
                RefreshBrowserTabs();
            };
            core.NewWindowRequested += BrowserPopup;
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

    private async void BrowserPopup(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!e.IsUserInitiated || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https" or "about")) return;
        var deferral = e.GetDeferral();
        try
        {
            var tab = AddBrowserTab(popup: true);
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
            $"[{index}] {tab.Title} {tab.Web.Source}{(tab == selectedBrowserTab ? " (active)" : "")}"));

    private async Task<WebView2> OpenBrowserForAgentAsync()
    {
        if (tool != "Browser" || MonitorPanel.Visibility != Visibility.Visible)
            ShowTool("Browser", false);
        var tab = selectedBrowserTab ?? AddBrowserTab();
        return await StartBrowserTabAsync(tab) ? tab.Web
            : throw new InvalidOperationException(tab.Error ?? "The browser tab was closed.");
    }

    private static Uri BrowserAddress(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https") return url;
        if (!text.Any(char.IsWhiteSpace) && text.Contains('.') &&
            Uri.TryCreate("https://" + text, UriKind.Absolute, out url)) return url;
        return new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(text));
    }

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
        if (handingBack) return;
        handingBack = true;
        try
        {
            ComposerStatus.Text = "Handing control back to the agent…";
            while (activeRun is not null || preparing) await Task.Delay(250);
            var page = BrowserWeb?.Source?.AbsoluteUri;
            var typed = Prompt.Text;
            Prompt.Text = page is null ? "I'm done in the browser. Take back over and continue." : $"I'm done in the browser (now on {page}). Take back over and continue.";
            if (browserWindow is { } window) window.WindowState = WindowState.Minimized;
            silentPrompt = true;
            await SubmitAsync();
            silentPrompt = false;
            Prompt.Text = typed; // keep whatever the person had typed in the composer
        }
        finally { handingBack = false; }
    }
    private bool handingBack, silentPrompt;
}
