using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private Capability[] selectedSkills = [];

    // Skill files turned on for every chat and agent ("Everywhere").
    internal string[] GlobalSkillPaths => store.Load<string[]>("skills-global", []);
    // Skills on by default in every chat and agent, by name so any installed copy counts. Loaded only when a task calls for them.
    internal string[] DefaultSkillNames => store.Load<string[]>("skills-default", AutoSkills.DefaultNames);
    // No choice made for this chat: Ponytail follows the default skills. The pre-run rules still keep it to coding work.
    private string PonyMode(string id) => store.Load("pony-mode:" + id, settings.AutoSkills && DefaultSkillNames.Contains("ponytail") ? "full" : "");
    // Skill files the user never wants to see: out of search, stacks and automatic picks until shown again.
    internal string[] HiddenSkillPaths => store.Load<string[]>("skills-hidden", []);

    // Adds or removes one path in a saved list, ignoring case, never leaving a duplicate.
    internal static string[] WithPath(string[] list, string path, bool on) =>
        [.. list.Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)), .. on ? new[] { path } : []];

    private static void SavePng(FrameworkElement element, double width, double height, string file)
    {
        element.Measure(new Size(width, height)); element.Arrange(new Rect(0, 0, width, height)); element.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32); bmp.Render(element);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = System.IO.File.Create(file); enc.Save(f);
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "for", "with", "how", "can", "you", "want", "need", "help", "make", "into", "from", "that", "this", "your", "some", "about", "what" };

    // Ranks skills for "what do you want to do": a word in the name counts most, then the description and kind.
    internal static Capability[] RankSkills(IEnumerable<Capability> all, string query)
    {
        var words = query.Split([' ', ',', '.', '/', '-'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1 && !StopWords.Contains(w)).ToArray();
        if (words.Length == 0) return all.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return all.Select(s => (Skill: s, Score: words.Sum(w =>
                (s.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ? 4 : 0) +
                (s.Description.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : 0) +
                (s.Kind.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : 0))))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Skill.Name, StringComparer.OrdinalIgnoreCase).Select(x => x.Skill).ToArray();
    }

    private async void ShowSkills(object sender, RoutedEventArgs e)
    {
        if (activeRun is not null) return;
        var root = project?.Root;
        SkillsButton.IsEnabled = false;
        Capability[] items;
        // Scanning the skill folders and reading files for missing descriptions stays off the UI thread.
        try
        {
            items = await Task.Run(() => CapabilityRegistry.Discover(root, SkillVault).DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .Select(s => s with { Description = CapabilityRegistry.Summary(s) }).ToArray());
        }
        catch (Exception ex) { ComposerStatus.Text = ShortError(ex); return; }
        finally { SkillsButton.IsEnabled = true; }

        // FindResource has intermittently come back empty right here (the first lookup after the scan), which crashed Skills.
        // ponytail: falls back to the dictionary, then the theme palette; the log line says which, to find the real cause.
        Brush B(string key) => TryFindResource(key) as Brush ?? Appearance.Brush(key);
        var dialog = new Window { Owner = LiveOwner(this), Title = "Skills", Width = 980, Height = 700, MinWidth = 640, MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("Canvas"), Foreground = B("Text"), Icon = Icon };
        var page = new DockPanel { Margin = new Thickness(24, 20, 24, 18) };
        dialog.Content = page;

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(head, Dock.Top); page.Children.Add(head);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tabs, Dock.Right); head.Children.Add(tabs);
        var source = new Button { Content = "Skill folder", Style = (Style)FindResource("QuietButton"),
            ToolTip = SkillVault ?? "Choose a vault containing .claude/skills" };
        source.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a Second Brain vault containing .claude/skills" };
            if (picker.ShowDialog(dialog) != true) return;
            if (picker.FolderName.StartsWith(@"\\") || !System.IO.Directory.Exists(System.IO.Path.Combine(picker.FolderName, ".claude", "skills")))
            {
                DeckBox.Show(dialog, "Choose a local folder containing .claude/skills.");
                return;
            }
            try
            {
                System.IO.File.WriteAllText(CapabilityRegistry.SkillSourceFile, picker.FolderName);
                dialog.Close();
                ShowSkills(this, new RoutedEventArgs());
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { DeckBox.Show(dialog, ShortError(ex)); }
        };
        tabs.Children.Add(source);
        var brain = items.Where(s => s.Ecosystem == "Second Brain").ToArray();
        head.Children.Add(new StackPanel { Children = {
            new TextBlock { Text = "Skills", FontSize = 22, FontWeight = FontWeights.SemiBold },
            new TextBlock { Text = $"{items.Length} available · Second Brain {brain.Length} found, {brain.Count(s => s.Portable)} ready for chat",
                Foreground = B("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) } } });

        // The shared TextBox template applies Padding twice (template margin plus the box itself), so keep it small.
        var search = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "What do you want to do?  e.g. edit a video, write SEO copy, review my code", FontSize = 15, MinHeight = 44 };
        System.Windows.Automation.AutomationProperties.SetName(search, "What do you want to do?");
        var searchHost = new Grid { Margin = new Thickness(0, 0, 0, 10), Children = { search } };
        var status = new TextBlock { Foreground = B("Muted"), FontSize = 12, Margin = new Thickness(2, 0, 0, 8) };
        var results = new StackPanel();
        var findView = new DockPanel();
        DockPanel.SetDock(searchHost, Dock.Top); DockPanel.SetDock(status, Dock.Top);
        var copies = new CheckBox { Content = "Show duplicate sources", Foreground = B("Muted"), Margin = new Thickness(8, 0, 0, 8) };
        var summary = new DockPanel();
        DockPanel.SetDock(summary, Dock.Top); DockPanel.SetDock(copies, Dock.Right);
        summary.Children.Add(copies); summary.Children.Add(status);
        findView.Children.Add(searchHost); findView.Children.Add(summary);
        findView.Children.Add(new ScrollViewer { Content = results, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var stacksList = new StackPanel();
        var stacksView = new ScrollViewer { Content = stacksList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        var body = new Grid { Children = { findView, stacksView } };
        page.Children.Add(body);

        Border Card(UIElement child) => new() { Background = B("Panel"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 8), Child = child };
        Border Chip(string text) => new() { Background = B("Control"), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 4, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = B("Muted") } };
        Button Quiet(string label, string tip) => new() { Content = label, ToolTip = tip, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0), FontSize = 12 };
        CheckBox Switch(string label, bool on, bool enabled)
        {
            var toggle = new CheckBox { Style = (Style)FindResource("Toggle"), IsChecked = on, IsEnabled = enabled, ToolTip = label, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(toggle, label);
            return toggle;
        }
        // The Toggle style draws only the switch, so its label sits beside it.
        UIElement Labeled(CheckBox toggle, string label) => new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), Opacity = toggle.IsEnabled ? 1 : 0.45,
            Children = { toggle, new TextBlock { Text = label, FontSize = 12, Foreground = B("Muted"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } };

        var view = "find"; // find, stacks or hidden
        var tabButtons = new Dictionary<string, Button>();
        Capability[] Visible() { var hidden = HiddenSkillPaths.ToHashSet(StringComparer.OrdinalIgnoreCase); return items.Where(s => !hidden.Contains(s.Path)).ToArray(); }
        void SetGlobal(string path, bool on) => store.Save("skills-global", WithPath(GlobalSkillPaths, path, on));

        ContextMenu AgentsMenu(Capability skill, Button button)
        {
            int Count() => agentProfiles.Count(a => a.Skills?.Contains(skill.Path, StringComparer.OrdinalIgnoreCase) == true);
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            if (agentProfiles.Count == 0) menu.Items.Add(new MenuItem { Header = "No agents yet. Make one from a stack.", IsEnabled = false });
            foreach (var agent in agentProfiles.ToList())
            {
                var item = new MenuItem { Header = agent.Name, IsCheckable = true, StaysOpenOnClick = true, IsChecked = agent.Skills?.Contains(skill.Path, StringComparer.OrdinalIgnoreCase) == true };
                item.Click += (_, _) =>
                {
                    var current = agentProfiles.First(a => a.Id == agent.Id);
                    SaveAgent(current with { Skills = WithPath(current.Skills ?? [], skill.Path, item.IsChecked) });
                    button.Content = Count() is var c && c > 0 ? $"On {c} agent{(c == 1 ? "" : "s")}  ▾" : "Agents  ▾";
                };
                menu.Items.Add(item);
            }
            return menu;
        }

        Button AgentsButton(Capability skill)
        {
            var n = agentProfiles.Count(a => a.Skills?.Contains(skill.Path, StringComparer.OrdinalIgnoreCase) == true);
            var button = Quiet(n > 0 ? $"On {n} agent{(n == 1 ? "" : "s")}  ▾" : "Agents  ▾", "Attach to or detach from your agents");
            button.Margin = new Thickness(14, 0, 0, 0); button.IsEnabled = skill.Portable;
            button.Click += (_, _) => AgentsMenu(skill, button).IsOpen = true;
            return button;
        }

        void SetHidden(Capability skill, bool hide)
        {
            store.Save("skills-hidden", WithPath(HiddenSkillPaths, skill.Path, hide));
            if (hide)
            {
                SetGlobal(skill.Path, false);
                selectedSkills = selectedSkills.Where(s => s.Path != skill.Path).ToArray();
                RefreshSkillsLabel();
            }
            tabButtons["hidden"].Content = $"Hidden ({HiddenSkillPaths.Length})";
            RefreshList();
        }

        UIElement SkillCard(Capability skill)
        {
            var row = new DockPanel();
            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(controls, Dock.Right); row.Children.Add(controls);
            if (view == "hidden")
            {
                var show = Quiet("Show again", "Put this skill back in search, stacks and automatic picks");
                show.Click += (_, _) => SetHidden(skill, false);
                controls.Children.Add(show);
            }
            else
            {
                var everywhere = Switch("Everywhere", GlobalSkillPaths.Contains(skill.Path, StringComparer.OrdinalIgnoreCase), skill.Portable);
                everywhere.Click += (_, _) => SetGlobal(skill.Path, everywhere.IsChecked == true);
                var chat = Switch("This chat", selectedSkills.Any(s => s.Path == skill.Path), skill.Portable);
                chat.Click += (_, _) =>
                {
                    selectedSkills = chat.IsChecked == true ? [.. selectedSkills.Where(s => s.Path != skill.Path), skill] : selectedSkills.Where(s => s.Path != skill.Path).ToArray();
                    RefreshSkillsLabel();
                };
                everywhere.ToolTip = "Send the full skill with every message";
                var byDefault = Switch("Default", DefaultSkillNames.Contains(skill.Name), skill.Portable);
                byDefault.ToolTip = "On in every chat and agent; the full text loads only when a task calls for it";
                byDefault.Click += (_, _) => store.Save("skills-default", WithPath(DefaultSkillNames, skill.Name, byDefault.IsChecked == true));
                controls.Children.Add(Labeled(byDefault, "Default")); controls.Children.Add(Labeled(everywhere, "Everywhere")); controls.Children.Add(AgentsButton(skill)); controls.Children.Add(Labeled(chat, "This chat"));
                if (skill.Path.Length > 0)
                {
                    var hide = Quiet("Hide", "Never show this skill. You can bring it back from the Hidden tab.");
                    hide.Foreground = B("Muted");
                    hide.Click += (_, _) => SetHidden(skill, true);
                    controls.Children.Add(hide);
                }
            }
            var text = new StackPanel();
            var title = new WrapPanel();
            title.Children.Add(new TextBlock { Text = skill.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(Chip(skill.Ecosystem));
            if (skill.Compatibility != "Portable") title.Children.Add(Chip(skill.Compatibility));
            text.Children.Add(title);
            if (skill.Compatibility == "Instructions only")
                text.Children.Add(new TextBlock { Text = "Markdown only · external tools require setup", ToolTip = skill.Dependencies,
                    FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = B("Muted") });
            text.Children.Add(new TextBlock { Text = skill.Description.Length > 0 ? skill.Description : "No description.", TextWrapping = TextWrapping.Wrap, MaxHeight = 40,
                TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B("Muted"), FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0), ToolTip = skill.Description });
            row.Children.Add(text);
            return Card(row);
        }

        void RefreshList()
        {
            var shown = Visible();
            var pool = view == "hidden" ? items.Except(shown).ToArray() : shown;
            var on = GlobalSkillPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            copies.Visibility = view == "hidden" ? Visibility.Collapsed : Visibility.Visible;
            if (view != "hidden" && copies.IsChecked != true)
                pool = pool.GroupBy(s => (s.Kind, s.Name)).Select(group => group
                    .OrderByDescending(s => on.Contains(s.Path) || selectedSkills.Any(a => a.Path == s.Path))
                    .ThenByDescending(s => s.Portable).ThenByDescending(s => s.Ecosystem == "Second Brain").First()).ToArray();
            var ranked = RankSkills(pool, search.Text);
            if (search.Text.Trim().Length == 0) ranked = ranked.OrderByDescending(s => on.Contains(s.Path)).ThenByDescending(s => DefaultSkillNames.Contains(s.Name)).ToArray();
            results.Children.Clear();
            foreach (var skill in ranked.Take(60)) results.Children.Add(SkillCard(skill));
            status.Text = view == "hidden"
                ? pool.Length == 0 ? "Nothing hidden. Use Hide on a skill you never want to see." : $"{pool.Length} hidden. They stay out of search, stacks and automatic picks until you show them again."
                : search.Text.Trim().Length == 0
                ? $"{DefaultSkillNames.Length} on by default · {on.Count} on everywhere · showing {Math.Min(60, ranked.Length)} of {pool.Length}. Type what you want to do to find the right ones."
                : ranked.Length == 0 ? "No skills match. Try other words, or open Stacks for ready-made kits." : $"{ranked.Length} match · best first";
        }
        copies.Click += (_, _) => RefreshList();
        search.TextChanged += (_, _) => RefreshList();

        void RenderStacks()
        {
            stacksList.Children.Clear();
            stacksList.Children.Add(new TextBlock { Text = "Ready-made kits: the skills, connectors and role for one kind of work. Turn a stack on everywhere, or make an agent from it.",
                Foreground = B("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 12) });
            var shown = Visible();
            var mine = store.Load<SkillStack[]>("skill-stacks", []);

            // Save your own: the skills that are on everywhere right now become a named stack.
            var onNow = GlobalSkillPaths;
            var stackName = new TextBox { Width = 220, FontSize = 13, Text = "My stack" };
            System.Windows.Automation.AutomationProperties.SetName(stackName, "Name for your stack");
            var saveStack = Quiet("Save my stack", "Keeps the skills that are on everywhere as a stack you can reuse"); saveStack.IsEnabled = onNow.Length > 0;
            saveStack.Click += (_, _) =>
            {
                var name = stackName.Text.Trim() is { Length: > 0 } typed ? typed : "My stack";
                store.Save("skill-stacks", mine.Where(m => !m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Append(new SkillStack(name, "Your stack.", [], [], "", onNow)).ToArray());
                RenderStacks();
            };
            var saveRow = new DockPanel { LastChildFill = true };
            var saveControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Children = { stackName, saveStack } };
            DockPanel.SetDock(saveControls, Dock.Right); saveRow.Children.Add(saveControls);
            saveRow.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = {
                new TextBlock { Text = "Your own stack", FontSize = 15, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = onNow.Length > 0 ? $"Name it and save the {onNow.Length} skill{(onNow.Length == 1 ? "" : "s")} you have on everywhere." : "Turn some skills on everywhere in Find, then save them here as a stack.",
                    Foreground = B("Muted"), FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap } } });
            stacksList.Children.Add(Card(saveRow));

            bool Ready(string id) => id is "agentmail" or "agentphone" ? Communication(id == "agentmail" ? "email" : "phone") is { On: true, Secret: not null } : Connectors.Active.Any(a => a.Id == id);
            foreach (var stack in mine.Concat(SkillStack.All))
            {
                var matched = stack.Match(shown);
                var card = new DockPanel();
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0) };
                DockPanel.SetDock(buttons, Dock.Right); card.Children.Add(buttons);
                var turnOn = Quiet("Turn on everywhere", "Use these skills in every chat and agent"); turnOn.IsEnabled = matched.Length > 0;
                turnOn.Click += (_, _) => { foreach (var s in matched) SetGlobal(s.Path, true); turnOn.Content = $"On · {matched.Length} skills"; };
                var makeAgent = new Button { Content = "Make an agent", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4), FontSize = 12,
                    BorderBrush = B("Mint"), Foreground = B("Mint"), Background = Brushes.Transparent };
                makeAgent.Click += (_, _) =>
                {
                    var agent = new AgentProfile(Guid.NewGuid().ToString("N")[..12], stack.Name + " agent", AgentKit.Auto, Role: stack.Role,
                        Skills: matched.Select(s => s.Path).ToArray(), Connections: stack.Connectors.Where(c => Connectors.All.Any(x => x.Id == c)).ToArray());
                    SaveAgent(agent);
                    dialog.Close();
                    EditAgent(agentProfiles.First(a => a.Id == agent.Id));
                };
                buttons.Children.Add(turnOn); buttons.Children.Add(makeAgent);
                if (stack.Paths is not null)
                {
                    var remove = Quiet("Remove", "Remove this stack. Its skills stay installed."); remove.Foreground = B("Muted");
                    remove.Click += (_, _) => { store.Save("skill-stacks", mine.Where(m => m != stack).ToArray()); RenderStacks(); };
                    buttons.Children.Add(remove);
                }
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = stack.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
                text.Children.Add(new TextBlock { Text = stack.Blurb, Foreground = B("Muted"), FontSize = 12.5, Margin = new Thickness(0, 3, 0, 4), TextWrapping = TextWrapping.Wrap });
                var chips = new WrapPanel();
                foreach (var s in matched.Take(10)) chips.Children.Add(Chip(s.Name));
                if (matched.Length > 10) chips.Children.Add(Chip($"+{matched.Length - 10} more"));
                if (matched.Length == 0) chips.Children.Add(Chip("No matching skills installed yet"));
                foreach (var c in stack.Connectors)
                {
                    if (Connectors.All.FirstOrDefault(x => x.Id == c) is not { } connector) continue;
                    if (Ready(c)) { chips.Children.Add(Chip("Connector · " + connector.Name)); continue; }
                    // Not signed in yet: the chip becomes a button that opens the place to connect it.
                    var connect = Quiet("Connect " + connector.Name, connector.Name + " is not signed in yet. This stack works better with it.");
                    connect.Foreground = B("Blue"); connect.Padding = new Thickness(7, 1, 7, 1); connect.Margin = new Thickness(0, 4, 6, 0); connect.FontSize = 11.5; connect.MinHeight = 0; connect.VerticalAlignment = VerticalAlignment.Center;
                    connect.Click += (_, _) => { dialog.Close(); if (c is "agentmail" or "agentphone") ShowCommunications(this, new RoutedEventArgs()); else ShowConnectors(this, new RoutedEventArgs()); };
                    chips.Children.Add(connect);
                }
                text.Children.Add(chips);
                card.Children.Add(text);
                stacksList.Children.Add(Card(card));
            }
        }

        void Show(string next)
        {
            view = next;
            findView.Visibility = view == "stacks" ? Visibility.Collapsed : Visibility.Visible;
            stacksView.Visibility = view == "stacks" ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (name, button) in tabButtons)
            {
                button.Foreground = name == view ? B("Text") : B("Muted");
                button.FontWeight = name == view ? FontWeights.SemiBold : FontWeights.Normal;
            }
            if (view == "stacks") RenderStacks(); else RefreshList();
        }
        foreach (var (name, label) in new[] { ("find", "Find"), ("stacks", "Stacks"), ("hidden", $"Hidden ({HiddenSkillPaths.Length})") })
        {
            var tab = Quiet(label, ""); tab.ToolTip = null; tab.FontSize = 13; tab.Padding = new Thickness(14, 6, 14, 6); tab.Margin = new Thickness(6, 0, 0, 0);
            tab.Click += (_, _) => Show(name);
            tabButtons[name] = tab; tabs.Children.Add(tab);
        }

        Show("find");
        dialog.Loaded += (_, _) => search.Focus();
        // Render audit: draw each view off-screen into this folder instead of opening the window.
        if (Environment.GetEnvironmentVariable("AGENTDECK_SKILLS_PNG") is { Length: > 0 } folder)
        {
            var content = (FrameworkElement)dialog.Content; dialog.Content = null;
            var frame = new Border { Background = B("Canvas"), Child = content };
            System.Windows.Documents.TextElement.SetForeground(frame, B("Text")); // the window normally supplies this
            foreach (var width in new[] { 1000, 1400 })
            {
                void Save(string name) => SavePng(frame, width, 760, System.IO.Path.Combine(folder, $"skills-{name}-{width}.png"));
                search.Text = "edit a video"; Save("find");
                search.Text = ""; Save("all");
                Show("hidden"); Save("hidden");
                Show("stacks"); Save("stacks");
                Show("find");
            }
            var first = Visible().First(s => s.Portable);
            var menu = AgentsMenu(first, new Button());
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SavePng(menu, Math.Ceiling(menu.DesiredSize.Width), Math.Ceiling(menu.DesiredSize.Height), System.IO.Path.Combine(folder, "skills-agents-menu.png"));
            return;
        }
        dialog.ShowDialog();
    }

    private void RefreshSkillsLabel()
    {
        SelectedSkillsText.Text = selectedSkills.Length == 0 ? "" : "Skills · " + string.Join(", ", selectedSkills.Select(x => x.Name));
        if (selectedSkills.Any(s => s.Name == "ponytail") && PonyPanel.Visibility != Visibility.Visible) ShowPony(true);
    }
}
