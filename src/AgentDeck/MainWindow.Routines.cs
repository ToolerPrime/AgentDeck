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
        if (name == "routine_list") return JsonSerializer.Serialize(routines.Where(r => r.ProjectId == owner));
        if (name == "routine_update")
        {
            var id = args["id"]?.GetValue<string>();
            var routine = routines.FirstOrDefault(r => r.Id == id && r.ProjectId == owner) ?? throw new InvalidOperationException("Routine not found in this project.");
            var action = args["action"]?.GetValue<string>();
            routine = action switch
            {
                "edit" => ParseRoutine(args, owner, routine),
                "pause" => routine with { On = false },
                "resume" => routine with { On = true, NextRun = routine.Next(DateTimeOffset.Now) },
                "run_now" => routine with { RunOnce = true, NextRun = DateTimeOffset.Now, LastStatus = "Queued: run once" },
                _ => throw new InvalidOperationException("Use edit, pause, resume, or run_now.")
            };
            SaveRoutine(routine); RefreshOverview();
            return JsonSerializer.Serialize(routine);
        }
        var created = ParseRoutine(args, owner);
        SaveRoutine(created); RefreshOverview();
        return JsonSerializer.Serialize(new { routine = created, execution = "AgentDeck must be open. Missed runs execute once when it reopens." });
    }

    private Routine ParseRoutine(JsonObject args, string owner, Routine? previous = null)
    {
        string Required(string key, int limit, string? fallback) => (args[key]?.GetValue<string>() ?? fallback)?.Trim() is { Length: > 0 } value && value.Length <= limit ? value : throw new InvalidOperationException($"Provide {key} (up to {limit} characters).");
        var title = Required("title", 180, previous?.Title); var prompt = Required("prompt", 12000, previous?.Prompt);
        var minutes = args["every_minutes"]?.GetValue<int>() ?? previous?.EveryMinutes ?? 0;
        var time = args.ContainsKey("time") ? args["time"]?.GetValue<string>() : args.ContainsKey("every_minutes") ? null : previous?.Time;
        if (time is null && minutes == 0) throw new InvalidOperationException("Ask the user for an interval or an exact local time before creating a routine.");
        var days = args["days"] is JsonArray array ? array.Select(d => Enum.TryParse<DayOfWeek>(d?.GetValue<string>(), true, out var day) && Enum.IsDefined(day) ? day : throw new InvalidOperationException("Use full weekday names.")).Distinct().ToArray() : args.ContainsKey("days") ? null : previous?.Days;
        var zone = args["timezone"]?.GetValue<string>() ?? previous?.TimeZone ?? TimeZoneInfo.Local.Id;
        var agentName = args["agent"]?.GetValue<string>() ?? agentProfiles.FirstOrDefault(a => a.Id == previous?.AgentId)?.Name;
        var agent = string.IsNullOrWhiteSpace(agentName) || agentName.Equals(SmartRouting, StringComparison.OrdinalIgnoreCase) || agentName.Equals("smart", StringComparison.OrdinalIgnoreCase) ? null
            : agentProfiles.FirstOrDefault(a => a.Name.Equals(agentName, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("The named agent does not exist. Use Smart routing or a saved agent.");
        var created = new Routine(previous?.Id ?? Guid.NewGuid().ToString("N"), agent?.Id ?? "smart", title, prompt, minutes, previous?.WeekdaysOnly ?? false, previous?.On ?? true, previous?.LastRun,
            owner, zone, time, days, LastStatus: previous?.LastStatus, LastResult: previous?.LastResult, HookKey: previous?.HookKey);
        try { return created with { NextRun = created.Next(DateTimeOffset.Now) }; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new InvalidOperationException("Choose a valid time zone before scheduling.", ex); }
    }

    private void ShowRoutine(Routine routine)
    {
        SettingsTitle.Text = routine.Title;
        SettingsBody.Children.Clear();
        var content = new TextBox { Text = routine.Prompt, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 100, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var status = new TextBlock { Text = routine.Schedule + "\n" + (routine.LastStatus ?? "No runs yet"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
        var run = new Button { Content = "Run now", Style = (Style)FindResource("QuietButton"), IsEnabled = activeRun is null && !preparing };
        run.Click += async (_, _) => { CloseSettings(this, new RoutedEventArgs()); await RunRoutineAsync(routine); };
        var edit = new Button { Content = routine.On ? "Pause" : "Resume", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 8) };
        edit.Click += (_, _) => { var current = routines.First(r => r.Id == routine.Id); SaveRoutine(current with { On = !current.On, NextRun = current.Next(DateTimeOffset.Now) }); CloseSettings(this, new RoutedEventArgs()); RefreshOverview(); };
        var history = store.Load<List<string>>("routine-history:" + routine.Id, []);
        var result = new TextBox { Text = history.Count > 0 ? string.Join("\n\n", history.AsEnumerable().Reverse()) : routine.LastResult ?? "Results will appear here after the first run.", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var change = new Button { Content = "Edit task and schedule", Style = (Style)FindResource("QuietButton") };
        change.Click += (_, _) => AddRoutine(agentProfiles.FirstOrDefault(a => a.Id == routine.AgentId), routines.First(r => r.Id == routine.Id));
        Section(SettingsBody, "Schedule and agent", status, content, run, edit, change);
        Section(SettingsBody, "Webhook", HookSection(routine));
        Section(SettingsBody, "Run history", result);
        SettingsPanel.Visibility = Visibility.Visible; Motion.SlideIn(SettingsPanel);
    }
}
