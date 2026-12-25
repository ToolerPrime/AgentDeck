using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentDeck;

// Connect apps, like Grok Bot's: Composio's 1,000+ apps through AgentDeck's backend (one house key, nothing to paste), a consent
// step, then the app's own sign-in page in the browser. Agents raise the same Connect card in chat with app_connect, and hand the
// Browser tab to the person with browser_hand_off (the Computer card: Skip, I'm done, Take over).
public partial class MainWindow
{
    private Window? appsWindow;
    private Brush Res(string key) => TryFindResource(key) as Brush ?? Appearance.Brush(key);

    private async Task RefreshAppsAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (!Connectors.Personal) await EnsureAppsServerAsync();
            await Task.WhenAll(Connectors.CatalogAsync(timeout.Token), Connectors.RefreshConnectedAsync(timeout.Token));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException) { Log("Connect apps: " + ShortError(ex)); }
    }

    // The person's own Composio Connect key: agents get Composio with it, and Connect apps runs on it.
    private void SaveComposioKey(string key)
    {
        connectors = connectors.Where(c => c.Id != "composio").Append(new ConnectorState("composio", true, Connectors.Protect(key))).ToList();
        store.Save("connectors", connectors);
        Connectors.Apply(Connectors.ForAgents(connectors));
        RefreshOverview();
    }

    // One device key per PC: Codex and Claude reach this account's apps through the backend's MCP proxy.
    private async Task EnsureAppsServerAsync()
    {
        var account = Cloud.Session?.UserId ?? "";
        if (connectors.Any(c => c.Id == Connectors.AppsId) && store.Load("apps-owner", "") == account) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (url, key) = await Connectors.AppsEnableAsync(timeout.Token);
        if (Cloud.Session?.UserId != account) return; // signed out or switched while waiting
        store.Save("apps-owner", account);
        connectors = connectors.Where(c => c.Id != Connectors.AppsId).Append(new ConnectorState(Connectors.AppsId, true, null, url, new() { ["x-agentdeck-key"] = Connectors.Protect(key) }, false, "Connected apps")).ToList();
        store.Save("connectors", connectors);
        Connectors.Apply(Connectors.ForAgents(connectors));
        RefreshOverview();
    }

    private static Uri? LogoUri(AppInfo app) =>
        Uri.TryCreate(app.Url, UriKind.Absolute, out var site) ? new Uri("https://www.google.com/s2/favicons?sz=128&domain=" + Uri.EscapeDataString(site.Host))
        : Uri.TryCreate(app.Logo, UriKind.Absolute, out var logo) && !app.Logo.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? logo : null;

    // The app's mark on a light rounded tile; the lettered badge shows until (or instead of) the picture.
    private FrameworkElement AppLogo(AppInfo app, double size)
    {
        var tile = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var badge = Brand.Badge(app.Name, size);
        tile.Children.Add(badge);
        if (LogoUri(app) is not { } uri) return tile;
        var picture = new BitmapImage();
        picture.BeginInit(); picture.UriSource = uri; picture.DecodePixelWidth = (int)(size * 2); picture.CacheOption = BitmapCacheOption.OnLoad; picture.EndInit();
        var art = new Border { CornerRadius = new CornerRadius(size * 0.28), Background = new SolidColorBrush(Color.FromRgb(0xF4, 0xF5, 0xF6)), Padding = new Thickness(size * 0.16), Visibility = Visibility.Hidden,
            Child = new Image { Source = picture, Stretch = Stretch.Uniform } };
        void Show() { art.Visibility = Visibility.Visible; badge.Visibility = Visibility.Hidden; }
        if (picture.IsDownloading) picture.DownloadCompleted += (_, _) => Show(); else Show();
        tile.Children.Add(art);
        return tile;
    }

    private Button Pill(string text, bool primary)
    {
        var b = new Button { Content = text, Padding = new Thickness(16, 7, 16, 7), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
        if (primary) { b.Background = Res("Text"); b.Foreground = Res("Canvas"); } else b.Style = (Style)FindResource("QuietButton");
        return b;
    }

    // A borderless dark sheet for the window and the consent step.
    private Window Sheet(Window owner, double width, double height, UIElement content, string title)
    {
        var card = new Border { Background = Res("Panel"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18), Margin = new Thickness(20), Child = content,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Direction = 270, Opacity = 0.5, Color = Colors.Black } };
        var sheet = new Window { Title = title, Owner = owner, Width = width + 40, Height = height + 40, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = card, Foreground = Res("Text") };
        sheet.KeyDown += (_, e) => { if (e.Key == Key.Escape) sheet.Close(); };
        card.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or StackPanel or DockPanel or Grid) sheet.DragMove(); };
        return sheet;
    }

    private bool AskConsent(AppInfo app, Window owner)
    {
        var ok = false;
        var body = new StackPanel { Margin = new Thickness(28, 26, 28, 22) };
        var mark = AppLogo(app, 48); mark.HorizontalAlignment = HorizontalAlignment.Left; body.Children.Add(mark);
        body.Children.Add(new TextBlock { Text = "Connect to " + app.Name, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 4) });
        body.Children.Add(new TextBlock { Text = "Let AgentDeck access and use this app on your behalf", Foreground = Res("Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap });
        foreach (var (glyph, head, line) in new[]
        {
            ("", "Your password stays private", $"You sign in on {app.Name}'s own page. AgentDeck never sees your password."),
            ("", "You approve what AgentDeck can access", $"{app.Name} shows what it shares before you allow it."),
            ("", "Remove the connection anytime", "Disconnect from Connect apps whenever you like."),
        })
        {
            var row = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, Width = 30, Margin = new Thickness(0, 2, 8, 0), VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(icon, Dock.Left); row.Children.Add(icon);
            row.Children.Add(new StackPanel { Children = { new TextBlock { Text = head, FontWeight = FontWeights.SemiBold, FontSize = 14 }, new TextBlock { Text = line, Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) } } });
            body.Children.Add(row);
        }
        body.Children.Add(new TextBlock { Text = "Manage connections anytime from Connect apps in the top bar.", Foreground = Res("Muted"), FontSize = 11.5, Margin = new Thickness(0, 24, 0, 14), TextWrapping = TextWrapping.Wrap });
        var cancel = Pill("Cancel", false); var go = Pill("Continue", true); go.IsDefault = true; go.Margin = new Thickness(8, 0, 0, 0);
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, go } });
        var sheet = Sheet(owner, 440, 470, body, "Connect to " + app.Name);
        sheet.SizeToContent = SizeToContent.Height; sheet.Height = double.NaN;
        cancel.Click += (_, _) => sheet.Close();
        go.Click += (_, _) => { ok = true; sheet.Close(); };
        sheet.ShowDialog();
        return ok;
    }

    // Consent, then the app's own sign-in page; done once the backend sees the connection (5 minutes at most).
    private async Task<bool> ConnectAppAsync(AppInfo app, Window owner, CancellationToken stop = default, bool chat = false)
    {
        if (!AskConsent(app, owner)) return false;
        try
        {
            if (!Connectors.Personal) await EnsureAppsServerAsync();
            int before;
            using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                stop.ThrowIfCancellationRequested();
                before = (await Connectors.AccountsAsync(app.Slug, t.Token)).Active; // another account counts as done only once the count goes up
                if (chat && before > 0) return true;
                var link = await Connectors.AppLinkAsync(app.Slug, t.Token);
                stop.ThrowIfCancellationRequested();
                Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
            }
            if (chat) return false; // the card watches for activation, even after this handler returns
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(TimeSpan.FromMinutes(5));
            while (true)
            {
                await Task.Delay(3000, wait.Token);
                var (active, failed) = await Connectors.AccountsAsync(app.Slug, wait.Token); // this app only: listing the whole catalog every 3 s was slow
                if (active > before) { Log("Connected " + app.Name + (active > 1 ? $" ({active} accounts)" : "")); RefreshOverview(); return true; }
                if (failed && before == 0) throw new InvalidOperationException($"{app.Name} sign-in failed at Composio. Click Connect to try again.");
            }
        }
        catch (OperationCanceledException)
        {
            if (stop.IsCancellationRequested) return false;
            DeckBox.Show(owner, $"Composio still shows {app.Name} as waiting for sign-in, so nothing was connected. Finish every page of the sign-in in your browser (including Allow), then click Connect again.", "Connect " + app.Name, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or System.ComponentModel.Win32Exception)
        {
            DeckBox.Show(owner, ShortError(ex), "Connect " + app.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void ShowApps(object sender, RoutedEventArgs e) => _ = OpenAppsAsync();

    internal async Task OpenAppsAsync(string query = "")
    {
        if (appsWindow is { } open) { open.Activate(); return; }
        var chip = "All";
        var root = new DockPanel { Margin = new Thickness(28, 22, 28, 0) };
        var close = new Button { Content = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(9), Margin = new Thickness(12, 0, 0, 0), ToolTip = "Close" };
        System.Windows.Automation.AutomationProperties.SetName(close, "Close Connect apps");
        var count = new TextBlock { Foreground = Res("Muted"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var faces = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        // Whether Composio itself answers, so a network or key problem never reads as "None connected".
        var appsPill = StatusPill.Make(ConnState.Checking, StatusPill.Checking, "Composio");
        appsPill.Margin = new Thickness(0, 0, 10, 0);
        var appsState = new ConnStatus(ConnState.Connected, "Connected");
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { appsPill, count, faces, close } };
        DockPanel.SetDock(right, Dock.Right); head.Children.Add(right);
        head.Children.Add(new TextBlock { Text = "Connect apps", FontSize = 24, FontWeight = FontWeights.SemiBold });
        DockPanel.SetDock(head, Dock.Top); root.Children.Add(head);

        var search = new TextBox { MinHeight = 42, FontSize = 14, Padding = new Thickness(38, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(search, "Search across apps and skills");
        var hint = new TextBlock { Text = "Search across apps and skills", Foreground = Res("Muted"), FontSize = 14, Margin = new Thickness(39, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var box = new Grid { Margin = new Thickness(0, 0, 0, 14), Children = { search, hint,
            new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Foreground = Res("Muted"), Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false } } };
        DockPanel.SetDock(box, Dock.Top); root.Children.Add(box);
        var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(chips, Dock.Top); root.Children.Add(chips);
        var results = new StackPanel { Margin = new Thickness(0, 0, 8, 24) };
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = results });

        var owner = LiveOwner(this) ?? this;
        var w = Sheet(owner, Math.Min(900, Math.Max(640, owner.ActualWidth - 160)), Math.Min(760, Math.Max(520, owner.ActualHeight - 120)), root, "Connect apps");
        w.ShowInTaskbar = true;
        close.Click += (_, _) => w.Close();
        w.Closed += (_, _) => appsWindow = null;
        appsWindow = w;
        w.Show();
        search.Text = query;
        search.Focus();

        void Message(string text, Button? action = null)
        {
            results.Children.Clear();
            results.Children.Add(new TextBlock { Text = text, Foreground = Res("Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 18, 0, 12) });
            if (action is not null) { action.HorizontalAlignment = HorizontalAlignment.Left; results.Children.Add(action); }
        }
        Message("Loading apps…");
        List<AppInfo> catalog;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            catalog = await Connectors.CatalogAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            Message("Apps could not load: " + ShortError(ex));
            StatusPill.Set(appsPill, ConnState.Failed, ex is HttpRequestException or OperationCanceledException ? "Could not reach Composio" : "Apps did not load", "Composio");
            return;
        }
        // Ready when the person's own Composio key works, or else AgentDeck's backend (house key) answers.
        // The key box only shows when no key is saved (and no AgentDeck sign-in), or Composio rejects the saved key.
        // A network hiccup keeps the saved key and the connections: they live in Composio, not on this PC.
        var ready = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            if (!Connectors.Personal && !await EnsureSignedInAsync()) { ready = false; appsState = new(ConnState.NotConnected, "Not connected"); }
            else
            {
                await Connectors.RefreshConnectedAsync(timeout.Token);
                if (!Connectors.Personal) _ = EnsureAppsServerAsync().ContinueWith(t => Dispatcher.Invoke(() => Log("Connect apps: " + ShortError(t.Exception!.InnerException!))), TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            Log("Connect apps: " + ShortError(ex));
            ready = Connectors.Personal && !ex.Message.StartsWith("Composio did not accept", StringComparison.Ordinal);
            appsState = ex.Message.StartsWith("Composio did not accept", StringComparison.Ordinal) ? new(ConnState.Failed, "Key not accepted")
                : ex is HttpRequestException or OperationCanceledException ? new(ConnState.Failed, "Could not reach Composio") : new(ConnState.Failed, ShortError(ex).TrimEnd('.'));
        }
        StatusPill.Set(appsPill, appsState, "Composio");
        var keyBox = new PasswordBox { MinHeight = 38, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(10, 0, 10, 0) };
        System.Windows.Automation.AutomationProperties.SetName(keyBox, "Composio key");
        if (!ready)
        {
            var save = Pill("Save key", true); save.Margin = new Thickness(8, 0, 0, 0);
            var getKey = new Button { Content = "Get your key at dashboard.composio.dev", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Foreground = Res("Blue") };
            getKey.Click += (_, _) => Process.Start(new ProcessStartInfo("https://dashboard.composio.dev") { UseShellExecute = true });
            var status = new TextBlock { Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            var entry = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(save, Dock.Right); entry.Children.Add(save); entry.Children.Add(keyBox);
            var panel = new Border { Background = Res("Control"), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 14, 16, 12), Margin = new Thickness(0, 4, 0, 8), Child = new StackPanel { Children = {
                new TextBlock { Text = "Add your Composio key to connect apps", FontWeight = FontWeights.SemiBold, FontSize = 14 },
                new TextBlock { Text = "It's free. Copy it from Composio (it starts with ck_). It stays encrypted on this PC.", Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) },
                entry, getKey, status } } };
            async Task SaveKey()
            {
                var key = keyBox.Password.Trim();
                if (!key.StartsWith("ck_", StringComparison.Ordinal)) { status.Text = "That isn't a Composio key: it starts with ck_."; return; }
                save.IsEnabled = false; status.Text = "Checking the key…";
                try
                {
                    using var t = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    await Connectors.ConnectCallAsync(key, "COMPOSIO_MANAGE_CONNECTIONS", new { toolkits = new[] { new { name = "gmail", action = "list" } } }, t.Token);
                    SaveComposioKey(key);
                    Log("Composio key saved");
                    w.Close();
                    _ = OpenAppsAsync();
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException) { status.Text = ShortError(ex); save.IsEnabled = true; }
            }
            save.Click += async (_, _) => await SaveKey();
            keyBox.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await SaveKey(); };
            DockPanel.SetDock(panel, Dock.Top);
            root.Children.Insert(root.Children.Count - 1, panel);
            keyBox.Focus();
        }
        // Chips: the catalog's biggest categories, the rest under More.
        var categories = catalog.SelectMany(a => a.Categories).GroupBy(c => c, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        var top = categories.Take(5).ToList();

        void Counter()
        {
            count.Text = Connectors.Connected.Count > 0 ? Connectors.Connected.Count + " connected" : appsState.State == ConnState.Connected ? "None connected" : "";
            faces.Children.Clear();
            foreach (var app in catalog.Where(a => Connectors.Connected.Contains(a.Slug)).Take(4))
            {
                var face = AppLogo(app, 24); face.Margin = new Thickness(faces.Children.Count == 0 ? 0 : -6, 0, 0, 0); faces.Children.Add(face);
            }
        }

        FrameworkElement Row(AppInfo app)
        {
            var action = new ContentControl { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            void Paint()
            {
                if (Connectors.Connected.Contains(app.Slug))
                {
                    var done = new Button { Content = "✓ Connected", Style = (Style)FindResource("QuietButton"), Foreground = Res("Muted"), Padding = new Thickness(10, 6, 10, 6), ToolTip = "Click to disconnect" };
                    done.Click += async (_, _) =>
                    {
                        if (DeckBox.Show(w, $"Disconnect {app.Name}? Agents lose access until you connect it again.", "Disconnect " + app.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                        try { using var t = new CancellationTokenSource(TimeSpan.FromSeconds(30)); await Connectors.DisconnectAppAsync(app.Slug, t.Token); Log("Disconnected " + app.Name); }
                        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException) { DeckBox.Show(w, ShortError(ex), "Disconnect " + app.Name); }
                        Paint(); Counter();
                    };
                    // Composio keeps several accounts per app (two Gmails, work and personal calendars); each Add opens a fresh sign-in.
                    var more = Pill("Add account", false);
                    System.Windows.Automation.AutomationProperties.SetName(more, "Add another " + app.Name + " account");
                    more.Click += async (_, _) => { if (!ready) { keyBox.Focus(); return; } more.IsEnabled = false; more.Content = "Waiting…"; await ConnectAppAsync(app, w); Paint(); Counter(); };
                    action.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { more, done } };
                    return;
                }
                var connect = Pill("Connect", true);
                System.Windows.Automation.AutomationProperties.SetName(connect, "Connect " + app.Name);
                connect.Click += async (_, _) =>
                {
                    if (!ready) { keyBox.Focus(); return; }
                    connect.IsEnabled = false; connect.Content = "Waiting…";
                    await ConnectAppAsync(app, w);
                    Paint(); Counter();
                };
                action.Content = connect;
            }
            Paint();
            var row = new DockPanel();
            DockPanel.SetDock(action, Dock.Right); row.Children.Add(action);
            var logo = AppLogo(app, 40); logo.Margin = new Thickness(0, 0, 14, 0); DockPanel.SetDock(logo, Dock.Left); row.Children.Add(logo);
            row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = {
                new TextBlock { Text = app.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = app.Description, Foreground = Res("Muted"), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = app.Description, Margin = new Thickness(0, 2, 0, 0) } } });
            var cell = new Border { Child = row, Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(12), Background = Brushes.Transparent, Margin = new Thickness(0, 0, 8, 4) };
            cell.MouseEnter += (_, _) => cell.Background = Res("Control");
            cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
            return cell;
        }

        void Section(string title, IEnumerable<AppInfo> apps, string? viewAll = null)
        {
            var list = apps.ToList();
            if (list.Count == 0) return;
            var bar = new DockPanel { Margin = new Thickness(2, 20, 8, 8) };
            if (viewAll is not null)
            {
                var all = new Button { Content = "View all", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4), Foreground = Res("Muted") };
                all.Click += (_, _) => { chip = viewAll; Render(); };
                DockPanel.SetDock(all, Dock.Right); bar.Children.Add(all);
            }
            bar.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            results.Children.Add(bar);
            var grid = new UniformGrid { Columns = w.Width > 760 ? 2 : 1 };
            foreach (var app in list) grid.Children.Add(Row(app));
            results.Children.Add(grid);
        }

        void Chips()
        {
            chips.Children.Clear();
            Button Chip(string name, string label)
            {
                var on = chip.Equals(name, StringComparison.OrdinalIgnoreCase);
                var b = new Button { Content = label, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 8), Cursor = Cursors.Hand };
                if (on) { b.Background = Res("Text"); b.Foreground = Res("Canvas"); } else { b.Style = (Style)FindResource("QuietButton"); b.Background = Res("Control"); }
                b.Click += (_, _) => { chip = name; search.Text = ""; Render(); };
                return b;
            }
            chips.Children.Add(Chip("All", "All"));
            foreach (var c in top) chips.Children.Add(Chip(c, c));
            var rest = categories.Skip(top.Count).ToList();
            if (rest.Count == 0) return;
            var more = Chip(top.Contains(chip) || chip == "All" ? "" : chip, top.Contains(chip) || chip == "All" ? "More ▾" : chip + " ▾");
            var menu = new ContextMenu();
            foreach (var c in rest) { var item = new MenuItem { Header = c }; item.Click += (_, _) => { chip = c; search.Text = ""; Render(); }; menu.Items.Add(item); }
            more.ContextMenu = menu;
            more.Click += (_, e) => { menu.PlacementTarget = more; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true; e.Handled = true; };
            chips.Children.Add(more);
        }

        bool In(AppInfo a, string category) => a.Categories.Contains(category, StringComparer.OrdinalIgnoreCase);
        void Render()
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Chips(); Counter();
            results.Children.Clear();
            var q = search.Text.Trim();
            if (q.Length > 0)
            {
                Section($"Results for “{q}”", catalog.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Slug.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .Concat(catalog.Where(a => a.Description.Contains(q, StringComparison.OrdinalIgnoreCase))).Distinct().Take(60));
                if (results.Children.Count == 0) Message($"No apps match “{q}”.");
                return;
            }
            if (chip != "All") { Section(chip, catalog.Where(a => In(a, chip)).Take(300)); return; }
            Section("Recommended for you", catalog.Where(a => !Connectors.Connected.Contains(a.Slug)).Take(6));
            Section("Connected", catalog.Where(a => Connectors.Connected.Contains(a.Slug)));
            foreach (var c in top) Section(c, catalog.Where(a => In(a, c)).Take(4), c);
        }
        var typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        typing.Tick += (_, _) => { typing.Stop(); Render(); };
        search.TextChanged += (_, _) => { hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; typing.Stop(); typing.Start(); };
        Render();
    }

    // A message that needs an app nothing covers: the Connect card goes in the chat, and the message sends once the app is connected.
    private async Task<bool> ConnectThenResendAsync(string app, string text, CancellationToken ct)
    {
        var owner = project?.Id;
        var agent = ActiveAgent?.Id;
        bool SameChat() => project?.Id == owner && ActiveAgent?.Id == agent;
        var result = await AppConnectToolAsync(new JsonObject { ["app"] = app, ["reason"] = "Needed for the message you just sent" }, ct);
        if (!SameChat()) return false;
        if (result.StartsWith("Error: no Composio key", StringComparison.Ordinal)) { await OpenAppsAsync(app); return false; }
        if (result.StartsWith("Error", StringComparison.Ordinal)) { ComposerStatus.Text = result[7..]; return false; }
        return Connectors.Covers(app) && Prompt.Text.Trim() == text.Trim() && text.Trim().Length > 0 && activeRun is null;
    }

    // Run before starting a provider. A new MCP session sees the newly authorized tools.
    internal static async Task<bool> EnsureTaskAppAsync(WorkspaceSession session, string app, CancellationToken ct)
    {
        var reply = await session.CallAsync("app_connect", new JsonObject
        {
            ["app"] = app, ["reason"] = $"Connect {app} to continue this task automatically."
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (reply.StartsWith("Error:", StringComparison.Ordinal)) throw new InvalidOperationException(reply[6..].Trim());
        return reply.StartsWith($"{app} is connected.", StringComparison.OrdinalIgnoreCase)
            || reply.StartsWith($"{app} is already connected.", StringComparison.OrdinalIgnoreCase);
    }

    internal static readonly TimeSpan AppWaitLimit = TimeSpan.FromMinutes(30);

    // One observer per card, including sign-ins completed from another window.
    internal static async Task<bool> WaitForAccountAsync(Task<bool> decision, Func<CancellationToken, Task<bool>> active,
        TimeSpan interval, CancellationToken ct)
    {
        while (!decision.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (await Task.WhenAny(decision, Task.Delay(interval, ct)) == decision) break;
            ct.ThrowIfCancellationRequested();
            try
            {
                var connected = await active(ct);
                ct.ThrowIfCancellationRequested();
                if (connected && !decision.IsCompleted) return true;
            }
            catch (HttpRequestException) { } // retry transient network failures until the card expires
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return await decision;
    }

    private async Task<string> AppConnectToolAsync(JsonObject args, CancellationToken ct)
    {
        using var over = WorkspaceSession.UntilOver(ct); ct = over.Token;
        var owner = WorkspaceSession.Current.Value?.ProjectId ?? project?.Id;
        var asked = args["app"]?.GetValue<string>()?.Trim() ?? "";
        if (asked.Length == 0) return "Error: say which app to connect.";
        if (!Connectors.Personal && (unattended.Value ? Cloud.Session is null : !await EnsureSignedInAsync())) return "Error: no Composio key is saved yet. Ask the person to open Connect apps (the Apps button in the top bar) and paste their Composio key, then try again.";
        List<AppInfo> catalog;
        try { catalog = await Connectors.CatalogAsync(ct); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException) { return "Error: " + ShortError(ex); }
        var app = catalog.FirstOrDefault(a => a.Slug.Equals(asked, StringComparison.OrdinalIgnoreCase) || a.Name.Equals(asked, StringComparison.OrdinalIgnoreCase))
            ?? catalog.FirstOrDefault(a => a.Name.Contains(asked, StringComparison.OrdinalIgnoreCase));
        if (app is null) return $"Error: no app called {asked} in the catalog. Ask the person which app they mean.";
        if ((await Connectors.AccountsAsync(app.Slug, ct)).Active > 0) return $"{app.Name} is already connected. Use it through the {Connectors.AppsServer} server's tools.";
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new Border { Background = Res("Control"), CornerRadius = new CornerRadius(16), Padding = new Thickness(16, 14, 16, 12), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) };
        var stack = new StackPanel();
        var line = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var later = Pill("Not now", false); var connect = Pill("Connect", true); connect.Margin = new Thickness(6, 0, 0, 0);
        System.Windows.Automation.AutomationProperties.SetName(connect, "Connect " + app.Name);
        actions.Children.Add(later); actions.Children.Add(connect);
        DockPanel.SetDock(actions, Dock.Right); line.Children.Add(actions);
        var logo = AppLogo(app, 42); logo.Margin = new Thickness(0, 0, 14, 0); DockPanel.SetDock(logo, Dock.Left); line.Children.Add(logo);
        var title = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = app.Name, FontWeight = FontWeights.SemiBold, FontSize = 15 },
            new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9, Foreground = Brushes.White, Background = Res("Blue"), Padding = new Thickness(3), Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Verified app" } } };
        var why = args["reason"]?.GetValue<string>() is { Length: > 0 } reason ? reason : "Let AgentDeck use " + app.Name;
        line.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, new TextBlock { Text = why, Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) } } });
        stack.Children.Add(line);
        stack.Children.Add(new TextBlock { Text = "AgentDeck always asks before making changes. Disconnect at any time.", Foreground = Res("Muted"), FontSize = 11.5, Margin = new Thickness(56, 10, 0, 0), TextWrapping = TextWrapping.Wrap });
        card.Child = stack;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(AppWaitLimit);
        var token = lifetime.Token;
        void Settle(bool connected, string text)
        {
            if (!done.TrySetResult(connected)) return;
            actions.Children.Clear();
            actions.Children.Add(new TextBlock { Text = text, Foreground = Res("Muted"), VerticalAlignment = VerticalAlignment.Center });
            lifetime.Cancel();
        }
        later.Click += (_, _) => Settle(false, "Not now");
        connect.Click += async (_, _) =>
        {
            connect.IsEnabled = later.IsEnabled = false; connect.Content = "Waiting…";
            if (await ConnectAppAsync(app, this, token, chat: true)) { Settle(true, "✓ Connected"); return; }
            if (done.Task.IsCompleted) return;
            connect.IsEnabled = later.IsEnabled = true; connect.Content = "Connect";
        };
        ct.ThrowIfCancellationRequested();
        var detach = AttachPendingCard(card, owner);
        var resume = HoldRunClock(owner, "An agent asks you to connect an app") + OpenAsk(owner, "An agent asks you to connect an app");
        try
        {
            var connected = await WaitForAccountAsync(done.Task,
                async cancel => (await Connectors.AccountsAsync(app.Slug, cancel)).Active > 0,
                TimeSpan.FromSeconds(5), token);
            ct.ThrowIfCancellationRequested();
            if (!connected) return $"The person chose not to connect {app.Name} now. Continue without it, and do not ask again unless they bring it up.";
            Settle(true, "✓ Connected");
            Log("Connected " + app.Name);
            RefreshOverview();
            return $"{app.Name} is connected. Use it now through the {Connectors.AppsServer} server's tools.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && done.Task.IsCompletedSuccessfully)
        {
            return done.Task.Result ? $"{app.Name} is connected." : $"The person chose not to connect {app.Name} now.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Settle(false, "Timed out");
            return $"The person did not connect {app.Name} yet. Tell them they can connect it any time from Connect apps.";
        }
        catch (OperationCanceledException) { Settle(false, "Stopped"); throw; }
        finally { detach(); resume(); }
    }

    // browser_hand_off: the Computer card. Its preview follows the page; Take over gives the person the whole window.
    private async Task<string> HandOffBrowserAsync(JsonObject args, CancellationToken ct)
    {
        using var over = WorkspaceSession.UntilOver(ct); ct = over.Token;
        var reason = args["reason"]?.GetValue<string>() is { Length: > 0 } r ? TextSafety.Clean(r) : "Take a look in the browser, then hand it back when you're done.";
        var owner = WorkspaceSession.Current.Value?.ProjectId ?? project?.Id;
        var web = await OpenBrowserForAgentAsync(show: true);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preview = new Image { Stretch = Stretch.UniformToFill, StretchDirection = StretchDirection.Both };
        var frame = new Border { Height = 230, CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = Res("Canvas"), Margin = new Thickness(0, 12, 0, 12), Child = preview, Cursor = Cursors.Hand, ToolTip = "Take over" };
        async Task Snap()
        {
            if (web.CoreWebView2 is null) return;
            using var shot = new MemoryStream();
            await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, shot);
            shot.Position = 0;
            var picture = new BitmapImage(); picture.BeginInit(); picture.StreamSource = shot; picture.DecodePixelWidth = 900; picture.CacheOption = BitmapCacheOption.OnLoad; picture.EndInit();
            preview.Source = picture;
        }
        var live = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        live.Tick += async (_, _) => { try { await Snap(); } catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or NotSupportedException) { } };
        var card = new Border { Background = Res("Control"), CornerRadius = new CornerRadius(16), Padding = new Thickness(16, 14, 16, 14), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) };
        var stack = new StackPanel();
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = {
            new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = "Computer", FontWeight = FontWeights.SemiBold, FontSize = 14 },
            new TextBlock { Text = "  ·  Action needed", Foreground = Res("Muted"), FontSize = 14 } } });
        stack.Children.Add(new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 8, 0, 0) });
        stack.Children.Add(frame);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var skip = Pill("Skip", false); var finished = Pill("I'm done", false); var take = Pill("Take over", true);
        finished.Margin = take.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(skip); buttons.Children.Add(finished); buttons.Children.Add(take);
        stack.Children.Add(buttons);
        card.Child = stack;
        void Settle(string how, string text)
        {
            live.Stop();
            buttons.Children.Clear();
            buttons.Children.Add(new TextBlock { Text = text, Foreground = Res("Muted") });
            done.TrySetResult(how);
        }
        skip.Click += (_, _) => Settle("skip", "Skipped");
        finished.Click += (_, _) => Settle("done", "Handed back");
        void TakeOver() => TakeOverBrowser(() => Settle("done", "Handed back"));
        take.Click += (_, _) => TakeOver();
        frame.MouseLeftButtonUp += (_, _) => { if (!done.Task.IsCompleted) TakeOver(); };
        ct.ThrowIfCancellationRequested();
        var detach = AttachPendingCard(card, owner);
        try { await Snap(); } catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or NotSupportedException) { }
        live.Start();
        var resume = HoldRunClock(owner, "An agent needs you in the Browser") + OpenAsk(owner, "An agent needs you in the Browser");
        try
        {
            using var stop = ct.Register(() => done.TrySetCanceled());
            return await done.Task.WaitAsync(TimeSpan.FromMinutes(9)) == "done"
                ? FollowPerson("The person finished in the browser and handed it back. Read the page again before you continue.")
                : "The person skipped this step. Continue without it, or ask what they would like instead.";
        }
        catch (TimeoutException) { Settle("skip", "Timed out"); return "The person did not take this step yet. Tell them what is left and stop."; }
        catch (OperationCanceledException) { Settle("skip", "Stopped"); throw; }
        finally { live.Stop(); detach(); resume(); }
    }

    // Take over: the Browser tab fills the window, with "You're in control | I'm done" under it.
    // The pill sits below the page, not on it: WebView2 always draws over WPF content in its own area.
    private void TakeOverBrowser(Action handBack)
    {
        browserWindow?.Close();
        if (!tools.TryGetValue("Browser", out var view) || ChangesOverlay.Parent is not Panel root) return;
        ToolHost.Children.Remove(view);
        view.Visibility = Visibility.Visible;
        var host = new Border { Padding = new Thickness(16, 12, 16, 0), Child = view };
        var finished = Pill("I'm done", true);
        var pill = new Border { CornerRadius = new CornerRadius(24), Background = Res("Panel"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), Padding = new Thickness(16, 6, 6, 6),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 16), Child = new StackPanel { Orientation = Orientation.Horizontal, Children = {
                new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Res("Mint"), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = "You're in control", FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center },
                new Border { Width = 1, Background = Res("Line"), Margin = new Thickness(0, 4, 8, 4) }, finished } } };
        var overlay = new DockPanel { Background = Res("Canvas") };
        Grid.SetColumnSpan(overlay, 5); Panel.SetZIndex(overlay, 3);
        DockPanel.SetDock(pill, Dock.Bottom); overlay.Children.Add(pill); overlay.Children.Add(host);
        root.Children.Add(overlay);
        Motion.Fade(overlay);
        finished.Focus();
        finished.Click += (_, _) =>
        {
            root.Children.Remove(overlay);
            host.Child = null;
            if (!ToolHost.Children.Contains(view)) ToolHost.Children.Add(view);
            view.Visibility = tool == "Browser" ? Visibility.Visible : Visibility.Collapsed;
            handBack();
        };
    }
}
