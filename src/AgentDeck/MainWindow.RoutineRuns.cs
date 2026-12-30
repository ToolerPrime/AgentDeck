namespace AgentDeck;

// Routines on time, side by side, each in a chat of its own. A run that was sent is never sent again; one that never started is tried again soon.
public partial class MainWindow
{
    private readonly Dictionary<string, CancellationTokenSource> routineStops = []; // routines that are starting, waiting for their turn or working; cancelling one stops only that one
    private readonly Dictionary<string, int> routineRetries = [];
    private DateTimeOffset routinesHeld; // AgentDeck is quitting, so nothing starts before this
    private bool CanStart(Routine routine) => !closed && DateTimeOffset.Now >= routinesHeld && !routineStops.ContainsKey(routine.Id);

    internal void RunDueRoutine()
    {
        var now = DateTimeOffset.Now;
        foreach (var routine in routines.Where(r => CanStart(r) && r.Due(now) && !Waits(r)).ToArray()) _ = RunRoutineAsync(routine);
    }

    // A follow-up speaks in the chat it was asked in, so it stays due until that chat is free and shown.
    private bool Waits(Routine routine) => routine.Once is not null && projects.Any(p => p.Id == routine.ChatId) && BackgroundBlocker(routine.ChatId!) is not null;

    /// <summary>AgentDeck is about to quit: every routine stops, and those that waited for their turn stay due for the next start instead of taking the places that come free.</summary>
    private void HoldRoutines()
    {
        routinesHeld = DateTimeOffset.Now.AddMinutes(1);
        foreach (var stop in routineStops.Values.ToArray()) stop.Cancel();
    }

    private void StopRoutine(string id) { if (routineStops.TryGetValue(id, out var stop)) stop.Cancel(); }

    private string RoutineState(Routine routine) => !routineStops.ContainsKey(routine.Id) ? routine.LastStatus ?? "Ready"
        : routine.ChatId is { } id && live.TryGetValue(id, out var chat) ? chat.Held > 0 ? "Waiting for your answer" : "Running" : "Waiting for its turn";

    /// <summary>promptOverride runs the routine once with a different prompt (a webhook body) without saving it.</summary>
    private async Task RunRoutineAsync(Routine routine, string? promptOverride = null)
    {
        if (!CanStart(routine)) return;
        routine = routines.FirstOrDefault(r => r.Id == routine.Id) ?? routine; // the caller's copy can be older than the last edit
        var owner = projects.FirstOrDefault(p => p.Id == routine.ProjectId);
        if (owner is null) { SaveRoutine(routine with { On = false, RunOnce = false, LastStatus = "Project unavailable" }); RefreshOverview(); return; }
        if (routine.AgentId is not ("" or "smart") && !agentProfiles.Any(a => a.Id == routine.AgentId && !a.Archived))
        {
            SaveRoutine(routine with { On = false, RunOnce = false, LastStatus = "Agent unavailable: choose another" }); RefreshOverview(); return;
        }
        var asked = DateTimeOffset.Now;
        var due = promptOverride is null && routine.Due(asked);
        using var stop = routineStops[routine.Id] = new CancellationTokenSource();
        void Started(RunRecord run) // saved before the model is asked, so nothing after this, not even a crash, runs it twice
        {
            var current = routines.FirstOrDefault(r => r.Id == routine.Id) ?? throw new InvalidOperationException("this routine was deleted");
            if (routine.On && !current.On && !current.RunOnce) throw new InvalidOperationException("this routine was paused");
            if ((current.Prompt, current.AgentId, current.ProjectId) != (routine.Prompt, routine.AgentId, routine.ProjectId)) throw new InvalidOperationException("this routine was changed while it waited");
            // A webhook run is extra: the scheduled run keeps its time.
            SaveRoutine(current with { LastRun = run.Updated, NextRun = promptOverride is null ? current.Next(run.Updated) : current.NextRun, LastStatus = "Running", RunOnce = promptOverride is not null && current.RunOnce,
                On = current.On && (current.Once is null || promptOverride is not null) });
        }
        BackgroundResult result;
        try
        {
            result = RoutineChat(routine, owner) is { } chat ? await RunInBackgroundAsync(chat, promptOverride ?? routine.Prompt, routine.AgentId, Started, stop.Token, routine.Once is not null, routine.Asked)
                : new("Not started: its chat is archived or hidden", "", null);
        }
        catch (Exception ex) { result = new("Not started: " + ShortError(ex), "", null); } // its chat could not be made
        finally { routineStops.Remove(routine.Id); }
        // Closing keeps what is saved: "Running" becomes "Stopped part way" at the next start, and a run that never started is still due then.
        if (closed || result.RunId is null && DateTimeOffset.Now < routinesHeld || routines.FirstOrDefault(r => r.Id == routine.Id) is not { } saved) return;
        try
        {
            // A follow-up that answered is done: the chat has it. One that failed, or was given a new time meanwhile, stays in the list.
            if (saved is { Once: not null, On: false } && result.RunId is not null && result.Status is not ("Failed" or "Timed out" or "Stopped")) { routineRetries.Remove(routine.Id); DeleteRoutine(saved.Id); RefreshOverview(); return; }
            var output = result.Text.Length > 0 ? result.Text : result.Status;
            saved = saved with { LastStatus = result.Status, LastResult = output[..Math.Min(2000, output.Length)] };
            // A due run that never started did not use up its slot: try again soon, three times at most.
            var tries = routineRetries.GetValueOrDefault(routine.Id);
            if (due && result.RunId is null && tries < 3 && !stop.IsCancellationRequested)
            {
                routineRetries[routine.Id] = tries + 1;
                var next = saved.Next(asked); var soon = asked.AddMinutes(10);
                saved = saved with { NextRun = next < soon && saved.Once is null ? next : soon };
            }
            else
            {
                routineRetries.Remove(routine.Id);
                if (due && result.RunId is null) saved = saved with { NextRun = saved.Next(DateTimeOffset.Now), RunOnce = false, On = saved.On && !(saved.Once <= DateTimeOffset.Now) };
                // Nothing will try it again, and no chat says so: mark it and tell the person. A hidden or archived project stays quiet.
                if ((due || promptOverride is not null) && result.RunId is null && !stop.IsCancellationRequested
                    && projects.Any(p => p.Id == saved.ProjectId && !p.Archived && GoingDark.Shows(p, settings)))
                {
                    if (projects.Any(p => p.Id == saved.ChatId && !p.Archived && GoingDark.Shows(p, settings))) MarkUnread(saved.ChatId!, null, failed: true);
                    Notify(NotifyEvent.Notification, $"{saved.Title}: {result.Status}");
                }
            }
            SaveRoutine(saved);
            store.Save("routine-history:" + routine.Id, store.Load<List<string>>("routine-history:" + routine.Id, []).Append($"{asked:O} · {result.Status} · {output[..Math.Min(1000, output.Length)]}").TakeLast(30).ToList());
        }
        catch (Exception ex) { Log("A routine's result was not saved: " + ShortError(ex)); }
        RefreshOverview();
    }

    /// <summary>The routine's own chat in its project, made the first time it runs and never opened here. Null when that chat or the project is archived or hidden.</summary>
    private string? RoutineChat(Routine routine, Project owner)
    {
        if (owner.Archived || !GoingDark.Shows(owner, settings)) return null;
        var local = ChatLocalOnly(owner.Id);
        if (projects.FirstOrDefault(p => p.Id == routine.ChatId) is { } chat)
        {
            if (chat.Archived || !GoingDark.Shows(chat, settings)) return null;
            // The project may have been made local only or hidden, or been given another folder, since the last run.
            if (local && !ChatLocalOnly(chat.Id)) KeepLocal(chat.Id, true);
            if (owner.Hidden && !chat.Hidden) { HideProject(chat.Id, true); chat = Current(chat.Id); }
            if ((chat.Root, chat.Repository) != (owner.Root, owner.Repository))
            {
                var moved = projects[projects.IndexOf(chat)] = chat with { Root = owner.Root, Repository = owner.Repository };
                if (project?.Id == moved.Id) project = moved;
                store.Save("projects", projects); RefreshSidebar();
            }
            return chat.Id;
        }
        var root = projects.FirstOrDefault(p => p.Id == owner.Parent) ?? owner; // sessions go one level deep
        var made = new Project(Guid.NewGuid().ToString("N"), routine.Title, owner.Root, owner.Profile, Repository: owner.Repository, Parent: root.Id, Hidden: owner.Hidden); // starts private: a shared chat's team is not copied
        if (local) KeepLocal(made.Id, true); // before the chat exists, so there is no moment in which a cloud model could take it
        projects.Insert(projects.IndexOf(root) + 1, made);
        store.Save("projects", projects);
        SaveRoutine(routine with { ChatId = made.Id });
        RefreshSidebar();
        return made.Id;
    }
}
