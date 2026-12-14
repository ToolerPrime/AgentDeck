using System.IO;

namespace AgentDeck;

// Chrome DevTools MCP in --autoConnect mode: agents attach to the user's running Chrome (remote debugging on at
// chrome://inspect/#remote-debugging) and Chrome asks for permission on each connection. Off unless Settings turns it on.
internal static class BrowserTool
{
    public static bool Enabled { get; set; }
    // Control: agents drive the in-app browser through its local debugging port instead of the user's Chrome.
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

    internal static bool AttachChrome => WorkspaceSession.Current.Value is { } session ? session.Needs.Target == ToolTarget.PersonalBrowser && Enabled : Active;
    internal static bool IncludeConnectors => WorkspaceSession.Current.Value?.Needs.Connector != false;
    private static bool Embedded => Control && WorkspaceSession.Current.Value?.Needs.Target != ToolTarget.PersonalBrowser;
    private static string Arg => Embedded ? "--browserUrl=" + BrowserDriver.Url : "--autoConnect";
    private static string Env => Embedded ? ",\"env\":{\"AGENTDECK_BROWSER_URL\":\"" + BrowserDriver.Url + "\"}" : "";

    private static string ClaudeChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ",\"" + Server + "\":{\"command\":" + System.Text.Json.JsonSerializer.Serialize(proxy) + ",\"args\":[\"--browser-proxy\"]" + Env + "}"
            : ",\"" + Server + "\":{\"command\":\"cmd\",\"args\":[\"/c\",\"npx\",\"-y\",\"" + Package + "\",\"" + Arg + "\"]}";

    private static string CodexChrome => !AttachChrome ? ""
        : Proxy is { } proxy
            ? ", " + Server + " = { command = " + System.Text.Json.JsonSerializer.Serialize(proxy) + ", args = [\"--browser-proxy\"], startup_timeout_sec = 60" + (Embedded ? ", env = { AGENTDECK_BROWSER_URL = \"" + BrowserDriver.Url + "\" }" : "") + " }"
            : ", " + Server + " = { command = \"cmd\", args = [\"/c\", \"npx\", \"-y\", \"" + Package + "\", \"" + Arg + "\"], startup_timeout_sec = 60 }";

    // Gods Eye View's own MCP server, for tasks about the live globe. AgentDeck launches agents with only the servers it names, so it is named here.
    internal static string? Globe => WorkspaceSession.Current.Value?.Needs.Globe == true ? MainWindow.GodsEyeStdio : null;
    private static string GlobeArgs(string stdio) => "[" + System.Text.Json.JsonSerializer.Serialize(stdio) + ",\"--api-base\",\"http://localhost:" + MainWindow.GodsEyePort + "\"]";
    private static string ClaudeGlobe => Globe is { } g ? ",\"gods-eye\":{\"command\":\"node\",\"args\":" + GlobeArgs(g) + "}" : "";
    private static string CodexGlobe => Globe is { } g ? ", gods-eye = { command = \"node\", args = " + GlobeArgs(g) + ", enabled = true, startup_timeout_sec = 30 }" : "";

    // AgentDeck's own Terminal and Browser tools are always on; Chrome when Settings allows it; then the user's connectors.
    public static string ClaudeConfig => "{\"mcpServers\":{" + DeckTools.ClaudeServers + ClaudeChrome + ClaudeGlobe + (IncludeConnectors ? Connectors.ClaudeServers : "") + "}}";

    public static string ClaudeAllowed => "mcp__" + DeckTools.Server + (AttachChrome ? ",mcp__" + Server : "") + (Globe is null ? "" : ",mcp__gods-eye") + (IncludeConnectors ? Connectors.ClaudeAllowed : "");

    public static string CodexConfig => "mcp_servers={ " + DeckTools.CodexServer + CodexChrome + CodexGlobe + (IncludeConnectors ? Connectors.CodexServers : "") + " }";
}
