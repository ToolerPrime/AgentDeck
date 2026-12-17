using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <param name="Primary">Smart routing gives Ultron everyday work first.</param>
/// <param name="Desktop">Ultron may use the real mouse and keyboard, one approved app at a time.</param>
/// <param name="Talk">Saying "Ultron" wakes him, and he answers out loud.</param>
/// <param name="ReadReplies">He also reads out his answers to typed messages.</param>
internal sealed record UltronOptions(bool On = false, string Source = "", string Python = "", string Model = "", string BaseUrl = UltronClient.OllamaUrl, string? Secret = null, bool Primary = true, bool Desktop = false,
    bool Talk = false, bool ReadReplies = false, string Voice = "bm_lewis");

/// <summary>
/// Ultron (OpenUltron's assistant core) as an AgentDeck engine. Ultron/host.py runs it in one long-lived worker process and talks
/// JSON lines, so its browser window stays open between messages. AgentDeck chooses the model, approves the actions and runs its own tools.
/// </summary>
internal static class UltronClient
{
    internal const string OllamaUrl = "http://127.0.0.1:11434/v1";
    internal const string AskAgent = "ask_agent";
    // Tool schemas alone take about 5K tokens; page text and up to 12 tool rounds need the rest.
    private const int ContextTokens = 32768;

    internal static bool Installed(UltronOptions o) => File.Exists(o.Python) && File.Exists(Path.Combine(o.Source, "src", "ultron", "server", "ultron_brain.py")) && HermesClient.BaseInterpreter(o.Python);

    /// <summary>True for a model served from this PC: Ollama or AgentDeck's managed llama.cpp, on any loopback port. Ollama's "-cloud" models forward to cloud providers and do not count. A loopback gateway (OmniRoute) is indistinguishable from a local server here.</summary>
    internal static bool OnThisPc(UltronOptions o) => IsLoopback(o) && !o.Model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) && !o.Model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase);
    internal static bool IsLoopback(UltronOptions o) => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) && url.IsLoopback;
    private static bool UsesOllama(UltronOptions o) => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) && url is { IsLoopback: true, Port: 11434 };

    /// <summary>What Ultron can do at all. Repository edits, images, PDFs, connected apps and other computers stay with the agents built for them.</summary>
    internal static bool Supports(TaskNeeds needs, UltronOptions o) =>
        !needs.Edits && !needs.Pdf && !needs.Explicit && !needs.Connector && !needs.GitHub && !needs.Globe && needs.NoExecutor is null && needs.Target == ToolTarget.Embedded
        && (needs.Desktop ? o.Desktop || needs.AppOnly : !needs.Vision);

    /// <summary>Whether Smart routing gives Ultron this task first. Hard, long or specialist work goes to the capability router instead.</summary>
    internal static bool Leads(TaskNeeds needs, UltronOptions o, Settings settings, bool localOnly) =>
        o is { On: true, Primary: true } && Supports(needs, o) && Blocker(o, settings, localOnly) is null
        && needs.Tier != Tier.Heavy && needs.Lead is null && !needs.CodeRun && !needs.Research;

    /// <summary>Why Ultron cannot run under the current settings, or null.</summary>
    internal static string? Blocker(UltronOptions o, Settings settings, bool localOnly) =>
        !Installed(o) ? "Ultron is not set up yet (Settings, Ultron)."
        : !o.On ? "Ultron is turned off (Settings, Ultron)."
        : settings.LocalPaused && OnThisPc(o) ? "Local models are paused in Settings."
        : settings.OffModels?.Contains(o.Model) == true && OnThisPc(o) ? $"{o.Model} is turned off in Settings, LLMs."
        : localOnly && !OnThisPc(o) ? "This chat is set to local models only, and Ultron is set to a model that may run off this PC. Type /routing auto to allow it."
        : null;

    internal static void Validate(UltronOptions o)
    {
        if (!Installed(o)) throw new InvalidOperationException("Set up Ultron in Settings, under Ultron.");
        if (string.IsNullOrWhiteSpace(o.Model)) throw new InvalidOperationException("Choose a model for Ultron in Settings, under Ultron.");
        if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0 || url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback))
            throw new InvalidOperationException("Ultron needs an HTTPS model endpoint, or HTTP on this PC.");
    }

    /// <summary>AgentDeck tools Ultron gets for this task. Its own browser and desktop control replace AgentDeck's, except for downloads, which AgentDeck verifies.</summary>
    internal static string[] DeckNames(WorkspaceSession session) => session.Allowed.Where(n => !n.StartsWith("computer_", StringComparison.Ordinal) && (session.Needs.Download || !n.StartsWith("browser_", StringComparison.Ordinal))).ToArray();
    private static readonly string[] OwnBrowser = ["browser_open", "browser_read", "browser_click", "browser_type", "browser_key", "browser_devtools"];

    private static JsonArray Tools(WorkspaceSession session)
    {
        var tools = DeckTools.Definitions(DeckNames(session));
        if (session.Delegate is not null)
            tools.Add(new JsonObject { ["name"] = AskAgent, ["description"] = "Hand a whole task to a stronger agent (Claude Code or Codex) that reads and reasons better than you, and get its answer. Use it for coding questions, long or careful analysis, or when you are unsure. It cannot see this chat, so write the full task with every fact it needs. It answers in text.",
                ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}""") });
        return tools;
    }

    // shortcut: one worker, so a second chat waits for the first to finish. Give each chat its own worker if people run several Ultron chats at once.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static ProviderProcess? worker;
    private static string workerKey = "";

    /// <summary>Ends the worker and its browser window. Apps Ultron opened for the user stay open.</summary>
    internal static void Stop() { var old = Interlocked.Exchange(ref worker, null); old?.Dispose(); }

    private static async Task<ProviderProcess> WorkerAsync(UltronOptions o, string model, string home, CancellationToken ct)
    {
        var key = string.Join('\n', o.Source, o.Python, model, o.BaseUrl, o.Secret, o.Desktop, home);
        if (worker is not null && workerKey == key) return worker;
        Stop();
        Directory.CreateDirectory(home);
        var started = new ProviderProcess(o.Python, home, ["-X", "utf8", Path.Combine(AppContext.BaseDirectory, "Ultron", "host.py")],
            new Dictionary<string, string> { ["PYTHONDONTWRITEBYTECODE"] = "1", ["GMAIL_ADDRESS"] = "", ["GMAIL_APP_PASSWORD"] = "" }, withoutConnectorSecrets: true, killTree: false);
        worker = started; workerKey = key;
        await started.SendAsync(new { type = "init", source = o.Source, home, endpoint = o.BaseUrl, model, api_key = o.Secret is null ? null : Connectors.Unprotect(o.Secret), ollama = UsesOllama(o), desktop = o.Desktop }, ct);
        using var ready = JsonDocument.Parse(await started.ReadLineAsync(ct) ?? throw await started.FailureAsync("Ultron", ct));
        if (ready.RootElement.Str("type") != "ready") throw new InvalidOperationException("Ultron could not start: " + TextSafety.Clean(ready.RootElement.Str("message") ?? "no details"));
        return started;
    }

    /// <summary>Starts the worker with these options and nothing else, so a broken install shows up in Settings and not in a chat.</summary>
    internal static async Task CheckAsync(UltronOptions options, string home, CancellationToken ct)
    {
        Validate(options);
        await Gate.WaitAsync(ct);
        try { await WorkerAsync(options, UsesOllama(options) ? await OllamaClient.PrepareContextModelAsync(options.Model, "ultron", ContextTokens, ct) : options.Model, home, ct); }
        catch { Stop(); throw; }
        finally { Gate.Release(); }
    }

    internal static async Task<AgentResult> RunAsync(string context, Action<string> delta, CancellationToken ct)
    {
        var session = WorkspaceSession.Current.Value ?? throw new InvalidOperationException("Ultron requires an active AgentDeck task.");
        var options = session.Ultron ?? throw new InvalidOperationException("Set up Ultron in Settings, under Ultron.");
        var home = session.UltronHome ?? throw new InvalidOperationException("No Ultron data folder was assigned.");
        Validate(options);
        await Gate.WaitAsync(ct);
        IDisposable? slot = null;
        var settled = false; // the worker finished its turn, so the next message can reuse it
        try
        {
            var ollama = UsesOllama(options);
            if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
            var process = await WorkerAsync(options, ollama ? await OllamaClient.PrepareContextModelAsync(options.Model, "ultron", ContextTokens, ct) : options.Model, home, ct);
            await process.SendAsync(new { type = "run", chat = session.ProjectId, context, prompt = session.Goal, tools = Tools(session), drop = session.Needs.Download ? OwnBrowser : [] }, ct);
            while (await process.ReadLineAsync(ct) is { } line)
            {
                using var parsed = JsonDocument.Parse(line);
                var item = parsed.RootElement;
                switch (item.Str("type"))
                {
                    case "text": delta(item.Str("text") ?? ""); break;
                    case "tool" when item.Str("phase") == "start":
                        AgentActivity.Report(ActivityKind.Connector, "Ultron · " + item.Str("name"));
                        if (!item.True("read")) session.Began();
                        break;
                    case "tool": if (item.True("ok")) session.Succeeded(); break;
                    case "ask":
                    {
                        // The reviewer model and the agents below need the GPU that Ultron's model is holding.
                        slot?.Dispose(); slot = null;
                        var (ok, why) = session.Approve is null ? (false, "Error: this task cannot ask for approval.") : await session.Approve(item.Str("title") ?? "Ultron", item.Str("detail") ?? "", item.True("ask"));
                        if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
                        await process.SendAsync(new { type = "reply", ok, why }, ct);
                        break;
                    }
                    case "call":
                    {
                        slot?.Dispose(); slot = null;
                        string text;
                        try
                        {
                            var args = JsonNode.Parse(item.Get("args").GetRawText()) as JsonObject ?? [];
                            var name = item.Str("name") ?? "";
                            if (name != AskAgent) text = await session.CallAsync(name, args, ct);
                            else
                            {
                                AgentActivity.Report(ActivityKind.Connector, "Ultron · " + AskAgent);
                                text = session.Delegate is null ? "Error: no other agent is available." : await session.Delegate(args["task"]?.ToString() ?? "", ct);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or JsonException or UnauthorizedAccessException or ArgumentException or IOException) { text = "Error: " + TextSafety.Clean(ex.Message); }
                        if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
                        await process.SendAsync(new { type = "reply", text = text.Length > 14000 ? text[..14000] + "\n[truncated]" : text }, ct);
                        break;
                    }
                    case "error":
                        settled = true;
                        throw new InvalidOperationException("Ultron: " + Redact(item.Str("message") ?? "the run failed", options));
                    case "done":
                    {
                        settled = true;
                        var answer = TextSafety.Answer(item.Str("text") ?? "").Trim();
                        if (answer.Length == 0) throw new InvalidOperationException("Ultron returned no answer.");
                        if (session.Needs is { Tools: true, ExecutionRequired: true } && session.SuccessfulCalls == 0 && !item.True("declined") && !answer.EndsWith('?'))
                            throw new UnexecutedToolTaskException("Ultron answered without carrying out any action. No success was recorded.");
                        return new AgentResult(Redact(answer, options), item.Int("input"), item.Int("output"));
                    }
                }
            }
            throw await process.FailureAsync("Ultron", ct);
        }
        finally
        {
            if (!settled) Stop(); // cancelled or crashed half way: never reuse a worker with an answer still in its pipe
            slot?.Dispose();
            Gate.Release();
        }
    }

    private static string Redact(string text, UltronOptions o) => TextSafety.Clean(o.Secret is null ? text : text.Replace(Connectors.Unprotect(o.Secret), "[redacted]"));
}
