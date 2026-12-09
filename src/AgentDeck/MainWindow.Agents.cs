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
internal sealed record AgentProfile(string Id, string Name, string Thinker, string? Worker = null, string Role = "");

// Agents, in the Grok Bot sense: a named persona with its own avatar, SOUL.md, MEMORY.md and a model stack
// (a thinker that plans and answers, plus an optional local worker that does the routine writing).
public partial class MainWindow
{
    internal const string SmartRouting = "Smart routing";
    private static readonly string[] Thinkers = ["Claude Opus", "Claude Sonnet", "Claude", "Codex"];
    private List<AgentProfile> agentProfiles = [];

    [GeneratedRegex(@"```memory[^\n]*\n([\s\S]*?)```")]
    private static partial Regex MemoryBlocks();

    private string AgentFolder(AgentProfile agent) => System.IO.Path.Combine(data, "agents", agent.Id);
    internal AgentProfile? ActiveAgent => agentProfiles.FirstOrDefault(a => a.Name == AgentPick.SelectedItem as string);

    private void LoadAgents()
    {
        agentProfiles = store.Load<List<AgentProfile>>("agents", []);
        RefreshAgents(store.Load("active-agent", SmartRouting));
    }

    private void RefreshAgents(string? select = null)
    {
        select ??= AgentPick.SelectedItem as string;
        var names = agentProfiles.Select(a => a.Name).Prepend(SmartRouting).ToArray();
        AgentPick.ItemsSource = names;
        AgentPick.SelectedItem = names.Contains(select) ? select : SmartRouting;
        AgentProfiles.Children.Clear();
        if (agentProfiles.Count == 0)
            AgentProfiles.Children.Add(new TextBlock { Text = "Create an agent to give it a model and a role.", TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(8, 0, 0, 0) });
        foreach (var agent in agentProfiles)
            AgentProfiles.Children.Add(AgentRow(agent));
    }

    private void AgentPicked(object sender, SelectionChangedEventArgs e)
    {
        if (AgentPick.SelectedItem is not string name) return;
        store.Save("active-agent", name);
        foreach (var row in AgentProfiles.Children.OfType<Button>())
            row.Background = (Brush)FindResource((string)row.Tag == name ? "Control" : "Panel");
        ComposerStatus.Text = ActiveAgent is { } agent ? $"Manual routing: {agent.Name} answers with {Stack(agent)}." : "";
    }

    private static string Stack(AgentProfile agent) => agent.Worker is null ? agent.Thinker.Replace("Ollama · ", "") : $"{agent.Thinker.Replace("Ollama · ", "")} → {agent.Worker}";

    private static (string Mark, string Color) Provider(string thinker) =>
        thinker.StartsWith("Claude") ? ("Cl", "#E8A27C") : thinker == "Codex" ? ("Cx", "#E7EFEC") : ("O", "#91E6BC");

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
        if (LoadImage(AgentFolder(agent)) is { } image)
            grid.Children.Add(new Ellipse { Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill }, Stroke = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)), StrokeThickness = 1 });
        else
        {
            var hue = (byte)(Math.Abs(agent.Name.GetHashCode()) % 200 + 40);
            grid.Children.Add(new Ellipse { Fill = new SolidColorBrush(Color.FromRgb(hue, (byte)(255 - hue / 2), 200)) });
            grid.Children.Add(new TextBlock { Text = agent.Name[..1].ToUpperInvariant(), FontWeight = FontWeights.SemiBold, FontSize = size * 0.42,
                Foreground = (Brush)FindResource("Canvas"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        }
        // The thinking model's mark sits on the avatar, like a status badge.
        var (mark, color) = Provider(agent.Thinker);
        var badge = size * 0.46;
        grid.Children.Add(new Border
        {
            Width = badge, Height = badge, CornerRadius = new CornerRadius(badge / 2), Background = (Brush)new BrushConverter().ConvertFromString(color)!,
            BorderBrush = (Brush)FindResource("Panel"), BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -badge * 0.2, -badge * 0.2), ToolTip = agent.Thinker,
            Child = ModelBadges.Icon(agent.Thinker, badge - 4) ?? new TextBlock { Text = mark, FontSize = badge * 0.42, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Canvas"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        return grid;
    }

    private Button AgentRow(AgentProfile agent)
    {
        var line = new DockPanel();
        var avatar = Avatar(agent, 30);
        avatar.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(avatar, Dock.Left);
        line.Children.Add(avatar);
        line.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = agent.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = Stack(agent), Foreground = (Brush)FindResource("Muted"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        var row = new Button
        {
            Content = line, Tag = agent.Name, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 2),
            Background = (Brush)FindResource(ActiveAgent?.Id == agent.Id ? "Control" : "Panel"),
            ToolTip = $"Chat with {agent.Name}. Click again for smart routing. Right-click to edit.",
        };
        System.Windows.Automation.AutomationProperties.SetName(row, $"Agent {agent.Name}, {Stack(agent)}");
        row.Click += (_, _) => AgentPick.SelectedItem = ActiveAgent?.Id == agent.Id ? SmartRouting : agent.Name;
        var menu = new ContextMenu();
        void Add(string header, Action act) { var item = new MenuItem { Header = header }; item.Click += (_, _) => act(); menu.Items.Add(item); }
        Add("Edit agent…", () => EditAgent(agent));
        Add("Open agent folder", () => { Directory.CreateDirectory(AgentFolder(agent)); Process.Start("explorer.exe", $"\"{AgentFolder(agent)}\""); });
        Add("Delete agent", () =>
        {
            if (MessageBox.Show(this, $"Delete {agent.Name}, including its soul, memory and picture? This cannot be undone.", "Delete agent",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            agentProfiles.Remove(agent);
            store.Save("agents", agentProfiles);
            try { Directory.Delete(AgentFolder(agent), true); } catch (IOException) { }
            RefreshAgents();
        });
        row.ContextMenu = menu;
        return row;
    }

    private void NewAgent(object sender, RoutedEventArgs e) => EditAgent(null);

    internal void EditAgent(AgentProfile? existing)
    {
        SettingsTitle.Text = existing is null ? "New agent" : $"Edit {existing.Name}";
        var body = SettingsBody;
        body.Children.Clear();
        TextBox Field(string text, bool tall = false) => new()
        {
            Text = text, Margin = new Thickness(0, 4, 0, 12), TextWrapping = TextWrapping.Wrap, AcceptsReturn = tall, MinHeight = tall ? 150 : 32,
            MaxHeight = tall ? 320 : 32, VerticalScrollBarVisibility = tall ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            FontFamily = tall ? new FontFamily("Cascadia Mono, Consolas") : FontFamily, FontSize = tall ? 12 : 14,
        };
        ComboBox Pick(string[] items, string selected) => new() { ItemsSource = items, SelectedItem = selected, Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 12) };
        TextBlock Label(string text) => new() { Text = text };
        TextBlock Hint(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 12) };

        var draftAgent = existing ?? new AgentProfile(Guid.NewGuid().ToString("N")[..12], "Felix", "Claude Opus", roster.Models.FirstOrDefault(m => m.Name.StartsWith("qwen"))?.Name);
        var folder = AgentFolder(draftAgent);
        string Read(string file, string fallback) => File.Exists(System.IO.Path.Combine(folder, file)) ? File.ReadAllText(System.IO.Path.Combine(folder, file)) : fallback;
        var name = Field(draftAgent.Name);
        var role = Field(draftAgent.Role);
        string? picture = null;
        var preview = new ContentControl { Content = Avatar(draftAgent, 56), Margin = new Thickness(0, 0, 16, 0) };
        var choose = new Button { Content = "Choose picture…", Style = (Style)FindResource("QuietButton"), VerticalAlignment = VerticalAlignment.Center };
        choose.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Title = "Agent picture", Filter = "Images|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp" };
            if (dialog.ShowDialog(this) != true) return;
            BitmapImage image;
            try { image = Decode(dialog.FileName); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException) { MessageBox.Show(this, "AgentDeck cannot read that picture. Try a PNG or JPEG.", "Agent picture"); return; }
            picture = dialog.FileName;
            preview.Content = new Ellipse { Width = 56, Height = 56, Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill } };
        };
        var local = roster.Models.Where(m => m.Completion).Select(m => m.Name).ToArray();
        var thinkers = Thinkers.Concat(local.Select(m => m.StartsWith("GGUF · ", StringComparison.Ordinal) ? m : "Ollama · " + m)).Append(draftAgent.Thinker).Distinct().ToArray();
        var workers = local.Prepend("None").Append(draftAgent.Worker ?? "None").Distinct().ToArray();
        var thinker = Pick(thinkers, draftAgent.Thinker);
        var worker = Pick(workers, draftAgent.Worker ?? "None");
        thinker.ItemTemplate = worker.ItemTemplate = (DataTemplate)FindResource("ModelPickerItem");
        var soul = Field(Read("SOUL.md", $"# {draftAgent.Name}\n\n## Who you are\nA senior engineer who ships small, working changes.\n\n## How you work\n- Say what you will do in one line, then do it.\n- Prefer the simplest change that works.\n- Ask when a decision is really the user's.\n\n## Never\n- Invent facts. Say when you are unsure.\n"), true);
        var memory = Field(Read("MEMORY.md", "# Memory\n"), true);

        Section(body, "Profile", new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 12), Children = { preview, choose } },
            Label("Name"), name, Label("Role"), role, Hint("One line, for example: full-stack coding agent for Clozr."));
        Section(body, "Models", Label("Thinking model"), thinker, Hint("Plans, decides and talks to you. Its mark shows on the avatar."),
            Label("Worker model"), worker, Hint(local.Length == 0
                ? "Add a local model and refresh health to pick a worker."
                : "Optional. A local model that writes the code or does the routine work the thinker hands it."));
        Section(body, "Soul (SOUL.md)", Hint("Personality, standards and rules. Sent at the start of every chat with this agent."), soul);
        Section(body, "Memory (MEMORY.md)", Hint("Facts the agent keeps between chats. It can add lines itself; you can edit them here."), memory);
        var error = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0) };
        var save = new Button { Content = existing is null ? "Create agent" : "Save agent", Background = (Brush)FindResource("Mint"),
            Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
        save.Click += (_, _) =>
        {
            var title = name.Text.Trim();
            if (title.Length == 0 || title == SmartRouting || agentProfiles.Any(a => a.Id != draftAgent.Id && string.Equals(a.Name, title, StringComparison.OrdinalIgnoreCase)))
            {
                error.Text = "Give the agent a unique name.";
                return;
            }
            var saved = draftAgent with { Name = title, Role = role.Text.Trim(), Thinker = (string)thinker.SelectedItem,
                Worker = worker.SelectedItem as string is "None" or null ? null : (string)worker.SelectedItem };
            Directory.CreateDirectory(folder);
            File.WriteAllText(System.IO.Path.Combine(folder, "SOUL.md"), soul.Text);
            File.WriteAllText(System.IO.Path.Combine(folder, "MEMORY.md"), memory.Text);
            if (picture is not null)
            {
                foreach (var old in Directory.GetFiles(folder, "avatar.*")) File.Delete(old);
                File.Copy(picture, System.IO.Path.Combine(folder, "avatar" + System.IO.Path.GetExtension(picture).ToLowerInvariant()));
            }
            var index = agentProfiles.FindIndex(a => a.Id == saved.Id);
            if (index >= 0) agentProfiles[index] = saved; else agentProfiles.Add(saved);
            store.Save("agents", agentProfiles);
            RefreshAgents(saved.Name);
            CloseSettings(this, new RoutedEventArgs());
        };
        body.Children.Add(save);
        body.Children.Add(error);
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        name.Focus();
    }

    // Manual routing: the agent's own stack replaces the smart router for this run.
    internal (Agent Agent, LocalModel? Model) AgentRoute(AgentProfile agent, bool worktree, ref bool delegated)
    {
        LocalModel Local(string name) => roster.Models.FirstOrDefault(m => m.Name == name)
            ?? throw new InvalidOperationException($"{agent.Name} uses {name}, which is unavailable. Add the model and refresh health.");
        var worker = agent.Worker is null ? null : Local(agent.Worker);
        if (agent.Thinker.StartsWith("Ollama · ", StringComparison.Ordinal) || agent.Thinker.StartsWith("GGUF · ", StringComparison.Ordinal))
        {
            if (settings.LocalPaused) throw new InvalidOperationException("Local models are paused in Settings.");
            delegated = false;
            var modelName = agent.Thinker.StartsWith("Ollama · ", StringComparison.Ordinal) ? agent.Thinker[9..] : agent.Thinker;
            return (Agent.Ollama, worktree && worker is not null ? worker : Local(modelName));
        }
        var senior = agent.Thinker == "Codex" ? Agent.Codex : Agent.Claude;
        if (senior == Agent.Codex && settings.CodexPaused) throw new InvalidOperationException("Codex is paused in Settings.");
        if (senior == Agent.Claude && (settings.ClaudePaused || !settings.ClaudeCreditsOff))
            throw new InvalidOperationException($"{agent.Name} thinks with Claude, which is paused. Unpause it and confirm usage credits are off in Settings.");
        worker ??= delegated || worktree ? roster.Models.FirstOrDefault(m => m.Name == settings.LocalModel) ?? roster.Models.FirstOrDefault(m => m.Completion) : null;
        if ((delegated || worktree) && worker is null)
            throw new InvalidOperationException($"Give {agent.Name} an available worker model.");
        delegated = delegated || worker is not null;
        return (senior, worker);
    }

    internal static string? ClaudeModel(AgentProfile agent) => agent.Thinker switch { "Claude Opus" => "opus", "Claude Sonnet" => "sonnet", _ => null };

    internal string AgentPrelude(AgentProfile agent)
    {
        string Read(string file, int max)
        {
            var path = System.IO.Path.Combine(AgentFolder(agent), file);
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return text.Length > max ? text[^max..] : text;
        }
        return $"You are {agent.Name}, an AgentDeck agent.{(agent.Role.Length > 0 ? " Role: " + agent.Role : "")}\n\nYour soul:\n{Read("SOUL.md", 4000)}\n\n" +
            $"Your memory (facts saved in earlier chats):\n{Read("MEMORY.md", 4000)}\n\n" +
            "To remember something for future chats, add one ```memory block with one short line per fact. Save only durable facts the user would want kept.\n\n";
    }

    internal void Remember(AgentProfile agent, string output)
    {
        var facts = MemoryBlocks().Matches(output).SelectMany(m => m.Groups[1].Value.Split('\n')).Select(x => x.Trim().TrimStart('-', ' ')).Where(x => x.Length > 0).ToArray();
        if (facts.Length == 0) return;
        Directory.CreateDirectory(AgentFolder(agent));
        File.AppendAllLines(System.IO.Path.Combine(AgentFolder(agent), "MEMORY.md"), facts.Select(f => $"- {f} ({DateTime.Now:yyyy-MM-dd})"));
        Log($"{agent.Name} saved {facts.Length} memory {(facts.Length == 1 ? "fact" : "facts")}");
    }
}
