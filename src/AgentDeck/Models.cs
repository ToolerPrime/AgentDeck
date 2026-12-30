namespace AgentDeck;

internal sealed record Project(string Id, string Name, string? Root, string Profile, string? Validation = null, string[]? Agents = null, string? Team = null, string? Background = null, string? Repository = null, bool Archived = false, string? Parent = null, string[]? Tags = null, bool Hidden = false)
{
    public string? ProjectName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string SidebarTitle => ProjectName ?? ShownName;
    // A chat is named by its first message; until there is one it is a new chat, never a date.
    [System.Text.Json.Serialization.JsonIgnore] public string ShownName => IsDated ? "New chat" : Name;
    [System.Text.Json.Serialization.JsonIgnore] public bool IsDated => System.Text.RegularExpressions.Regex.IsMatch(Name, @"^Chat [A-Z][a-z]{2} \d{1,2}, \d{1,2}:\d{2} [AP]M( \(fork\))*$");
    [System.Text.Json.Serialization.JsonIgnore] public string MainChatTitle => ProjectName == null ? "" : "Main chat   " + ShownName;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility MainChatVisibility =>
        ProjectName != null && !SidebarState.Collapsed.Contains(Id) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    // Projects are folders: a top-level chat with a folder lists its sessions (chats with Parent set) under it.
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility AvatarVisibility => Agents is { Length: > 0 } ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility FolderVisibility => SidebarState.Folders.Contains(Id) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility EmptyVisibility => SidebarState.Empty.Contains(Id) && !SidebarState.Collapsed.Contains(Id) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Thickness RowMargin => SidebarState.Sessions.Contains(Id) ? new(30, 0, 2, 0) : new(2, 0, 2, 0);
    [System.Text.Json.Serialization.JsonIgnore] public string FolderGlyph => SidebarState.Collapsed.Contains(Id) ? "\uE8B7" : "\uE838";
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.FontWeight TitleWeight => SidebarState.Folders.Contains(Id) ? System.Windows.FontWeights.Medium : System.Windows.FontWeights.Normal;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility Working => Marked(SidebarState.Running) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    // A closed folder shows the marks of its sessions, or nobody sees that one needs them.
    private bool Marked(HashSet<string> ids) => ids.Contains(Id) || SidebarState.Collapsed.Contains(Id) && SidebarState.ParentOf.Any(s => s.Value == Id && ids.Contains(s.Key));
    [System.Text.Json.Serialization.JsonIgnore] public string WorkingWord => Marked(SidebarState.Waiting) || Marked(SidebarState.Asking) ? "Needs you" : "Working";
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility Broken => Marked(SidebarState.Failed) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore] public string Section => SidebarState.Folders.Contains(Id) || SidebarState.Sessions.Contains(Id) ? "Projects" : "Chats";
    // Read by the sidebar list; not stored.
    [System.Text.Json.Serialization.JsonIgnore] public string Preview => SidebarState.Preview.GetValueOrDefault(Id, Root ?? Profile);
    [System.Text.Json.Serialization.JsonIgnore] public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    [System.Text.Json.Serialization.JsonIgnore] public string AgentList => SidebarState.AgentNames.GetValueOrDefault(Id, "");
    // Tags the person set, then the newest pull request the chat links to (like Grok Bot's task tags and PR pills).
    [System.Text.Json.Serialization.JsonIgnore] public string TagLine => string.Join("   ", (Tags ?? []).Select(t => "#" + t).Concat(SidebarState.Pulls.TryGetValue(Id, out var pr) ? [pr] : []));
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility TagVisibility => TagLine.Length > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    // Yellow: waiting on a response, yours or the agent's. Red: the last run went wrong. Blue: a reply you have not opened.
    [System.Text.Json.Serialization.JsonIgnore] public string Dot => SidebarState.Asking.Contains(Id) || SidebarState.Running.Contains(Id) ? "yellow" : SidebarState.Failed.Contains(Id) ? "red" : SidebarState.Unread.Contains(Id) ? "blue" : "";
    [System.Text.Json.Serialization.JsonIgnore] public string DotLine => SidebarState.Asking.Contains(Id) ? "Waiting for your answer" : SidebarState.Running.Contains(Id) ? "Waiting for a response" : Dot.Length > 0 ? Preview : "";
}
internal sealed record Attachment(string Name, string Path, long Bytes, int Width, int Height)
{
    public bool IsImage => Width > 0 && Height > 0;
    public bool IsVideo => Media.VideoType(System.IO.Path.GetExtension(Path));
    public string Detail => IsImage ? $"{Width} × {Height} px" : IsVideo ? $"Video · {(Bytes < 1048576 ? $"{Bytes / 1024d:0.#} KB" : $"{Bytes / 1048576d:0.#} MB")} · speech transcribed on send" : $"{Bytes:N0} bytes";
}
internal sealed record Entry(string Author, string Text, Attachment[] Attachments, DateTimeOffset? At = null, bool Pinned = false, string? Id = null, string? Origin = null, string? Sender = null, string? Route = null, int Rating = 0, bool Answer = false, ToolProgress[]? Steps = null, WorkItem[]? Checklist = null, Proof? Proof = null, bool Phone = false); // Phone: written on the phone page
internal sealed record Settings(bool ClaudePaused = true, bool CodexPaused = false, string Mode = "Automatic balanced",
    string? LocalModel = null, bool SetupComplete = false, bool LocalPaused = false, Agent ManualAgent = Agent.Codex, bool ClaudeCreditsOff = false, string PermissionMode = "Ask", int ObjectiveConcurrency = 2, bool BrowserAccess = false, string? LibraryPath = null, int SwitchAtPercent = 90, string[]? OffModels = null,
    bool JevRouting = false, string OutputStyle = "Auto", bool AutoSkills = true, bool BrowserControl = true,
    string UserName = "", string Theme = "AgentDeck", string UserBubble = "", string AgentBubble = "", bool UpdateNotify = true, string UpdateFolder = "",
    bool CaptureChats = true, bool BrainSearch = true,
    bool AutoEscalation = true, int MaxFailedAttemptsPerAgent = 2, int MaxTotalAttempts = 4, string[]? LocalServers = null,
    bool Jarvis = false, string JarvisVoice = "bm_george",
    string JarvisEngine = "kokoro", string JarvisServer = "", bool JarvisShare = false, string JarvisClip = "", string JarvisClipText = "",
    // Gods Eye View: run its Cesium globe as a loopback sidecar and show it in Jarvis's HUD. GodsEyeDir blank = the default install folder.
    bool GodsEye = false, string GodsEyeDir = "",
    // World Monitor: run its dashboard as a loopback sidecar for the HUD's World panel. WorldMonitorDir blank = the default install folder.
    bool WorldMonitor = false, string WorldMonitorDir = "",
    // Computer use on this PC: risky (the default, ask only before sending, buying, deleting, moving or recording, like Opensky), ask (per app), always, or never.
    string ComputerUse = "risky",
    // The stricter desktop executor: DesktopRisk approvals, change receipts, no blind repeats, takeover watch, stop key and computer_wait. Off by default.
    bool DesktopEngine = false,
    bool JevPrivacy = false, bool JevScreen = false, bool CodeMode = false,
    // Effort: Auto sizes the model to the task; Low, Medium, High and Max fix model size, reasoning effort and how many agents work at once.
    // BypassPermissions: every tool, command, download and connector action runs without an approval card.
    string Effort = "Auto", bool BypassPermissions = false,
    // Sites whose downloads agents save without asking ("Always allow from" on the download card). A site covers its subdomains.
    string[]? TrustedDownloadSites = null,
    // After a local model answers without acting or goes in circles, one other local model with a verified record for this kind of task tries before a paid route.
    bool LocalFirstRecovery = true,
    // Check once per model build that advertised tool calling and vision really work before trusting them (CapabilityProbe). Off by default.
    bool ProbeLocalModels = false,
    bool VerifyToolCalls = true,
    // Optional SearXNG instance for web_search (an AGPL service the user runs; never bundled). Unset = no search tool.
    string? SearxngUrl = null,
    // Grok Build runs AgentDeck's own tools (browser, files, terminal, documents) under the same approval cards as Claude and Codex.
    bool GrokTools = false,
    // seo_harvest's proxies, used in turn: host:port or http://user:pass@host:port. Unset = a direct connection. web_read never uses them.
    string[]? SeoProxies = null, bool GoingDark = false, bool GoingDarkTor = true, string TorMode = "auto", string TorDir = "", string VpnClient = "",
    string WireguardConf = "", bool GoingDarkAllowRental = false, bool TelemetryOff = false,
    bool PreferSubscriptions = false, bool AllowPaidApiAuto = false,
    // Which of the person's own browsers BrowserAccess attaches to: an OwnBrowser id. Only the Settings window changes it.
    string OwnBrowser = "chrome",
    // Browser tasks in a chat go to that browser unless the words say otherwise (BrowserChoice). Only the Settings window changes it.
    bool OwnBrowserFirst = false,
    // A lesson an agent writes is tried on a local model (LessonTrial) and joins the field guide only when the user keeps it.
    bool TestLessons = false,
    // Watts (Jarvis's face): the small orb instead of the character, a bare "Watts" also waking him, staying on screen between turns,
    // and a folder of recorded voice lines (VoicePack).
    bool WattsCompact = false, bool WattsBareWake = false, bool WattsStay = false, string? VoicePackDir = null,
    // His floating window: height in screen units, above other windows, and speech bubbles.
    double WattsSize = 180, bool WattsTop = true, bool WattsBubbles = true,
    // Jev's second look at a click the built-in rules let through: it can only add an approval card. Off by default.
    bool JevPressCheck = false);
internal sealed record LimitWindow(string Label, double? UsedPercent, DateTimeOffset? ResetsAt, string? Status = null)
{
    public static string Name(int? minutes) => minutes switch
    {
        300 => "5-hour limit",
        10080 => "Weekly limit",
        null => "Limit",
        < 1440 => $"{minutes / 60}-hour limit",
        _ => $"{minutes / 1440}-day limit",
    };

    // Unix seconds, or milliseconds when the value is too large to be seconds.
    public static DateTimeOffset FromUnix(double value) => value > 1e12
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)value) : DateTimeOffset.FromUnixTimeSeconds((long)value);
}
