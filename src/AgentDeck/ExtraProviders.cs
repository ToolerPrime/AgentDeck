using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// Factory's droid CLI, one-shot and read-only (no --auto): the same pattern as the Codex and Claude adapters.
internal static class DroidClient
{
    public static async Task<AgentResult> RunAsync(string workspace, string prompt, Action<string> delta, CancellationToken ct)
    {
        if (ToolPath.Find("droid") is null)
            throw new InvalidOperationException("Factory droid is not installed. In PowerShell: irm https://app.factory.ai/cli/windows | iex, then droid to sign in.");
        var file = Path.Combine(Path.GetTempPath(), $"agentdeck-droid-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, prompt, ct); // a file, not an argument: prompts outgrow the command line
        try
        {
            using var cli = new ProviderProcess("droid", workspace, ["exec", "-o", "text", "-f", file]);
            var text = new StringBuilder();
            while (await cli.ReadLineAsync(ct) is string line)
            {
                text.AppendLine(line);
                delta(line + "\n");
            }
            if (await cli.ExitAsync(ct) != 0)
                throw await cli.FailureAsync("Factory droid", ct);
            return new AgentResult(text.ToString().Trim(), null, null);
        }
        finally { File.Delete(file); }
    }
}

// Official vendor CLIs run one-shot and read-only, like droid: Gemini CLI and xAI's Grok Build both run in plan mode,
// so neither can edit files or run commands. The prompt goes on stdin; each CLI keeps its own sign-in or API key.
internal sealed record CliAgent(string Label, string Command, string Install, string[] Args)
{
    public static readonly CliAgent Gemini = new("Gemini CLI", "gemini",
        "npm install -g @google/gemini-cli, then run gemini once to sign in. A GEMINI_API_KEY is the supported way for other apps to use it.",
        ["-p", "Complete the task given on standard input.", "--output-format", "text", "--approval-mode", "plan"]);
    public static readonly CliAgent Grok = new("Grok Build", "grok",
        "In PowerShell: irm https://x.ai/cli/unified/install.ps1 | iex, then grok login (SuperGrok, X Premium or Cursor account) or set XAI_API_KEY.",
        ["-p", "--permission-mode", "plan"]); // bare -p: Grok reads the whole prompt from stdin

    /// <summary>Installed and signed in (its own sign-in file or API key), so smart routing may pick it without asking.</summary>
    public bool Ready => ToolPath.Find(Command) is not null && (Command == "gemini"
        ? File.Exists(Path.Combine(Home, ".gemini", "oauth_creds.json")) || Key("GEMINI_API_KEY") || Key("GOOGLE_API_KEY")
        : File.Exists(Path.Combine(Home, ".grok", "auth.json")) || Key("XAI_API_KEY"));
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static bool Key(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    // PowerShell for the tour's Set up button: install the CLI if it is missing, then its own browser sign-in. No key to paste.
    public string SetupScript => Command == "gemini"
        ? "if (-not (Get-Command npm -ErrorAction SilentlyContinue)) { winget install --id OpenJS.NodeJS.LTS -e --accept-source-agreements --accept-package-agreements; " +
          "$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User') }; " +
          "if (-not (Get-Command gemini -ErrorAction SilentlyContinue)) { npm install -g @google/gemini-cli }; " +
          "Write-Host 'Choose Sign in with Google. When Gemini says you are signed in, type /quit to come back to AgentDeck.' -ForegroundColor Cyan; gemini"
        : "if (-not (Get-Command grok -ErrorAction SilentlyContinue)) { irm https://x.ai/cli/unified/install.ps1 | iex; $env:Path += ';' + (Join-Path $HOME '.grok\\bin') }; " +
          "Write-Host 'Sign in with your SuperGrok, X Premium or Cursor account.' -ForegroundColor Cyan; grok login";

    /// <summary>Settings, Let Grok Build use AgentDeck's tools. Off: Grok stays read-only in plan mode.</summary>
    public static bool GrokTools { get; set; }

    public Task<AgentResult> RunAsync(string workspace, string prompt, Action<string> delta, CancellationToken ct) => RunCoreAsync(workspace, Args, prompt, delta, ct);

    // Grok Build with AgentDeck's tools: a throwaway folder holds a project .mcp.json (AgentDeck's own MCP server, the same named-pipe
    // proxy Claude Code gets) and a .grok/config.toml that denies Grok's built-in shell, edit and read tools and allows only AgentDeck's.
    // Every call still lands in WorkspaceSession.CallAsync, so the approval cards in the window are the real gate. ~/.grok is never touched.
    public async Task<AgentResult> RunToolsAsync(string prompt, Action<string> delta, CancellationToken ct)
    {
        var runDir = Path.Combine(Path.GetTempPath(), $"agentdeck-grok-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(runDir, ".grok"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runDir, ".mcp.json"), BrowserTool.GrokConfig, ct);
            await File.WriteAllTextAsync(Path.Combine(runDir, ".grok", "config.toml"), GrokPermissions(BrowserTool.AttachChrome, BrowserTool.Globe is not null), ct);
            // ponytail: flags from xAI's CLI reference (--cwd, --max-turns); text output, since the streaming-json event schema was not captured live.
            return await RunCoreAsync(runDir, ["-p", "--cwd", runDir, "--max-turns", "40"], prompt, delta, ct);
        }
        finally { try { Directory.Delete(runDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal static string GrokPermissions(bool chrome, bool globe) =>
        "[permission]\ndeny = [\"Bash(*)\", \"Edit(**)\", \"Write(**)\", \"Read(**)\", \"Grep(**)\", \"WebFetch(*)\"]\nallow = [\"MCPTool(" + DeckTools.Server + "__*)\""
        + (chrome ? ", \"MCPTool(" + BrowserTool.Server + "__*)\"" : "") + (globe ? ", \"MCPTool(gods-eye__*)\"" : "") + "]\n";

    private async Task<AgentResult> RunCoreAsync(string workspace, string[] args, string prompt, Action<string> delta, CancellationToken ct)
    {
        if (ToolPath.Find(Command) is null) throw new InvalidOperationException($"{Label} is not installed. {Install}");
        using var cli = new ProviderProcess(Command, workspace, args);
        await cli.WriteAndCloseAsync(prompt, ct);
        var text = new StringBuilder();
        while (await cli.ReadLineAsync(ct) is string line)
        {
            text.AppendLine(line);
            delta(line + "\n");
        }
        if (await cli.ExitAsync(ct) != 0) throw await cli.FailureAsync(Label, ct);
        var answer = text.ToString().Trim();
        return answer.Length > 0 ? new AgentResult(answer, null, null) : throw await cli.FailureAsync(Label + " returned no answer", ct);
    }
}
