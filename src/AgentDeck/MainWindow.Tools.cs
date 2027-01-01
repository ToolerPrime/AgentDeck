using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private WorkspaceSession? workspaceSession;
    /// <summary>Which server a Codex tool request may reach at all, before any approval card. Connector and Chrome tools do not pass
    /// WorkspaceSession.CallAsync, so a read-only agent gets none of them, whatever the approval setting. The kit decides, as it does for the servers loaded.</summary>
    internal static bool CodexMayReach(WorkspaceSession session, string server, string tool, bool chrome) =>
        server == DeckTools.Server ? session.Allowed.Contains(tool) :
        session.IsReadOnly?.Invoke() != true &&
        (BrowserTool.WantsApps(session) && !session.CompactMail && (session.ConnectionIds is null || session.ConnectionIds.Contains(server)) && Connectors.CodexIds.Contains(server)
            || session.Needs.Target == ToolTarget.PersonalBrowser && chrome && server == BrowserTool.Server);

    private async Task<bool> CodexMcpApproval(WorkspaceSession owner, JsonElement request, CancellationToken ct)
    {
        if (owner is not { Active: true } session || ct.IsCancellationRequested) return false;
        var server = request.Str("serverName") ?? "";
        var metadata = request.Get("_meta");
        var tool = metadata.Str("tool_name") ?? "";
        if (!CodexMayReach(session, server, tool, settings.BrowserAccess)) return false;
        // Native communication tools review the exact outbound transaction themselves; avoid two dialogs.
        // AgentDeck's own tools ask for approval themselves where one is needed; a second card from Codex left runs waiting unseen.
        if (server == DeckTools.Server) return true;
        return await ConnectorApproval(session, "Codex", server, tool, metadata.Get("tool_params"), ct, reads: ClaudeApproval.AsksItself(server, tool));
    }

    /// <summary>The one gate for a connector, personal browser or globe call that Codex or Claude Code (ClaudeMcpApproval) makes itself. The caller has checked that the session
    /// may reach the server. reads: the server marks the tool read-only; full: the run mode does not ask; always: a card even with Bypass permissions on. Never allow rules come before both, and before Bypass permissions.</summary>
    private async Task<bool> ConnectorApproval(WorkspaceSession session, string agent, string server, string tool, JsonElement parameters, CancellationToken ct, bool reads = false, bool full = false, bool always = false)
    {
        var rules = agentProfiles.FirstOrDefault(a => a.Id == session.AgentId)?.BlockRules ?? [];
        if (Approvals.Blocked(rules, server + " " + Connectors.NameOf(server) + " " + tool, parameters))
        {
            if (!session.Unattended) ComposerStatus.Text = $"Not run: {tool} matches one of this agent's Never allow rules.";
            session.Refused(); // no card shows it
            return false;
        }
        if (ct.IsCancellationRequested) return false;
        if (reads || full && rules.Length == 0) return true; // rules are plain words: with any set, an action they do not clearly cover is shown, not assumed fine
        var gmail = session.Needs.RequiredApps.Contains("Gmail", StringComparer.OrdinalIgnoreCase)
            ? GmailRead.Parse(server, tool, parameters) : null;
        var step = server != DeckTools.Server ? ToolProgress.Connector(server, tool, parameters) : null;
        if (gmail is not null && session.CanReadGmail(gmail))
        {
            if (step is not null) Track(session.ProjectId, step);
            return true;
        }
        var details = new JsonObject { ["task"] = session.Goal, ["project"] = session.ProjectId, ["server"] = server, ["tool"] = tool,
            ["arguments"] = parameters.ValueKind == JsonValueKind.Object ? JsonNode.Parse(parameters.GetRawText()) : null };
        var title = gmail is null ? agent + " tool request" : "Read Gmail";
        if (step is not null) Track(session.ProjectId, new(step.Brand, "Waiting for approval"));
        Notify(NotifyEvent.Calling, gmail is null ? agent + " requests approval for " + tool : "Allow Gmail search and thread reading?");
        var grant = false;
        var ok = await ReviewToolAction(title, gmail is null
            ? agent + " requests approval to run " + tool + ". Review this action before allowing it once."
            : "Allow this search once, or let this task search Gmail and read threads through this connection until it finishes. Sending and changing mail still require separate permission.",
            details, ct, gmail is null ? null : () => grant = true, always: always || rules.Length > 0, phone: gmail is not null || LooksOnly(server, tool));
        if (!session.Active || ct.IsCancellationRequested || session.Stop.IsCancellationRequested) return false;
        if (ok && grant && gmail is not null) session.AllowGmailReads(gmail);
        if (step is not null) Track(session.ProjectId, ok ? step : new(step.Brand, "Permission declined"));
        return ok;
    }
    // Going by its name, whether a connector's tool only looks something up. One whose name does not say so could send, buy, share or change something, so only this PC may allow it.
    private static readonly string[] Looks = ["get", "list", "search", "find", "fetch", "read", "lookup", "view", "describe", "count"],
        Changes = ["and", "or", "then", "add", "create", "update", "upsert", "write", "save", "send", "delete", "remove", "replace", "move", "mark", "execute", "buy", "pay",
            "access", "share", "shared", "sharing", "shareable", "post", "publish", "cancel", "reset", "set"];
    internal static bool LooksOnly(string server, string tool)
    {
        var words = System.Text.RegularExpressions.Regex.Matches(tool, "[A-Z]+(?![a-z])|[A-Z]?[a-z]+").Select(m => m.Value.ToLowerInvariant()).ToArray();
        return server != BrowserTool.Server && Looks.Contains(words.FirstOrDefault()) && !words.Any(Changes.Contains);
    }

    internal static bool NeedsDecisionText(JsonElement question) => !question.True("isSecret") &&
        (question.True("isOther") || !question.Get("options").Items().Any(o => !string.IsNullOrWhiteSpace(o.Str("label"))));

    private JsonElement CodexUserInput(WorkspaceSession owner, JsonElement request, CancellationToken ct)
    {
        var answers = new Dictionary<string, object>();
        if (owner is not { Active: true, Unattended: false } session || ct.IsCancellationRequested) return JsonSerializer.SerializeToElement(new { answers }); // an unattended run asks with cards: CodexCardInputAsync
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Over);
        var origin = string.Join(" / ", new[] { projects.FirstOrDefault(p => p.Id == session.ProjectId)?.Name,
            agentProfiles.FirstOrDefault(a => a.Id == session.AgentId)?.Name }.Where(n => !string.IsNullOrWhiteSpace(n)));
        foreach (var question in request.Get("questions").Items())
        {
            if (!session.Active || stop.IsCancellationRequested) { answers.Clear(); break; }
            if (question.True("isSecret") || question.Str("id") is not { Length: > 0 } id) continue;
            var selected = "";
            var body = new StackPanel { Margin = new Thickness(22) };
            if (origin.Length > 0) body.Children.Add(new TextBlock { Text = origin, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            var goal = TextSafety.Clean(session.Goal);
            body.Children.Add(new TextBlock { Text = "Current task: " + goal[..Math.Min(500, goal.Length)], TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 12) });
            body.Children.Add(new TextBlock { Text = TextSafety.Clean(question.Str("question") ?? "Codex needs your decision."), TextWrapping = TextWrapping.Wrap, MaxHeight = 240, FontSize = 15 });
            var dialog = new Window { Owner = LiveOwner(this), Title = "AgentDeck · Codex decision", Width = 500, MaxHeight = 700, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Background = (Brush)FindResource("Panel"), Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            foreach (var option in question.Get("options").Items())
            {
                var label = option.Str("label") ?? "";
                if (string.IsNullOrWhiteSpace(label)) continue;
                var button = new Button { Content = new TextBlock { Text = TextSafety.Clean(label + "\n" + option.Str("description")), TextWrapping = TextWrapping.Wrap }, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 10, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Left };
                button.Click += (_, _) => { selected = label; dialog.Close(); };
                body.Children.Add(button);
            }
            if (NeedsDecisionText(question))
            {
                var own = new TextBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
                System.Windows.Automation.AutomationProperties.SetName(own, "Your own answer");
                var send = new Button { Content = "Send answer", IsEnabled = false, IsDefault = true, Margin = new Thickness(0, 8, 0, 0) };
                own.TextChanged += (_, _) => send.IsEnabled = !string.IsNullOrWhiteSpace(own.Text);
                send.Click += (_, _) => { selected = own.Text.Trim(); dialog.Close(); };
                body.Children.Add(own);
                body.Children.Add(send);
            }
            var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 12, 0, 0), IsCancel = true };
            cancel.Click += (_, _) => dialog.Close(); body.Children.Add(cancel);
            using var cancelled = stop.Token.Register(() => Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
            Notify(NotifyEvent.Calling, "Codex needs your decision");
            var resume = HoldRunClock(session.ProjectId) + OpenAsk(session.ProjectId, "Codex needs your decision"); // the question waits on the person, so its time is not the agent's
            try { dialog.ShowDialog(); }
            finally { resume(); }
            if (!session.Active || stop.IsCancellationRequested || selected.Length == 0) { answers.Clear(); break; }
            answers[id] = new { answers = new[] { selected } };
        }
        return JsonSerializer.SerializeToElement(new { answers });
    }
    private WorkspaceAccess WorkspaceAccessFor(string? root)
    {
        var remote = computeProbes.FirstOrDefault(p => p.Node.Id == store.Load("compute-tool-target", ""))?.Manifest;
        return new WorkspaceAccess(Browser: true, Files: root is not null, Terminal: true, ImageGeneration: store.Load("image-provider", new ImageProvider()).On || CodexImages && !LocalOnly || ComfyFolder is not null,
            Routines: true, PersonalBrowser: settings.BrowserAccess, RemoteComputer: remote is { Browser: true }, Connectors: Connectors.Active.Count > 0, Desktop: settings.ComputerUse != "never");
    }
    private WorkspaceSession? ActiveSession(string? id) => live.Values.Select(c => c.Session).Append(workspaceSession).Concat(stepSessions.Values).FirstOrDefault(s => s is { Active: true } && s.Id == id);
    private async Task<string> SessionTool(string name, JsonObject args, string? session)
    {
        if (ActiveSession(session) is not { } active) return "Error: this task session has ended or is not authorized.";
        RunChat.Value = active.ProjectId; // calls from Codex, Claude and Hermes arrive on a pipe with no chat; results belong to the chat that asked
        unattended.Value = active.Unattended;
        DelegationChain.LocalOnlyRun.Value = active.LocalOnly || IsLocalOnly(active.ProjectId); // and so does its local-only rule: nothing from it goes to Jev
        return await active.CallAsync(name, args, active.Stop);
    }
    // Every tool reply is scrubbed of saved passwords, 2FA keys, API keys and this task's one-time codes before a model reads it (a script could read back a filled box).
    private async Task<string> WorkspaceTool(string name, JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        // The shimmering status line says what the agent is doing right now, not just that it is busy.
        var step = NativeProgress(name, args);
        if (session.InferenceDevice != null)
            step = step with { Label = $"{step.Label}  |  {PrivateRouting.ToolHost(name, session.Needs.Target)}" };
        Track(session.ProjectId, step);
        var run = live.GetValueOrDefault(session.ProjectId);
        var action = run?.Session == session ? run.Checklist.BeginAction(name, step.Label) : null;
        void RefreshActions()
        {
            if (action != null && live.GetValueOrDefault(session.ProjectId) == run && project?.Id == session.ProjectId)
                DrawChecklist(run);
        }
        RefreshActions();
        void Mark(bool ok)
        {
            if (run?.Checklist.FinishAction(action, ok) == true) RefreshActions();
            if (action == null && run?.Session == session && run.Checklist.Update(name, ok ? "done" : "blocked")
                && project?.Id == session.ProjectId) DrawChecklist(run);
        }
        string result;
        try
        {
            result = Vault.Scrub(await WorkspaceToolCore(name, args, session, ct), [.. Vault.Secrets(store), .. session.Codes]);
            Mark(!ct.IsCancellationRequested && !result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
        }
        catch { Mark(false); throw; }
        // Local browser_read screens its page text before AgentDeck's own sign-in hint; a remote PC's page is screened here.
        // What another chat said is labelled as data already, and an ask_user answer is the person's own: neither goes to Jev.
        var reply = name is "agent_list" or "agent_read" or "agent_send" or "agent_start" or "ask_agent" or "post_message" or "read_messages" or "ask_user" or "recall" || name == "browser_read" && session.Needs.Target != ToolTarget.RemoteComputer ? result : await JevScreenAsync(name, result, ct);
        return !ct.IsCancellationRequested && CarriesMail(name, reply, session) ? reply + TakeMail(session.ProjectId, 12500) : reply;
    }

    /// <summary>Jev's injection warning in front of untrusted tool content, when Settings turns it on. Secrets are scrubbed before the text leaves.</summary>
    private async Task<string> JevScreenAsync(string tool, string content, CancellationToken ct)
    {
        if (!settings.JevScreen || !Jev.Ready || DelegationChain.LocalOnlyRun.Value || content.StartsWith(Jev.InjectionWarning, StringComparison.Ordinal)) return content; // a paired PC may have screened it already
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8)); // a slow screen must not stall the agent; no answer means no warning, as before Jev
        return Jev.Flag(content, await Jev.InjectionAsync(tool, Vault.Scrub(content, [.. Vault.Secrets(store), .. WorkspaceSession.Current.Value?.Codes ?? []]), limit.Token));
    }

    internal static string Doing(string tool, JsonObject args)
    {
        string? Arg(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var host = Uri.TryCreate(Arg("url"), UriKind.Absolute, out var url) ? url.Host.Replace("www.", "") : null;
        return tool switch
        {
            "browser_open" => host is null ? "Searching the web" : host.EndsWith("google.com") || host.EndsWith("bing.com") ? "Searching the web" : "Opening " + host,
            "browser_read" => "Reading the page",
            "web_search" => "Searching the web",
            "web_image" => "Inspecting the linked photo",
            "web_read" => host is null ? "Reading a page" : "Reading " + host,
            "browser_run_js" => "Working on the page",
            "browser_elements" => "Looking at the page's buttons",
            "browser_click" => "Clicking on the page",
            "browser_type" => "Typing on the page",
            "browser_screenshot" => "Looking at the page",
            "computer_windows" => "Listing open apps",
            "computer_screenshot" => "Looking at the screen",
            "computer_elements" => "Reading the app's controls",
            "computer_action" => "Using an app",
            "computer_wait" => "Waiting for the app",
            "computer_workflow" => "Running a saved workflow",
            "browser_sign_in" or "browser_ask_login" => "Signing in",
            "browser_download" or "download_file" => host is null ? "Downloading the file" : "Downloading from " + host,
            "nexus_download" => "Downloading a mod from Nexus",
            "release_download" => "Getting the release file",
            "terminal_run" => "Running a command",
            "terminal_read" => "Checking the terminal",
            "files_list" => "Looking through the files",
            "file_read" => Arg("path") is { } path ? "Reading " + System.IO.Path.GetFileName(path) : "Reading a file",
            "image_generate" => "Making the image",
            "video_analyze" => "Analyzing shot timing with REA Video",
            "video_generate" => "Rendering video",
            "seo_harvest" => "Harvesting search data",
            "document_create" => "Writing the document",
            "speech_generate" => "Recording the voice",
            "routine_create" or "routine_update" or "routine_list" => "Setting up the routine",
            "communications" => "Checking messages",
            "email_campaign" => "Preparing the email campaign",
            "email_campaign_status" => "Checking the email campaign",
            "email_suppress" => "Updating the do-not-email list",
            "github_status" or "github_sync" => "Syncing with GitHub",
            "skill_find" => "Searching for skills",
            "skill_install" => "Installing a skill",
            "app_connect" => "Connecting an app",
            "key_request" => "Asking for a key",
            "ask_user" => "Waiting for your answer",
            "recall" => "Looking through earlier messages",
            "agent_list" or "agent_read" => "Checking on other agents",
            "agent_send" => "Messaging another agent",
            "agent_start" => "Working with another agent",
            "ask_agent" => "Asking another agent",
            "post_message" => "Messaging the team",
            "read_messages" => "Reading team messages",
            "browser_hand_off" => "Waiting for you in the browser",
            "settings_list" or "settings_update" => "Changing settings",
            "connector_install" => "Adding a connector",
            _ => "Working",
        };
    }
    private async Task<string> WorkspaceToolCore(string name, JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        if (projects.FirstOrDefault(p => p.Id == session.ProjectId) is not { } owner || owner.Root != session.Root) throw new UnauthorizedAccessException("This chat's project folder changed. Restart the task before using workspace tools.");
        var previous = WorkspaceSession.Current.Value; WorkspaceSession.Current.Value = session;
        var routeTrace = session.Unattended ? null : this.routeTrace; // the route notes are about the message sent on screen
        try
        {
            if (session.Needs.Target == ToolTarget.RemoteComputer && name is "browser_sign_in" or "browser_ask_login") return "Error: saved logins only fill in this PC's own Browser tab, never on another computer.";
            if (session.Needs.Target == ToolTarget.RemoteComputer && name.StartsWith("browser_", StringComparison.Ordinal))
                return await RemoteWorkspaceTool(name, args, session, ct);
            if (GoingDark.NetworkRefusal(settings, name, GoingDark.VpnUp) is { } refused) return "Error: " + refused;
            if (GoingDark.TorBypass(settings, name) is { } bypass) return "Error: " + bypass;
            if (session.DrivesOwnBrowser && name.StartsWith("browser_", StringComparison.Ordinal) && name != "browser_ask_login") return await OwnBrowserToolAsync(name, args, session, ct);
            // Changes to routines and agents outlive the run, so they ask too when nobody watches it, and so does a routine nobody asked for.
            // One follow-up in this chat does not: it runs once and asks for its own changes. Read first, so a call with a mistake in it is not shown to the person.
            var unasked = !session.Needs.Routines && (name == "routine_update" || name == "routine_create" && ParseRoutine(args, session.ProjectId).Once is null);
            if ((session.Unattended ? name is "routine_create" or "routine_update" or "agent_update" or "agent_add_skill" or "agent_connect" : unasked) &&
                !await ReviewToolAction("Change your routines or agents?", session.Unattended ? "A background run wants to make this change, and it stays after the run. Allow it?" : "The agent wants to set up or change a routine you did not ask for, and it stays after this answer. Allow it?", args, ct)) return "Error: the person declined this change, so nothing was changed.";
            switch (name)
            {
                case "communications": return await CommunicationTool(args, session, ct);
                case "email_campaign" or "email_campaign_status" or "email_suppress": return await CampaignTool(name, args, session, ct);
                case "browser_ask_login": return await AskLoginAsync(args, session, ct);
                case "ask_user": return await AskUserToolAsync(args, session, ct);
                case "browser_hand_off": return await HandOffBrowserAsync(args, ct);
                case "settings_list" or "settings_update": return await SettingsToolAsync(name, args);
                case "brain_search":
                    if (!GoingDark.Effective(settings).BrainSearch || !connectors.Any(c => c.Id == "brain" && c.On)
                        || session.ConnectionIds is { } ids && !ids.Contains("brain"))
                        return "Error: enable Second Brain search and allow its connector for this agent.";
                    return await BrainConnector.SearchAsync(args["query"]?.ToString(), ct);
                case "recall": return await RecallToolAsync(args, session);
                case "app_connect": return await AppConnectToolAsync(args, ct);
                case "key_request": return await KeyRequestToolAsync(args, session, ct);
                case "files_list":
                {
                    var root = session.Root ?? throw new InvalidOperationException("No project folder was selected.");
                    var folder = Path.GetFullPath(Path.Combine(root, args["folder"]?.GetValue<string>() ?? "."));
                    var relative = Path.GetRelativePath(root, folder);
                    if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || !CapabilityRegistry.SafePath(folder)) throw new UnauthorizedAccessException("Choose a direct path inside this task's project.");
                    AgentActivity.Report(ActivityKind.File, relative);
                    if (!session.Unattended) ShowTool("Files"); // the side panel stays on what the person is looking at
                    return string.Join('\n', Directory.EnumerateFileSystemEntries(folder).Where(p => !Path.GetFileName(p).StartsWith('.') && !Path.GetFileName(p).Contains("secret", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(p).Contains("credential", StringComparison.OrdinalIgnoreCase)).Take(200).Select(p => Path.GetRelativePath(root, p) + (Directory.Exists(p) ? "/" : "")));
                }
                case "file_read":
                {
                    var root = session.Root ?? throw new InvalidOperationException("No project folder was selected.");
                    var path = ProjectFiles.VerifyTextFile(root, Path.Combine(root, args["path"]?.GetValue<string>() ?? ""));
                    AgentActivity.Report(ActivityKind.File, Path.GetRelativePath(root, path)); if (!session.Unattended) { ShowTool("Files"); OpenFile(path); }
                    return await File.ReadAllTextAsync(path, ct);
                }
                case "gmail_lookup":
                    return await CompactLookupAsync(session, args, ct);
                case "web_image":
                    try { return await WebSearch.ReadImageAsync(args["url"]?.ToString() ?? "", ct); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
                    { return "Error: Could not view this link as a public HTTPS JPEG or PNG up to 2 MB. Report unverified."; }
                case "browser_screenshot":
                {
                    return await CaptureBrowserToolAsync(false);
                }
                case "agent_update" or "agent_add_skill" or "agent_connect": return AgentManagementTool(name, args);
                case "agent_list" or "agent_read" or "agent_send" or "agent_start" or "ask_agent": return await AgentTeamToolAsync(name, args, session, ct);
                case "post_message" or "read_messages": return RunMailTool(name, args, session);
                case "skill_find":
                {
                    var query = args["query"]?.GetValue<string>()?.Trim() ?? "";
                    if (query.Length < 2) throw new InvalidOperationException("Say what the skill should do.");
                    return await StoreCatalog.FindOpenSkillsAsync(query, ct);
                }
                case "skill_install":
                {
                    var query = args["query"]?.GetValue<string>()?.Trim() ?? "";
                    if (query.Length < 2) throw new InvalidOperationException("Say what the skill should do.");
                    if (StoreCatalog.OpenSkill(query) is var (repo, skill))
                    {
                        if (session.Permission != "Full" && !await ReviewToolAction("Install a skill", $"Install the skill {skill} from github.com/{repo}? Skills are instructions and scripts every agent can use.", args, ct, persistent: true))
                            return "Error: the user declined installing " + skill + ".";
                        var at = await StoreCatalog.InstallOpenSkillAsync(repo, skill, ct);
                        AgentActivity.Report(ActivityKind.Skill, skill);
                        return $"Installed {skill} from {repo}\n{at}";
                    }
                    var found = (await StoreCatalog.SkillsAsync("All time", "All", query, ct, 10)).OrderByDescending(s => s.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ThenByDescending(s => s.Count).FirstOrDefault()
                        ?? throw new InvalidOperationException("No skill on ClawHub matches " + query + ".");
                    if (session.Permission != "Full" && !await ReviewToolAction("Install a skill", $"Install the skill {found.Name} by {found.Publisher} from ClawHub ({found.Count:N0} downloads)? Skills are instructions and scripts every agent can use.", args, ct, persistent: true))
                        return "Error: the user declined installing " + found.Name + ".";
                    var installed = await StoreCatalog.InstallSkillAsync(found, StoreCatalog.SkillRoots(), ct);
                    AgentActivity.Report(ActivityKind.Skill, found.Name);
                    return $"Installed {found.Name} by {found.Publisher}: {found.Summary}\n{installed}";
                }
                case "connector_install":
                {
                    var query = args["query"]?.GetValue<string>()?.Trim() ?? "";
                    if (query.Length < 2) throw new InvalidOperationException("Say which app or service the connector is for.");
                    var found = (await StoreCatalog.ConnectorsAsync("All time", query, ct, 10)).OrderByDescending(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ThenByDescending(c => c.Official).ThenByDescending(c => c.Count).FirstOrDefault()
                        ?? throw new InvalidOperationException("No hosted MCP server in the Store matches " + query + ". Try one or two words, or browse for its setup page.");
                    var url = await StoreCatalog.McpUrlAsync(found, ct);
                    if (session.Permission != "Full" && !await ReviewToolAction("Add a connector", $"Add the connector {found.Name} ({found.Publisher}) at {new Uri(url).Host}? Your agents can then call its tools.", args, ct, persistent: true))
                        return "Error: the user declined adding " + found.Name + ".";
                    var id = AddStoreConnector(found, url);
                    AgentActivity.Report(ActivityKind.Skill, found.Name);
                    return $"Added the connector {found.Name} ({found.Publisher}), on for every agent: {found.Summary}\nIf it asks for a sign-in, open Connectors and press Sign in next to {found.Name} (id {id}). Its tools are available from the next message.";
                }
                case "github_status" or "github_sync":
                {
                    // Nothing linked yet: connect the chat's own folder now instead of sending the user to the GitHub panel.
                    GitHubLink? Linked() => session.Unattended ? GitLinks.FirstOrDefault(r => r.Id == owner.Repository) : ChatRepository; // a background run has its own chat's repository, not that of the chat on screen
                    var link = session.Repository ?? Linked();
                    if (link is null && session.Unattended) return "Error: no repository is linked to this chat. The person can link one in the GitHub panel.";
                    if (link is null) { var (found, note) = await ConnectChatGitAsync(ct); link = found ?? throw new InvalidOperationException(note); }
                    if (Linked() != link) throw new UnauthorizedAccessException("The repository or account changed. Start a new task before syncing.");
                    if (link.Folder != session.Root) throw new UnauthorizedAccessException("This task is outside the linked repository.");
                    if (name == "github_status") return JsonSerializer.Serialize(await GitHubSync.State(link, ct));
                    var action = args["action"]?.GetValue<string>() ?? "";
                    if (action is not ("fetch" or "pull" or "push")) throw new InvalidOperationException("Choose fetch, pull or push.");
                    var afterFix = action == "push" && ChecksMemory(link.Id).FixFrom is not null; // a push after Fix it asks even in Full mode
                    if (PushNeedsCard(action, session.Permission, afterFix) && !await ReviewToolAction("GitHub " + action, $"{action} {link.Repo} with account {link.Account} in {link.Folder}", args, ct, always: afterFix, phone: action == "pull")) return "Error: GitHub action was declined."; // a push sends work out, so only this PC may allow it
                    var account = GitAccounts.FirstOrDefault(a => a.Login == link.Account) ?? throw new InvalidOperationException("Reconnect the repository's GitHub account first.");
                    AgentActivity.Report(ActivityKind.File, "GitHub " + action + " · " + link.Repo);
                    var state = await GitHubSync.Sync(link, account, action, ct); RefreshOverview();
                    if (action == "push") { SaveChecksMemory(link.Id, ChecksMemory(link.Id) with { FixFrom = null }); _ = WatchChecksAsync(link); }
                    return JsonSerializer.Serialize(state);
                }
                case "download_file":
                {
                    if (!Uri.TryCreate(args["url"]?.GetValue<string>(), UriKind.Absolute, out var link)) return "Error: url must be a full http(s) link.";
                    var folder = NativeTools.DownloadFolder(session.Root);
                    // The shared gate: "Always allow" covers the whole site, and agent rules and auto review apply.
                    var site = DownloadSite(link.AbsoluteUri);
                    if (!Unreviewed(session) && !TrustedSite(site, settings.TrustedDownloadSites) && await ApproveAsync($"Download from {link.Host}?", $"{args["file_name"]?.GetValue<string>() ?? Path.GetFileName(link.LocalPath)} to {folder}. It is saved only, never opened or run.", session.Permission != "Full", also: site.Length == 0 ? null : ("Always allow from " + site, () => TrustDownloads(site)), phone: true,
                        shown: NativeTools.DownloadCard(link, args["file_name"]?.GetValue<string>(), folder)) is { Ok: false } no) return no.Why;
                    AgentActivity.Report(ActivityKind.File, "Download · " + link.Host);
                    try
                    {
                        var saved = await NativeTools.DownloadAsync(link, folder, line => Dispatcher.InvokeAsync(() => ExecutionStatus.Text = line), ct, args["file_name"]?.GetValue<string>(), args["sha256"]?.GetValue<string>(), owner: session.Id);
                        session.RecordDownload(saved);
                        routeTrace?.Ok("File downloaded and verified by AgentDeck: " + Path.GetFileName(saved.Path));
                        return saved.Describe();
                    }
                    catch (Exception ex) when (ex is DownloadVerificationException or System.Net.Http.HttpRequestException or IOException or InvalidOperationException)
                    {
                        routeTrace?.Fail("Download not accepted: " + ex.Message);
                        return "Error: " + TextSafety.Clean(ex.Message);
                    }
                }
                case "nexus_download":
                {
                    var mod = args["mod"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(mod)) return "Error: give mod, a Nexus mod id or mod page URL.";
                    var key = Vault.Key("NEXUS_API_KEY");
                    if (string.IsNullOrWhiteSpace(key)) return "Error: no NEXUS_API_KEY saved. Add the user's Nexus API key in Settings, Keys and logins (name it NEXUS_API_KEY); get it at nexusmods.com/users/myaccount?tab=api.";
                    NexusApi.NexusFile resolved;
                    var into = args["folder"]?.GetValue<string>() ?? "";
                    if (into.Length > 0 && !AssetRequest.SafeFolder(into)) return "Error: folder must be a plain folder name inside the download folder.";
                    try { resolved = await NexusApi.ResolveAsync(mod, args["game"]?.GetValue<string>(), args["file"]?.ToString(), key, ct, args["version"]?.GetValue<string>(), args["file_name"]?.GetValue<string>()); }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or InvalidOperationException or TaskCanceledException)
                    {
                        routeTrace?.Fail("Nexus lookup failed: " + ex.Message);
                        return "Error: " + TextSafety.Clean(ex.Message);
                    }
                    var folder = Path.Combine(NativeTools.DownloadFolder(session.Root), into);
                    var site = DownloadSite(resolved.Uri.AbsoluteUri);
                    if (!Unreviewed(session) && !TrustedSite(site, settings.TrustedDownloadSites) && await ApproveAsync($"Download {resolved.FileName} from {resolved.Uri.Host}?", $"{resolved.FileName}{(resolved.Version.Length > 0 ? " (" + resolved.Version + ")" : "")} to {folder}. It is saved only, never opened or run.", session.Permission != "Full", also: site.Length == 0 ? null : ("Always allow from " + site, () => TrustDownloads(site)), phone: true) is { Ok: false } no) return no.Why;
                    AgentActivity.Report(ActivityKind.File, "Nexus download · " + resolved.FileName);
                    try
                    {
                        // Nexus lists the file's size: checked before the file takes its name, so nothing is moved into place and then deleted.
                        var saved = await NativeTools.DownloadAsync(resolved.Uri, folder, line => Dispatcher.InvokeAsync(() => ExecutionStatus.Text = line), ct, resolved.FileName, null, expectedBytes: resolved.Bytes, owner: session.Id);
                        session.RecordDownload(saved);
                        routeTrace?.Ok("Nexus file downloaded and verified by AgentDeck: " + Path.GetFileName(saved.Path));
                        return saved.Describe() + $" Nexus file id {resolved.FileId}{(resolved.Version.Length > 0 ? ", version " + resolved.Version : "")}.{resolved.Note}";
                    }
                    catch (Exception ex) when (ex is DownloadVerificationException or System.Net.Http.HttpRequestException or IOException or InvalidOperationException)
                    {
                        routeTrace?.Fail("Nexus download not accepted: " + ex.Message);
                        return "Error: " + TextSafety.Clean(ex.Message);
                    }
                }
                case "release_download":
                {
                    string Text(string key) => args[key]?.GetValue<string>()?.Trim() ?? "";
                    var request = new AssetRequest(Text("source"), Text("release"), Text("platform"), Text("file_name"), Text("folder"), Text("sha256"));
                    if (request.Problem() is { } wrong) return "Error: " + wrong;
                    // A release names its file: the task is done only with that file (and its checksum, when one is given), not with any file.
                    session.Expect(new ArtifactExpectation(request.FileName, request.Sha256.Length > 0 ? request.Sha256 : null));
                    var stale = store.Load<HashSet<string>>("workflow-stale", []);
                    var workflow = AssetWorkflows.For(new Uri(request.Source), LocalSkills.Workflows(), stale);
                    // Each step goes back through the session, so it is scoped, counted and approved like the agent's own call.
                    var outcome = await AssetWorkflows.RunAsync(workflow, request, session.CallAsync, () => session.Downloads, ct);
                    if (outcome.End == WorkflowEnd.Stale && workflow.Id != "builtin")
                    {
                        // Remembered by content hash: a corrected workflow has a new one and is used again at once.
                        stale.Add(workflow.Id); store.Save("workflow-stale", stale);
                        Log($"Workflow {workflow.Name} no longer fits its site and is set aside until it is updated");
                    }
                    return outcome.Text;
                }
                case "image_generate": return await GenerateImageForTask(args, session, ct);
                case "video_analyze": return await session.ReferenceVideo!.AnalyzeAsync(ct);
                case "video_generate": { var made = await GenerateVideoForTask(args, session, ct); session.VideoAttached = true; return made; }
                case "seo_harvest":
                    AgentActivity.Report(ActivityKind.Browser, "SEO " + (args["action"]?.ToString() ?? "harvest"));
                    try { return await SeoHarvest.RunAsync(args, settings.SeoProxies ?? [], ct); }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or InvalidOperationException or System.Net.Sockets.SocketException or TaskCanceledException && !ct.IsCancellationRequested)
                    { return "Error: " + TextSafety.Clean(ex.Message) + " Use browser_open for pages that need scripts."; }
                case "document_create": return await CreateDocumentAsync(args, ct);
                case "speech_generate": return await SpeakForTask(args, session, ct);
                case "routine_create" or "routine_list" or "routine_update": return RoutineTool(name, args);
                case "mesh_list_nodes" or "mesh_find_best_agent": return await MeshTool(name, args);
                default: return await AgentTool(name, args, ct);
            }
        }
        finally { WorkspaceSession.Current.Value = previous; }
    }

    private async Task<string> CaptureBrowserToolAsync(bool remote)
    {
        var web = await OpenBrowserForAgentAsync();
        var folder = Path.Combine(data, "browser-shots"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
        await using (var file = File.Create(path)) await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, file);
        AgentActivity.Report(ActivityKind.Browser, "Captured current page");
        if (remote) return JsonSerializer.Serialize(new { image = Convert.ToBase64String(await File.ReadAllBytesAsync(path)) });
        if (WorkspaceSession.Current.Value is { } session) session.CapturedImage = path;
        AddCapturedImage(path, WorkspaceSession.Current.Value, "Browser screenshot");
        return JsonSerializer.Serialize(new { path });
    }

    private void AddCapturedImage(string path, WorkspaceSession? owner, string title)
    {
        var image = new System.Windows.Media.Imaging.BitmapImage(new Uri(path));
        var entry = new Entry(title, "", [new Attachment(Path.GetFileName(path), path, new FileInfo(path).Length, image.PixelWidth, image.PixelHeight)]);
        if (owner is not null && owner.ProjectId != project?.Id)
        {
            if (live.TryGetValue(owner.ProjectId, out var chat) && chat.Session == owner)
            {
                chat.Entries.Add(Stamp(entry));
                store.Save($"entries:{owner.ProjectId}", chat.Entries);
            }
            return;
        }
        AddEntry(entry);
    }
}
