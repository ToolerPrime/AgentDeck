using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AgentDeck;

// LLM switches: turn any model off, and take Codex or Claude out of routing once its plan usage passes a threshold.
public partial class MainWindow
{
    // A window whose reset time has passed no longer counts: a saved 95% from last week kept Claude out of every route until it was called again.
    internal double? CodexUsedPercent => codexUsage?.Windows.Where(Current).Max(x => x.UsedPercent);
    internal double? ClaudeUsedPercent => ClaudeClient.Limits.Values.Where(Current).Max(x => x.UsedPercent);
    private static bool Current(LimitWindow w) => w.ResetsAt is not { } at || at > DateTimeOffset.Now;

    // Settings as routing should see them: switched-off and over-threshold providers count as paused.
    internal Settings Effective()
    {
        var limit = settings.SwitchAtPercent;
        var codexOver = limit < 100 && CodexUsedPercent >= limit;
        var claudeOver = limit < 100 && ClaudeUsedPercent >= limit;
        // "Use only local models" in this chat counts the cloud providers as paused, so every routing path honors it.
        return settings with { CodexPaused = settings.CodexPaused || codexOver || LocalOnly, ClaudePaused = settings.ClaudePaused || claudeOver || LocalOnly };
    }

    // Local-only keeps work on this PC: other computers, borrowed devices and rented GPUs are left out too.
    internal Roster EffectiveRoster() => roster with { Models = roster.Models.Where(m => settings.OffModels?.Contains(m.Id) != true && settings.OffModels?.Contains(m.Name) != true).Where(OnPreferredDevice)
        .Where(m => !LocalOnly || m.Source == "local" || DarkRental && m.Source != OpenRouter.Source).ToArray(), Gemini = roster.Gemini && !LocalOnly, Grok = roster.Grok && !LocalOnly };

    // Going Dark with rentals allowed: rented and borrowed GPUs (Vast.ai, RunPod) and Venice's no-log API count (OpenRouter never: its providers may log), unless this chat itself is set to local only. Cloud agents stay out.
    private bool DarkRental => settings is { GoingDark: true, GoingDarkAllowRental: true } && !(project is { } p && ChatLocalOnly(p.Id));

    /// <summary>The roster without local models bigger than this PC's graphics card, for automatic choices. If none fit, all stay. A model the user picks by name is not limited.</summary>
    internal Roster FittingRoster() => CapabilityRouter.FitsGpu(EffectiveRoster(), (hardware ??= DetectHardware()) is { VramGb: > 0 } pc ? pc.VramGb : -1, false);

    /// <summary>Says which providers are out and why, in place of a bare "no available agent".</summary>
    internal string NoAgentReason()
    {
        var limit = settings.SwitchAtPercent;
        string? Cloud(string name, bool paused, bool ready, double? used, bool needsCredits = false) =>
            paused ? $"{name} is paused" :
            needsCredits ? $"{name} needs the usage credits box ticked" :
            limit < 100 && used >= limit ? $"{name} is at {used:0}% of its plan and auto-switch is set to {limit}%" :
            ready ? null : $"{name} is not ready";
        var local = settings.LocalPaused ? "Ollama is paused" : EffectiveRoster().Models.Any(m => m.Completion) ? null : "no local model is installed";
        var reasons = new[] { Cloud("Codex", settings.CodexPaused, roster.Codex, CodexUsedPercent), Cloud("Claude Code", settings.ClaudePaused, roster.Claude, ClaudeUsedPercent, !settings.ClaudeCreditsOff), local }.OfType<string>().ToArray();
        return reasons.Length == 0 ? "No agent fits the selected routing mode. Change the mode in Settings." : "No agent can answer: " + string.Join("; ", reasons) + ". Change this in Settings.";
    }

    /// <summary>Who finishes when Codex or Claude runs out of plan usage mid-run: the other one, else the chosen local model.</summary>
    private (Agent Agent, LocalModel? Model)? LimitBackup(Agent failed)
    {
        var settings = Effective(); var available = EffectiveRoster();
        if (failed == Agent.Codex && available.Claude && !settings.ClaudePaused) return (Agent.Claude, null);
        if (failed == Agent.Claude && available.Codex && !settings.CodexPaused) return (Agent.Codex, null);
        return LocalBackup() is { } local ? (Agent.Ollama, local) : null;
    }

    // Usage-limit backup only, never a way around a refusal: the chosen local model, else the first one that can answer.
    internal LocalModel? LocalBackup()
    {
        if (settings.LocalPaused) return null;
        var models = EffectiveRoster().Models.Where(m => m.Completion).ToArray();
        return models.FirstOrDefault(m => m.Id == settings.LocalModel || m.Name == settings.LocalModel) ?? models.FirstOrDefault();
    }

    internal string? SwitchNotice()
    {
        var limit = settings.SwitchAtPercent;
        if (limit >= 100) return null;
        var over = new List<string>();
        if (!settings.CodexPaused && CodexUsedPercent is double c && c >= limit) over.Add($"Codex {c:0}%");
        if (!settings.ClaudePaused && ClaudeUsedPercent is double l && l >= limit) over.Add($"Claude {l:0}%");
        return over.Count == 0 ? null : $"Auto-switched away from {string.Join(" and ", over)} (limit {limit}%).";
    }

    private FrameworkElement[] LlmSettings(out Func<Settings, Settings> apply)
    {
        var label = new TextBlock { Margin = new Thickness(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap };
        var slider = new Slider { Minimum = 50, Maximum = 100, TickFrequency = 5, IsSnapToTickEnabled = true, Value = Math.Clamp(settings.SwitchAtPercent, 50, 100),
            AutoToolTipPlacement = AutoToolTipPlacement.TopLeft };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Switch away when plan usage reaches this percent");
        void Show() => label.Text = slider.Value >= 100 ? "Auto-switch: off (use a model until its limit)" : $"Auto-switch away from Codex or Claude at {slider.Value:0}% plan usage";
        slider.ValueChanged += (_, _) => Show();
        Show();
        var now = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8),
            Text = $"Now: Codex {(CodexUsedPercent is double c ? $"{c:0}%" : "not read")} · Claude {(ClaudeUsedPercent is double l ? $"{l:0}%" : "not read")}" };
        var local = new StackPanel();
        foreach (var model in roster.Models.Where(m => m.Completion))
            local.Children.Add(new CheckBox { Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { Brand.Badge(model.Name, 20), new TextBlock { Text = model.Label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } }, Tag = model.Id, IsChecked = settings.OffModels?.Contains(model.Id) != true && settings.OffModels?.Contains(model.Name) != true, Margin = new Thickness(0, 0, 0, 4) });
        if (local.Children.Count == 0)
            local.Children.Add(new TextBlock { Text = "Start Ollama and refresh health to list local models.", Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
        apply = s => s with
        {
            SwitchAtPercent = (int)slider.Value,
            OffModels = local.Children.OfType<CheckBox>().Where(c => c.IsChecked != true).Select(c => (string)c.Tag).ToArray(),
        };
        return [label, slider, now, new TextBlock { Text = "Models in use (this PC, paired computers and cloud keys)", Margin = new Thickness(0, 6, 0, 4) }, local];
    }

    // Composer picker: smart routing, your agents, or any single model.
    internal string[] ModelChoices() => Thinkers.Concat(ExtraThinkers)
        .Concat(EffectiveRoster().Models.Where(m => m.Completion).Select(m => m.ViaOllama ? "Ollama · " + m.Label : m.Label)).ToArray();

    private void NewTeam(object sender, RoutedEventArgs e)
    {
        SettingsTitle.Text = "New team";
        var body = SettingsBody;
        body.Children.Clear();
        ComboBox Pick(string[] items, string selected) => new() { ItemsSource = items, SelectedItem = selected, Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 4) };
        TextBlock Hint(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        var choices = ModelChoices().Prepend(AgentKit.Auto).ToArray();
        var local = EffectiveRoster().Models.Where(m => m.Completion).Select(m => m.Label).ToArray();
        var planner = Pick(choices, AgentKit.Auto);
        var worker = Pick(local.Prepend(AgentKit.Auto).Prepend("None").ToArray(), AgentKit.Auto);
        Section(body, "Roles",
            new TextBlock { Text = "Planner / orchestrator" }, planner,
            Hint("Breaks the work down, decides the design, reviews. Never writes the code itself. Few tokens, so a strong model pays off here."),
            new TextBlock { Text = "Worker" }, worker,
            Hint("Writes the code from fully specified tasks. Workers use most of the tokens, so a local model saves the most."));
        var save = new Button { Content = "Use this team", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
        save.Click += (_, _) =>
        {
            var w = worker.SelectedItem as string is "None" or null ? null : (string)worker.SelectedItem;
            var name = w is null ? $"Team · {planner.SelectedItem}" : $"Team · {((string)planner.SelectedItem).Replace("Ollama · ", "")} + {w}";
            var team = agentProfiles.FirstOrDefault(a => a.Name == name) ?? new AgentProfile(Guid.NewGuid().ToString("N")[..12], name, (string)planner.SelectedItem, w,
                "Planner/worker team: the planner decomposes and reviews, the worker implements.");
            if (!agentProfiles.Contains(team)) agentProfiles.Add(team);
            store.Save("agents", agentProfiles);
            RefreshAgents(team.Name);
            CloseSettings(this, new RoutedEventArgs());
        };
        body.Children.Add(save);
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        planner.Focus();
    }
}
