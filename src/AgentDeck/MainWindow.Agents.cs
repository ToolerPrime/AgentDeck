using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace AgentDeck;

// Thinker is shown as stored: "Claude Opus", "Claude Sonnet", "Claude", "Codex" or "Ollama · <model>".
internal sealed record AgentProfile(string Id, string Name, string Thinker, string? Worker = null, string Role = "", string[]? Skills = null, string[]? Files = null,
    string[]? Connections = null, bool Onboarding = false, string? Repository = null, string? EmailInbox = null, string? PhoneNumber = null, bool Archived = false, string Approvals = AgentDeck.Approvals.Ask,
    string[]? AllowRules = null, string[]? BlockRules = null, bool Zephyr = false, string? Starter = null, bool UseComputer = false, string? BotColor = null);

// Agents, in the Grok Bot sense: a named persona with its own avatar, SOUL.md, MEMORY.md and a model stack
// (a thinker that plans and answers, plus an optional local worker that does the routine writing).
public partial class MainWindow
{
    internal const string SmartRouting = "Smart routing";
    private static readonly string[] Thinkers = [AgentKit.Auto, "Claude Opus", "Claude Sonnet", "Claude", "Codex"];
    private static readonly string[] ExtraThinkers = ["Ultron", "Factory droid", "Hermes", "Gemini CLI", "Grok Build"];
    private List<AgentProfile> agentProfiles = [];

    [GeneratedRegex(@"```memory[^\n]*\n([\s\S]*?)```")]
    private static partial Regex MemoryBlocks();

    private string AgentFolder(AgentProfile agent) => System.IO.Path.Combine(data, "agents", agent.Id);
    internal AgentProfile? ActiveAgent => AgentPick.SelectedItem as string is not { } pick || pick == SmartRouting ? null
        : agentProfiles.FirstOrDefault(a => a.Name == pick) ?? (ModelChoices().Contains(pick) || PickedModel(pick) ? new AgentProfile("model", pick.Replace("Ollama · ", ""), pick) : null);

    private void LoadAgents()
    {
        agentProfiles = store.Load<List<AgentProfile>>("agents", []).Select(PrepareAgent).ToList();
        store.Save("agents", agentProfiles);
        RefreshAgents(store.Load("active-agent", SmartRouting));
    }

    private void RefreshAgents(string? select = null)
    {
        select ??= AgentPick.SelectedItem as string;
        var names = agentProfiles.Where(a => !a.Archived).Select(a => a.Name).Prepend(SmartRouting).Concat(ModelChoices())
            .Concat(select is not null && PickedModel(select) ? [select] : []).Distinct().ToArray();
        AgentPick.ItemsSource = names;
        AgentPick.SelectedItem = names.Contains(select) ? select : SmartRouting;
        AgentProfiles.Children.Clear();
        if (agentProfiles.Count == 0)
            AgentProfiles.Children.Add(new TextBlock { Text = "Make an agent like Felix: its own picture, soul, memory and models.", TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(8, 0, 0, 0) });
        foreach (var agent in agentProfiles.Where(a => showArchived || !a.Archived))
            AgentProfiles.Children.Add(AgentRow(agent));
    }

    private void AgentPicked(object sender, SelectionChangedEventArgs e)
    {
        if (AgentPick.SelectedItem is not string name) return;
        RefreshOverview();
        store.Save("active-agent", name);
        foreach (var row in AgentProfiles.Children.OfType<Button>())
            row.Background = (string)row.Tag == name ? (Brush)FindResource("Control") : Brushes.Transparent;
        ComposerStatus.Text = ActiveAgent is { } agent ? agent.Thinker == AgentKit.Auto ? $"Smart routing for {agent.Name}: models are chosen for each task." : agent.Id == "model" ? $"Manual routing: {agent.Name} answers on its own." : $"Manual routing: {agent.Name} answers with {Stack(agent)}." : "";
    }

    // An engine that runs on the agent's own model is named by that model.
    private static string Stack(AgentProfile agent) => agent is { Thinker: "Ultron", Worker: { } own } && own != AgentKit.Auto ? own : agent.Worker is null ? Watts.Shown(agent.Thinker).Replace("Ollama · ", "") : $"{Watts.Shown(agent.Thinker).Replace("Ollama · ", "")} → {agent.Worker}";

    private static BitmapImage? LoadImage(string folder)
    {
        var file = Directory.Exists(folder) ? Directory.GetFiles(folder, "avatar.*").FirstOrDefault() : null;
        if (file is null) return null;
        try { return Decode(file); }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException) { return null; } // unreadable picture: fall back to the initial
    }

    private static BitmapImage Decode(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // do not lock the file, so it can be replaced
        image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        image.DecodePixelWidth = 128;
        image.UriSource = new Uri(file);
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal FrameworkElement Avatar(AgentProfile agent, double size)
    {
        var grid = new Grid { Width = size, Height = size };
        var color = Array.IndexOf(BotColors, agent.BotColor ?? "");
        if (color >= 0)
            grid.Children.Add(new Companion(this, agent, color, size));
        else if (LoadImage(AgentFolder(agent)) is { } image)
            grid.Children.Add(new Ellipse { Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill }, Stroke = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)), StrokeThickness = 1 });
        else
        {
            var hue = (byte)(Math.Abs(agent.Name.GetHashCode()) % 200 + 40);
            var disc = Color.FromRgb(hue, (byte)(255 - hue / 2), 200);
            grid.Children.Add(new Ellipse { Fill = new SolidColorBrush(disc) });
            grid.Children.Add(new TextBlock { Text = agent.Name[..1].ToUpperInvariant(), FontWeight = FontWeights.SemiBold, FontSize = size * 0.42,
                Foreground = Appearance.ReadableOn(disc), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        }
        // The thinking model's mark sits on the avatar, like a status badge.
        var badge = size * (color >= 0 ? 0.32 : 0.46);
        var logo = Brand.Badge(agent.Thinker, badge);
        logo.HorizontalAlignment = HorizontalAlignment.Right; logo.VerticalAlignment = VerticalAlignment.Bottom;
        logo.Margin = new Thickness(0, 0, -badge * 0.2, -badge * 0.2); logo.ToolTip = agent.Thinker;
        if (logo is Border b) { b.BorderBrush = (Brush)FindResource("Panel"); b.BorderThickness = new Thickness(1.5); }
        grid.Children.Add(logo);
        return grid;
    }

    private Button AgentRow(AgentProfile agent)
    {
        var line = new DockPanel();
        var avatar = Avatar(agent, 44);
        avatar.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(avatar, Dock.Left);
        line.Children.Add(avatar);
        line.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                CopyOnDoubleClick(new TextBlock { Text = agent.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, t => t.Text),
                new TextBlock { Text = entries.LastOrDefault(x => x.Author.StartsWith(agent.Name + " ·")) is { } said ? PreviewOf(said) : Stack(agent),
                    Foreground = (Brush)FindResource("Muted"), FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        if (SidebarState.UnreadAgents.Contains(agent.Id))
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(0x2F, 0x80, 0xFF)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(dot, Dock.Right);
            line.Children.Insert(0, dot);
        }
        var row = new Button
        {
            Content = line, Tag = agent.Name, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 2),
            Background = ActiveAgent?.Id == agent.Id ? (Brush)FindResource("Control") : Brushes.Transparent,
            ToolTip = $"Chat with {agent.Name}. Click again for smart routing. Right-click to edit.",
        };
        System.Windows.Automation.AutomationProperties.SetName(row, $"Agent {agent.Name}, {Stack(agent)}");
        row.Click += (_, _) =>
        {
            if (ActiveAgent?.Id == agent.Id && project?.Agents is [var owner] && owner == agent.Id)
                SelectChoice(SmartRouting);
            else SelectChoice(agent.Name);
        };
        var menu = new ContextMenu();
        void Add(string header, Action act) { var item = new MenuItem { Header = header }; item.Click += (_, _) => act(); menu.Items.Add(item); }
        Add("Edit agent…", () => EditAgent(agent));
        Add("Open agent folder", () => { Directory.CreateDirectory(AgentFolder(agent)); Process.Start("explorer.exe", $"\"{AgentFolder(agent)}\""); });
        Add("Share agent publicly…", () => ShareAgent(agent));
        Add(agent.Archived ? "Restore agent" : "Archive agent", () =>
        {
            agentProfiles[agentProfiles.IndexOf(agent)] = agent with { Archived = !agent.Archived };
            store.Save("agents", agentProfiles);
            RefreshAgents();
        });
        menu.Items.Add(new Separator());
        Add("Delete agent", () =>
        {
            if (DeckBox.Show(this, $"Delete {agent.Name}, including its soul, memory and picture? This cannot be undone.", "Delete agent",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            agentProfiles.Remove(agent);
            store.Save("agents", agentProfiles);
            try { Directory.Delete(AgentFolder(agent), true); } catch (IOException) { }
            RefreshAgents();
        });
        ((MenuItem)menu.Items[^1]).Foreground = DangerBrush;
        if (agent.Archived) row.Opacity = 0.55;
        row.ContextMenu = menu;
        // Drag the agent onto a chat in the sidebar to add it to that project's orchestration team.
        Point dragFrom = default;
        row.PreviewMouseLeftButtonDown += (_, e) => dragFrom = e.GetPosition(null);
        row.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var now = e.GetPosition(null);
            if (Math.Abs(now.X - dragFrom.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - dragFrom.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            DragDrop.DoDragDrop(row, new DataObject("agent-id", agent.Id), DragDropEffects.Copy);
        };
        return row;
    }

    private void NewAgent(object sender, RoutedEventArgs e) => EditAgent(null);

    internal void EditAgent(AgentProfile? existing, string? projectBrief = null, Action<AgentProfile, string>? onProjectSave = null)
    {
        SettingsTitle.Text = existing is null ? "New agent" : $"Edit {existing.Name}";
        var body = SettingsBody;
        body.Children.Clear();
        TextBox Field(string text, bool tall = false) => new()
        {
            Text = text, Margin = new Thickness(0, 4, 0, 12), TextWrapping = TextWrapping.Wrap, AcceptsReturn = tall, MinHeight = tall ? 150 : 36,
            MaxHeight = tall ? 320 : double.PositiveInfinity, VerticalContentAlignment = tall ? VerticalAlignment.Top : VerticalAlignment.Center, VerticalScrollBarVisibility = tall ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            FontFamily = tall ? new FontFamily("Cascadia Mono, Consolas") : FontFamily, FontSize = tall ? 12 : 14,
        };
        ComboBox Pick(string[] items, string selected) => new() { ItemsSource = items, SelectedItem = selected, Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 12) };
        TextBlock Label(string text) => new() { Text = text };
        TextBlock Hint(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 12) };

        var draftAgent = existing ?? new AgentProfile(Guid.NewGuid().ToString("N")[..12], agentProfiles.Any(a => a.Name == "New agent") ? "New agent " + (agentProfiles.Count + 1) : "New agent", AgentKit.Auto, AgentKit.Auto, Connections: AgentKit.Connections, Onboarding: true);
        var folder = AgentFolder(draftAgent);
        string Read(string file, string fallback) => File.Exists(System.IO.Path.Combine(folder, file)) ? File.ReadAllText(System.IO.Path.Combine(folder, file)) : fallback;
        var name = Field(draftAgent.Name);
        var role = Field(draftAgent.Role);
        string? picture = null;
        var preview = new ContentControl { Content = Avatar(draftAgent, 56), Margin = new Thickness(0, 0, 16, 0) };
        const string standard = "Picture or initials";
        var botPick = Pick([standard, .. BotColors], BotColors.Contains(draftAgent.BotColor ?? "") ? draftAgent.BotColor! : standard);
        botPick.SelectionChanged += (_, _) =>
        {
            picture = null;
            preview.Content = Avatar(draftAgent with { BotColor = botPick.SelectedIndex > 0 ? botPick.SelectedItem as string : null }, 56);
        };
        var choose = new Button { Content = "Choose picture…", Style = (Style)FindResource("QuietButton"), VerticalAlignment = VerticalAlignment.Center };
        choose.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Title = "Agent picture", Filter = "Images|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp" };
            if (dialog.ShowDialog(this) != true) return;
            BitmapImage image;
            try { image = Decode(dialog.FileName); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException) { DeckBox.Show(this, "AgentDeck cannot read that picture. Try a PNG or JPEG.", "Agent picture"); return; }
            botPick.SelectedIndex = 0;
            picture = dialog.FileName;
            preview.Content = new Ellipse { Width = 56, Height = 56, Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill } };
        };
        var local = roster.Models.Where(m => m.Completion).Select(m => m.Label).ToArray();
        var thinkers = Thinkers.Concat(ExtraThinkers).Concat(local.Select(m => m.StartsWith("GGUF · ", StringComparison.Ordinal) ? m : "Ollama · " + m)).Append(draftAgent.Thinker).Distinct().ToArray();
        var workers = local.Prepend(AgentKit.Auto).Prepend("None").Append(draftAgent.Worker ?? "None").Distinct().ToArray();
        var thinker = ModelPicker(thinkers, draftAgent.Thinker);
        var worker = ModelPicker(workers, draftAgent.Worker ?? "None");
        var soul = Field(Read("SOUL.md", $"# {draftAgent.Name}\n\n## Who you are\nA senior engineer who ships small, working changes.\n\n## How you work\n- Say what you will do in one line, then do it.\n- Prefer the simplest change that works.\n- Ask when a decision is really the user's.\n\n## Never\n- Invent facts. Say when you are unsure.\n"), true);
        var memory = Field(Read("MEMORY.md", "# Memory\n"), true);
        var (soulAtOpen, memoryAtOpen) = (soul.Text, memory.Text);
        StackPanel Checks(IEnumerable<(string Label, string Key)> items, string[]? chosen, string empty)
        {
            var list = new StackPanel { Margin = new Thickness(0, 4, 0, 12) };
            foreach (var (label, key) in items)
                list.Children.Add(new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Tag = key, Margin = new Thickness(0, 0, 0, 6),
                    IsChecked = chosen?.Contains(key, StringComparer.OrdinalIgnoreCase) == true });
            if (list.Children.Count == 0) list.Children.Add(Hint(empty));
            return list;
        }
        string[] Chosen(StackPanel list) => list.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
        var catalog = AgentSkills(draftAgent);
        var skills = Checks(catalog.Select(s => (s.Name + "  ·  " + s.Ecosystem, s.Path)), draftAgent.Skills, "No portable skills found. Open Skills in the header to see what AgentDeck can use.");
        var files = Checks(LibraryFiles().Select(f => (f, f)), draftAgent.Files, "The library has no notes yet besides MAIN.md. Add .md files to it.");
        var openLibrary = new Button { Content = "Open library folder", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        openLibrary.Click += (_, _) => OpenLibrary();

        var builder = new StackPanel();
        body.Children.Add(builder);
        var bidPanel = new StackPanel();
        body.Children.Add(bidPanel);
        bool zephyr = draftAgent.Zephyr;
        if (zephyr) BidControls(bidPanel, draftAgent);
        Section(body, "Profile", new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12), Children = { preview, choose } },
            Label("Animated bot"), botPick, Hint("Pick a color to show live activity. Switch back to restore your picture."),
            Label("Name"), name, Label("Role"), role, Hint("One line, for example: full-stack coding agent for Clozr."));
        // Name is all a new agent needs; the rest stays folded so creating one is one field and one button.
        var more = new StackPanel();
        Section(more, "Models", Label("Thinking model"), thinker, Hint("Plans, decides and talks to you. Its mark shows on the avatar."),
            Label("Worker model"), worker, Hint(local.Length == 0
                ? "Start Ollama and refresh health to pick a local worker."
                : "Optional. A local model that writes the code or does the routine work the thinker hands it. With Watts as the thinking model, Watts runs on this model instead of the one in Settings."));
        var approvals = Pick(Approvals.Modes.Select(m => m.Label).ToArray(), Approvals.Modes.First(m => m.Key == Approvals.Of(draftAgent)).Label);
        System.Windows.Automation.AutomationProperties.SetName(approvals, "Agent approval mode");
        var approvalHint = Hint(Approvals.Modes.First(m => m.Key == Approvals.Of(draftAgent)).Hint);
        approvals.SelectionChanged += (_, _) => approvalHint.Text = Approvals.Modes[approvals.SelectedIndex].Hint;
        var allowRules = Field(string.Join("\n", draftAgent.AllowRules ?? []), true);
        var blockRules = Field(string.Join("\n", draftAgent.BlockRules ?? []), true);
        allowRules.MinHeight = blockRules.MinHeight = 70;
        System.Windows.Automation.AutomationProperties.SetName(allowRules, "Always allow rules");
        System.Windows.Automation.AutomationProperties.SetName(blockRules, "Never allow rules");
        var useComputer = new CheckBox { Content = new TextBlock { Text = "Let this agent use the mouse and keyboard on this PC", TextWrapping = TextWrapping.Wrap }, IsChecked = draftAgent.UseComputer, Margin = new Thickness(0, 6, 0, 2) };
        System.Windows.Automation.AutomationProperties.SetName(useComputer, "Let this agent use the mouse and keyboard");
        Section(more, "Approvals", approvals, approvalHint,
            Label("Always allow"), allowRules, Hint("One rule per line, up to 20. \"Always allow\" on an approval card adds one here. Auto review also reads these."),
            Label("Never allow"), blockRules, Hint("One rule per line. Auto review refuses anything that matches and asks you instead."),
            useComputer, Hint("Its chats and project tasks that use tools also get the screen tools, to click what the browser tools cannot. Settings, Computer and browser, still decides what it asks first. Not in Git projects, and not for Hermes or Watts, which have their own switches."));
        var importedSkills = new List<string>();
        var importStatus = Hint("Drop .md files here, or choose files. SOUL.md and MEMORY.md fill their fields; other documents become agent notes or skills.");
        var import = new Button { Content = "Import Markdown or skills…", Style = (Style)FindResource("QuietButton") };
        void Import(string[] paths)
        {
            try
            {
                foreach (var path in paths)
                {
                    var text = AgentKit.ReadMarkdown(path);
                    var file = System.IO.Path.GetFileName(path);
                    if (file.Equals("SOUL.md", StringComparison.OrdinalIgnoreCase)) soul.Text = text;
                    else if (file.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)) memory.Text = text;
                    else
                    {
                        var isSkill = file.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("---", StringComparison.Ordinal);
                        var target = AgentKit.Import(folder, path, isSkill);
                        if (isSkill) importedSkills.Add(target);
                    }
                }
                importStatus.Text = $"Imported {paths.Length} Markdown file(s). Save this agent to apply them.";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { importStatus.Text = ShortError(ex); }
        }
        import.Click += (_, _) => { var picker = new OpenFileDialog { Filter = "Markdown|*.md", Multiselect = true }; if (picker.ShowDialog(this) == true) Import(picker.FileNames); };
        agentMarkdownDrop = Import; agentMarkdownTarget = name; // the name field: the import zone can sit in a folded section, outside the visual tree
        Section(more, "Import", importStatus, import);
        var connections = Checks(Connectors.All.Select(c => (c.Name + (c.Id is "agentmail" or "agentphone" ? " · " + CommunicationStatus(c.Id == "agentmail" ? "email" : "phone", draftAgent) : Connectors.Active.Any(a => a.Id == c.Id) ? " · Enabled" : c.Id == "obsidian" ? " · Optional REST plugin" : " · Needs setup"), c.Id)).Append(("Phone harness" + (Connectors.OnPath(Connectors.PhoneHarness) ? " · Installed" : " · Needs installation"), Connectors.PhoneHarness)), draftAgent.Connections ?? AgentKit.Connections, "No connections available.");
        var connect = new Button { Content = "Save and manage account sign-ins…", Style = (Style)FindResource("QuietButton") };
        Section(more, "Connections", connections, Hint("Selecting a connection makes it available to this agent after the account is connected. Email and phone require their own account access."), connect);
        var repository = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = new object[] { "No default repository" }.Concat(GitLinks), Margin = new Thickness(0, 4, 0, 12) };
        repository.SelectedItem = (object?)GitLinks.FirstOrDefault(r => r.Id == draftAgent.Repository) ?? "No default repository";
        System.Windows.Automation.AutomationProperties.SetName(repository, "Agent default GitHub repository");
        Section(more, "GitHub repository", repository, Hint("New chats with this agent use this checkout. Existing chats keep their own repository. Add accounts and repositories from GitHub in the menu."));
        Section(more, "Soul (SOUL.md)", Hint("Personality, standards and rules. Sent at the start of every chat with this agent. The first 4,000 characters are sent; anything after that is left out, and the agent is told."), soul);
        Section(more, "Memory (MEMORY.md)", Hint("Facts the agent keeps between chats. It can add lines itself; you can edit them here."), memory);
        var skillPath = System.IO.Path.Combine(folder, ".agents", "skills", "agent-workflow", "SKILL.md");
        var workflow = Field(File.Exists(skillPath) ? File.ReadAllText(skillPath).Split("---\n\n", 2).Last().Trim() : "", true);
        bool workflowChanged = false;
        workflow.TextChanged += (_, _) => workflowChanged = true;
        var starter = Field(draftAgent.Starter ?? "");
        System.Windows.Automation.AutomationProperties.SetName(workflow, "Agent workflow");
        System.Windows.Automation.AutomationProperties.SetName(starter, "First task");
        Section(more, "Custom workflow", workflow, Label("Suggested first task"), starter);
        Section(more, "Skills", Hint("Skills this agent always gets, on top of any you pick for one run."), new ScrollViewer { MaxHeight = 220, Content = skills, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Section(more, "Library files", Hint("Notes from the shared library this agent always reads. Extra .md files in its own folder are read too. MAIN.md goes to every agent."),
            new ScrollViewer { MaxHeight = 220, Content = files, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, openLibrary);
        var error = new TextBlock { Foreground = (Brush)FindResource("Bad"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0) };
        var save = new Button { Content = onProjectSave != null ? "Create and add to team" : existing is null ? "Create and chat" : "Save agent", Background = (Brush)FindResource("Mint"),
            Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
        bool SaveDraft(bool beginChat)
        {
            var title = name.Text.Trim();
            if (title.Length == 0 || title == SmartRouting || agentProfiles.Any(a => a.Id != draftAgent.Id && string.Equals(a.Name, title, StringComparison.OrdinalIgnoreCase)))
            {
                error.Text = "Give the agent a unique name.";
                return false;
            }
            var paths = Chosen(skills).Concat(importedSkills).ToList();
            if (workflow.Text.Trim().Length > 0 && !File.Exists(skillPath))
                paths.Add(AgentDesign.SaveSkill(folder, workflow.Text));
            else if (File.Exists(skillPath) && workflowChanged && workflow.Text.Trim().Length > 0)
                AgentDesign.SaveSkill(folder, workflow.Text);
            else if (File.Exists(skillPath) && workflowChanged)
            {
                // The box was emptied: the workflow goes, from the folder and from the agent's skills, so it is not sent again.
                File.Delete(skillPath);
                paths.RemoveAll(p => p.Equals(skillPath, StringComparison.OrdinalIgnoreCase));
            }
            var saved = draftAgent with { BotColor = botPick.SelectedIndex > 0 ? botPick.SelectedItem as string : null,
                Zephyr = zephyr, Starter = starter.Text.Trim(), Name = title, Role = role.Text.Trim(), Thinker = (string)thinker.Tag,
                Onboarding = (existing?.Onboarding ?? true) && (role.Text.Trim().Length == 0 || title.StartsWith("New agent", StringComparison.OrdinalIgnoreCase)),
                Worker = worker.Tag as string is "None" or null ? null : (string)worker.Tag,
                Skills = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), Files = Chosen(files), Connections = Chosen(connections), Repository = (repository.SelectedItem as GitHubLink)?.Id,
                Approvals = Approvals.Modes[Math.Max(0, approvals.SelectedIndex)].Key,
                AllowRules = Approvals.Rules(allowRules.Text), BlockRules = Approvals.Rules(blockRules.Text), UseComputer = useComputer.IsChecked == true };
            Directory.CreateDirectory(folder);
            // Only what was edited here is written: the agent may have saved new memory while this panel was open, and the text loaded at open must not undo it.
            var (soulFile, memoryFile) = (System.IO.Path.Combine(folder, "SOUL.md"), System.IO.Path.Combine(folder, "MEMORY.md"));
            if (!File.Exists(soulFile) || soul.Text != soulAtOpen) File.WriteAllText(soulFile, soul.Text);
            if (onProjectSave != null) File.WriteAllText(memoryFile, "");
            else if (!File.Exists(memoryFile) || memory.Text != memoryAtOpen) File.WriteAllText(memoryFile, memory.Text);
            if (picture is not null)
            {
                foreach (var old in Directory.GetFiles(folder, "avatar.*")) File.Delete(old);
                File.Copy(picture, System.IO.Path.Combine(folder, "avatar" + System.IO.Path.GetExtension(picture).ToLowerInvariant()));
            }
            saved = PrepareAgent(saved); SaveAgent(saved);
            CloseSettings(this, new RoutedEventArgs());
            if (onProjectSave != null) onProjectSave(saved, memory.Text);
            else if (existing is null && beginChat) BeginAgentChat(saved);
            return true;
        }
        save.Click += (_, _) => SaveDraft(true);
        connect.Click += (_, _) => { if (SaveDraft(false)) ShowConnectors(this, new RoutedEventArgs()); };
        body.Children.Add(save);
        body.Children.Add(error);
        body.Children.Add(new Expander { Header = "Models, approvals, skills and more", Foreground = (Brush)FindResource("Muted"), Content = more, IsExpanded = existing is not null, Margin = new Thickness(4, 14, 0, 0) });
        if (existing is null)
        {
            BuilderPanel(builder, catalog, (design, useSite) =>
            {
                name.Text = design.Name;
                role.Text = design.Role;
                soul.Text = design.Soul;
                memory.Text = design.Memory;
                workflow.Text = design.Workflow;
                starter.Text = design.Test;
                zephyr = useSite;
                bidPanel.Children.Clear();
                if (zephyr) BidControls(bidPanel, draftAgent);
                var selected = catalog.Where(c => design.Skills.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
                    .DistinctBy(c => c.Name).Select(c => c.Path).ToHashSet();
                foreach (var box in skills.Children.OfType<CheckBox>()) box.IsChecked = selected.Contains((string)box.Tag);
                foreach (var box in connections.Children.OfType<CheckBox>()) box.IsChecked = false;
                if (design.Connections.Length > 0)
                {
                    bidPanel.Children.Add(Muted("Suggested MCP connections. Enable only the accounts you want this agent to use."));
                    foreach (var box in connections.Children.OfType<CheckBox>().Where(b => design.Connections.Contains((string)b.Tag, StringComparer.OrdinalIgnoreCase)))
                    {
                        var pick = new CheckBox { Content = ((TextBlock)box.Content).Text };
                        pick.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding("IsChecked") { Source = box, Mode = System.Windows.Data.BindingMode.TwoWay });
                        bidPanel.Children.Add(pick);
                    }
                }
                name.Focus();
                bidPanel.BringIntoView();
            }, projectBrief);
        }
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        if (existing != null) name.Focus();
        else builder.BringIntoView();
    }

    // Manual routing: the agent's own stack replaces the smart router for this run.
    internal (Agent Agent, LocalModel? Model) AgentRoute(AgentProfile agent, bool worktree, ref bool delegated)
    {
        var settings = Effective();
        var roster = EffectiveRoster();
        if (LocalOnly && IsCloudPick(agent.Thinker)) throw new InvalidOperationException(LocalOnlyRefusal($"{agent.Name} ({agent.Thinker})"));
        if (StopBlocker(agent.Thinker) is { } stopped) throw new InvalidOperationException(stopped);
        LocalModel Local(string name) => roster.Models.FirstOrDefault(m => (m.Id == name || m.Name == name || m.Label == name))
            ?? throw new InvalidOperationException(name.StartsWith("Venice · ", StringComparison.Ordinal)
                ? "This Venice model is unavailable. Check the Venice API key and refresh model discovery."
                : name.StartsWith("OpenRouter · ", StringComparison.Ordinal)
                ? "This OpenRouter model is unavailable. Check the OpenRouter API key and refresh model discovery."
                : $"{agent.Name} uses {name}, which Ollama has not loaded. Start Ollama and refresh health.");
        if (Thinker.Parse(agent.Thinker) is null)
            throw new InvalidOperationException($"{agent.Name} is set to \"{agent.Thinker}\", which is not a model AgentDeck knows, so nothing was sent. Edit the agent and pick a model.");
        if (AcpClient.IsPick(agent.Thinker))
        {
            delegated = false;
            return PickAddedAgent(agent.Thinker);
        }
        if (agent.Thinker == AgentKit.Auto)
        {
            delegated = false;
            roster = UsagePreference.ForAuto(settings, roster);
            return worktree ? Coordinator.RouteWorktree(settings, roster, usage, false, DateTimeOffset.Now, FittingRoster()) : Coordinator.Route(settings, roster, usage, false, false, false, DateTimeOffset.Now);
        }
        var worker = agent.Worker == AgentKit.Auto ? Coordinator.CodingWorker(settings, roster.Models.Where(LocalWorker.Supports), FittingRoster().Models) : agent.Worker is null ? null : Local(agent.Worker);
        if (agent.Thinker.StartsWith("Ollama · ") || agent.Thinker.StartsWith("GGUF · "))
        {
            if (settings.LocalPaused) throw new InvalidOperationException("Local models are paused in Settings.");
            delegated = false;
            var name = agent.Thinker.StartsWith("GGUF · ") ? agent.Thinker : agent.Thinker[9..];
            return (Agent.Ollama, worktree ? worker ?? Local(name) : Local(name));
        }
        // A model on LM Studio, Venice or OpenRouter, saved by its roster label.
        if (Thinker.Parse(agent.Thinker) is { Agent: Agent.Ollama, Auto: false, Model: { } served } hosted)
        {
            if (settings.LocalPaused && !hosted.Cloud) throw new InvalidOperationException("Local models are paused in Settings.");
            delegated = false;
            return (Agent.Ollama, worktree ? worker ?? Local(served) : Local(served));
        }
        // Hermes and Ultron can be pointed at a cloud address in Settings; a local-only chat must not reach it on any path.
        if (LocalOnly && (agent.Thinker is "Hermes" or "Ultron") && ThinkerBlocker(agent.Thinker, true, agent) is { } remote) throw new InvalidOperationException(remote);
        if (agent.Thinker is "Factory droid" or "Hermes" || agent.Thinker.StartsWith("Grok · "))
        {
            // The exact xAI model the person picked, or a plain reason; never another engine in its place.
            if (Thinker.Parse(agent.Thinker) is { XaiApi: true } && ThinkerBlocker(agent.Thinker, LocalOnly) is { } off) throw new InvalidOperationException(off);
            delegated = delegated && worker is not null;
            return (agent.Thinker == "Factory droid" ? Agent.Droid : Agent.Hermes, worker);
        }
        if (agent.Thinker == "Ultron")
        {
            delegated = false;
            return (Agent.Ultron, null);
        }
        if (agent.Thinker is "Gemini CLI" or "Grok Build")
        {
            delegated = delegated && worker is not null;
            return (agent.Thinker == "Gemini CLI" ? Agent.Gemini : Agent.Grok, worker);
        }
        var senior = agent.Thinker.StartsWith("Codex") ? Agent.Codex : Agent.Claude;
        if (senior == Agent.Codex && settings.CodexPaused) throw new InvalidOperationException("Codex is paused in Settings.");
        if (senior == Agent.Claude && (settings.ClaudePaused || !settings.ClaudeCreditsOff))
            throw new InvalidOperationException($"{agent.Name} thinks with Claude, which is paused or over its usage limit. Check Settings, Providers.");
        // The program itself does code work, with its own tools. A worker model chosen by name keeps the older split: this one plans, the worker edits.
        if (worktree && agent.Worker is null or AgentKit.Auto) return (senior, null);
        worker ??= delegated || worktree ? roster.Models.FirstOrDefault(m => (m.Id == settings.LocalModel || m.Name == settings.LocalModel)) ?? roster.Models.FirstOrDefault(m => m.Completion) : null;
        if ((delegated || worktree) && worker is null)
            throw new InvalidOperationException($"Give {agent.Name} a worker model, or start Ollama.");
        delegated = delegated || worker is not null;
        return (senior, worker);
    }

    /// <summary>Resolves one assigned agent to an objective provider from its Thinker, carrying the agent's name and role so the
    /// orchestrator can delegate a sub-task to it and the worker answers in character. Returns false with a reason when the
    /// agent's model is paused, not installed or not signed in, so the run can report who sat out.</summary>
    internal bool TryAgentProvider(AgentProfile agent, bool localOnly, out ObjectiveProvider? provider, out string? why)
    {
        provider = null;
        var roster = EffectiveRoster();
        if (agent.Archived) { why = "is archived"; return false; }
        if (Thinker.Parse(agent.Thinker) is { Auto: true }) { why = "uses smart routing, not a fixed model"; return false; }
        why = ThinkerBlocker(agent.Thinker, localOnly, agent);
        if (why is not null) return false;
        var t = Thinker.Parse(agent.Thinker)!;
        if (t.Agent == Agent.Acp) { why = "an added agent works in a chat of its own, not in a team"; return false; }
        if (t.Agent == Agent.Codex && !roster.Codex) { why = "Codex is not signed in"; return false; }
        if (t.Agent == Agent.Claude && !roster.Claude) { why = "Claude Code is not signed in"; return false; }
        LocalModel? model = null;
        if (t.Agent == Agent.Ollama && (model = roster.Models.FirstOrDefault(m => m.Id == t.Model || m.Name == t.Model || m.Label == t.Model)) is null) { why = $"{t.Model} is not loaded in Ollama"; return false; }
        provider = new ObjectiveProvider(t.Agent, agent.Name, model, model is null ? t.Model : null, string.IsNullOrWhiteSpace(agent.Role) ? null : agent.Role, agent.Id);
        return true;
    }

    /// <summary>The model behind a reply, for the bubble header. Null when AgentDeck cannot know it (that CLI picks on its own).</summary>
    internal static string? ModelLabel(Agent engine, LocalModel? local, AgentProfile? profile, SmartPlan? plan, string? engineModel = null) => engine switch
    {
        Agent.Ollama => local?.Label,
        Agent.Claude => ClaudeModelWithRoom(ClaudeClient.Model.Value ?? (profile is not null ? ClaudeModel(profile) : null) ?? plan?.ClaudeModel ?? DefaultModel(System.IO.Path.Combine(".claude", "settings.json"), "\"model\"\\s*:\\s*\"([^\"]+)\"")),
        Agent.Codex => (CodexClient.Model.Value ?? (profile?.Thinker.StartsWith("Codex · ") == true ? profile.Thinker[8..] : null) ?? plan?.CodexModel ?? DefaultModel(System.IO.Path.Combine(".codex", "config.toml"), "^model\\s*=\\s*\"([^\"]+)\""))
            is { } codex ? codex + ((CodexClient.Effort.Value ?? plan?.CodexEffort) is { } level ? " · " + level : "") : plan?.CodexEffort is { } effort ? effort + " effort" : null,
        Agent.Hermes or Agent.Ultron => engineModel is { Length: > 0 } ? engineModel : null,
        _ => null,
    };

    // ponytail: first match in the CLI's own user config; a project-level override is not read.
    private static string? DefaultModel(string relative, string pattern)
    {
        var file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), relative);
        try { return File.Exists(file) && System.Text.RegularExpressions.Regex.Match(File.ReadAllText(file), pattern, System.Text.RegularExpressions.RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null; }
        catch (IOException) { return null; }
    }

    internal static string? ClaudeModel(AgentProfile agent) => Thinker.Parse(agent.Thinker) is { Agent: Agent.Claude } t ? t.Model : null;
    /// <summary>A specific cloud model picked in the composer's model picker.</summary>
    internal static bool PickedModel(string pick) => pick.StartsWith("Ollama · ", StringComparison.Ordinal) || pick.StartsWith("Venice · ", StringComparison.Ordinal) || pick.StartsWith("Codex · ") || pick.StartsWith("Claude · ") || pick.StartsWith("Grok · ");

    /// <summary>identityOnly leaves out skills, notes and library files: who the agent is, what it remembers and how to save a fact, for a local worker with little room.</summary>
    internal string AgentPrelude(AgentProfile agent, string? owner = null, bool identityOnly = false)
    {
        // A model picked by name is not a saved agent. It has no soul and no memory, so one chat's facts cannot follow it into every other chat and project.
        if (agent.Id == "model") return "";
        if ((owner ?? project?.Id) is { } id && TeamScoped(id)) return TeamPersona(identityOnly ? agent with { Skills = null } : agent, id);
        string Read(string file, int max)
        {
            var path = System.IO.Path.Combine(AgentFolder(agent), file);
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return text.Length > max ? text[^max..] : text;
        }
        var memory = AgentMemory.Shown(Read("MEMORY.md", int.MaxValue), cloud: !(owner is null ? LocalOnly : IsLocalOnly(owner)), AgentMemory.Today);
        if (memory.Length > 4000) // newest whole lines only, and say so
        {
            var cut = memory.IndexOf('\n', memory.Length - 4001);
            memory = "(Older facts are not shown here; recall finds them when you have it.)\n" + (cut < 0 ? memory[^4000..] : memory[(cut + 1)..]);
        }
        return $"You are {agent.Name}, an AgentDeck agent.{(agent.Role.Length > 0 ? " Role: " + agent.Role : "")}\n\nYour soul:\n{HeadRead(System.IO.Path.Combine(AgentFolder(agent), "SOUL.md"), SoulChars, SoulCut)}\n\n" +
            $"Your memory (facts saved in earlier chats):\n{memory}\n\n" +
            (identityOnly ? "" : AgentKnowledge(agent) + BidContext(agent)) +
            "To remember something for future chats, add one ```memory block with one short line per fact. Save only durable facts the user would want kept.\n\n";
    }

    /// <summary>Saves what a reply asks to keep: with the saved agent that wrote it, else with this project only. A model picked by name has no memory of its own,
    /// so one chat's facts cannot follow it into other projects.</summary>
    internal void KeepFacts(AgentProfile? agent, string output, string chatId)
    {
        if (agent is not null and not { Id: "model" }) { if (TeamScoped(chatId)) RememberTeam(agent, output, chatId); else Remember(agent, output, chatId); }
        else if (FamilyOf(chatId) is { } family) ProjectMemory.Remember(store, family, AgentMemory.Parse(output), local: IsLocalOnly(chatId));
    }

    internal void Remember(AgentProfile agent, string output, string? chatId = null)
    {
        if (KeepNotes(System.IO.Path.Combine(AgentFolder(agent), "MEMORY.md"), output, chatId is null ? LocalOnly : IsLocalOnly(chatId)) is > 0 and var changed)
            Log($"{agent.Name} updated {changed} memory {(changed == 1 ? "fact" : "facts")}");
    }

    private static int KeepNotes(string file, string output, bool local, bool own = false)
    {
        if (AgentMemory.Parse(output) is not { Length: > 0 } lines) return 0;
        var old = File.Exists(file) ? File.ReadAllLines(file) : [];
        var (notes, changed) = AgentMemory.Update(old, lines, AgentMemory.Today, local, own);
        if (changed == 0) return 0;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        if (notes.Take(old.Length).SequenceEqual(old)) AppendLines(file, notes[old.Length..]);
        else { File.WriteAllLines(file + ".new", notes); File.Move(file + ".new", file, true); } // never half a file
        return changed;
    }
}
