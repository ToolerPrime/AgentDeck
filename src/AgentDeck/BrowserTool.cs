using System.IO;

namespace AgentDeck;

/// <summary>The person's own browsers AgentDeck can attach to. Folder is the profile folder that holds the browser's debugging port
/// (null: the DevTools server finds Chrome's itself). Only an id from this list is ever accepted, never a folder.</summary>
internal sealed record OwnBrowser(string Id, string Name, string? Folder)
{
    private static string Local(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), .. parts]);

    public static readonly OwnBrowser[] All =
    [
        new("chrome", "Chrome", null),
        new("brave", "Brave", Local("BraveSoftware", "Brave-Browser", "User Data")),
        new("edge", "Edge", Local("Microsoft", "Edge", "User Data")),
    ];

    public static OwnBrowser? Find(string? id) => All.FirstOrDefault(b => b.Id == id);
    /// <summary>The saved choice; a value this version does not know means Chrome.</summary>
    public static OwnBrowser Saved(string? id) => Find(id) ?? All[0];

    public string InspectPage => Id + "://inspect/#remote-debugging";
    public string[] Args => Folder is null ? ["--autoConnect"] : ["--autoConnect", "--userDataDir=" + Folder];

    /// <summary>What to tell the person when the browser has no debugging port to connect to; null when it has one, and for Chrome, where the DevTools server says so itself.</summary>
    public string? NotReady => Folder is null || File.Exists(Path.Combine(Folder, "DevToolsActivePort")) ? null
        : $"AgentDeck cannot connect to {Name}: remote debugging is off. Ask the person to open {Name}, go to {InspectPage}, turn on remote debugging, and then try again.";
}

// Chrome DevTools MCP in --autoConnect mode: agents attach to the user's running Chrome, Brave or Edge (remote debugging on at
// chrome://inspect/#remote-debugging) and Chrome asks for permission on each connection. Off unless Settings turns it on.
// AgentDeck's own Browser tab is never offered as raw DevTools: a debugging port reaches every tab, so agents drive it only
// through AgentDeck's managed browser tools, which keep each task in its own tab and pass WorkspaceSession.CallAsync.
internal static class BrowserTool
{
    public static bool Enabled { get; set; }
    // Which of the person's browsers Enabled attaches to. Only their own pick in Settings sets it.
    public static OwnBrowser Own { get; set; } = OwnBrowser.All[0];
    // Control: agents drive the in-app browser through AgentDeck's managed tools. It never adds a raw DevTools server.
    public static bool Control { get; set; }
    public static bool Active => Enabled || Control;
    public const string Server = "agentdeck_chrome";
    private const string Package = "chrome-devtools-mcp@1.15.0";

    // Saved logins in the vault. When there are any and the proxy is installed, Chrome is reached through it so {{vault:...}} placeholders work.
    // Brave and Edge always go through it when it is installed, because it can say in plain words that remote debugging is off.
    public static int VaultEntries { get; set; }

    static string? Proxy => VaultEntries == 0 && Own.Folder is null ? null : ProxyExe;
    /// <summary>The program that runs BrowserProxy, or null in a build without one.</summary>
    internal static string? ProxyExe
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "AgentDeck.Mcp.exe");
            if (File.Exists(beside)) return beside;
            // A source checkout keeps the proxy under artifacts\mcp. Only trust a parent folder that is the checkout itself,
            // so an installed copy never runs an exe someone dropped higher up the drive.
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory).Parent; dir is not null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "AgentDeck.Mcp")) && Path.Combine(dir.FullName, "artifacts", "mcp", "AgentDeck.Mcp.exe") is var built && File.Exists(built))
                    return built;
            // The installed app ships no separate proxy exe; it can run the proxy itself.
            return Environment.ProcessPath is { } self && Path.GetFileName(self).Equals("AgentDeck.exe", StringComparison.OrdinalIgnoreCase) ? self : null;
        }
    }

    // The person's own browser only: with its switch on, for a task that asked for their browser, and never for a read-only agent
    // (the DevTools server's tools do not pass the read-only floor in WorkspaceSession.CallAsync).
    internal static bool AttachChrome => WorkspaceSession.Current.Value is { } session
        ? Enabled && session.Needs.Target == ToolTarget.PersonalBrowser && !session.ManagedBrowser && session.IsReadOnly?.Invoke() != true
        : Enabled;
    // Connector tools do not pass WorkspaceSession.CallAsync either, so a read-only agent gets none of their servers.
    private static bool Connectable(Func<WorkspaceSession, bool> asks) => WorkspaceSession.Current.Value is not { } session ||
        asks(session) && !session.CompactMail && session.IsReadOnly?.Invoke() != true;
    internal static bool IncludeConnectors => Connectable(session => session.Needs.Connector);
    // Codex asks AgentDeck before every connector call (CodexMcpApproval), so it also gets the servers when the open kit offers app_connect.
    // Claude Code asks before each call too (ClaudeApproval), but keeps them for requests that ask for a connected app.
    internal static bool CodexConnectors => Connectable(WantsApps);
    internal static bool WantsApps(WorkspaceSession session) => session.Needs.Connector || session.ToolNeeds?.Connector == true;
    // Quoted and joined; a JSON string list is also a valid TOML one.
    private static string Joined(IEnumerable<string> args) => string.Join(", ", args.Select(a => System.Text.Json.JsonSerializer.Serialize(a)));
    // Chrome keeps the bare switch it always had.
    private static string ProxyArgs => Joined(Own.Folder is null ? ["--browser-proxy"] : ["--browser-proxy", Own.Id]);
    private static string DirectArgs => Joined(["/c", "npx", "-y", Package, .. Own.Args]);

    private static string ClaudeChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ",\"" + Server + "\":{\"command\":" + System.Text.Json.JsonSerializer.Serialize(proxy) + ",\"args\":[" + ProxyArgs + "]}"
            : ",\"" + Server + "\":{\"command\":\"cmd\",\"args\":[" + DirectArgs + "]}";

    private static string CodexChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ", " + Server + " = { command = " + System.Text.Json.JsonSerializer.Serialize(proxy) + ", args = [" + ProxyArgs + "], startup_timeout_sec = 60 }"
            : ", " + Server + " = { command = \"cmd\", args = [" + DirectArgs + "], startup_timeout_sec = 60 }";

    // Gods Eye View's own MCP server, for tasks about the live globe. AgentDeck launches agents with only the servers it names, so it is named here.
    internal static string? Globe => WorkspaceSession.Current.Value?.Needs.Globe == true ? MainWindow.GodsEyeStdio : null;
    private static string GlobeArgs(string stdio) => "[" + System.Text.Json.JsonSerializer.Serialize(stdio) + ",\"--api-base\",\"http://localhost:" + MainWindow.GodsEyePort + "\"]";
    private static string ClaudeGlobe => Globe is { } g ? ",\"gods-eye\":{\"command\":\"node\",\"args\":" + GlobeArgs(g) + "}" : "";
    private static string CodexGlobe => Globe is { } g ? ", gods-eye = { command = \"node\", args = " + GlobeArgs(g) + ", enabled = true, startup_timeout_sec = 30 }" : "";

    // AgentDeck's own Terminal and Browser tools are always on; Chrome when Settings allows it; then the user's connectors.
    public static string ClaudeConfig => "{\"mcpServers\":{" + DeckTools.ClaudeServers + ClaudeChrome + ClaudeGlobe + (IncludeConnectors ? Connectors.ClaudeServers : "") + "}}";

    // Grok Build gets AgentDeck's servers only: the raw browser, globe and connector servers do not pass WorkspaceSession.CallAsync, and Grok has no approval card for them.
    public static string GrokConfig => "{\"mcpServers\":{" + DeckTools.ClaudeServers + "}}";

    public static string ClaudeAllowed => "mcp__" + DeckTools.Server + (AttachChrome ? ",mcp__" + Server : "") + (Globe is null ? "" : ",mcp__gods-eye") + (IncludeConnectors ? Connectors.ClaudeAllowed : "");

    public static string CodexConfig => "mcp_servers={ " + DeckTools.CodexServer + CodexChrome + CodexGlobe + (CodexConnectors ? Connectors.CodexServers : "") + " }";
}
