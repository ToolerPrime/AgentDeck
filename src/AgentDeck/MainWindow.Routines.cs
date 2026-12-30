using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private string RoutineTool(string name, JsonObject args)
    {
        var owner = WorkspaceSession.Current.Value?.ProjectId ?? project?.Id ?? throw new InvalidOperationException("Choose a project for the routine.");
        bool Mine(Routine r) => r.ProjectId == owner || r.ChatId == owner; // also from the routine's own chat
        // A model gets no webhook key, and no result from a chat that is kept on this PC unless its own chat is too.
        Routine Shown(Routine r) => r with { HookKey = null, LastResult = r.ChatId is { } chat && ChatLocalOnly(chat) && !StaysLocal(owner) ? null : r.LastResult };
        if (name == "routine_list") return JsonSerializer.Serialize(routines.Where(Mine).Select(Shown));
        if (PhoneRun(WorkspaceSession.Current.Value) && args["prompt"]?.GetValue<string>() is { } words && TaskNeeds.Analyze(TextSafety.Clean(words), null, false).SkipDownloadReview)
            return "Error: a routine asked for from the phone cannot save files without review. Leave that out, or tell the user to change it on the PC.";
        if (name == "routine_update")
        {
            var id = args["id"]?.GetValue<string>();
            var routine = routines.FirstOrDefault(r => r.Id == id && Mine(r)) ?? throw new InvalidOperationException("Routine not found in this project.");
            var action = args["action"]?.GetValue<string>();
            routine = action switch
            {
                "edit" => ParseRoutine(args, routine.ProjectId ?? owner, routine),
                "pause" => routine with { On = false },
                "resume" => routine with { On = true, NextRun = routine.Next(DateTimeOffset.Now) },
                "run_now" when routineStops.ContainsKey(routine.Id) => throw new InvalidOperationException("This routine is already working."), // also keeps a routine from starting itself over and over
                "run_now" => routine with { RunOnce = true, NextRun = DateTimeOffset.Now, LastStatus = "Queued: run once" },
                _ => throw new InvalidOperationException("Use edit, pause, resume, or run_now.")
            };
            SaveRoutine(routine); RefreshOverview();
            return JsonSerializer.Serialize(Shown(routine));
        }
        var created = ParseRoutine(args, owner);
        if (created.Once is not null && WorkspaceSession.Current.Value is { Needs.Routines: false } && routines.Count(r => r is { On: true, Once: not null } && r.ChatId == owner) >= 3)
            return "Error: three follow-ups already wait in this chat, so no other was made. Change one of them with routine_update instead.";
        SaveRoutine(created); RefreshOverview();
        return JsonSerializer.Serialize(new { routine = Shown(created), execution = created.Once is null ? "It runs in its own chat while AgentDeck is open. Missed runs happen once when it reopens."
            : "It runs one time and answers in this chat while AgentDeck is open. If it is closed then, it runs when AgentDeck opens again." });
    }

    /// <summary>When a task that runs one time is due, or null for one that repeats.</summary>
    private static DateTimeOffset? OnceIn(JsonObject args, string? zone) =>
        args["in_minutes"]?.GetValue<int>() is { } later and not 0 ? later is > 0 and <= 525600 ? DateTimeOffset.Now.AddMinutes(later) : throw new InvalidOperationException("Choose from one minute to one year from now.")
        : args["once_at"]?.GetValue<string>() is { Length: > 0 } at ? Routine.OnceAt(at, zone) : null;

    private Routine ParseRoutine(JsonObject args, string owner, Routine? previous = null)
    {
        string Required(string key, int limit, string? fallback) => (args[key]?.GetValue<string>() ?? fallback)?.Trim() is { Length: > 0 } value && value.Length <= limit ? value : throw new InvalidOperationException($"Provide {key} (up to {limit} characters).");
        var title = Required("title", 180, previous?.Title); var prompt = Required("prompt", 12000, previous?.Prompt);
        var zone = args["timezone"]?.GetValue<string>() ?? previous?.TimeZone ?? TimeZoneInfo.Local.Id;
        var again = OnceIn(args, zone);
        var once = again ?? (args.ContainsKey("time") || args.ContainsKey("every_minutes") ? null : previous?.Once);
        var minutes = once is not null ? 0 : args["every_minutes"]?.GetValue<int>() ?? previous?.EveryMinutes ?? 0;
        var time = once is not null ? null : args.ContainsKey("time") ? args["time"]?.GetValue<string>() : args.ContainsKey("every_minutes") ? null : previous?.Time;
        if (once is null && time is null && minutes == 0) throw new InvalidOperationException("Give an interval or an exact local time, or once_at or in_minutes for one time only. Ask the user when you do not know which.");
        var days = once is not null ? null : args["days"] is JsonArray array ? array.Select(d => Enum.TryParse<DayOfWeek>(d?.GetValue<string>(), true, out var day) && Enum.IsDefined(day) ? day : throw new InvalidOperationException("Use full weekday names.")).Distinct().ToArray() : args.ContainsKey("days") ? null : previous?.Days;
        var agentName = args["agent"]?.GetValue<string>() ?? agentProfiles.FirstOrDefault(a => a.Id == previous?.AgentId)?.Name;
        var agent = string.IsNullOrWhiteSpace(agentName) || agentName.Equals(SmartRouting, StringComparison.OrdinalIgnoreCase) || agentName.Equals("smart", StringComparison.OrdinalIgnoreCase) ? null
            : agentProfiles.FirstOrDefault(a => a.Name.Equals(agentName, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("The named agent does not exist. Use Smart routing or a saved agent.");
        // A follow-up comes from whoever was asked, in the same chat. One that is given a new time waits again; one that starts to repeat gets a chat of its own.
        var asked = once is null || previous is not null || agentName is not null ? null : agentProfiles.FirstOrDefault(a => a.Id == WorkspaceSession.Current.Value?.AgentId)?.Id;
        var created = new Routine(previous?.Id ?? Guid.NewGuid().ToString("N"), agent?.Id ?? asked ?? "smart", title, prompt, minutes, once is null && (previous?.WeekdaysOnly ?? false), again is not null || (previous?.On ?? true), previous?.LastRun,
            owner, zone, time, days, LastStatus: previous?.LastStatus, LastResult: previous?.LastResult, HookKey: previous?.HookKey, ChatId: once is not null ? previous?.ChatId ?? owner : previous?.Once is null ? previous?.ChatId : null, Once: once,
            Asked: once is null ? null : previous is null || args.ContainsKey("prompt") ? WorkspaceSession.Current.Value?.Goal : previous.Asked);
        try { return created with { NextRun = created.Next(DateTimeOffset.Now) }; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new InvalidOperationException("Choose a valid time zone before scheduling.", ex); }
    }

    private void ShowRoutine(Routine routine)
    {
        SettingsTitle.Text = routine.Title;
        SettingsBody.Children.Clear();
        var content = new TextBox { Text = routine.Prompt, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 100, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var status = new TextBlock { Text = routine.Schedule + "\n" + (routineStops.ContainsKey(routine.Id) ? RoutineState(routine) : routine.LastStatus ?? "No runs yet"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
        var run = new Button { Content = "Run now", Style = (Style)FindResource("QuietButton"), IsEnabled = !routineStops.ContainsKey(routine.Id) };
        run.Click += async (_, _) => { CloseSettings(this, new RoutedEventArgs()); await RunRoutineAsync(routine); };
        var edit = new Button { Content = routine.On ? "Pause" : "Resume", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 8) };
        edit.Click += (_, _) => { var current = routines.First(r => r.Id == routine.Id); SaveRoutine(current with { On = !current.On, NextRun = current.Next(DateTimeOffset.Now) }); CloseSettings(this, new RoutedEventArgs()); RefreshOverview(); };
        var history = store.Load<List<string>>("routine-history:" + routine.Id, []);
        var result = new TextBox { Text = history.Count > 0 ? string.Join("\n\n", history.AsEnumerable().Reverse()) : routine.LastResult ?? "Results will appear here after the first run.", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var change = new Button { Content = "Edit task and schedule", Style = (Style)FindResource("QuietButton") };
        change.Click += (_, _) => AddRoutine(agentProfiles.FirstOrDefault(a => a.Id == routine.AgentId), routines.First(r => r.Id == routine.Id));
        var open = new Button { Content = "Open its chat", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 0), IsEnabled = projects.Any(p => p.Id == routine.ChatId) };
        open.Click += (_, _) =>
        {
            if (preparing || ChatListLocked) status.Text = "Wait for the current step to finish before switching chats.";
            else if (OpenListedChat(routine.ChatId!)) CloseSettings(this, new RoutedEventArgs());
            else status.Text = "Its chat is archived, hidden or deleted.";
        };
        var stop = new Button { Content = "Stop", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 0), IsEnabled = routineStops.ContainsKey(routine.Id) };
        stop.Click += (_, _) => { StopRoutine(routine.Id); stop.IsEnabled = false; status.Text = "Stopping"; };
        var remove = new Button { Content = "Delete", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 0), IsEnabled = !routineStops.ContainsKey(routine.Id) };
        remove.Click += (_, _) =>
        {
            if (DeckBox.Show(this, $"Delete \u201c{routine.Title}\u201d and its run history? Its chat stays. This cannot be undone.", "Delete routine", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            DeleteRoutine(routine.Id); CloseSettings(this, new RoutedEventArgs()); RefreshOverview();
        };
        Section(SettingsBody, "Schedule and agent", status, content, run, stop, open, edit, change, remove);
        Section(SettingsBody, "Webhook", HookSection(routine));
        Section(SettingsBody, "Run history", result);
        SettingsPanel.Visibility = Visibility.Visible; Motion.SlideIn(SettingsPanel);
    }
}
