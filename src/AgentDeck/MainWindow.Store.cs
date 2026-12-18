using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentDeck;

public partial class MainWindow
{
    internal static string Count(long n, string noun) => n <= 0 ? "" : (n >= 1_000_000 ? $"{n / 1_000_000d:0.#}M" : n >= 1000 ? $"{n / 1000d:0.#}K" : n.ToString()) + " " + noun;

    private static readonly (string Label, string Glyph, string Search)[] CreateTiles =
        [("Music", "", "music"), ("Video", "", "video"), ("3D", "", "3d"), ("Image editing", "", "image editing"), ("Transcription", "", "transcription")];

    private void ShowStore(object sender, RoutedEventArgs e)
    {
        Brush B(string key) => TryFindResource(key) as Brush ?? Appearance.Brush(key);
        var dialog = new Window { Owner = LiveOwner(this), Title = "Store", Width = 1040, Height = 760, MinWidth = 680, MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("Canvas"), Foreground = B("Text"), Icon = Icon };
        var page = new DockPanel { Margin = new Thickness(24, 20, 24, 18) };
        dialog.Content = page;

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(head, Dock.Top); page.Children.Add(head);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tabs, Dock.Right); head.Children.Add(tabs);
        head.Children.Add(new StackPanel { Children = {
            new TextBlock { Text = "Store", FontSize = 22, FontWeight = FontWeights.SemiBold },
            new TextBlock { Text = "The most downloaded skills and most used connectors, plus ready-made packs for your industry. Skills install for Codex, Claude and Hermes.",
                Foreground = B("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) } } });

        var search = new TextBox { FontSize = 14, MinHeight = 38, Padding = new Thickness(8, 3, 8, 3), MinWidth = 260 };
        System.Windows.Automation.AutomationProperties.SetName(search, "Search the store");
        var period = new ComboBox { MinWidth = 140, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(period, "Ranking");
        var category = new ComboBox { MinWidth = 140, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center,
            ItemsSource = new[] { "All", "creative", "productivity", "development", "research", "automation", "communication", "integrations", "finance", "operations", "knowledge", "agents", "security", "lifestyle" }, SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(category, "Category");
        var hint = new TextBlock { Text = "Search, e.g. slack, video, seo, transcribe", Foreground = B("Muted"), FontSize = 14, IsHitTestVisible = false, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        search.TextChanged += (_, _) => hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var filters = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { period, category } };
        DockPanel.SetDock(right, Dock.Right); filters.Children.Add(right); filters.Children.Add(new Grid { Children = { search, hint } });

        var create = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var status = new TextBlock { Foreground = B("Muted"), FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel();
        var top = new StackPanel { Children = { filters, create, status } };
        DockPanel.SetDock(top, Dock.Top); page.Children.Add(top);
        page.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        Border Card(UIElement child) => new() { Background = B("Panel"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), Child = child };
        Border Chip(string text, bool strong = false) => new() { Background = strong ? B("Mint") : B("Control"), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 4, 6, 0), Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = strong ? B("Canvas") : B("Muted") } };
        FrameworkElement Logo(StoreItem item)
        {
            // The initials tile shows at once; the real logo replaces it when it loads.
            var host = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = Brand.Badge(item.Name, 36) };
            _ = Swap();
            return host;
            async Task Swap()
            {
                if (await StoreIcons.LoadAsync(item) is { } image)
                    host.Child = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(10), Padding = new Thickness(image is DrawingImage ? 6 : 0),
                        Child = new Image { Source = image, Stretch = Stretch.Uniform } };
            }
        }

        var tab = "skills";
        var loads = 0;
        CancellationTokenSource? running = null;
        var tabButtons = new Dictionary<string, Button>();

        bool Installed(StoreItem item) => item.Kind == "skill"
            ? Directory.Exists(StoreCatalog.SkillFolder(StoreCatalog.SkillRoots()[0], item))
            : connectors.Any(c => c.Id == StoreCatalog.ConnectorId(item) || item.McpUrl is not null && c.Url == item.McpUrl);

        UIElement Row(StoreItem item)
        {
            var card = new DockPanel();
            var install = new Button { Content = Installed(item) ? "Installed" : item.Kind == "skill" ? "Install" : "Connect", IsEnabled = !Installed(item), Padding = new Thickness(14, 5, 14, 5),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0), BorderBrush = B("Mint"), Foreground = B("Mint"), Background = Brushes.Transparent };
            System.Windows.Automation.AutomationProperties.SetName(install, $"Install {item.Name}");
            var note = new TextBlock { FontSize = 11.5, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
            // ponytail: the descriptor keeps each note alive for the session; fine for a store window, swap for a binding if cards ever number in the thousands.
            System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(note, (_, _) => note.Visibility = note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
            install.Click += async (_, _) =>
            {
                install.IsEnabled = false;
                try
                {
                    if (item.Kind == "skill")
                    {
                        var ask = DeckBox.Show(dialog, $"Install the skill \"{item.Name}\" by {item.Publisher} from ClawHub?\n\nSkills are instructions and scripts written by other people. AgentDeck only lists skills ClawHub has not flagged, but read what a skill does before you rely on it.\n\nIt goes into: {string.Join(", ", StoreCatalog.SkillRoots())}",
                            "Install skill", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                        if (ask != MessageBoxResult.OK) { install.IsEnabled = true; return; }
                        note.Text = "Installing…";
                        var at = await StoreCatalog.InstallSkillAsync(item, StoreCatalog.SkillRoots(), CancellationToken.None);
                        install.Content = "Installed";
                        note.Text = "Installed. Turn it on for a chat or agent in Skills.";
                    }
                    else
                    {
                        note.Text = "Finding its address…";
                        var url = await StoreCatalog.McpUrlAsync(item, CancellationToken.None);
                        var id = AddStoreConnector(item, url);
                        install.Content = "Added";
                        await SignInConnector(id, url, install, note, null); // OAuth servers ask in the browser; open ones just work
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    note.Text = ShortError(ex);
                    install.IsEnabled = true;
                }
            };
            DockPanel.SetDock(install, Dock.Right); card.Children.Add(install);
            var icon = Logo(item); icon.Margin = new Thickness(0, 2, 12, 0); icon.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(icon, Dock.Left); card.Children.Add(icon);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = item.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
            var meta = string.Join("  ·  ", new[] { item.Publisher, Count(item.Count, item.Kind == "skill" ? "downloads" : "uses") }.Where(s => s.Length > 0));
            text.Children.Add(new TextBlock { Text = meta, FontSize = 11.5, Foreground = B("Muted"), Margin = new Thickness(0, 1, 0, 0) });
            text.Children.Add(new TextBlock { Text = item.Summary.Length > 0 ? item.Summary : Explain(item), MaxHeight = 54, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Details ?? item.Summary, FontSize = 12.5, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            var chips = new WrapPanel();
            if (item.Official) chips.Children.Add(Chip("Official", true));
            foreach (var t in item.Tags) chips.Children.Add(Chip(t, StoreCatalog.MediaTags.Contains(t)));
            if (item.Kind == "skill" && item.Category != "other") chips.Children.Add(Chip(item.Category));
            text.Children.Add(chips);
            // More: the full description and a link to the item's page.
            var more = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
            if ((item.Details ?? (item.Summary.Length > 160 ? item.Summary : null)) is { } details) more.Children.Add(new TextBlock { Text = details, FontSize = 12.5, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap });
            if (item.McpUrl is { } address) more.Children.Add(new TextBlock { Text = "MCP address: " + address, FontSize = 11.5, Foreground = B("Muted"), Margin = new Thickness(0, 4, 0, 0) });
            if (Uri.TryCreate(item.Page, UriKind.Absolute, out var page) && page.Scheme == "https")
            {
                var open = new Button { Content = "Open its page", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 3, 8, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), FontSize = 12 };
                open.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.ToString()) { UseShellExecute = true });
                more.Children.Add(open);
            }
            if (more.Children.Count > 0)
            {
                var toggle = new Button { Content = "More", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 1, 8, 1), MinHeight = 0, Margin = new Thickness(0, 4, 0, 0), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
                toggle.Click += (_, _) => { var shown = more.Visibility == Visibility.Visible; more.Visibility = shown ? Visibility.Collapsed : Visibility.Visible; toggle.Content = shown ? "More" : "Less"; };
                chips.Children.Add(toggle);
                text.Children.Add(more);
            }
            text.Children.Add(note);
            card.Children.Add(text);
            return Card(card);
        }

        void Packs()
        {
            list.Children.Clear();
            status.Text = "Each pack installs the top matching skills from ClawHub, adds its connectors, and makes an agent with the right role.";
            foreach (var pack in StoreCatalog.Packs)
            {
                var card = new DockPanel();
                var add = new Button { Content = "Get pack", Padding = new Thickness(14, 5, 14, 5), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0),
                    BorderBrush = B("Mint"), Foreground = B("Mint"), Background = Brushes.Transparent };
                var note = new TextBlock { FontSize = 11.5, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
                add.Click += async (_, _) => { add.IsEnabled = false; await InstallPack(pack, note, dialog); add.IsEnabled = true; };
                DockPanel.SetDock(add, Dock.Right); card.Children.Add(add);
                var badge = Brand.Badge(pack.Industry, 36); badge.Margin = new Thickness(0, 2, 12, 0); badge.VerticalAlignment = VerticalAlignment.Top;
                DockPanel.SetDock(badge, Dock.Left); card.Children.Add(badge);
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = pack.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
                text.Children.Add(new TextBlock { Text = pack.Industry + "  ·  " + pack.Blurb, FontSize = 12.5, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
                var chips = new WrapPanel();
                foreach (var s in pack.SkillSearches) chips.Children.Add(Chip("Skill · " + s));
                foreach (var c in pack.Connectors) chips.Children.Add(Chip("Connector · " + (StoreCatalog.Create.FirstOrDefault(x => x.Id == c)?.Name ?? Connectors.NameOf(c)), true));
                text.Children.Add(chips);
                text.Children.Add(note);
                card.Children.Add(text);
                list.Children.Add(Card(card));
            }
        }

        // The last search's source is disposed once it finishes; cancelling it then threw and crashed the next search or the close.
        void Stop() { try { running?.Cancel(); } catch (ObjectDisposedException) { } }
        async Task Load()
        {
            Stop();
            var cts = running = new CancellationTokenSource(TimeSpan.FromSeconds(40)); // not disposed: a later search may still cancel it
            var mine = ++loads;
            if (tab == "packs") { Packs(); return; }
            list.Children.Clear();
            status.Text = "Loading the top 50…";
            try
            {
                var items = tab == "skills"
                    ? await StoreCatalog.SkillsAsync(period.SelectedItem as string ?? "All time", category.SelectedItem as string ?? "All", search.Text, cts.Token)
                    : await StoreCatalog.ConnectorsAsync(period.SelectedItem as string ?? "Most used", search.Text, cts.Token);
                if (mine != loads) return;
                var q = search.Text.Trim();
                status.Text = items.Length == 0 ? $"Nothing matched \"{q}\". Try a shorter word, like video or slack." : q.Length >= 2 ? $"{items.Length} {tab} match \"{q}\"." : tab == "skills"
                    ? $"Skills are written instructions your agents follow for a kind of job. Top {items.Length} from ClawHub; music, video, 3D, image editing and transcription always get a spot."
                    : period.SelectedItem as string == "Newest"
                        ? $"Connectors are hosted apps that give your agents new tools; Connect signs you in in your browser. The {items.Length} newest in the official MCP registry; check who publishes one before you connect it."
                        : $"Connectors are hosted apps that give your agents new tools; Connect signs you in in your browser. Official creative servers first, then {items.Length - StoreCatalog.Create.Length} popular official app servers.";
                if (tab == "connectors") list.Children.Add(AppsBanner(q));
                foreach (var item in items) list.Children.Add(Row(item));
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                if (mine == loads) status.Text = "Could not load the store: " + ShortError(ex);
            }
        }

        void Show(string next)
        {
            tab = next;
            period.ItemsSource = tab == "skills" ? StoreCatalog.SkillPeriods : StoreCatalog.ConnectorPeriods;
            period.SelectedIndex = 0;
            period.Visibility = tab == "packs" ? Visibility.Collapsed : Visibility.Visible;
            category.Visibility = tab == "skills" ? Visibility.Visible : Visibility.Collapsed;
            create.Visibility = ((UIElement)search.Parent).Visibility = tab == "packs" ? Visibility.Collapsed : Visibility.Visible;
            foreach (var (name, button) in tabButtons)
            {
                button.Foreground = name == tab ? B("Text") : B("Muted");
                button.FontWeight = name == tab ? FontWeights.SemiBold : FontWeights.Normal;
            }
            _ = Load();
        }

        foreach (var (name, label) in new[] { ("skills", "Skills"), ("connectors", "Connectors"), ("packs", "Packs") })
        {
            var b = new Button { Content = label, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(4, 0, 0, 0), FontSize = 13 };
            b.Click += (_, _) => Show(name);
            tabButtons[name] = b; tabs.Children.Add(b);
        }
        foreach (var (label, glyph, word) in CreateTiles)
        {
            var tile = new Button { Style = (Style)FindResource("QuietButton"), Padding = new Thickness(12, 6, 14, 6), Margin = new Thickness(0, 0, 8, 6), ToolTip = $"Top {label.ToLowerInvariant()} skills and connectors",
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = {
                    new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Foreground = B("Mint"), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } } };
            System.Windows.Automation.AutomationProperties.SetName(tile, label);
            tile.Click += (_, _) => { search.Text = word; _ = Load(); };
            create.Children.Add(tile);
        }
        // Search as you type: wait for a short pause so each keystroke does not hit the catalogs.
        var typing = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        typing.Tick += (_, _) => { typing.Stop(); _ = Load(); };
        search.TextChanged += (_, _) => { typing.Stop(); if (search.Text.Trim().Length is 0 or >= 2) typing.Start(); };
        search.KeyDown += (_, k) => { if (k.Key == Key.Enter) { typing.Stop(); _ = Load(); } };
        period.SelectionChanged += (_, _) => { if (period.SelectedIndex >= 0 && period.IsLoaded) _ = Load(); };
        category.SelectionChanged += (_, _) => { if (category.IsLoaded) _ = Load(); };
        dialog.Closed += (_, _) => Stop();
        Show("skills");
        dialog.Show();
    }

    // Top of the Store's Connectors tab: Composio's one-click apps, the same set Grok-style app stores offer, open to every agent.
    private Border AppsBanner(string query)
    {
        var matches = query.Length >= 2 ? Connectors.Catalog.Count(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || a.Slug.Contains(query, StringComparison.OrdinalIgnoreCase)) : 0;
        var count = Connectors.Catalog.Count > 0 ? Connectors.Catalog.Count.ToString("N0") : "2,000+";
        var open = Pill(matches > 0 ? $"Show {matches}" : "Browse apps", true);
        open.VerticalAlignment = VerticalAlignment.Center;
        open.Click += (_, _) => _ = OpenAppsAsync(matches > 0 ? query : "");
        var line = new DockPanel();
        DockPanel.SetDock(open, Dock.Right); line.Children.Add(open);
        line.Children.Add(new StackPanel { Children = {
            new TextBlock { Text = matches > 0 ? $"{matches} one-click apps match \"{query}\"" : $"One-click apps · {count}", FontWeight = FontWeights.SemiBold, FontSize = 14 },
            new TextBlock { Text = "Gmail, Slack, Notion, HubSpot, GitHub and more. Sign in once in your browser and Codex and Claude both use them.", Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 12, 0) } } });
        return new Border { Background = Res("Control"), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12, 12, 12), Margin = new Thickness(0, 0, 0, 10), Child = line };
    }

    /// <summary>Adds a Store connector as a custom MCP server; returns its id. An existing one with the same name is reused.</summary>
    /// <summary>One plain line on what adding this does, so people know what they are installing.</summary>
    internal static string Explain(StoreItem item) => item.Kind == "skill"
        ? "Skill: written instructions (and sometimes scripts) your agents follow for this kind of job. Works in Codex, Claude and Hermes chats once installed."
        : item.McpUrl is not null
            ? "Connector: a hosted MCP server that gives your agents new tools. Connect signs you in in your browser; nothing runs on this PC."
            : "Connector: gives your agents new tools.";

    internal string AddStoreConnector(StoreItem item, string url)
    {
        var id = StoreCatalog.ConnectorId(item);
        if (id.Length == 0 || Connectors.All.Any(d => d.Id == id) || id == DeckTools.Server || id == BrowserTool.Server) id = "store" + Math.Abs(item.Id.GetHashCode() % 100000);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") throw new InvalidOperationException($"{item.Name} has no secure MCP address.");
        if (connectors.Any(c => c.Id == id)) return id;
        connectors = connectors.Append(new ConnectorState(id, true, null, uri.ToString(), null, false, item.Name)).ToList();
        store.Save("connectors", connectors);
        Connectors.Apply(connectors);
        RefreshOverview();
        return id;
    }

    private async Task InstallPack(StorePack pack, TextBlock note, Window owner)
    {
        try
        {
            note.Text = "Finding the top skills for this pack…";
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var picks = new List<StoreItem>();
            foreach (var query in pack.SkillSearches)
                if ((await StoreCatalog.SkillsAsync("All time", "All", query, cts.Token, 10)).Where(s => !picks.Any(p => p.Id == s.Id)).OrderByDescending(s => s.Count).FirstOrDefault() is { } best)
                    picks.Add(best);
            var links = StoreCatalog.Create.Where(c => pack.Connectors.Contains(c.Id)).ToArray();
            var ask = DeckBox.Show(owner, $"Set up the {pack.Name} pack?\n\nSkills from ClawHub:\n{string.Join("\n", picks.Select(p => $"  {p.Name} by {p.Publisher} ({Count(p.Count, "downloads")})"))}\n\nConnectors (sign in later in Connectors):\n{(links.Length == 0 ? "  none" : string.Join("\n", links.Select(l => "  " + l.Name)))}\n\nThen an agent named \"{pack.Name}\" is made with these. Skills are written by other people; read what they do before relying on them.",
                "Get pack", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (ask != MessageBoxResult.OK) { note.Text = ""; return; }
            var roots = StoreCatalog.SkillRoots();
            var paths = new List<string>();
            foreach (var skill in picks)
            {
                note.Text = $"Installing {skill.Name}…";
                try
                {
                    if (!Directory.Exists(StoreCatalog.SkillFolder(roots[0], skill))) await StoreCatalog.InstallSkillAsync(skill, roots, cts.Token);
                    paths.Add(Path.Combine(StoreCatalog.SkillFolder(roots[0], skill), "SKILL.md"));
                }
                catch (InvalidOperationException ex) { App.LogError(ex); }
            }
            var ids = links.Select(l => AddStoreConnector(l, l.McpUrl!)).Concat(pack.Connectors.Where(c => Connectors.All.Any(d => d.Id == c))).ToArray();
            var agent = new AgentProfile(Guid.NewGuid().ToString("N")[..12], pack.Name, AgentKit.Auto, Role: pack.Role, Skills: paths.ToArray(), Connections: ids);
            SaveAgent(agent);
            note.Text = $"Done: {paths.Count} skills, {ids.Length} connectors and the {pack.Name} agent. Sign in to the connectors in Connectors.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            note.Text = ShortError(ex);
        }
    }
}
