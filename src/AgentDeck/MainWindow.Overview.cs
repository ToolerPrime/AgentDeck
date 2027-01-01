using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

// The right panel's Overview: the agent's profile and routines, where it works, what fills its context,
// its connectors, the files it produced and the uncommitted changes. Modeled on Codex and Claude's side panels.
public partial class MainWindow
{
    internal List<Routine> routines = [];
    internal List<(string Label, int Chars)> contextParts = [];
    internal const int ContextLimit = 30000;
    private string environmentLine = "", changesLine = "";
    private bool routinesExpanded;
    internal const int RoutineCap = 5;
    private readonly DispatcherTimer routineClock = new() { Interval = TimeSpan.FromMinutes(1) };

    private void InitOverview()
    {
        routines = store.Load<List<Routine>>("routines", []).Select(r =>
        {
            r = OpenRoutine(r);
            if (r.LastStatus == "Running") r = r with { LastStatus = "Stopped part way when AgentDeck closed. It was not run again." };
            try
            {
                var next = r.Next(DateTimeOffset.Now);
                return r.ProjectId is null ? r with { On = false, RunOnce = false, LastStatus = "Choose a project before enabling", NextRun = next }
                    : r with { NextRun = r.NextRun ?? next };
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return r with { On = false, RunOnce = false, LastStatus = "Schedule needs repair" }; }
        }).ToList();
        SaveRoutines();
        routineClock.Tick += (_, _) => RunDueRoutine();
        routineClock.Tick += (_, _) => ResumeCampaigns();
        Closed += (_, _) => StopCampaignLoops();
        routineClock.Start();
        Closed += (_, _) => routineClock.Stop();
        StartHooks();
        RefreshOverview();
    }

    /// <summary>Opens a chat even when the search box or a collapsed folder hides it: the list ignores selecting a row it does not show. False when it stays hidden (archived, or hidden outside Going Dark).</summary>
    private bool OpenListedChat(string id)
    {
        if (project?.Id == id) return true;
        if (projects.FirstOrDefault(p => p.Id == id) is not { } chat) return false;
        SidebarSearch.Clear();
        if (chat.Parent is { } parent) SidebarState.Collapsed.Remove(parent);
        RefreshSidebar();
        ProjectsList.SelectedItem = Current(id);
        return project?.Id == id;
    }

    /// <summary>The draft from before AgentDeck sent a prompt of its own, plus what was typed while that ran. loaded is that prompt, still in the composer when the run never started.</summary>
    internal static string DraftAfterRoutine(string before, string loaded, string now)
    {
        var typed = now.StartsWith(loaded, StringComparison.Ordinal) ? now[loaded.Length..] : now;
        return typed.Length == 0 ? before : before.Length == 0 ? typed : before + Environment.NewLine + typed;
    }

    internal void SaveRoutine(Routine routine)
    {
        routines = routines.Where(r => r.Id != routine.Id).Append(routine).ToList();
        SaveRoutines();
    }

    private void DeleteRoutine(string id)
    {
        routines = routines.Where(r => r.Id != id).ToList();
        SaveRoutines(); store.DeleteFor(id);
    }

    private bool HiddenRoutine(Routine r) => projects.Any(p => p.Hidden && (p.Id == r.ProjectId || p.Id == r.ChatId));

    // A hidden chat's routine is saved sealed inside a nameless one that never runs, and so is one whose chat was deleted: that chat may have been hidden.
    // One by one, so a routine Windows cannot open takes no other with it.
    private void SaveRoutines() => store.Save("routines", routines.Select(r => HiddenRoutine(r) || r.ProjectId is { } id && !projects.Any(p => p.Id == id)
        ? new Routine(r.Id, "smart", "Hidden routine", DeckStore.SealLine(JsonSerializer.Serialize(r)), 60, false, false) : r).ToList());

    private static Routine OpenRoutine(Routine r)
    {
        if (!DeckStore.IsSealed(r.Prompt)) return r;
        try { return JsonSerializer.Deserialize<Routine>(DeckStore.OpenLine(r.Prompt)) ?? r; }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException) { return r; } // stays sealed, and is saved again as it is
    }

    private TextBlock Head(string text) => new() { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 18, 0, 8) };

    private FrameworkElement Line(string glyph, string text, string? detail = null, Action? click = null, UIElement? right = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        if (right is not null) { DockPanel.SetDock(right, Dock.Right); row.Children.Add(right); }
        FrameworkElement icon = glyph.StartsWith("brand:") ? Brand.Badge(glyph[6..], 22) : new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Width = 22, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        words.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 });
        if (detail is { Length: > 0 })
            words.Children.Add(new TextBlock { Text = detail, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = (Brush)FindResource("Muted") });
        row.Children.Add(words);
        if (click is null) return new Border { Child = row, Padding = new Thickness(8, 6, 8, 6) };
        var button = new Button { Content = row, Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 6, 8, 6) };
        System.Windows.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private Border Card(UIElement child) => new() { Child = child, Background = (Brush)FindResource("GlassCard"), BorderBrush = (Brush)FindResource("GlassRim"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16), Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 4) };

    internal void RefreshOverview()
    {
        if (OverviewBody is null) return;
        var body = OverviewBody;
        body.Children.Clear();
        var agent = ActiveAgent is { Id: not "model" } saved ? saved : null;

        // Profile: picture, name and what the agent is doing, then its routines.
        var header = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
        if (agent is not null)
        {
            header.Children.Add(new ContentControl { Content = Avatar(agent, 64), HorizontalAlignment = HorizontalAlignment.Center });
            header.Children.Add(CopyOnDoubleClick(new TextBlock { Text = agent.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) }, t => t.Text));
            if (agent.Role.Length > 0)
                header.Children.Add(new TextBlock { Text = agent.Role, ToolTip = agent.Role, Foreground = (Brush)FindResource("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 52, Margin = new Thickness(12, 3, 12, 0) });
            header.Children.Add(new TextBlock { Text = Stack(agent), Foreground = (Brush)FindResource("Muted"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 3, 12, 0) });
        }
        else
            header.Children.Add(new TextBlock { Text = AgentPick.SelectedItem as string ?? SmartRouting, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        body.Children.Add(header);
        if (routeLine.Length > 0) body.Children.Add(new TextBlock { Text = routeLine, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8, 8, 8, 4) });

        var recent = runs.Where(r => r.Project == project?.Id).OrderByDescending(r => r.Updated).Take(3).ToList();
        if (recent.Count > 0)
        {
            body.Children.Add(Head("Activity"));
            var list = new StackPanel();
            foreach (var run in recent)
                list.Children.Add(Line(run.Status.StartsWith("Running") ? "" : run.Status == "Completed" ? "" : "", run.Objective, run.Status));
            body.Children.Add(Card(list));
        }

        body.Children.Add(Head("GitHub"));
        body.Children.Add(Line("brand:GitHub", ChatRepository?.Repo ?? "Connect a repository", ChatRepository is { } github ? github.Account + " · " + github.Folder : "Optional, only for code you keep on GitHub", () => ShowGitHub(this, new RoutedEventArgs())));
        AddCheckRows(body);
        body.Children.Add(Head("Routines"));
        var routineList = new StackPanel();
        var shown = routines.Where(r => settings.GoingDark || !HiddenRoutine(r)).ToArray();
        foreach (var routine in shown.OrderByDescending(r => r.On).ThenBy(r => r.Title).Take(routinesExpanded ? int.MaxValue : RoutineCap))
        {
            var toggle = new CheckBox { Style = (Style)FindResource("Toggle"), IsChecked = routine.On, VerticalAlignment = VerticalAlignment.Center, ToolTip = routine.On ? "Pause routine" : "Resume routine" };
            System.Windows.Automation.AutomationProperties.SetName(toggle, routine.Title);
            toggle.Click += (_, _) => { var current = routines.First(r => r.Id == routine.Id); SaveRoutine(current with { On = toggle.IsChecked == true, NextRun = current.Next(DateTimeOffset.Now) }); RefreshOverview(); };
            var runner = agentProfiles.FirstOrDefault(a => a.Id == routine.AgentId)?.Name ?? SmartRouting;
            var detail = (projects.FirstOrDefault(p => p.Id == routine.ProjectId)?.Name ?? "Missing project") + " · " + runner + " · " + (routine.On ? "Next " + routine.NextRun?.ToLocalTime().ToString("g") : "Paused") + "\n" + RoutineState(routine);
            routineList.Children.Add(Line("", routine.Title, detail, () => ShowRoutine(routines.First(r => r.Id == routine.Id)), toggle));
        }
        if (shown.Length > RoutineCap)
            routineList.Children.Add(Line(routinesExpanded ? "\uE70E" : "\uE70D", routinesExpanded ? "Show less" : $"Show more ({shown.Length - RoutineCap})", null, () => { routinesExpanded = !routinesExpanded; RefreshOverview(); }));
        routineList.Children.Add(Line("", "Add a routine", "Smart routing or a saved agent", () => AddRoutine(agent)));
        routineList.Children.Add(new TextBlock { Text = "Each routine runs in its own chat while AgentDeck is open, and a follow-up in the chat it was asked in. Missed runs happen once when it reopens.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8) });
        body.Children.Add(Card(routineList));

        // Environment: where the agent works.
        body.Children.Add(Head("Environment"));
        var env = new StackPanel();
        env.Children.Add(Line("", "This computer", Environment.MachineName));
        if (project is not null)
            env.Children.Add(Line("", project.Name, project.Root ?? "No folder yet", project.Root is { } root ? () => Process.Start("explorer.exe", $"\"{root}\"") : null));
        if (environmentLine.Length > 0) env.Children.Add(Line("", environmentLine));
        env.Children.Add(Line("", "Library", Library, OpenLibrary));
        if (IsTeam) env.Children.Add(Line("", "Mesh job queue", "Assign, run, and review shared project jobs", ShowTeamWorkers));
        body.Children.Add(Card(env));

        // Context: what this chat sends to the model, by part.
        body.Children.Add(ContextSection());

        // Connectors, with a one-click way to connect the rest.
        body.Children.Add(Head("Connectors"));
        var used = sessionActivity.Where(a => a.Kind == ActivityKind.Connector).Select(a => a.Detail).ToHashSet();
        var connectorList = new StackPanel();
        foreach (var def in Connectors.All)
        {
            if (def.Id is "agentmail" or "agentphone")
            {
                connectorList.Children.Add(Line("brand:" + def.Name, def.Name, CommunicationStatus(def.Id == "agentmail" ? "email" : "phone", ActiveAgent), () => ShowCommunications(this, new RoutedEventArgs()))); continue;
            }
            // The same state as the connector's own row: connected, off, needs a key, failed with why, or still checking.
            var state = StatusPill.Make(ConnState.Checking, StatusPill.Checking, def.Name);
            ((TextBlock)state.Child).MaxWidth = 150;
            StatusPill.Watch(state, def.Name, ConnectorCheck(def), now => { if (now.State == ConnState.Connected && used.Contains(def.Id)) StatusPill.Set(state, ConnState.Connected, "Used", def.Name); });
            connectorList.Children.Add(Line("brand:" + def.Name, def.Name, null, () => ShowConnectors(this, new RoutedEventArgs()), state));
        }
        body.Children.Add(Card(connectorList));
        body.Children.Add(Line("brand:Ultron", "Watts, primary agent", UltronSummary(), () => ShowUltron(this, new RoutedEventArgs())));
        body.Children.Add(Line("brand:Hermes", "Hermes runtime", HermesSettings.On ? "Configured · " + HermesSettings.Model : "Set up isolated agent runtime", () => ShowHermes(this, new RoutedEventArgs())));
        body.Children.Add(Line("brand:NemoClaw", "NVIDIA NemoClaw runtime", "External sandbox · No AgentDeck connection · Windows setup guide",
            () => OpenSource(new Uri("https://docs.nvidia.com/nemoclaw/v1/prerequisites"))));

        // Outputs: files agents changed or handed back this session.
        var outputs = sessionActivity.Where(a => a.Kind == ActivityKind.File).Select(a => a.Detail).Concat(entries.TakeLast(20).SelectMany(e => HandedFiles(e.Text)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Reverse().Take(6).ToList();
        if (outputs.Count > 0)
        {
            body.Children.Add(Head("Outputs"));
            var list = new StackPanel();
            foreach (var file in outputs)
                list.Children.Add(Line("", Path.GetFileName(file), Path.GetDirectoryName(file), () => Process.Start("explorer.exe", $"/select,\"{file}\"")));
            body.Children.Add(Card(list));
        }

        body.Children.Add(Head("Changes"));
        body.Children.Add(Card(Line("", project?.Root is { } changeRoot ? Path.GetFileName(changeRoot) + " · " + environmentLine : "No project folder", changesLine.Length > 0 ? changesLine : project?.Root is null ? "Set a project folder to track changes" : "Working tree is clean",
            () => { if (project?.Root is null && !ChooseFolder()) return; ShowTool("Changes"); if (ChangesOverlay.Visibility != Visibility.Visible) ToggleChangesExpanded(); })));
    }

    private FrameworkElement ContextSection()
    {
        var total = contextParts.Sum(p => p.Chars);
        var percent = Math.Min(100, total * 100 / ContextLimit);
        var colors = new[] { "#4F8DFF", "#E8A27C", "#91E6BC", "#B9A6FF", "#F2C14E", "#7FB2C9", "#D98BB4" };
        var bar = new Grid { Height = 6, Margin = new Thickness(0, 6, 0, 8) };
        var legend = new StackPanel();
        var i = 0;
        foreach (var (label, chars) in contextParts.Where(p => p.Chars > 0))
        {
            var color = (Brush)new BrushConverter().ConvertFromString(colors[i++ % colors.Length])!;
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(chars, GridUnitType.Star) });
            var piece = new Border { Background = color, Margin = new Thickness(0, 0, 2, 0), CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(piece, bar.ColumnDefinitions.Count - 1);
            bar.Children.Add(piece);
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var amount = new TextBlock { Text = $"{Tokens(chars)}  {chars * 100.0 / ContextLimit:0.0}%", Foreground = (Brush)FindResource("Muted"), FontSize = 12 };
            System.Windows.Documents.Typography.SetNumeralAlignment(amount, FontNumeralAlignment.Tabular);
            DockPanel.SetDock(amount, Dock.Right);
            row.Children.Add(amount);
            row.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(2), Background = color, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(new TextBlock { Text = label, FontSize = 12 });
            legend.Children.Add(row);
        }
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, ContextLimit - total), GridUnitType.Star) });
        var free = new Border { Background = (Brush)FindResource("Line"), CornerRadius = new CornerRadius(2) };
        Grid.SetColumn(free, bar.ColumnDefinitions.Count - 1);
        bar.Children.Add(free);
        var inner = new StackPanel { Margin = new Thickness(8, 4, 8, 8) };
        inner.Children.Add(bar);
        inner.Children.Add(legend);
        inner.Children.Add(new TextBlock { Text = "Older messages are compacted into a summary automatically. Type /compact to do it now.", Foreground = (Brush)FindResource("Muted"),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var expander = new Expander { Header = $"Context  ·  {percent}% used  ·  {Tokens(total)} of {Tokens(ContextLimit)}", Content = inner, Margin = new Thickness(0, 18, 0, 0),
            Foreground = (Brush)FindResource("Text"), IsExpanded = store.Load("context-open", false) };
        expander.Expanded += (_, _) => store.Save("context-open", true);
        expander.Collapsed += (_, _) => store.Save("context-open", false);
        return expander;
    }

    private static string Tokens(int chars) => chars / 4 >= 1000 ? $"{chars / 4000.0:0.#}K" : $"{chars / 4}";

    // Branch, repository and a diff summary for the project folder; cheap git calls, refreshed after each run.
    internal async Task RefreshEnvironmentAsync()
    {
        _ = WatchChecksAsync(ChatRepository);
        if (project?.Root is not { } root)
        {
            (environmentLine, changesLine) = ("", "");
            RefreshOverview();
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var snapshot = await GitChanges.ReadAsync(root, false, timeout.Token);
            if (project?.Root != root) return;
            environmentLine = snapshot.Branch;
            changesLine = snapshot.Files.Length > 0 ? snapshot.Summary : "";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { environmentLine = "Git unavailable"; changesLine = ShortError(ex); }
        RefreshOverview();
    }

    private void AddRoutine(AgentProfile? agent, Routine? existing = null)
    {
        SettingsTitle.Text = existing is null ? $"New routine for {agent?.Name ?? SmartRouting}" : "Edit " + existing.Title;
        var body = SettingsBody; body.Children.Clear();
        TextBox Input(string value, string label) { var input = new TextBox { Text = value, MinHeight = 32, Margin = new Thickness(0, 4, 0, 8) }; System.Windows.Automation.AutomationProperties.SetName(input, label); return input; }
        TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
        var title = Input(existing?.Title ?? "", "Routine name");
        var prompt = Input(existing?.Prompt ?? "", "What the agent should do");
        prompt.MinHeight = 110; prompt.MaxHeight = 240; prompt.AcceptsReturn = true; prompt.TextWrapping = TextWrapping.Wrap; prompt.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var runner = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = agentProfiles.Select(a => a.Name).Prepend(SmartRouting).ToArray(), SelectedItem = agent?.Name ?? SmartRouting };
        var owner = new ComboBox { Style = (Style)FindResource("DeckComboBox"), ItemsSource = projects.Where(p => GoingDark.Shows(p, settings)).ToArray(), DisplayMemberPath = "Name", SelectedItem = projects.FirstOrDefault(p => p.Id == existing?.ProjectId) ?? project };
        var daily = new CheckBox { Content = new TextBlock { Text = "Run at a local time instead of an interval", TextWrapping = TextWrapping.Wrap }, IsChecked = existing?.Time is not null, Margin = new Thickness(0, 10, 0, 0) };
        var minutes = Input((existing?.EveryMinutes > 0 ? existing.EveryMinutes : 60).ToString(), "Interval in minutes");
        var time = Input(existing?.Time ?? "09:00", "Local time HH:mm");
        var zone = Input(existing?.TimeZone ?? TimeZoneInfo.Local.Id, "Time zone");
        var days = Input(existing?.Days is { Length: > 0 } selected ? string.Join(", ", selected) : "", "Weekdays, comma-separated");
        var only = Input(existing?.Once is { } at ? $"{at.ToLocalTime():yyyy-MM-dd HH:mm}" : "", "Date and time for one time only");
        var weekdays = new CheckBox { Content = "Weekdays only", IsChecked = existing?.WeekdaysOnly ?? false, Margin = new Thickness(0, 10, 0, 0) };
        var error = Label(""); error.Foreground = (Brush)FindResource("Bad");
        var save = new Button { Content = "Save routine", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) };
        save.Click += (_, _) =>
        {
            try
            {
                if (title.Text.Trim().Length is < 1 or > 180 || prompt.Text.Trim().Length is < 1 or > 12000) throw new InvalidOperationException("Provide a name (up to 180 characters) and task (up to 12,000 characters).");
                var once = only.Text.Trim().Length > 0 ? Routine.OnceAt(only.Text, null) : (DateTimeOffset?)null;
                var interval = daily.IsChecked == true || once is not null ? 0 : int.TryParse(minutes.Text, out var parsed) ? parsed : throw new InvalidOperationException("Enter an interval in minutes.");
                var selectedDays = days.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) && Enum.IsDefined(day) ? day : throw new InvalidOperationException("Use full weekday names, separated by commas.")).Distinct().ToArray();
                var routine = new Routine(existing?.Id ?? Guid.NewGuid().ToString("N"), agentProfiles.FirstOrDefault(a => a.Name == runner.SelectedItem as string)?.Id ?? "smart", title.Text.Trim(), prompt.Text.Trim(), interval, once is null && weekdays.IsChecked == true, once is not null || (existing?.On ?? true),
                    existing?.LastRun, (owner.SelectedItem as Project)?.Id ?? throw new InvalidOperationException("Choose a project for this routine."), zone.Text.Trim(), daily.IsChecked == true && once is null ? time.Text.Trim() : null, once is null ? selectedDays : null, LastStatus: existing?.LastStatus, LastResult: existing?.LastResult, HookKey: existing?.HookKey,
                    ChatId: once is not null ? (owner.SelectedItem as Project)?.Id
                        : routines.FirstOrDefault(r => r.Id == existing?.Id) is { Once: null } saved && saved.ProjectId == (owner.SelectedItem as Project)?.Id ? saved.ChatId : null, Once: once); // moved to another project: a new chat there
                routine = routine with { NextRun = routine.Next(DateTimeOffset.Now) };
                SaveRoutine(routine); CloseSettings(this, new RoutedEventArgs()); RefreshOverview();
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { error.Text = ShortError(ex); }
        };
        Section(body, "Task", Label("Name"), title, Label("What to do each time"), prompt, Label("Project"), owner, Label("Agent"), runner);
        Section(body, "Schedule", daily, Label("Interval in minutes"), minutes, Label("Local time (HH:mm)"), time, Label("Time zone"), zone, Label("Days (blank means every day)"), days, weekdays,
            Label("One time only (yyyy-MM-dd HH:mm, this PC's time; blank means it repeats). It answers in the chat picked above."), only,
            Label("Runs in its own chat in this project while AgentDeck is open. What you are typing is not touched. Commands, downloads and messages ask you first, and no answer within 30 minutes (2 for Watts or a local Hermes model) means No."));
        body.Children.Add(save); body.Children.Add(error);
        SettingsPanel.Visibility = Visibility.Visible; Motion.SlideIn(SettingsPanel);
    }
}
