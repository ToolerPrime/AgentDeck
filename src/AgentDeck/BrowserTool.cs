using System.Text.Json;

namespace AgentDeck;

internal static class BrowserTool
{
    public static bool Enabled { get; set; }
    public static string? EmbeddedPipe { get; set; }
    public const string Server = "agentdeck_chrome";
    private static readonly Dictionary<string, string> NoGitHubToken = new() { [GitHubConnector.TokenVariable] = "" };
    private static readonly string[] ChromeArgs = ["/c", "npx", "-y", "chrome-devtools-mcp@1.15.0", "--autoConnect"];

    public static string ClaudeConfig
    {
        get
        {
            var servers = new Dictionary<string, object>();
            if (Enabled) servers.Add(Server, new { command = "cmd", args = ChromeArgs, env = NoGitHubToken });
            if (EmbeddedPipe is not null)
                servers.Add(EmbeddedBrowserMcp.Name, new { command = Environment.ProcessPath, args = new[] { EmbeddedBrowserMcp.Argument },
                    env = new Dictionary<string, string>(NoGitHubToken)
                    {
                        [EmbeddedBrowserMcp.PipeVariable] = "${" + EmbeddedBrowserMcp.PipeVariable + "}"
                    } });
            if (GitHubConnector.Configured) servers.Add(GitHubConnector.Server, GitHubConnector.ClaudeServer);
            return JsonSerializer.Serialize(new { mcpServers = servers });
        }
    }

    public static string[] ClaudeAllowedTools =>
        [.. (Enabled ? new[] { $"mcp__{Server}" } : []),
         .. (EmbeddedPipe is not null ? new[] { $"mcp__{EmbeddedBrowserMcp.Name}" } : []),
         .. (GitHubConnector.Configured ? new[] { $"mcp__{GitHubConnector.Server}" } : [])];

    public static string CodexConfig
    {
        get
        {
            var servers = new List<string>();
            if (Enabled)
                servers.Add(Server + " = { command = \"cmd\", args = " + JsonSerializer.Serialize(ChromeArgs) + ", env = { " + GitHubConnector.TokenVariable + " = \"\" }, startup_timeout_sec = 60 }");
            if (EmbeddedPipe is not null)
                servers.Add(EmbeddedBrowserMcp.Name + " = { command = " + JsonSerializer.Serialize(Environment.ProcessPath) +
                    ", args = " + JsonSerializer.Serialize(new[] { EmbeddedBrowserMcp.Argument }) +
                    ", env_vars = " + JsonSerializer.Serialize(new[] { EmbeddedBrowserMcp.PipeVariable }) + ", env = { " + GitHubConnector.TokenVariable + " = \"\" }, enabled = true }");
            if (GitHubConnector.Configured) servers.Add(GitHubConnector.CodexServer);
            return "mcp_servers={" + string.Join(", ", servers) + "}";
        }
    }
}
