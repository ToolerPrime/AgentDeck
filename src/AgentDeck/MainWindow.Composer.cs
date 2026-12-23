using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentDeck;

// A command an agent ran (or is running), shown as a Codex-style collapsible row.
internal sealed record ActivityItem(string Id, string Command, string? Output, int? ExitCode, bool Done);

internal static class ActivityFeed
{
    public static readonly AsyncLocal<Action<ActivityItem>?> Current = new();
}

public partial class MainWindow
{
    private UIElement? liveRow;
    private readonly Dictionary<string, (TextBlock Header, TextBox Output, TextBlock Status, string Command)> activities = [];

    // Chips in the composer replace the old row of big dropdowns: the hidden ComboBoxes still hold the selection, the chips just show and change it.
    private void InitComposer()
    {
        AgentPick.SelectionChanged += (_, _) => { UpdateDarkCloudPick(); RefreshChips(); };
        RunMode.SelectionChanged += (_, _) => RefreshChips();
        UsagePopup.PlacementTarget = UsageRing;
        UsagePopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        UsagePopup.HorizontalOffset = -330;
        UsagePopup.VerticalOffset = -8;
        RefreshChips();
        BrandSidebarModels();
        StartGlobalDictation();
        MergeAssistants();
        if (store.Load("jarvis-asleep", false)) JarvisSleep(true); // muted before the last close: stay muted
        ApplyJarvis();
        if (settings is { Jarvis: true, WattsStay: true }) Loaded += (_, _) => ShowJarvis(); // kept on screen: there from the start
        Glass.Attach(this);
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(SettingsTitle,
            (_, _) => { if (SettingsTitle.Text != settingsSaveTitle) SettingsSave.Visibility = Visibility.Collapsed; });
        var who = Environment.UserName; FooterName.Text = who.Length > 0 ? char.ToUpper(who[0]) + who[1..] : "You"; FooterInitials.Text = FooterName.Text[..1];
    }

    // The three provider rows under Models are written in XAML with initials; give them their real logos.
    private void BrandSidebarModels()
    {
        foreach (var panel in ((Panel)SidebarBottom.Content).Children.OfType<DockPanel>().ToList())
            if (panel.Children.OfType<Border>().FirstOrDefault(b => b.Width == 30 && b.Child is TextBlock) is { } circle)
            {
                var label = ((TextBlock)circle.Child).Text switch { "Cx" => "Codex", "Cl" => "Claude Code", "O" => "Ollama", var other => other };
                var logo = Brand.Badge(label, 30);
                logo.Margin = circle.Margin; logo.VerticalAlignment = VerticalAlignment.Top; DockPanel.SetDock(logo, Dock.Left);
                var at = panel.Children.IndexOf(circle); panel.Children.RemoveAt(at); panel.Children.Insert(at, logo);
            }
    }

    private void RefreshChips()
    {
        var pick = AgentPick.SelectedItem as string ?? SmartRouting;
        var plain = pick == SmartRouting || agentProfiles.Any(a => a.Name == pick);
        AgentChip.Content = Chip(plain ? pick : ProviderOfChoice(pick));
        ModelChip.Visibility = plain ? Visibility.Collapsed : Visibility.Visible;
        if (!plain) ModelChip.Content = Chip(ModelOptions(ProviderOfChoice(pick)).FirstOrDefault(o => o.Choice == pick)?.Label ?? pick.Split(" · ")[^1]);
        ModeChip.Content = Chip(RunMode.SelectedItem as string ?? "Ask");
        EffortChip.Content = Chip((settings.Effort == "Auto" ? "Auto effort" : settings.Effort + " effort") + (settings.BypassPermissions ? " · Bypass" : ""));
        EffortChip.Foreground = (Brush)FindResource(settings.BypassPermissions ? "Text" : "Muted");
        FolderChip.Content = Chip(project?.Root is { } root ? System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)).Length > 0 ? System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)) : root : "No folder");
    }

    private FrameworkElement Chip(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L3.5,3.5 L7,0"), Stroke = (Brush)FindResource("Muted"), StrokeThickness = 1.2, Margin = new Thickness(7, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        return row;
    }

    private void ChipMenu(Button anchor, ComboBox source)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        foreach (var item in source.Items.OfType<string>())
        {
            var entry = new MenuItem { Header = item, Icon = Brand.Badge(item, 18), IsChecked = Equals(source.SelectedItem, item) };
            entry.Click += (_, _) => source.SelectedItem = item;
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void PickMode(object sender, RoutedEventArgs e) => ChipMenu(ModeChip, RunMode);

    private void PickEffort(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = EffortChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        foreach (var (level, hint) in new[] { ("Auto", "Sized to each task"), ("Low", "Fastest: small models, one agent"), ("Medium", "Mid models, two agents"),
            ("High", "Largest models, three agents"), ("Max", "Largest models, deepest thinking, four agents") })
        {
            var item = new MenuItem { Header = level, InputGestureText = hint, IsChecked = settings.Effort == level };
            item.Click += (_, _) => SaveComposerSetting(settings with { Effort = level });
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var bypass = new MenuItem { Header = "Bypass permissions", InputGestureText = "No approval cards", IsCheckable = true, IsChecked = settings.BypassPermissions };
        bypass.Click += (_, _) => SaveComposerSetting(settings with { BypassPermissions = bypass.IsChecked });
        menu.Items.Add(bypass);
        menu.Items.Add(new Separator());
        var routing = new MenuItem { Header = "Routing settings\u2026" };
        routing.Click += (_, _) => EditSettings("Routing");
        menu.Items.Add(routing);
        menu.IsOpen = true;
    }

    private void SaveComposerSetting(Settings next)
    {
        settings = next;
        store.Save("settings", settings);
        RefreshChips();
    }

    private void MoreOptions(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        var delegateItem = new MenuItem { Header = "Delegate to Ollama", IsCheckable = true, IsChecked = DelegateTask.IsChecked == true };
        delegateItem.Click += (_, _) => DelegateTask.IsChecked = delegateItem.IsChecked;
        var attach = new MenuItem { Header = "Attach files…" };
        attach.Click += (_, _) => { var picker = new Microsoft.Win32.OpenFileDialog { Title = "Attach files", Multiselect = true }; if (picker.ShowDialog(this) == true) ImportFiles(picker.FileNames); };
        var paste = new MenuItem { Header = "Paste image" };
        paste.Click += (_, _) => PasteImage(this, new RoutedEventArgs());
        var compare = new MenuItem { Header = "Compare images" };
        compare.Click += (_, _) => CompareImages(this, new RoutedEventArgs());
        var pony = new MenuItem { Header = "Ponytail modes and usage" };
        pony.Click += (_, _) => ShowPony(true);
        menu.Items.Add(pony);
        menu.Items.Add(delegateItem);
        menu.Items.Add(attach);
        menu.Items.Add(paste);
        menu.Items.Add(compare);
        menu.IsOpen = true;
    }

    // The ring in the composer: how much of the tightest plan limit is used. Click for the full breakdown.
    internal void UpdateRing(double? percent)
    {
        var shown = Math.Clamp(percent ?? 0, 0, 100);
        UsageRing.ToolTip = percent is null ? "Usage limits" : $"{percent:0}% of the tightest plan limit used";
        UsageArc.Visibility = percent is null || shown <= 0 ? Visibility.Collapsed : Visibility.Visible;
        var angle = Math.Min(shown, 99.9) / 100 * 2 * Math.PI;
        const double c = 9, r = 7.75;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(c, c - r), false, false);
            g.ArcTo(new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle)), new Size(r, r), 0, angle > Math.PI, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        UsageArc.Data = geometry;
        UsageArc.Stroke = shown >= 90 ? new SolidColorBrush(Color.FromRgb(0xE8, 0x7A, 0x6B)) : (Brush)FindResource("Mint");
    }

    // The "Thinking" text gets a soft highlight that sweeps across it while an agent works.
    private void SetShimmer(bool on)
    {
        if (!on || !Motion.On) { ThinkingLabel.Foreground = (Brush)FindResource("Muted"); return; }
        var dim = ((SolidColorBrush)FindResource("Muted")).Color;
        var bright = ((SolidColorBrush)FindResource("Text")).Color;
        var move = new TranslateTransform(-1, 0);
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(dim, 0), new(dim, 0.38), new(bright, 0.5), new(dim, 0.62), new(dim, 1)
        }, new Point(0, 0), new Point(1, 0)) { RelativeTransform = move };
        ThinkingLabel.Foreground = brush;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1, 1, TimeSpan.FromSeconds(1.7)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    // Codex-style activity: a collapsed "Running ..." row that opens to the shell block with the command and its output.
    internal void ShowActivity(ActivityItem item)
    {
        if (!activities.TryGetValue(item.Id, out var parts))
        {
            var header = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var chevron = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L4,4 L8,0"), Stroke = (Brush)FindResource("Muted"), StrokeThickness = 1.3, Margin = new Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var output = new TextBox { IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
                TextWrapping = TextWrapping.NoWrap, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 6, 0, 0) };
            var status = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            var body = new Border { Visibility = Visibility.Collapsed, Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 6, 0, 0), MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left };
            var shell = new StackPanel();
            shell.Children.Add(new TextBlock { Text = "Shell", Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
            shell.Children.Add(output);
            shell.Children.Add(status);
            body.Child = shell;
            var title = new DockPanel { Cursor = System.Windows.Input.Cursors.Hand, Background = Brushes.Transparent };
            title.Children.Add(chevron);
            DockPanel.SetDock(chevron, Dock.Right);
            title.Children.Add(header);
            title.MouseLeftButtonUp += (_, _) =>
            {
                body.Visibility = body.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                chevron.Data = Geometry.Parse(body.Visibility == Visibility.Visible ? "M0,4 L4,0 L8,4" : "M0,0 L4,4 L8,0");
            };
            var row = new StackPanel { Margin = new Thickness(14, 0, 0, 10), MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left };
            row.Children.Add(title);
            row.Children.Add(body);
            var at = liveRow is not null ? Conversation.Children.IndexOf(liveRow) : -1;
            if (at >= 0) Conversation.Children.Insert(at, row); else Conversation.Children.Add(row);
            activities[item.Id] = parts = (header, output, status, item.Command);
            WelcomePanel.Visibility = Visibility.Collapsed;
        }
        var action = ToolProgress.Command(parts.Command);
        parts.Header.Text = item.Done ? action.Label + (item.ExitCode is 0 or null ? " · Done" : " · Failed") : action.Label;
        parts.Header.FontWeight = item.Done ? FontWeights.Normal : FontWeights.SemiBold;
        parts.Output.Text = "$ " + parts.Command.Trim() + (string.IsNullOrWhiteSpace(item.Output) ? "" : "\n" + item.Output.TrimEnd());
        parts.Status.Text = !item.Done ? "Running..." : item.ExitCode is 0 or null ? "✓ Success" : $"✗ Exit code {item.ExitCode}";
        FollowEnd();
    }
}
