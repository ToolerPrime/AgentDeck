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
    // Opus and Sonnet have their own weekly windows: a spent one steps down a model, it does not take all of Claude out.
    internal double? ClaudeUsedPercent => ClaudeClient.Limits.Where(x => x.Key is not ("seven_day_opus" or "seven_day_sonnet") && Current(x.Value)).Max(x => x.Value.UsedPercent);
    private static int claudeSwitchAt = 90;
    internal static string? ClaudeModelWithRoom(string? model)
    {
        bool Spent(string key) => ClaudeClient.Limits.TryGetValue(key, out var w) && Current(w) && LimitHandoff.AtLimit(w.UsedPercent, claudeSwitchAt);
        // No model named means the CLI's own default, which can be Opus.
        if (model is null or "opus" && Spent("seven_day_opus")) model = "sonnet";
        return model == "sonnet" && Spent("seven_day_sonnet") ? "haiku" : model;
    }
    private static bool Current(LimitWindow w) => w.ResetsAt is not { } at || at > DateTimeOffset.Now;

    // Settings as routing should see them: switched-off and over-threshold providers count as paused.
    internal Settings Effective()
    {
        var limit = claudeSwitchAt = settings.SwitchAtPercent;
        var codexOver = LimitHandoff.AtLimit(CodexUsedPercent, limit);
        var claudeOver = LimitHandoff.AtLimit(ClaudeUsedPercent, limit);
        // "Use only local models" in this chat counts the cloud providers as paused, so every routing path honors it.
        // So does a provider the project stopped ("stop using Claude"): chat, sessions, Swarm, /delegate and /review all route from here.
        var local = LocalOnly;
        var rules = RoutingRules(TurnChat);
        return UsagePreference.Apply(settings with { CodexPaused = settings.CodexPaused || codexOver || local || rules?.Stops("codex") == true,
            ClaudePaused = settings.ClaudePaused || claudeOver || local || rules?.Stops("claude") == true }, local, DarkRental);
    }

    // The project's own rules ("stop using Claude", "strictly local") bind every route. The project scheduler and the list of models a
    // person can name read the plain view instead: they apply the same rules themselves, and a stopped model must stay nameable there.
    [ThreadStatic] private static bool plainRules;
    internal static T WithoutProjectRules<T>(Func<T> read)
    {
        var before = plainRules;
        plainRules = true;
        try { return read(); }
        finally { plainRules = before; }
    }
    private string TurnChat => GoingDark.Turn.Owner ?? project?.Id ?? "";
    /// <summary>The leadership rules that bind this chat's routing, or null inside WithoutProjectRules.</summary>
    internal ProjectLeadership? RoutingRules(string chatId) => plainRules || chatId.Length == 0 ? null : LeadershipFor(chatId);
    /// <summary>Why a model label is ruled out by "stop using ..." in this project, or null. A Grok model on xAI's API counts as grok, as in a project run.</summary>
    internal string? StopBlocker(string? thinker) =>
        Thinker.Parse(thinker) is { Auto: false } t && (t.XaiApi ? "grok" : Leadership.FamilyOf(t.Agent)) is var family && RoutingRules(TurnChat)?.Stops(family) == true
            ? $"{thinker} was not used: you stopped {family} for this project. Open Mission Control and choose Allow {family} again to use it." : null;

    // A pinned device cannot remove the local roster or authorize sending a request.
    // Cloud consent covers hosted APIs, not unrelated borrowed computers.
    internal Roster EffectiveRoster()
    {
        var local = LocalOnly;
        var dark = GoingDark.Turn.Dark(settings.GoingDark);
        var rental = DarkRental && GoingDark.Turn.Owner is { } id ? GoingDark.Turn.Device(id) : null;
        bool Eligible(LocalModel m) => local
            ? GoingDark.OnPc(m) || rental is not null && m.Source == rental
            : !dark || m.Source is "local" or Venice.Source or OpenRouter.Source;
        var models = roster.Models.Where(m => !dark || PrivateRouting.OpenModel(m)).Where(m => settings.OffModels?.Contains(m.Id) != true && settings.OffModels?.Contains(m.Name) != true)
            .Where(Eligible).ToArray();
        if (!local && !dark && ChatGpu is { } approved)
            return PrivateRouting.OnDevice(roster with { Models = models }, approved, computeNodes);
        if (rental is not null) models = models.Where(m => m.Source == rental).ToArray();
        else if (!local && !dark) models = models.Where(OnPreferredDevice).ToArray();
        var rules = RoutingRules(TurnChat);
        bool On(bool signedIn, string family) => signedIn && !local && rules?.Stops(family) != true;
        return roster with { Models = models, Codex = On(roster.Codex, "codex"), Claude = On(roster.Claude, "claude"),
            Gemini = On(roster.Gemini, "gemini"), Grok = On(roster.Grok, "grok") };
    }

    private ComputeNode? ChatGpu => GoingDark.Turn.Owner is { } chat && !LocalOnly && LeadershipFor(chat).Local != LocalPolicy.Strict && !routineRunning &&
        !silentPrompt && !jarvisWorking && project?.Id == chat ? privateDevices.GetValueOrDefault(chat) : null;

    private bool DarkRental => settings.GoingDark &&
        GoingDark.Turn.Owner is { } id && !ChatLocalOnly(id) && GoingDark.Turn.Device(id) is { } device && device != OpenRouter.Source;

    /// <summary>The roster without local models bigger than this PC's graphics card, for automatic choices. If none fit, all stay. A model the user picks by name is not limited.</summary>
    internal Roster FittingRoster() => CapabilityRouter.FitsGpu(EffectiveRoster(), (hardware ??= DetectHardware()) is { VramGb: > 0 } pc ? pc.VramGb : -1, false);

    /// <summary>Says which providers are out and why, in place of a bare "no available agent".</summary>
    internal string NoAgentReason()
    {
        var limit = settings.SwitchAtPercent;
        string? Cloud(string name, bool paused, bool ready, double? used, bool needsCredits = false) =>
            paused ? $"{name} is paused" :
            needsCredits ? $"{name} needs the usage credits box ticked" :
            LimitHandoff.AtLimit(used, limit) ? $"{name} is at {used:0}% of its plan and auto-switch is set to {limit}%" :
            ready ? null : $"{name} is not ready";
        var local = settings.LocalPaused ? "Ollama is paused" : EffectiveRoster().Models.Any(m => m.Completion) ? null : "no local model is installed";
        var reasons = new[] { Cloud("Codex", settings.CodexPaused, roster.Codex, CodexUsedPercent), Cloud("Claude Code", settings.ClaudePaused, roster.Claude, ClaudeUsedPercent, !settings.ClaudeCreditsOff), local }.OfType<string>().ToArray();
        return reasons.Length == 0 ? "No agent fits the selected routing mode. Change the mode in Settings." : "No agent can answer: " + string.Join("; ", reasons) + ". Change this in Settings.";
    }

    private bool PlanExhausted(string? thinker) => Thinker.Parse(thinker)?.Agent switch
    {
        Agent.Codex => !settings.CodexPaused && LimitHandoff.AtLimit(CodexUsedPercent, settings.SwitchAtPercent),
        Agent.Claude => !settings.ClaudePaused && LimitHandoff.AtLimit(ClaudeUsedPercent, settings.SwitchAtPercent),
        _ => false
    };

    private (Agent Agent, LocalModel? Model)? LimitBackup(Agent failed, Roster? original, TaskNeeds needs,
        WorkspaceAccess access, int calls, bool pinned)
    {
        if (original is null) return null;
        var current = UsagePreference.ForAuto(Effective(), EffectiveRoster());
        // A chat may be in the background when its provider reports a limit. Intersect
        // the original task's device and account permissions with current availability.
        var available = original with
        {
            Codex = original.Codex && current.Codex,
            Claude = original.Claude && current.Claude,
            Models = original.Models.Where(m => current.Models.Any(c => c.Id == m.Id)).ToArray()
        };
        return LimitHandoff.Backup(failed, Effective(), available, needs, access, calls, pinned, usage, DateTimeOffset.Now);
    }

    internal string? SwitchNotice()
    {
        var limit = settings.SwitchAtPercent;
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
        .Concat(EffectiveRoster().Models.Where(m => m.Completion).Select(m => m.ViaOllama ? "Ollama · " + m.Label : m.Label)).Concat(AddedAgents().Select(a => AcpClient.Prefix + a.Name)).ToArray();

    private void NewTeam(object sender, RoutedEventArgs e)
    {
        SettingsTitle.Text = "New team";
        var body = SettingsBody;
        body.Children.Clear();
        ComboBox Pick(string[] items, string selected) => new() { ItemsSource = items, SelectedItem = selected, Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 4) };
        TextBlock Hint(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        var choices = ModelChoices().Where(c => !AcpClient.IsPick(c)).Prepend(AgentKit.Auto).ToArray();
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
