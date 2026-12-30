using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// The phone app's other tabs: agents, routines, usage and settings. MainWindow.Phone.cs has chats and the routes.
public partial class MainWindow
{
    private sealed record PhoneSetting(string Name, string Label, string Help = "", string[]? Options = null);

    /// <summary>The settings the phone shows, in the PC's own groups. Anything not here is changed on the PC only (PhonePcOnly).</summary>
    private static readonly (string Title, PhoneSetting[] Items)[] PhoneSettings =
    [
        ("Providers",
        [
            new("ClaudePaused", "Pause Claude Code"), new("CodexPaused", "Pause Codex"), new("LocalPaused", "Pause local models"),
            new("PreferSubscriptions", "Prefer my subscriptions", "Use the plans you already have before anything billed per use."),
            new("SwitchAtPercent", "Switch agents at this much of a limit", "Percent of a plan limit used.", ["50", "60", "70", "80", "90", "95", "100"]),
            new("ClaudeCreditsOff", "Claude usage credits are off", "On means you confirmed Claude Code cannot spend paid credits."),
            new("GrokTools", "Let Grok Build use AgentDeck's tools"),
        ]),
        ("Local models",
        [
            new("LocalModel", "Default local model"), new("LocalFirstRecovery", "Try another local model before a cloud agent"),
            new("VerifyToolCalls", "Check tool calls on a model's first use"), new("ProbeLocalModels", "Run the longer check too"),
            new("LocalServers", "Local servers", "One address per line."),
        ]),
        ("Routing",
        [
            new("Mode", "Routing mode"), new("ManualAgent", "Agent for manual assignment"), new("PermissionMode", "How agents work", "Applies to new messages."),
            new("Effort", "Effort"), new("OutputStyle", "Answer length"), new("AutoEscalation", "Hand a failed task to a better model"),
            new("MaxFailedAttemptsPerAgent", "Tries per model", "", ["1", "2", "3", "4", "5"]), new("MaxTotalAttempts", "Tries per task, all models", "", ["1", "2", "3", "4", "5", "6", "7", "8"]),
            new("ObjectiveConcurrency", "Parallel tasks", "", ["1", "2", "3", "4"]), new("AutoSkills", "Use matching skills automatically"),
            new("CodeMode", "Code mode"), new("JevRouting", "Let Jev judge task difficulty", "Sends the start of each prompt to TypeSafe."),
            new("JevPrivacy", "Jev: ask before private data goes to the cloud", "Needs Jev difficulty routing on."), new("JevScreen", "Jev: screen pages for hidden instructions"),
        ]),
        ("Computer and browser",
        [
            new("ComputerUse", "Computer use"), new("BrowserControl", "Let agents control the Browser tab"),
            new("BrowserAccess", "Let agents use my own browser", "Restart AgentDeck on your PC after changing this."),
            new("TrustedDownloadSites", "Sites agents may download from", "One site per line. Downloads from these are not asked about."), new("SearxngUrl", "SearXNG address"),
        ]),
        ("Look and name", [new("Theme", "Theme"), new("UserName", "Your name"), new("UserBubble", "My message color", "Like #2F80FF. Blank follows the theme."), new("AgentBubble", "Agent message color", "Blank follows the theme.")]),
        ("Watts", [new("Jarvis", "Watts on this PC"), new("JarvisVoice", "Voice"), new("JarvisShare", "Share this PC's voice with my other PCs"), new("GodsEye", "Gods Eye View globe"), new("WorldMonitor", "World Monitor")]),
        ("Second brain and updates", [new("BrainSearch", "Second brain search"), new("CaptureChats", "Save chats to the second brain"), new("TestLessons", "Test lessons before agents share them"), new("UpdateNotify", "Tell me about new builds")]),
    ];

    /// <summary>Settings an agent may change with an approval card but the phone leaves to the PC: folders, voice files, proxies that can hold a password, and how the PC's own window, desktop control and Watts behave.</summary>
    internal static readonly string[] PhonePcOnly = ["LibraryPath", "OffModels", "JarvisEngine", "JarvisServer", "JarvisClip", "JarvisClipText", "SeoProxies",
        "DesktopEngine", "JevPressCheck", "WattsCompact", "WattsBareWake", "WattsStay", "WattsSize", "WattsTop", "WattsBubbles", "VoicePackDir"];
    internal static string[] PhoneSettingNames => [.. PhoneSettings.SelectMany(g => g.Items).Select(i => i.Name)];

    private static readonly Dictionary<string, string> PhoneOptionNames = new()
    {
        ["ComputerUse risky"] = "Ask before risky steps", ["ComputerUse ask"] = "Ask for each app", ["ComputerUse always"] = "Never ask", ["ComputerUse never"] = "Off",
        ["ManualAgent Claude"] = "Claude Code", ["ManualAgent Ollama"] = "Local model",
        ["JarvisVoice bm_george"] = "George", ["JarvisVoice bm_lewis"] = "Lewis", ["JarvisVoice bm_daniel"] = "Daniel", ["JarvisVoice bm_fable"] = "Fable",
    };

    // asks: how many cards wait for an answer, so every tab can say so.
    private string PhoneData(object data) => JsonSerializer.Serialize(new { pc = Environment.MachineName, asks = PhoneAsks().Length, data });

    internal string PhoneSettingsPage()
    {
        var choices = SettingChoices();
        return PhoneData(new
        {
            groups = PhoneSettings.Select(g => new
            {
                title = g.Title,
                items = g.Items.Select(i =>
                {
                    var property = typeof(Settings).GetProperty(i.Name)!;
                    var value = property.GetValue(settings);
                    var text = value switch { null => "", bool b => b ? "true" : "false", string[] list => string.Join('\n', list), _ => value.ToString() ?? "" };
                    var options = i.Name == nameof(Settings.LocalModel)
                        ? roster.Models.Where(m => m.Source == "local" || m.Id == text).Select(m => (m.Id, m.Label)).Prepend(("", "Automatic")).ToArray()
                        : (i.Options ?? choices.GetValueOrDefault(i.Name) ?? (property.PropertyType.IsEnum ? Enum.GetNames(property.PropertyType) : [])).Select(o => (o, PhoneOptionNames.GetValueOrDefault(i.Name + " " + o, o))).ToArray();
                    if (options.Length > 0 && !options.Any(o => o.Item1 == text)) options = [.. options, (text, text)]; // a value set on the PC outside these steps
                    return new
                    {
                        name = i.Name, label = i.Label, help = i.Help, value = text,
                        kind = property.PropertyType == typeof(bool) ? "switch" : options.Length > 0 ? "choice" : property.PropertyType == typeof(string[]) ? "list" : "text",
                        options = options.Select(o => new { value = o.Item1, label = o.Item2 }),
                    };
                }),
            }),
            connections = connectors.Select(c => new { name = c.Name ?? Connectors.All.FirstOrDefault(d => d.Id == c.Id)?.Name ?? c.Id, on = c.On }),
            version = BuildInfo.Version,
        });
    }

    /// <summary>One change from the phone, by the rules of settings_update. Returns why it was not made, or "". One that holds agents back less is made on the PC.</summary>
    internal string PhoneChangeSetting(string? name, string? value)
    {
        if (PhoneSettings.SelectMany(g => g.Items).FirstOrDefault(i => i.Name == name) is not { } item) return "Change that one on your PC.";
        if (item.Options is { } steps && !steps.Contains(value)) return "Pick one of the choices.";
        var (next, change, _, error) = ChangeSetting(settings, name, value, "set");
        if (error is not null) return char.ToUpperInvariant(error[0]) + error[1..].Replace(item.Name, item.Label);
        if (change.Length == 0) return "";
        if (Looser(item.Name, settings, next!)) return OnlyStricter;
        ApplySettings(next!, change);
        Log("A setting was changed from the phone");
        return "";
    }

    internal string PhoneAgentsPage() => PhoneData(agentProfiles.Where(a => !a.Archived).Select(a => new { id = a.Id, name = a.Name, role = Cap(a.Role, 200), model = Stack(a), chat = AgentConversation(a)?.Id }));

    /// <summary>Opens the agent's own chat, as a click on it in the PC's sidebar does.</summary>
    private (string? Id, string Status) PhoneAgentChat(string? id)
    {
        if (agentProfiles.FirstOrDefault(a => a.Id == id && !a.Archived) is not { } agent) return (null, "That agent is no longer on your PC.");
        return OpenAgentConversation(agent) && project is { } chat && PhoneChat(chat.Id) is not null ? (chat.Id, "") : (null, "Your PC is busy in the open chat. Try again when it finishes.");
    }

    /// <summary>A chat's name on the phone: an agent's chat that has no title yet goes by the agent.</summary>
    private string PhoneName(Project chat) => chat.SidebarTitle is "New chat" && chat.Agents is [var only] && agentProfiles.FirstOrDefault(a => a.Id == only) is { } agent ? agent.Name : chat.SidebarTitle;

    // A routine in a hidden or archived chat stays on the PC, like the chat.
    private Routine? PhoneRoutine(string? id) => routines.FirstOrDefault(r => r.Id == id && !HiddenRoutine(r) && PhoneChat(r.ProjectId) is not null);

    internal string PhoneRoutinesPage() => PhoneData(new
    {
        chats = projects.Where(p => PhoneChat(p.Id) is not null && !Blank(p)).Select(p => new { id = p.Id, name = PhoneName(p) }),
        routines = routines.Where(r => PhoneRoutine(r.Id) is not null).OrderByDescending(r => r.On).ThenBy(r => r.NextRun ?? DateTimeOffset.MaxValue).Select(r => new
        {
            id = r.Id, title = r.Title, prompt = r.Prompt, on = r.On, schedule = r.Schedule, next = r.On || r.RunOnce ? r.NextRun : null, status = r.LastStatus, result = r.LastResult, last = r.LastRun,
            once = r.Once is not null, time = r.Time, every = r.EveryMinutes, days = r.Days is { Length: > 0 } days ? days.Select(d => d.ToString()) : r.WeekdaysOnly ? ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"] : [],
            chatName = PhoneName(PhoneChat(r.ProjectId)!), agent = agentProfiles.FirstOrDefault(a => a.Id == r.AgentId)?.Name ?? SmartRouting,
        }),
    });

    internal string PhoneRoutineAction(string? id, string? action, JsonObject args)
    {
        if (args["prompt"]?.GetValue<string>() is { } words && TaskNeeds.Analyze(TextSafety.Clean(words), null, false).SkipDownloadReview)
            return "A routine from the phone cannot save files without review. Leave that out, or change it on the PC.";
        args.Remove("agent"); // who runs it is picked on the PC
        try
        {
            if (action == "create")
            {
                if (PhoneChat(args["chat"]?.GetValue<string>()) is not { } chat) return "Pick a chat for it to run in.";
                SaveRoutine(ParseRoutine(args, chat.Id));
            }
            else
            {
                if (PhoneRoutine(id) is not { } routine) return "That routine is no longer on your PC.";
                SaveRoutine(action switch
                {
                    "edit" => ParseRoutine(args, routine.ProjectId!, routine with { WeekdaysOnly = false }), // the phone sends the days themselves
                    "pause" => routine with { On = false },
                    "resume" => routine with { On = true, NextRun = routine.Next(DateTimeOffset.Now) },
                    "run_now" => routine with { RunOnce = true, NextRun = DateTimeOffset.Now, LastStatus = "Starting" },
                    _ => throw new InvalidOperationException("Unknown action."),
                });
            }
            RefreshOverview();
            return "";
        }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    private readonly SystemPulse phonePulse = new();
    internal string PhoneUsagePage()
    {
        _ = RefreshClaudeLimitsAsync(); // at most once a minute
        var week = DateTimeOffset.Now.AddDays(-7);
        object Row(string name, string state, Agent agent, IEnumerable<LimitWindow> windows)
        {
            var recent = usage.Where(x => x.Agent == agent && x.At >= week).ToArray();
            return new
            {
                name, state, requests = recent.Length, input = Compact(recent.Sum(x => (long)(x.Input ?? 0))), output = Compact(recent.Sum(x => (long)(x.Output ?? 0))),
                windows = windows.Where(Current).OrderBy(w => w.Label).Select(w => new { label = w.Label, used = w.UsedPercent, reset = w.ResetsAt, status = w.Status }),
            };
        }
        var pulse = phonePulse.Sample();
        return PhoneData(new
        {
            agents = new[]
            {
                Row("Claude", settings.ClaudePaused ? "Paused" : "", Agent.Claude, ClaudeClient.Limits.Values),
                Row("Codex", settings.CodexPaused ? "Paused" : "", Agent.Codex, codexUsage?.Windows ?? []),
                Row("Local models", settings.LocalPaused ? "Paused" : localModelCount is int n ? $"{n} installed" : "", Agent.Ollama, []),
            },
            pc = new { cpu = pulse.Cpu, memory = pulse.MemoryUsedGb, memoryTotal = pulse.MemoryTotalGb, disk = pulse.DiskFreeGb, diskTotal = pulse.DiskTotalGb, up = pulse.Uptime },
        });
    }
}
