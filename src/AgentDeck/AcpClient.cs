using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>An agent the person added: any program that speaks the Agent Client Protocol. Command is the full path found when it was added, and exactly that file is started.</summary>
internal sealed record AcpAgent(string Id, string Name, string Command, string[] Args);

/// <summary>What an added agent answered instead of a result.</summary>
internal sealed class AcpException(int code, string message) : InvalidOperationException(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// One run of an added agent over the Agent Client Protocol, version 1: JSON-RPC, one message a line, over the program's own input and output. The agent brings its own model and tools, and
/// AgentDeck answers what it asks for: permission, files and commands. Asking is the agent's choice, so AgentDeck also reads what it reports. The first command or change it did not ask about
/// ends the run, or in Build mode is put to the person once. That is after the fact: to keep such a program from acting at all, it has to run in a sandbox.
/// </summary>
internal sealed partial class AcpClient : IDisposable
{
    internal const string Prefix = "Added agent · ";
    internal const string Honest = "This program has your Windows rights. It can change files, run commands and send data without asking.";
    internal static bool IsPick(string? pick) => pick?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    /// <summary>In Ask mode it gets AgentDeck's reading tools and no others, so a task that needs more is not for it there.</summary>
    internal static bool Fits(TaskNeeds needs) => CapabilityRouter.ReadOnlyTask(needs with { Files = false, Brain = false });

    // Shorter in checks.
    internal static TimeSpan StartLimit { get; set; } = TimeSpan.FromSeconds(60);
    internal static TimeSpan SilenceLimit { get; set; } = TimeSpan.FromMinutes(15);
    internal static TimeSpan StopGrace { get; set; } = TimeSpan.FromSeconds(2);
    private const int LineCap = 8_000_000, AnswerCap = 400_000, StepCap = 5000, CardCap = 20_000, QuestionCap = 4000, AnswersCap = 5;
    private const int SignInNeeded = -32000, UnknownMethod = -32601, Refusal = -32603;

    /// <summary>The added agent this run was given, and how it asks the person in Ask and Plan mode. Set where the run is routed.</summary>
    internal sealed record Choice(AcpAgent Agent, Func<NativeRun> Reading);
    internal static readonly AsyncLocal<Choice?> Picked = new();

    private const string ReadLead = """
        You answer inside AgentDeck. In this chat you may only read: do not change files and do not run commands, because AgentDeck ends the run when you do.
        Your working folder is empty. Look at the user's project only with the tools files_list and file_read of the "agentdeck" server, when you have them.
        When the user asks for a change, show it in your answer and say that Build mode lets you make it.


        """;

    /// <summary>Ask and Plan mode, for the agent this run was given.</summary>
    public static Task<AgentResult> AskAsync(string prompt, Attachment[] images, Action<string> delta, CancellationToken ct) =>
        Picked.Value is { } pick ? RunAsync(pick.Agent, pick.Reading(), WorkspaceSession.Current.Value, ReadLead + prompt, images, delta, ct)
            : throw new InvalidOperationException("That added agent is not in AgentDeck any more. Pick another one.");

    /// <summary>One message to an added agent. run.Worktree is its copy of the project, or empty when it may only read. chat is the task's own tool session, which is read-only from here on.</summary>
    public static async Task<AgentResult> RunAsync(AcpAgent agent, NativeRun run, WorkspaceSession? chat, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct)
    {
        // Nobody knows where an added program sends what it reads, so it counts as an online service whatever it says about itself.
        if (DelegationChain.Current.LocalOnly || chat?.LocalOnly == true)
            throw new UnauthorizedAccessException($"This stays on this PC, and {agent.Name} may send what it reads to the internet. Pick a local model.");
        if (images.Length > 0) throw new InvalidOperationException($"AgentDeck cannot send pictures to {agent.Name}. Take the picture out or pick another agent.");
        if (chat is not null) chat.ReadOnlyRun = true;
        var reading = run.Worktree.Length == 0;
        var folder = reading ? Path.Combine(Path.GetTempPath(), $"agentdeck-agent-{Guid.NewGuid():N}") : run.Worktree;
        if (reading) Directory.CreateDirectory(folder);
        var running = new object();
        runs[running] = agent.Id;
        try
        {
            using var client = new AcpClient(agent, folder, reading, run, chat, delta, ct);
            await client.OpenAsync();
            return await client.PromptAsync(TextSafety.Clean(prompt));
        }
        finally
        {
            runs.TryRemove(running, out _);
            for (var tries = 0; reading && Directory.Exists(folder) && tries < 10; tries++)
                try { Directory.Delete(folder, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(100, CancellationToken.None); } // the program is still ending
        }
    }

    /// <summary>Starts the program once and waits for its hello, so nothing is saved that AgentDeck cannot talk to.</summary>
    public static async Task CheckAsync(AcpAgent agent, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"agentdeck-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            using var client = new AcpClient(agent, folder, true, null, null, _ => { }, ct);
            try { await client.HelloAsync(); }
            catch (InvalidOperationException ex) when (client.gone)
            {
                // Nothing was asked of it yet, so its own error text holds no message, file or command.
                var said = await Task.WhenAny(client.process.Errors, Task.Delay(1000, CancellationToken.None)) == client.process.Errors ? TextSafety.Clean((await client.process.Errors).Trim()) : "";
                throw said.Length == 0 ? ex : new InvalidOperationException($"{ex.Message} It said: {said[..Math.Min(300, said.Length)]}");
            }
        }
        finally
        {
            for (var tries = 0; Directory.Exists(folder) && tries < 10; tries++)
                try { Directory.Delete(folder, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(100, CancellationToken.None); }
        }
    }

    /// <summary>The program itself, with its input and output connected. A sandbox starts it here.</summary>
    internal static ProviderProcess Start(AcpAgent agent, string folder)
    {
        if (!File.Exists(agent.Command)) throw new InvalidOperationException($"{agent.Name} is not where it was when you added it. Add it again in Settings, Providers.");
        if (!ToolPath.Carries(agent.Command, agent.Args)) throw new InvalidOperationException($"{agent.Name} has a start option that Windows would read as something else. Add it again without special characters.");
        // goose runs everything without asking unless it is told to ask.
        var ask = Path.GetFileNameWithoutExtension(agent.Command).Equals("goose", StringComparison.OrdinalIgnoreCase) ? new Dictionary<string, string> { ["GOOSE_MODE"] = "approve" } : null;
        return new ProviderProcess(agent.Command, folder, agent.Args, ask, withoutConnectorSecrets: true, stranger: true);
    }

    private readonly AcpAgent agent;
    private readonly string folder;
    private readonly bool reading;
    private readonly NativeRun? run;
    private readonly WorkspaceSession? chat;
    private readonly AcpCopy? copy;
    private readonly Action<string> delta;
    private readonly CancellationToken stop;
    private readonly ProviderProcess process;
    private readonly CancellationTokenSource ended = new(), quiet = new();
    private readonly SemaphoreSlim writing = new(1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> waiting = [];
    private readonly TaskCompletionSource<JsonElement> broken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource toldToStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, Step> steps = [];
    private readonly List<string> turnedDown = []; // commands it asked AgentDeck to run and did not get
    private readonly StringBuilder answer = new();
    private readonly Dictionary<string, Task> questions = []; // the "Go on?" cards, by what each is about
    private static readonly ConcurrentDictionary<object, string> runs = [];
    internal static bool Running(string id) => runs.Values.Contains(id);
    private JsonElement can;
    private (string Id, string Name)[] signIns = [];
    private string? session;
    private int lastId, cards;
    private volatile bool prompting, gone;
    private bool stepped;
    private Exception? refused; // why AgentDeck itself ended the run

    private AcpClient(AcpAgent agent, string folder, bool reading, NativeRun? run, WorkspaceSession? chat, Action<string> delta, CancellationToken stop)
    {
        (this.agent, this.folder, this.reading, this.run, this.chat, this.delta, this.stop) = (agent, folder, reading, run, chat, delta, stop);
        process = Start(agent, folder);
        copy = reading || run is null || chat is null ? null : new AcpCopy(agent.Name, folder, chat, ask => PersonAsync(() => run.Approve(ask, ended.Token)), Heard);
        quiet.Token.Register(() => Break(new InvalidOperationException($"Nothing came from {agent.Name} for {Long(SilenceLimit)}, so AgentDeck stopped it.")));
        Heard();
        // Not on another thread: delta and the step labels belong to the thread that started this run.
        _ = ReadAsync();
        _ = WatchAsync();
    }

    private static string Long(TimeSpan time) => time.TotalMinutes >= 2 ? $"{time.TotalMinutes:0} minutes" : $"{time.TotalSeconds:0} seconds";

    // ---- Messages ----

    private async Task SendAsync(object message)
    {
        await writing.WaitAsync();
        try { await process.SendAsync(message, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { } // the program is gone, and the reader says so
        finally { writing.Release(); }
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, TimeSpan limit)
    {
        stop.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref lastId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = reply;
        try
        {
            _ = SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            return await await Task.WhenAny(reply.Task, broken.Task).WaitAsync(limit, stop);
        }
        catch (TimeoutException) { throw new InvalidOperationException($"{agent.Name} did not answer within {Long(limit)}."); }
        catch (OperationCanceledException) when (prompting && stop.IsCancellationRequested)
        {
            // It gets a moment to end its turn and save the conversation. Then it is ended, with everything it started.
            copy?.StopCommands();
            var grace = Task.Delay(StopGrace, CancellationToken.None);
            await Task.WhenAny(SendAsync(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId = session } }), grace);
            toldToStop.TrySetResult();
            await Task.WhenAny(reply.Task, broken.Task, grace);
            throw;
        }
        finally { waiting.TryRemove(id, out _); }
    }

    private void Break(Exception why)
    {
        if (broken.TrySetException(why)) _ = broken.Task.Exception; // seen, also when nobody waits any more
    }

    /// <summary>Ends the run because of what the agent did. The program and everything it started end now.</summary>
    private void Refuse(Exception why)
    {
        refused ??= why;
        Break(why);
        copy?.StopCommands();
        try { ended.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void Heard()
    {
        // The clock stands still while the person has a question open.
        try { quiet.CancelAfter(Volatile.Read(ref cards) > 0 ? Timeout.InfiniteTimeSpan : SilenceLimit); }
        catch (ObjectDisposedException) { }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await process.ReadLineAsync(LineCap, ended.Token) is { } line)
            {
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; } // a stray line of log text is not a message
                using (document) Take(document.RootElement);
            }
            gone = true;
            Break(Ended());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { gone = true; Break(Ended()); }
        catch (Exception ex) { Refuse(new InvalidOperationException($"AgentDeck stopped {agent.Name}. {ex.Message}")); }
    }

    // A helper it left running can hold its output open, so the end of the output is not the only sign.
    private async Task WatchAsync()
    {
        try
        {
            await process.ExitAsync(ended.Token);
            await Task.Delay(1000, ended.Token); // what it wrote last is read first
            gone = true;
            Break(Ended());
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
    }

    private InvalidOperationException Ended() => new($"{agent.Name} stopped by itself before it finished.");

    private static JsonElement Keep(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? default : value.Clone();

    private void Take(JsonElement message)
    {
        var id = message.Get("id");
        if (message.Str("method") is not { } method)
        {
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var number) || !waiting.TryGetValue(number, out var reply)) return;
            Heard();
            if (message.Get("error") is { ValueKind: JsonValueKind.Object } error)
            {
                var said = TextSafety.Clean((error.Str("message") ?? "").Trim());
                var failed = new AcpException(error.Int("code") ?? 0, $"{agent.Name} could not go on{(said.Length == 0 ? "." : ": " + said[..Math.Min(300, said.Length)])}");
                if (reply.TrySetException(failed)) _ = reply.Task.Exception;
            }
            else reply.TrySetResult(Keep(message.Get("result")));
            return;
        }
        var given = message.Get("params");
        if (id.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null) { Heard(); _ = AnswerAsync(Keep(id), method, Keep(given)); }
        else if (method == "session/update" && prompting && given.Str("sessionId") == session) { Heard(); Update(given.Get("update")); } // before the prompt it only repeats an older conversation
    }

    // ---- Start, sign in, one message ----

    private async Task HelloAsync()
    {
        var hello = await CallAsync("initialize", new
        {
            protocolVersion = 1,
            clientInfo = new { name = "agentdeck", title = "AgentDeck", version = typeof(AcpClient).Assembly.GetName().Version!.ToString(3) },
            // Offered in every mode, also where the answer is always no: without them an agent uses its own file and command tools, and AgentDeck never hears of it.
            clientCapabilities = new { fs = new { readTextFile = true, writeTextFile = true }, terminal = true },
        }, StartLimit);
        if (hello.Int("protocolVersion") != 1) throw new InvalidOperationException($"{agent.Name} speaks another version of the agent protocol than AgentDeck, so they cannot work together yet.");
        can = hello.Get("agentCapabilities");
        signIns = hello.Get("authMethods").Items().Where(m => m.Str("type") is null or "agent" && m.Str("id") is { Length: > 0 })
            .Select(m => (m.Str("id")!, TextSafety.Clean(m.Str("name") is { Length: > 0 } name ? name : m.Str("id")!).Trim())).Where(m => m.Item2.Length is > 0 and <= 200).DistinctBy(m => m.Item2).Take(5).ToArray(); // as the card shows them
    }

    private async Task OpenAsync()
    {
        await HelloAsync();
        await SignedInAsync(async () => { await SessionAsync(); return default; });
        run!.Started(session!);
    }

    private async Task SessionAsync()
    {
        var mcpServers = Servers();
        var goOn = can.Get("sessionCapabilities").Get("resume").ValueKind is JsonValueKind.Object or JsonValueKind.True ? "session/resume" : can.True("loadSession") ? "session/load" : null;
        if (run!.Resume is { Length: > 0 } saved && goOn is not null)
            try
            {
                await CallAsync(goOn, new { sessionId = saved, cwd = folder, mcpServers }, StartLimit);
                session = saved;
                return;
            }
            catch (AcpException ex) when (ex.Code != SignInNeeded) { } // it does not have that conversation any more: a new one goes on in the same copy
        session = (await CallAsync("session/new", new { cwd = folder, mcpServers }, StartLimit)).Str("sessionId") is { Length: > 0 } id ? id
            : throw new InvalidOperationException($"{agent.Name} did not open a conversation.");
    }

    // AgentDeck's own tools and nothing else: the person's connectors stay with the agents AgentDeck knows.
    private object[] Servers() => chat?.Offers != true ? [] : JsonNode.Parse(BrowserTool.GrokConfig)!["mcpServers"]!.AsObject().Select(server => (object)new
    {
        name = server.Key, command = server.Value!["command"], args = server.Value["args"],
        env = server.Value["env"]!.AsObject().Select(e => new { name = e.Key, value = e.Value }).ToArray(),
    }).ToArray();

    /// <summary>Runs a call, and once more after the person signed in when the agent asks for that.</summary>
    private async Task<JsonElement> SignedInAsync(Func<Task<JsonElement>> call)
    {
        try { return await call(); }
        catch (AcpException ex) when (ex.Code == SignInNeeded) { }
        var own = $"{agent.Name} is not signed in. Open it once by itself, sign in there, then send your message again.";
        if (signIns.Length == 0) throw new InvalidOperationException(own);
        var said = await PersonAsync(() => run!.Question($"{agent.Name} needs you to sign in first. How do you want to sign in? It may open a page in your browser.", signIns.Select(s => s.Name).ToArray(), ended.Token));
        if (signIns.FirstOrDefault(s => s.Name == said).Id is not { } methodId) throw new InvalidOperationException(own);
        await CallAsync("authenticate", new { methodId }, SilenceLimit); // the person may be typing in a browser
        try { return await call(); }
        catch (AcpException ex) when (ex.Code == SignInNeeded) { throw new InvalidOperationException(own); }
    }

    private async Task<AgentResult> PromptAsync(string text)
    {
        prompting = true;
        var end = await SignedInAsync(() => CallAsync("session/prompt", new { sessionId = session, prompt = new[] { new { type = "text", text } } }, Timeout.InfiniteTimeSpan));
        Step[] open;
        lock (steps) open = steps.Values.ToArray();
        foreach (var step in open) Judge(step, over: true);
        Task[] unanswered;
        lock (steps) unanswered = questions.Values.ToArray();
        if (unanswered.Length > 0) await Task.WhenAny(Task.WhenAll(unanswered), broken.Task);
        if (refused is not null) throw refused;
        stop.ThrowIfCancellationRequested();
        prompting = false;
        await CloseAsync();
        string said;
        lock (answer) said = TextSafety.Clean(answer.ToString().Trim());
        switch (end.Str("stopReason"))
        {
            case "refusal": throw new InvalidOperationException($"{agent.Name} did not want to do this.");
            case "cancelled": throw new InvalidOperationException($"{agent.Name} stopped before it finished.");
            case "max_tokens": said += "\n\nIt stopped here because its answer reached its own length limit."; break;
            case "max_turn_requests": said += "\n\nIt stopped here because it reached its own limit of steps for one message."; break;
        }
        if (said.Trim().Length == 0 && reading) throw new InvalidOperationException($"{agent.Name} gave no answer.");
        return new AgentResult(said.Trim(), null, null);
    }

    // With its input closed an agent saves what it has and ends. The next message goes on in that conversation.
    private async Task CloseAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(StopGrace);
            await process.WriteAndCloseAsync("", limit.Token);
            await process.ExitAsync(limit.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    // ---- What it reports ----

    /// <summary>One tool step of the agent, put together from everything it said about it.</summary>
    private sealed class Step
    {
        public string Kind = "other", Title = "", Input = "", Extra = "", Status = "pending";
        public bool Unknown, Output; // Unknown: its arguments hold something AgentDeck cannot read. Output: it showed something for what it did
        public string? Command;
        public bool Changes, Asked, Allowed, Denied; // Asked: it wanted permission to act and has no yes to that. Allowed or Denied: an answer it got.
        public (bool Runs, string? Command, int Paths)? Judged; // what it had done when it was judged
        public readonly List<string> Agreed = []; // the commands that got a yes, as the card showed them
        public readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase), Granted = new(StringComparer.OrdinalIgnoreCase), Terminals = [];
        public bool Runs => Kind == "execute" || Command is not null || Terminals.Count > 0;
        public bool Acts => Changes || Runs;
    }

    private static readonly string[] PathKeys = ["path", "file_path", "filePath", "filepath", "absolute_path", "abs_path", "target_file", "notebook_path", "old_path", "new_path", "source_path", "destination_path",
        "cwd", "workdir", "working_directory", "directory", "dir_path"];
    private static readonly string[] NewContentKeys = ["content", "before", "after", "new_string", "new_str", "new_text", "newText", "file_text"];
    private static readonly string[] CallKeys = ["sessionUpdate", "toolCallId", "title", "kind", "status", "locations", "content", "rawInput", "rawOutput"];

    private static string Capped(string text) => text.Length > CardCap ? text[..CardCap] + "…" : text;
    private static string[]? Texts(JsonElement list) => list.ValueKind == JsonValueKind.Array && list.Items().All(i => i.ValueKind == JsonValueKind.String) ? list.Items().Select(i => i.GetString()!).ToArray() : null;
    private static bool Shows(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => false,
        JsonValueKind.String => value.GetString()!.Trim().Length > 0,
        JsonValueKind.Array => value.EnumerateArray().Any(Shows),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name != "type" && Shows(p.Value)),
        _ => true,
    };

    private Step Note(JsonElement call)
    {
        var id = call.Str("toolCallId") ?? Guid.NewGuid().ToString();
        lock (steps)
        {
            if (!steps.TryGetValue(id, out var step))
            {
                if (steps.Count >= StepCap) throw new InvalidOperationException("It took more steps in one message than AgentDeck follows.");
                steps[id] = step = new Step();
                chat?.NativeCall();
            }
            step.Kind = call.Str("kind") ?? step.Kind;
            step.Title = call.Str("title") ?? step.Title;
            step.Status = call.Str("status") ?? step.Status;
            void Place(string? path) { if (path is { Length: > 0 and < 1000 }) step.Paths.Add(path); }
            foreach (var place in call.Get("locations").Items()) Place(place.Str("path"));
            var extra = new StringBuilder();
            foreach (var part in call.Get("content").Items())
            {
                if (part.Str("type") == "diff") { step.Changes = true; Place(part.Str("path")); }
                if (part.Str("type") == "terminal") step.Terminals.Add(part.Str("terminalId") ?? "");
                else extra.Append('\n').Append(part.Str("type") == "content" && part.Get("content").Str("text") is { } words ? words : part.GetRawText());
            }
            if (call.ValueKind == JsonValueKind.Object)
                foreach (var other in call.EnumerateObject().Where(p => !CallKeys.Contains(p.Name))) extra.Append('\n').Append(other.Name).Append(": ").Append(other.Value.GetRawText());
            if (extra.Length > 0) step.Extra = Capped(extra.ToString(1, extra.Length - 1));
            var input = call.Get("rawInput");
            foreach (var key in PathKeys) Place(input.Str(key));
            if (input.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && input.GetRawText() is var raw && raw != "{}")
            {
                step.Input = Capped(raw);
                step.Unknown = input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(p => !(p.Name switch
                {
                    "command" => p.Value.ValueKind == JsonValueKind.String || Texts(p.Value) is not null,
                    "args" => Texts(p.Value) is not null,
                    _ => PathKeys.Contains(p.Name) && p.Value.ValueKind == JsonValueKind.String,
                }));
            }
            // A common file tool says in "command" what it does with the file at "path".
            if (input.Str("path") is not null && input.Str("command") is "view" or "create" or "write" or "str_replace" or "insert" or "undo_edit")
            {
                if (input.Str("command") != "view") step.Changes = true;
                else if (step.Kind == "other") step.Kind = "read";
            }
            // AgentDeck's own tools can have a "command" too, and those are checked when they arrive.
            else if (!Ours(step))
            {
                string[] words = [.. input.Str("command") is { } one ? [one] : input.Get("command").Items().Select(p => p.ToString()), .. input.Get("args").Items().Select(p => p.ToString())];
                if (Shows(input.Get("command")) && words is [var program, .. var rest]) step.Command = AcpCopy.Line(program, rest);
            }
            // A file and new text for it is a change, whatever the step calls itself.
            if (step.Paths.Count > 0 && NewContentKeys.Any(key => input.Get(key).ValueKind == JsonValueKind.String) && !Ours(step)) step.Changes = true;
            step.Changes |= step.Kind is "edit" or "delete" or "move"; // it stays a change, whatever a later report calls it
            return step;
        }
    }

    // Agents name a call to AgentDeck's own tools in their own way: agentdeck_file_read, mcp__agentdeck__file_read, "Agentdeck: File read", "Tool: agentdeck/file_read", "file_read (agentdeck MCP Server)".
    [GeneratedRegex(@"^(?:Tool: )?(?:mcp_{1,2})?agentdeck[_\-./: ]{1,2}(?<tool>[a-z_ ]+)$|^(?<tool>[a-z_]+) \(agentdeck(?: MCP Server)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex OurTool();
    private bool Ours(Step step) => step.Kind is not ("execute" or "edit" or "delete" or "move") && !step.Changes && OurTool().Match(step.Title.Trim()) is { Success: true } match && chat?.Allowed.Contains(match.Groups["tool"].Value.Replace(' ', '_').ToLowerInvariant()) == true;

    private bool Mine(string path) => AcpCopy.Full(folder, path) is not null;

    private void Update(JsonElement update)
    {
        switch (update.Str("sessionUpdate"))
        {
            case "agent_message_chunk" when update.Get("content").Str("text") is { Length: > 0 } text:
                lock (answer)
                {
                    if (stepped && answer.Length > 0) text = "\n\n" + text;
                    stepped = false;
                    if (answer.Length + text.Length > AnswerCap) throw new InvalidOperationException("Its answer is far too long.");
                    answer.Append(text);
                }
                delta(text);
                break;
            case "tool_call" or "tool_call_update":
                stepped = true;
                var before = steps.Count;
                var step = Note(update);
                if (steps.Count > before) { chat?.OwnCall(step.Kind is "read" or "search" or "fetch" or "think"); ToolProgress.Current.Value?.Invoke(Label(step)); }
                lock (steps)
                    if ((step.Denied || step.Status == "completed") && (Shows(update.Get("rawOutput")) || Shows(update.Get("content")))) step.Output = true;
                Judge(step, over: false);
                break;
            case "plan" when WorkChecklist.Parse(update.Get("entries")) is { Length: > 0 } plan:
                WorkChecklist.Updates.Value?.Invoke(plan);
                break;
        }
    }

    // The kind and nothing more: a title can hold a path, a command or a piece of the message.
    private ToolProgress Label(Step step) => step.Command is { } command ? ToolProgress.Command(command) : new(agent.Name, step.Kind switch
    {
        "read" => "Reading a file", "search" => "Searching files", "edit" => "Changing a file", "delete" => "Deleting a file", "move" => "Moving a file",
        "execute" => "Running a command", "fetch" => "Reading the web", "think" => "Thinking", _ => "Using a tool",
    });

    /// <summary>Decides about a command or change the agent says it made. over: the turn has ended, so a step it never closed counts as done.
    /// shortcut: a step is judged when it is done, because good agents report it before they ask. A sandbox around the program is what stops the first one.</summary>
    private void Judge(Step step, bool over)
    {
        bool runs, outside, saysDone;
        lock (steps)
        {
            runs = step.Runs;
            var did = (runs, step.Command, step.Paths.Count); // a step that turns out to have done more is judged again
            if (step.Judged == did || !step.Acts || !(over || step.Status is "completed" or "failed")) return;
            step.Judged = did;
            outside = step.Paths.Any(p => !step.Granted.Contains(p) && !Mine(p));
            // Allowed, or done through AgentDeck, which checked it there. A command the person allowed may reach anywhere, a change only where they said yes to.
            // A yes to a change, to something unknown or to another command is no yes to this command.
            var agreed = step.Agreed.Count > 0 && (step.Command is not { } ran || step.Agreed.Any(line => AcpCopy.Same(line, ran)));
            if (runs ? agreed || copy?.Ran(step.Command, step.Terminals) == true : !outside && (step.Allowed || copy?.Wrote(step.Paths) == true)) return;
            // Not done: a change that failed, or something it was told no about.
            if (step.Status != "completed" && (step.Asked || !runs && step.Status == "failed" || runs && turnedDown.Any(line => step.Command is null || AcpCopy.Same(line, step.Command)))) return;
            // Some agents call a refused step done. With nothing to show for it, nobody can tell, so the person decides.
            saysDone = step.Status == "completed" && !step.Output && (step.Asked && step.Denied || runs && step.Command is { } command && turnedDown.Any(line => AcpCopy.Same(line, command)));
        }
        if (saysDone)
        {
            Put($"refused {Guid.NewGuid()}", new NativeAsk($"{agent.Name} says a step you refused is done. Go on?",
                "It shows nothing from it, so it may not have run. AgentDeck cannot tell.\n" + (step.Command ?? step.Title) + "\n" + Waiting, Always: true, Once: true),
                $"{agent.Name} said a refused step was done and you said no to going on, so AgentDeck stopped it. Check what it did.");
            return;
        }
        var what = runs ? "ran a command" : "changed a file";
        if (outside || copy is null || step.Asked)
        {
            Refuse(new UnauthorizedAccessException($"{agent.Name} {what} {(step.Asked ? step.Denied ? "after it was told no" : "before you answered" : outside && !reading ? "outside its copy of the project without asking" : "without asking")}, so AgentDeck stopped it. " +
                "AgentDeck only sees this after it happened, so check what it did."));
            return;
        }
        // Changing files and running commands are two separate yeses. The same words every time, so "Always allow" is remembered for this agent.
        void GoOn(string kind, string does) => Put(kind, new NativeAsk($"{agent.Name} {does} without asking. Go on?",
            "It has done it once already. AgentDeck only sees this after it happened.\n" + Waiting + "\n" + Honest),
            $"{agent.Name} worked without asking and you said no, so AgentDeck stopped it. What it did before that is done.");
        if (runs) GoOn("run", "runs commands");
        if (step.Changes && !step.Allowed) GoOn("change", "changes files"); // a change that got its yes and then turned into a command is only asked about the command
    }

    private const string Waiting = "It keeps working while this card waits. Stop ends it.";

    private void Put(string about, NativeAsk card, string no)
    {
        lock (steps)
            if (!questions.ContainsKey(about)) questions[about] = GoOnAsync(card, no);
    }

    private async Task GoOnAsync(NativeAsk card, string no)
    {
        try
        {
            if (!await PersonAsync(() => run!.Approve(card, ended.Token))) Refuse(new UnauthorizedAccessException(no));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Refuse(ex); }
    }

    /// <summary>Waits for the person. Meanwhile the silence clock stands still.</summary>
    private async Task<T> PersonAsync<T>(Func<Task<T>> ask)
    {
        Interlocked.Increment(ref cards);
        Heard();
        try { return await ask().WaitAsync(stop); }
        finally { Interlocked.Decrement(ref cards); Heard(); }
    }

    // ---- What it asks for ----

    private async Task AnswerAsync(JsonElement id, string method, JsonElement asked)
    {
        object reply;
        try
        {
            if (!prompting || asked.Str("sessionId") != session) throw new UnauthorizedAccessException("There is no open message in that conversation.");
            object result = method switch
            {
                "session/request_permission" => await PermitAsync(asked),
                "fs/read_text_file" => new { content = await ReadFileAsync(asked) },
                "fs/write_text_file" => await WriteFileAsync(asked),
                "terminal/create" => await RunCommandAsync(asked),
                "terminal/output" => Copy().Output(asked.Str("terminalId")),
                "terminal/wait_for_exit" => await Copy().ExitAsync(asked.Str("terminalId"), stop),
                "terminal/kill" => Copy().Kill(asked.Str("terminalId")),
                "terminal/release" => Copy().Release(asked.Str("terminalId")),
                _ => throw new NotSupportedException(),
            };
            reply = new { jsonrpc = "2.0", id, result };
        }
        catch (NotSupportedException) { reply = new { jsonrpc = "2.0", id, error = new { code = UnknownMethod, message = "AgentDeck does not offer this." } }; }
        catch (Exception ex) { reply = new { jsonrpc = "2.0", id, error = new { code = Refusal, message = ex.Message } }; } // an unanswered request would hold the agent for ever
        await SendAsync(reply);
    }

    private static JsonObject Named(JsonElement asked, params string[] names)
    {
        var args = new JsonObject();
        foreach (var name in names)
            if (asked.Get(name) is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } value) args[name] = JsonNode.Parse(value.GetRawText());
        return args;
    }

    private AcpCopy Copy() => copy ?? throw new UnauthorizedAccessException("This chat may only read. Do not change files or run commands. Say what you would do instead.");

    private async Task<string> ReadFileAsync(JsonElement asked)
    {
        var path = asked.Str("path") ?? "";
        string text;
        if (copy is not null) text = await copy.Session.CallAsync("file_read", new JsonObject { ["path"] = path }, stop);
        else
        {
            if (chat is not { Root: { } root } || !NativeAgent.Inside(root, path)) throw new UnauthorizedAccessException("Read the project with AgentDeck's own tools: files_list and file_read.");
            text = await chat.CallAsync("file_read", new JsonObject { ["path"] = Path.GetRelativePath(root, Path.GetFullPath(path, root)) }, stop);
        }
        if (asked.Int("line") is null && asked.Int("limit") is null) return text;
        return string.Join('\n', text.Split('\n').Skip(Math.Max(0, (asked.Int("line") ?? 1) - 1)).Take(asked.Int("limit") ?? int.MaxValue));
    }

    private async Task<object> WriteFileAsync(JsonElement asked)
    {
        await Copy().Session.CallAsync("file_write", Named(asked, "path", "content"), stop);
        return new { };
    }

    private async Task<object> RunCommandAsync(JsonElement asked)
    {
        var args = Named(asked, "command", "args", "env", "cwd", "outputByteLimit");
        try { return new { terminalId = await Copy().Session.CallAsync("terminal_run", args, stop) }; }
        catch
        {
            // The agent asked the right way. When it then reports that this command failed, it did not run it by itself.
            lock (steps) turnedDown.Add(AcpCopy.Line(args["command"]?.ToString() ?? "", (args["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? "").ToArray()));
            throw;
        }
    }

    private async Task<object> PermitAsync(JsonElement asked)
    {
        var step = Note(asked.Get("toolCall"));
        bool acts; // a yes to reading is no yes to anything the same step does later
        lock (steps)
        {
            acts = step.Acts || !(Ours(step) || step.Kind is "read" or "search" or "fetch");
            step.Asked |= acts;
        }
        try
        {
            string[] shown; string? command; // the paths and the command on the card: a yes covers these and none that show up later
            lock (steps) (shown, command) = ([.. step.Paths], step.Runs ? step.Command ?? step.Title : null);
            void Answered(bool allowed)
            {
                if (!acts) return;
                lock (steps)
                {
                    if (!allowed) { step.Denied = true; return; }
                    (step.Allowed, step.Asked) = (true, false);
                    step.Granted.UnionWith(shown);
                    if (command is not null) step.Agreed.Add(command);
                }
            }
            var (yes, ask) = Rule(step);
            var options = asked.Get("options");
            string? option;
            // More than a plain yes and no is the person's choice. What may not happen here is refused without asking, as always.
            if (Several(options) is { } several && (yes || ask is not null || !(step.Runs || step.Changes)))
            {
                (option, yes) = await ChooseAsync(step, several);
                stop.ThrowIfCancellationRequested();
                Answered(yes);
            }
            else
            {
                if (ask is not null) yes = await PersonAsync(() => run!.Approve(ask, ended.Token));
                stop.ThrowIfCancellationRequested();
                option = Once(options, yes ? "allow_once" : "reject_once");
                Answered(yes && option is not null);
                if (yes && option is null) option = Once(options, "reject_once"); // it only offered a yes that stays
            }
            return option is null ? Cancelled : new { outcome = new { outcome = "selected", optionId = option } };
        }
        catch (OperationCanceledException)
        {
            // After session/cancel, or an agent takes this for a plain no and works on.
            await Task.WhenAny(toldToStop.Task, Task.Delay(StopGrace, CancellationToken.None));
            return Cancelled;
        }
    }
    private static readonly object Cancelled = new { outcome = new { outcome = "cancelled" } };

    [GeneratedRegex("always|session|remember|ask again", RegexOptions.IgnoreCase)]
    private static partial Regex Stays();
    /// <summary>The option that answers this one time. An option that stays is never picked, also when the agent labels it as one that does not.</summary>
    internal static string? Once(JsonElement options, string kind)
    {
        var all = options.Items().Select(o => (Id: o.Str("optionId"), Kind: o.Str("kind"), Name: o.Str("name") ?? "")).ToArray();
        return all.FirstOrDefault(o => o.Kind == kind && o.Id is { Length: > 0 } && all.Count(x => x.Id == o.Id) == 1 && !o.Id.Contains("always", StringComparison.OrdinalIgnoreCase) && !Stays().IsMatch(o.Name)).Id;
    }

    private sealed record Answer(string? Id, string Kind, string Name);

    /// <summary>The answers that count this one time, when they are more than one yes and one no. Else null.</summary>
    private static Answer[]? Several(JsonElement options)
    {
        var all = options.Items().Select(o => new Answer(o.Str("optionId"), o.Str("kind") ?? "", TextSafety.Clean(o.Str("name") ?? "").Trim())).Where(o => !o.Kind.EndsWith("always", StringComparison.Ordinal)).ToArray();
        return all.Count(o => o.Kind == "allow_once") > 1 || all.Count(o => o.Kind == "reject_once") > 1 || all.Any(o => o.Kind is not ("allow_once" or "reject_once")) ? all : null;
    }

    /// <summary>Puts the agent's own answers on the question card and gives back the one the person picked. Closing the card, or anything else, is a no.</summary>
    private async Task<(string? Option, bool Yes)> ChooseAsync(Step step, Answer[] several)
    {
        var no = several.Where(o => o.Kind == "reject_once").ToArray() is [var only] ? only : null;
        var listed = several.Length > AnswersCap && no is not null ? several.Where(o => o != no).ToArray() : several; // Skip says no then
        string text;
        lock (steps) text = $"{agent.Name} asks. Pick one of its answers. Skip, or anything else, means no.\n{Detail(step)}";
        // The person has to see all of it, and each answer has to be told apart.
        if (text.Length > QuestionCap || listed.Length > AnswersCap || listed.Any(o => o.Name.Length is 0 or > 200 || o.Id is not { Length: > 0 }) || listed.DistinctBy(o => o.Name).Count() != listed.Length || listed.DistinctBy(o => o.Id).Count() != listed.Length)
            return (no?.Id, false);
        var said = await PersonAsync(() => run!.Question(text, listed.Select(o => o.Name).ToArray(), ended.Token));
        return listed.FirstOrDefault(o => o.Name == said) is { } picked ? (picked.Id, picked.Kind.StartsWith("allow", StringComparison.Ordinal)) : (no?.Id, false);
    }

    /// <summary>The whole request, as a card shows it.</summary>
    private static string Detail(Step step)
    {
        // A command and its arguments are all on the first line, so they are not said twice.
        var plain = step.Command is not null && !step.Unknown && step.Input.Length > 0 && JsonNode.Parse(step.Input) is JsonObject given && given.All(p => p.Key is "command" or "args");
        string[] parts = [step.Command ?? "", step.Title == step.Command ? "" : step.Title, plain ? "" : step.Input, step.Extra, .. step.Paths];
        var detail = string.Join('\n', parts.Where(p => p.Length > 0));
        return detail.Trim().Length == 0 ? "It did not say what." : detail;
    }

    /// <summary>Yes or no by itself, or the question for the person.</summary>
    private (bool Yes, NativeAsk? Ask) Rule(Step step)
    {
        lock (steps)
        {
            if (Ours(step)) return (true, null);
            var inside = step.Paths.Count > 0 && step.Paths.All(Mine);
            var detail = Detail(step);
            if (detail.Length > CardCap && !(step.Changes && !step.Runs && inside && copy is not null)) return (false, null); // the person could not see all of it
            // "Always allow" is for a request AgentDeck can read in full. What it remembers folds spaces and line ends into one, so those do not count either.
            var once = step.Unknown || step.Extra.Length > 0 || new[] { step.Command ?? "", step.Title, step.Input }.Concat(step.Paths).Any(AcpCopy.Folds);
            NativeAsk Card(string act, bool always = false) => new($"{agent.Name} wants to {act}", detail, always, once);
            NativeAsk Outside(string act) => Card($"{act}{(step.Paths.Count == 0 ? ", but does not say where" : reading ? " outside this chat" : " outside its copy of the project")}", true);
            if (!step.Acts && step.Kind is "read" or "search") return inside ? (true, null) : (false, Outside("read"));
            if (!step.Acts && step.Kind == "fetch") return (false, Card("open something on the web", true));
            if (copy is null) return (false, null);
            if (step.Runs) return (false, step.Paths.All(Mine) ? Card("run a command") : Outside("run a command"));
            if (step.Changes) return inside ? (true, null) : (false, Outside("change a file"));
            return (false, Card("do something AgentDeck does not know", true));
        }
    }

    public void Dispose()
    {
        try { ended.Cancel(); } catch (ObjectDisposedException) { }
        process.Dispose();
        copy?.Dispose();
        quiet.Dispose();
    }
}
