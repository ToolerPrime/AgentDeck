using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

// Claude Code runs connector, personal browser and globe tools itself, so AgentDeck gates them with a PreToolUse hook: Claude Code starts
// "AgentDeck.exe --claude-approval" before each such call, which asks the open window over the task pipe and prints the answer.
// Those servers are left out of --allowedTools and the run stays in dontAsk mode, so a hook that is missing, fails or times out ends in a denial.
internal static class ClaudeApproval
{
    public const string Switch = "--claude-approval";
    private const string Allow = "allow";
    private const int Seconds = 3600; // as long as a person may take to answer, like Codex's tool_timeout_sec

    /// <summary>Every server Claude Code gets except AgentDeck's own, whose tools ask for themselves in WorkspaceSession.CallAsync.</summary>
    internal static string[] Servers => BrowserTool.ClaudeAllowed.Split(',').Select(n => n["mcp__".Length..]).Where(n => n != DeckTools.Server).ToArray();

    /// <summary>The run's permission arguments: only AgentDeck's own tools are allowed outright, and the hook decides on the rest.</summary>
    internal static string[] Arguments()
    {
        string[] own = ["--allowedTools", "mcp__" + DeckTools.Server];
        if (Servers is not { Length: > 0 } servers) return own;
        var hook = new { type = "command", command = Path.Combine(AppContext.BaseDirectory, "AgentDeck.exe"), args = new[] { Switch, DeckTools.TargetPipe, DeckTools.Session, Environment.ProcessId.ToString() }, timeout = Seconds };
        var matcher = "^mcp__(?:" + string.Join("|", servers.Select(System.Text.RegularExpressions.Regex.Escape)) + ")__.*$";
        return [.. own, "--settings", JsonSerializer.Serialize(new { hooks = new { PreToolUse = new[] { new { matcher, hooks = new[] { hook } } } } })];
    }

    // The one browser tool that shows no page: BrowserProxy lists only the run's own tabs. wait_for, console and network lists return what a page holds, so they
    // ask, whatever the server's readOnlyHint says. Connectors and the globe always ask.
    internal static bool ReadsOnly(string server, string tool) => server == BrowserTool.Server && tool == "list_pages";
    // BrowserProxy puts up the card for this one itself, with the tab's title and address on it. A second card before that one would say less.
    internal static bool AsksItself(string server, string tool) => server == BrowserTool.Server && tool == BrowserProxy.OpenTab;

    // ---- hook side: AgentDeck.exe --claude-approval <pipe> <session> <AgentDeck process id> ----
    /// <summary>Exit 0 with an allow decision only when the window said so. Anything else is exit 2, which blocks the call.</summary>
    public static int RunHook(string pipeName, string session, string owner)
    {
        var reason = "AgentDeck could not ask the person, so this action was not run.";
        try
        {
            var call = JsonNode.Parse(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)).ReadToEnd())!;
            var ask = new JsonObject { ["tool_name"] = call["tool_name"]!.GetValue<string>(), ["tool_input"] = call["tool_input"]!.AsObject().DeepClone() };
            if (Send(pipeName, session, owner, ask))
            {
                using var output = Console.OpenStandardOutput();
                output.Write(JsonSerializer.SerializeToUtf8Bytes(new { hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = Allow, permissionDecisionReason = "Approved in AgentDeck." } }));
                return 0;
            }
            reason = "AgentDeck did not allow this action. Do not retry it. Tell the user what you would do instead.";
        }
        catch (Exception) { } // fail closed, and write no detail: it could hold the tool's arguments
        using var error = Console.OpenStandardError();
        error.Write(Encoding.UTF8.GetBytes(reason));
        return 2;
    }

    private static bool Send(string pipeName, string session, string owner, JsonObject ask)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(3000);
        // A pipe name can be served by more than one program; only the AgentDeck that started this run may answer.
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server.ToString() != owner) throw new IOException();
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        writer.WriteLine(new JsonObject { ["approve"] = ask, ["session"] = session }.ToJsonString());
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        return JsonSerializer.Deserialize<string>(reader.ReadLine()!) == Allow;
    }

    /// <summary>BrowserProxy's question about one of the person's own tabs. Anything but a yes from the window is a no.</summary>
    internal static bool Ask(string pipeName, string session, string owner, JsonObject ask)
    {
        try { return Send(pipeName, session, owner, ask); }
        catch (Exception) { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint processId);

    // ---- window side ----
    /// <summary>Answers one hook on its own connection. The hook going away (Claude Code stopped, or its time ran out) withdraws the question.</summary>
    internal static async Task ServeAsync(JsonObject call, string? session, Func<JsonObject, string?, CancellationToken, Task<bool>> approve, StreamReader reader, StreamWriter writer, CancellationToken stop)
    {
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var closed = reader.ReadLineAsync(gone.Token).AsTask();
        try
        {
            var answer = approve(call, session, gone.Token);
            if (await Task.WhenAny(answer, closed) == closed) gone.Cancel();
            await writer.WriteLineAsync(JsonSerializer.Serialize(await answer && !gone.IsCancellationRequested ? Allow : "deny"));
        }
        finally
        {
            gone.Cancel();
            try { await closed; } catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}

public partial class MainWindow
{
    /// <summary>One Claude Code call to a server that does not pass WorkspaceSession.CallAsync, asked about the way Codex's are.</summary>
    private async Task<bool> ClaudeMcpApproval(JsonObject call, string? id, CancellationToken gone)
    {
        if (ActiveSession(id) is not { } session) return false;
        WorkspaceSession.Current.Value = session; RunChat.Value = session.ProjectId; // a pipe call carries no chat, and the card belongs in the one that asked
        var name = call["tool_name"]!.GetValue<string>();
        // Servers are the ones this session was given, so a connector it may not use, or a browser switched off since, is refused here.
        if (session.IsReadOnly?.Invoke() == true || ClaudeApproval.Servers.FirstOrDefault(s => name.StartsWith("mcp__" + s + "__", StringComparison.Ordinal)) is not { } server) return false;
        var tool = name[("mcp__" + server + "__").Length..];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session.Stop, gone);
        // open_tab: BrowserProxy asks for a tab the person already had open (RunHook never sends that mark). Always a card, in Full and with Bypass permissions too.
        if (call["open_tab"] is not null) return await ConnectorApproval(session, "The agent in your signed-in " + BrowserTool.Own.Name, server, tool, JsonSerializer.SerializeToElement(call["tool_input"]), stop.Token, always: true);
        return await ConnectorApproval(session, "Claude Code", server, tool, JsonSerializer.SerializeToElement(call["tool_input"]), stop.Token,
            reads: ClaudeApproval.ReadsOnly(server, tool) || ClaudeApproval.AsksItself(server, tool), full: !Approvals.AsksIn(session.Permission));
    }
}
