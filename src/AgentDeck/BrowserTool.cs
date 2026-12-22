using System.IO;

namespace AgentDeck;

// Chrome DevTools MCP in --autoConnect mode: agents attach to the user's running Chrome (remote debugging on at
// chrome://inspect/#remote-debugging) and Chrome asks for permission on each connection. Off unless Settings turns it on.
// AgentDeck's own Browser tab is never offered as raw DevTools: a debugging port reaches every tab, so agents drive it only
// through AgentDeck's managed browser tools, which keep each task in its own tab and pass WorkspaceSession.CallAsync.
internal static class BrowserTool
{
    public static bool Enabled { get; set; }
    // Control: agents drive the in-app browser through AgentDeck's managed tools. It never adds a raw DevTools server.
    public static bool Control { get; set; }
    public static bool Active => Enabled || Control;
    public const string Server = "agentdeck_chrome";
    private const string Package = "chrome-devtools-mcp@1.15.0";

    // Saved logins in the vault. When there are any and the proxy is installed, Chrome is reached through it so {{vault:...}} placeholders work.
    public static int VaultEntries { get; set; }

    static string? Proxy
    {
        get
        {
            if (VaultEntries == 0) return null;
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

    // The person's own Chrome only: with the Chrome switch on, for a task that asked for their browser, and never for a read-only agent
    // (the DevTools server's tools do not pass the read-only floor in WorkspaceSession.CallAsync).
    internal static bool AttachChrome => WorkspaceSession.Current.Value is { } session
        ? Enabled && session.Needs.Target == ToolTarget.PersonalBrowser && session.IsReadOnly?.Invoke() != true
        : Enabled;
    // Connector tools do not pass WorkspaceSession.CallAsync either, so a read-only agent gets none of their servers.
    private static bool Connectable(Func<WorkspaceSession, bool> asks) => WorkspaceSession.Current.Value is not { } session ||
        asks(session) && !session.CompactMail && session.IsReadOnly?.Invoke() != true;
    internal static bool IncludeConnectors => Connectable(session => session.Needs.Connector);
    // Codex asks AgentDeck before every connector call (CodexMcpApproval), so it also gets the servers when the open kit offers app_connect.
    // Claude Code asks before each call too (ClaudeApproval), but keeps them for requests that ask for a connected app.
    internal static bool CodexConnectors => Connectable(WantsApps);
    internal static bool WantsApps(WorkspaceSession session) => session.Needs.Connector || session.ToolNeeds?.Connector == true;
    private const string Arg = "--autoConnect";

    private static string ClaudeChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ",\"" + Server + "\":{\"command\":" + System.Text.Json.JsonSerializer.Serialize(proxy) + ",\"args\":[\"--browser-proxy\"]}"
            : ",\"" + Server + "\":{\"command\":\"cmd\",\"args\":[\"/c\",\"npx\",\"-y\",\"" + Package + "\",\"" + Arg + "\"]}";

    private static string CodexChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ", " + Server + " = { command = " + System.Text.Json.JsonSerializer.Serialize(proxy) + ", args = [\"--browser-proxy\"], startup_timeout_sec = 60 }"
            : ", " + Server + " = { command = \"cmd\", args = [\"/c\", \"npx\", \"-y\", \"" + Package + "\", \"" + Arg + "\"], startup_timeout_sec = 60 }";

    // Gods Eye View's own MCP server, for tasks about the live globe. AgentDeck launches agents with only the servers it names, so it is named here.
    internal static string? Globe => WorkspaceSession.Current.Value?.Needs.Globe == true ? MainWindow.GodsEyeStdio : null;
    private static string GlobeArgs(string stdio) => "[" + System.Text.Json.JsonSerializer.Serialize(stdio) + ",\"--api-base\",\"http://localhost:" + MainWindow.GodsEyePort + "\"]";
    private static string ClaudeGlobe => Globe is { } g ? ",\"gods-eye\":{\"command\":\"node\",\"args\":" + GlobeArgs(g) + "}" : "";
    private static string CodexGlobe => Globe is { } g ? ", gods-eye = { command = \"node\", args = " + GlobeArgs(g) + ", enabled = true, startup_timeout_sec = 30 }" : "";

    // AgentDeck's own Terminal and Browser tools are always on; Chrome when Settings allows it; then the user's connectors.
    public static string ClaudeConfig => "{\"mcpServers\":{" + DeckTools.ClaudeServers + ClaudeChrome + ClaudeGlobe + (IncludeConnectors ? Connectors.ClaudeServers : "") + "}}";

    // Grok Build gets AgentDeck's servers but no connectors: their tools do not pass WorkspaceSession.CallAsync.
    public static string GrokConfig => "{\"mcpServers\":{" + DeckTools.ClaudeServers + ClaudeChrome + ClaudeGlobe + "}}";

    public static string ClaudeAllowed => "mcp__" + DeckTools.Server + (AttachChrome ? ",mcp__" + Server : "") + (Globe is null ? "" : ",mcp__gods-eye") + (IncludeConnectors ? Connectors.ClaudeAllowed : "");

    public static string CodexConfig => "mcp_servers={ " + DeckTools.CodexServer + CodexChrome + CodexGlobe + (CodexConnectors ? Connectors.CodexServers : "") + " }";
}
