namespace AgentDeck;

// Routing the user asks for in chat: /delegate, /switch, /review, /routing auto|local|why, and the same in plain words
// ("have Codex handle this", "switch to Claude", "have Gemini review that", "use only local models"). Applied before any
// model runs. A named agent that is missing, paused or not allowed here is reported as a blocker, never swapped for another.
public partial class MainWindow
{
    private readonly HashSet<string> localOnlyChats = [];
    private const string LocalOnlyKey = "local-only-chats";
    // Saved on every change and read back at startup (InitializeRouting): "use only local models" holds across a restart and in a fork.
    private void KeepLocal(string chatId, bool on)
    {
        if (on ? localOnlyChats.Add(chatId) : localOnlyChats.Remove(chatId)) store.Save(LocalOnlyKey, localOnlyChats.ToArray());
    }
    // Chats already asked the Jev privacy question this session: one answer per chat, Allow or Deny.
    private readonly HashSet<string> privacyAnswered = [];

    /// <summary>This chat is limited to local models ("use only local models"), until /routing auto.</summary>
    internal bool LocalOnly => IsLocalOnly(GoingDark.Turn.Owner ?? project?.Id ?? "");

    internal string[] RoutingChoices() => agentProfiles.Where(a => !a.Archived).Select(a => a.Name).Concat(ModelChoices()).Distinct().ToArray();

    internal static bool IsCloudPick(string pick) =>
        pick.StartsWith("Codex") || pick.StartsWith("Claude") || pick is "Gemini CLI" or "Grok Build" or "Factory droid" || pick.StartsWith("Grok · ") || AcpClient.IsPick(pick);

    private AgentProfile ProfileFor(string pick) =>
        agentProfiles.FirstOrDefault(a => a.Name == pick) ?? new AgentProfile("model", pick.Replace("Ollama · ", ""), pick);

    /// <summary>Why the named pick cannot take work right now, or null when it can.</summary>
    internal string? RoutingBlocker(string pick)
    {
        var agent = agentProfiles.FirstOrDefault(a => a.Name == pick);
        var thinker = agent?.Thinker ?? pick;
        if (LocalOnly && IsCloudPick(thinker)) return LocalOnlyRefusal(pick);
        return ThinkerBlocker(thinker, LocalOnly, agent);
    }

    // The project's own "local only" rule outlives /routing auto, so the way back is named for the rule that applies.
    private bool ProjectStrict => RoutingRules(TurnChat)?.Local == LocalPolicy.Strict;
    private string LocalOnlyRefusal(string who) => ProjectStrict
        ? $"This project is set to local models only, so {who} was not used. Say \"prefer local\" to allow cloud models again."
        : $"This chat is set to local models only, so {who} was not used. Type /routing auto to allow cloud models again.";

    /// <summary>Why a model label cannot take work right now, or null. The one eligibility check for solo chats, project teams and /delegate.</summary>
    internal string? ThinkerBlocker(string thinker, bool localOnly, AgentProfile? agent = null)
    {
        if (Thinker.Parse(thinker) is not { } t) return $"\"{thinker}\" is not a model AgentDeck knows, so nothing was sent to it. Edit the agent and pick a model.";
        if (localOnly && t.Cloud) return $"{thinker} runs in the cloud and this project is local only.";
        if (StopBlocker(thinker) is { } stopped) return stopped;
        var s = Effective();
        string? Missing(string command, string label) => ToolPath.Find(command) is null ? $"{label} is not installed on this PC. Set it up from Help, Tour, Engines." : null;
        return thinker switch
        {
            _ when t.Auto => null,
            _ when thinker.StartsWith("Codex") => Missing("codex", "Codex") ?? (s.CodexPaused ? "Codex is paused or over its usage limit (Settings, Providers)." : null),
            _ when thinker.StartsWith("Claude") => Missing("claude", "Claude Code") ?? (s.ClaudePaused || !s.ClaudeCreditsOff ? "Claude is paused, over its usage limit, or needs usage credits confirmed off (Settings, Providers)." : null),
            "Gemini CLI" => Missing("gemini", "Gemini CLI"),
            "Grok Build" => Missing("grok", "Grok Build"),
            "Factory droid" => Missing("droid", "Factory droid"),
            _ when t.Agent == Agent.Acp => AddedAgentBlocker(thinker),
            "Ultron" => UltronClient.Blocker(UltronFor(agent), s, localOnly),
            _ when t.XaiApi => !HermesClient.Installed(HermesSettings) ? $"{thinker} runs on xAI's API through Hermes, and Hermes is not set up yet (Settings, Hermes). Grok Build is the one that uses a Grok subscription."
                : store.Load<string?>("xai-key", null) is null ? $"{thinker} runs on xAI's API, which needs its own xAI API key and is billed separately from a Grok subscription. Add the key from the Grok menu under the chat, or pick Grok Build." : null,
            "Hermes" => HermesClient.Blocker(HermesSettings, s, localOnly),
            _ when thinker.StartsWith("Ollama · ") || thinker.StartsWith("GGUF · ") => s.LocalPaused ? "Local models are paused in Settings." : null,
            _ => null,
        };
    }

    internal RoutingPreference[] RoutingPrefs() => store.Load<RoutingPreference[]?>(RoutingPreferences.StoreKey, null) ?? [];

    /// <summary>The saved preference that applies to this request, or null. Lowest tier of the policy order: only on Smart
    /// routing (no /delegate, no picked model or agent), never past local-only or a paused provider (RoutingBlocker).</summary>
    internal RoutingPreference? PreferenceFor(string prompt, bool picked) =>
        picked || ActiveAgent is not null ? null
        : RoutingPreferences.Match(RoutingPrefs(), prompt) is { } pref && RoutingChoices().Contains(pref.Agent) && RoutingBlocker(pref.Agent) is null ? pref : null;

    /// <summary>Applies a routing instruction. Stop: nothing more to send. Otherwise Prompt is what to run, Pick the
    /// one-run agent (null = the usual routing) and ReadOnly forces Ask mode (reviews never edit files).</summary>
    internal (bool Stop, string Prompt, string? Pick, bool ReadOnly) ApplyRoutingIntent(string prompt)
    {
        if (project is not { } chat || RoutingIntent.Parse(prompt, RoutingChoices()) is not { } intent) return (false, prompt, null, false);
        if (FromPhone.Value && Looser(intent))
        {
            ComposerStatus.Text = OnlyStricter;
            return (true, "", null, false);
        }
        Prompt.Clear();
        CloseSuggest();
        (bool, string, string?, bool) Done(string note) { Note(note); return (true, "", null, false); }
        string? LastAsk() => entries.LastOrDefault(e => e.Author == "You" && e.Text.Trim().Length > 0 && RoutingIntent.Parse(e.Text, RoutingChoices()) is null && !e.Text.TrimStart().StartsWith('/'))?.Text;
        switch (intent.Action)
        {
            case RoutingIntent.Explain:
                ShowRouting();
                return (true, "", null, false);
            case RoutingIntent.Preferences:
            {
                var saved = RoutingPrefs();
                return Done(saved.Length == 0 ? "No saved routing preferences. Say \"remember Codex is better at <kind of task>\" to add one."
                    : "Saved routing preferences (used on Smart routing when that agent can do the task):\n" + string.Join("\n", saved.Select(p => $"· {p.Topic} → {p.Agent}")) +
                      "\nRemove one with /routing forget <topic>.");
            }
            case RoutingIntent.Policy:
            {
                var active = RouteStats.Current.Policy;
                if (intent.Task == "rollback")
                {
                    var previous = SavedPolicy(RoutePolicy.PreviousKey) ?? RoutePolicy.Default;
                    if (previous.Same(active)) return Done($"Nothing to roll back: the active policy is already {active}.");
                    store.Save(RoutePolicy.PreviousKey, active);
                    store.Save(RoutePolicy.StoreKey, previous);
                    RouteStats.Current.Policy = previous;
                    return Done($"Rolled back. Routing now uses: {previous}. The learning check at the next start can change it again only if newer results show a better fit; /routing policy rollback swaps back.");
                }
                var last = store.Journal<PolicyGate.Verdict>(RoutePolicy.GateJournal, 1).LastOrDefault();
                return Done($"Learned routing policy: {active}." + (active.Since > DateTimeOffset.MinValue ? $" Promoted {active.Since:MMM d}." : " This is the default; nothing learned has replaced it yet.")
                    + (last is null ? "" : $"\nLast check ({last.At:MMM d}): {last.Reason}") + "\nSaved preferences and hard limits are separate and never changed by learning.");
            }
            case RoutingIntent.Forget:
            {
                var (kept, removed) = RoutingPreferences.Forget(RoutingPrefs(), intent.Task, RoutingChoices());
                if (removed.Length > 0) store.Save(RoutingPreferences.StoreKey, kept);
                return Done(removed.Length == 0 ? $"No saved routing preference matches \"{intent.Task}\". Type /routing prefs to list them."
                    : "Forgot: " + string.Join("; ", removed.Select(p => $"{p.Topic} → {p.Agent}")) + ".");
            }
            case RoutingIntent.Remember:
            {
                if (intent.Target is null) return Done($"AgentDeck has no agent called \"{intent.Asked}\", so nothing was saved.");
                try { store.Save(RoutingPreferences.StoreKey, RoutingPreferences.Save(RoutingPrefs(), intent.Task, intent.Target, DateTimeOffset.Now)); }
                catch (InvalidOperationException ex) { return Done(ex.Message); }
                var now = RoutingBlocker(intent.Target) is { } off ? $" It is not available right now ({off}), so other agents take this work until it is." : "";
                return Done($"Saved: {intent.Target} for \"{intent.Task}\". It applies on Smart routing whenever {intent.Target} can do the task; a model you pick or name still wins.{now} /routing forget {intent.Task} removes it.");
            }
            case RoutingIntent.Auto:
                KeepLocal(chat.Id, false);
                AgentPick.SelectedItem = SmartRouting;
                RememberChatChoice(SmartRouting);
                return Done(ProjectStrict ? "Smart routing is on, but this project is still set to local models only. Say \"prefer local\" to allow cloud models again."
                    : "Smart routing is on: AgentDeck picks the model for each task, cloud models included.");
            case RoutingIntent.LocalOnly:
                KeepLocal(chat.Id, true);
                if (AgentPick.SelectedItem is string current && IsCloudPick(ProfileFor(current).Thinker)) AgentPick.SelectedItem = SmartRouting;
                Note("Local models only in this chat: Codex, Claude, Gemini, Grok, other computers and rented GPUs are not used here until you type /routing auto.");
                return intent.Task.Length > 0 ? (false, intent.Task, null, false) : (true, "", null, false);
        }
        if (intent.Target is null && intent.Action != RoutingIntent.Review)
            return Done(intent.Asked is { } asked
                ? $"AgentDeck has no agent called \"{asked}\". Use a name from the agent list, for example /{intent.Action} codex."
                : $"Name the agent, for example /{intent.Action} codex.");
        if (intent.Target is { } named && RoutingBlocker(named) is { } blocker) return Done(blocker);
        switch (intent.Action)
        {
            case RoutingIntent.Switch:
                AgentPick.SelectedItem = intent.Target;
                RememberChatChoice(intent.Target!);
                return Done($"Switched to {intent.Target}. It answers from here on; type /routing auto to go back to Smart routing.");
            case RoutingIntent.Review:
            {
                var answer = entries.LastOrDefault(e => e.Author != "You" && e.Text.Trim().Length > 0);
                if (answer is null) return Done("There is no answer to review yet.");
                var criteria = RoutingIntent.MeansCurrentTask(intent.Task) ? "" : $"\nAlso check: {intent.Task}";
                var review = "Review the answer below as an independent reviewer. Do not redo the work and do not change any files. " +
                    "List concrete problems (wrong facts, bugs, missing steps, unverified claims) with the fix for each, then a one-line verdict." + criteria +
                    $"\n\nOriginal request:\n{LastAsk() ?? "(not available)"}\n\nAnswer by {answer.Author}:\n{answer.Text}";
                return (false, review, intent.Target, true);
            }
            default:
            {
                var task = RoutingIntent.MeansCurrentTask(intent.Task) ? LastAsk() : intent.Task;
                if (string.IsNullOrWhiteSpace(task)) return Done($"Tell {intent.Target} what to do, for example /delegate {intent.Target} fix the failing test.");
                return (false, task, intent.Target, false);
            }
        }
    }
}
