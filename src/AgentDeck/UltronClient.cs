using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <param name="Primary">Smart routing gives Ultron everyday work first.</param>
/// <param name="Desktop">Ultron may use the real mouse and keyboard, one approved app at a time.</param>
/// <param name="Talk">Saying "Ultron" wakes him, and he answers out loud.</param>
/// <param name="ReadReplies">He also reads out his answers to typed messages.</param>
/// <param name="ForJarvis">Jarvis works with Ultron's brain and tools (never the Skyrim ones), and Ultron gets the HUD's readings. Off = both as they were.</param>
/// <param name="JarvisReads">Jarvis reads out answers to typed messages.</param>
internal sealed record UltronOptions(bool On = false, string Source = "", string Python = "", string Model = "", string BaseUrl = UltronClient.OllamaUrl, string? Secret = null, bool Primary = true, bool Desktop = false,
    bool Talk = false, bool ReadReplies = false, string Voice = "bm_lewis", bool ForJarvis = false, bool JarvisReads = false);

/// <summary>
/// Ultron (OpenUltron's assistant core) as an AgentDeck engine. Ultron/host.py runs it in one long-lived worker process and talks
/// JSON lines, so its browser window stays open between messages. AgentDeck chooses the model, approves the actions and runs its own tools.
/// </summary>
internal static class UltronClient
{
    internal const string OllamaUrl = "http://127.0.0.1:11434/v1";
    /// <summary>Stands in for the endpoint when Ultron's model is a GGUF model served by AgentDeck's own managed llama-server. The real address and key exist only while that server runs.</summary>
    internal const string ManagedUrl = "agentdeck-managed://gguf";
    internal const string AskAgent = "ask_agent";
    /// <summary>Stands in for the endpoint when Ultron thinks with a subscription: GPT on the signed-in Codex, Claude on the signed-in Claude Code.</summary>
    internal const string SubscriptionUrl = "agentdeck-subscription://";
    /// <summary>The subscription choices. Agent null is Auto: GPT or Claude, and which of their models, chosen for each task.</summary>
    internal static readonly (Agent? Agent, string Model, string Url)[] Subscriptions =
        [(null, "Auto · GPT or Claude, model picked per task", SubscriptionUrl + "auto"), (Agent.Codex, "GPT · ChatGPT plan (Codex)", SubscriptionUrl + "codex"), (Agent.Claude, "Claude · Claude plan (Claude Code)", SubscriptionUrl + "claude")];
    /// <summary>True when Ultron thinks with the user's subscriptions (Auto, GPT or Claude).</summary>
    internal static bool OnSubscription(UltronOptions o) => Subscriptions.Any(s => s.Url == o.BaseUrl);
    /// <summary>Codex or Claude when Ultron is set to that one subscription; null for Auto and everything else.</summary>
    internal static Agent? Subscription(UltronOptions o) => Subscriptions.Where(s => s.Url == o.BaseUrl).Select(s => s.Agent).FirstOrDefault();

    // GPT models per task tier, best first. Only models the Codex sign-in actually offers are used; none offered means Codex's own default.
    // Quick asks get Terra at low effort, not Luna: Ultron carries the browser on every task, and a short "click the download button"
    // on a real site needs a model that drives pages reliably.
    private static readonly string[][] GptByTier = [["gpt-5.6-terra", "gpt-5.5"], ["gpt-5.6-terra", "gpt-5.5"], ["gpt-6-astra", "gpt-5.6-sol"]];
    /// <summary>Claude's model for Ultron at every tier: Opus 4.8 is strong and uses less of the Claude plan than the newest Opus.</summary>
    internal const string ClaudeModel = "claude-opus-4-8";

    /// <summary>
    /// What Ultron thinks with for a task of this tier, in the order to try: GPT models and effort from the task's size, and Claude on
    /// Opus 4.8. Auto puts Claude first for heavy tasks and GPT first otherwise. Paused providers are left out.
    /// </summary>
    internal static UltronPick[] Picks(UltronOptions o, Settings settings, Tier tier)
    {
        var plan = Smart.Decide(settings, tier, "Ultron", false, stageFloor: false);
        var gpt = new UltronPick(Agent.Codex, GptByTier[(int)tier], plan.CodexEffort);
        var claude = new UltronPick(Agent.Claude, [ClaudeModel], "");
        var order = Subscription(o) switch
        {
            Agent.Codex => [gpt],
            Agent.Claude => [claude],
            _ when !OnSubscription(o) => [],
            _ => tier == Tier.Heavy ? new[] { claude, gpt } : [gpt, claude],
        };
        return order.Where(p => p.Agent == Agent.Codex ? !settings.CodexPaused : !settings.ClaudePaused && settings.ClaudeCreditsOff).ToArray();
    }
    // Tool schemas alone take about 5K tokens; page text and up to 12 tool rounds need the rest.
    private const int ContextTokens = 32768;

    internal static bool Installed(UltronOptions o) => File.Exists(o.Python) && File.Exists(Path.Combine(o.Source, "src", "ultron", "server", "ultron_brain.py")) && HermesClient.BaseInterpreter(o.Python);

    /// <summary>True only for a model that runs on this PC. A gateway on loopback (OmniRoute) forwards to cloud providers, and so do Ollama's "-cloud" models.</summary>
    internal static bool OnThisPc(UltronOptions o) => IsManagedGguf(o) || UsesOllama(o) && Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url)
        && RuntimeAttestation.Classify(url) == EndpointClass.OllamaDefault && !RuntimeAttestation.RemoteModelName(o.Model);
    /// <summary>True for a model choice such as "GGUF · name" that runs on AgentDeck's managed llama-server.</summary>
    internal static bool IsManagedGguf(UltronOptions o) => o.BaseUrl == ManagedUrl && o.Model.StartsWith(RuntimeAttestation.ModelPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Why a managed GGUF model cannot count as local right now, or null. Trusted only when AgentDeck itself started the process behind the endpoint
    /// (RuntimeAttestation), never because the address is on loopback. With no live runtime it passes only if AgentDeck can start one at run time,
    /// and RunAsync checks the attestation again before anything is sent.
    /// </summary>
    internal static string? ManagedBlocker(UltronOptions o) =>
        RuntimeAttestation.ForModel(o.Model) is { } live && RuntimeAttestation.IsLocal(RuntimeAttestation.Classify(live.Endpoint)) ? null
        : RuntimeAttestation.EnsureRunning is not null ? null
        : $"{o.Model} is not running under AgentDeck's managed GGUF runtime, so Ultron cannot treat it as a model on this PC. Start it from the model list, then try again.";

    private static bool UsesOllama(UltronOptions o) => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) && url is { IsLoopback: true, Port: 11434 };

    /// <summary>What Ultron can do at all. Repository edits, images, PDFs, connected apps and other computers stay with the agents built for them.</summary>
    internal static bool Supports(TaskNeeds needs, UltronOptions o) =>
        !needs.Edits && !needs.Pdf && !needs.Explicit && !needs.Connector && !needs.GitHub && !needs.Globe && needs.NoExecutor is null && needs.Target != ToolTarget.RemoteComputer
        && (needs.Desktop ? o.Desktop || needs.AppOnly : !needs.Vision);

    /// <summary>Whether Smart routing gives Ultron this task first. Hard, long or specialist work goes to the capability router instead.</summary>
    internal static bool Leads(TaskNeeds needs, UltronOptions o, Settings settings, bool localOnly) =>
        o is { On: true, Primary: true } && Supports(needs, o) && Blocker(o, settings, localOnly) is null
        && needs.Tier != Tier.Heavy && needs.Lead is null && !needs.CodeRun && !needs.Research;

    /// <summary>
    /// The task as Ultron leads it, or null when normal routing answers. voice is who was spoken to, null for a typed message. Jarvis needs the user's switch.
    /// addedDesktop: the screen tools were put on a command that did not ask for the screen, so they do not count against Ultron.
    /// </summary>
    internal static TaskNeeds? LeadNeeds(TaskNeeds needs, UltronOptions o, Settings settings, bool localOnly, string? voice, bool addedDesktop)
    {
        if (voice == "Jarvis" && !o.ForJarvis) return null;
        if (addedDesktop) needs = needs with { Desktop = false };
        return Leads(needs, voice is null ? o : o with { Primary = true }, settings, localOnly) ? needs : null;
    }

    /// <summary>Whose voice reads a finished answer to a typed message, or null for none.</summary>
    internal static string? ReadsTyped(Agent agent, bool jarvisOn, UltronOptions o) =>
        agent == Agent.Ultron && o.ReadReplies ? "Ultron" : jarvisOn && o.JarvisReads ? "Jarvis" : null;

    /// <summary>Why Ultron cannot run under the current settings, or null.</summary>
    internal static string? Blocker(UltronOptions o, Settings settings, bool localOnly) =>
        !Installed(o) ? "Ultron is not set up yet (Settings, Ultron)."
        : !o.On ? "Ultron is turned off (Settings, Ultron)."
        : settings.LocalPaused && OnThisPc(o) ? "Local models are paused in Settings."
        : settings.OffModels?.Contains(o.Model) == true && OnThisPc(o) ? $"{o.Model} is turned off in Settings, LLMs."
        : IsManagedGguf(o) && ManagedBlocker(o) is { } why ? why
        : OnSubscription(o) && Picks(o, settings, Tier.Standard).Length == 0 ? Subscription(o) switch
        {
            Agent.Codex => "Codex is paused in Settings, so Ultron cannot think with GPT.",
            Agent.Claude => "Claude is paused in Settings (or its usage-credits check is not confirmed), so Ultron cannot think with Claude.",
            _ => "Codex and Claude are both paused in Settings (Claude also needs its usage-credits check), so Ultron has no subscription model to think with.",
        }
        : localOnly && !OnThisPc(o) ? "This chat is set to local models only, and Ultron is set to a model that may run off this PC. Type /routing auto to allow it."
        : null;

    internal static void Validate(UltronOptions o)
    {
        if (!Installed(o)) throw new InvalidOperationException("Set up Ultron in Settings, under Ultron.");
        if (string.IsNullOrWhiteSpace(o.Model)) throw new InvalidOperationException("Choose a model for Ultron in Settings, under Ultron.");
        if (IsManagedGguf(o) || OnSubscription(o)) return;
        if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0 || url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback))
            throw new InvalidOperationException("Ultron needs an HTTPS model endpoint, or HTTP on this PC.");
    }

    /// <summary>
    /// Ultron is the user's everyday agent: whatever the words looked like, it may browse in AgentDeck's Browser tab, download and use the
    /// terminal. Each of those still passes WorkspaceSession.CallAsync and asks the user where AgentDeck always asks.
    /// </summary>
    internal static TaskNeeds Kit(TaskNeeds needs) => needs with { Browser = true, Download = true, Terminal = true, Settings = true, Team = true };

    /// <summary>AgentDeck tools Ultron gets for this task. Websites open in AgentDeck's own Browser tab; desktop work goes through AgentDeck's computer use like every agent's,
    /// unless the person has not let Ultron use the mouse and keyboard (desktop).
    /// No browser_screenshot: host.py passes only text back, so the picture would never reach the model.</summary>
    internal static string[] DeckNames(WorkspaceSession session, bool desktop = true) => session.Allowed.Where(n => n != "browser_screenshot" && (desktop || session.ScreenControl || !n.StartsWith("computer_", StringComparison.Ordinal))).ToArray();
    /// <summary>Ultron's own tools that would open a separate Edge window or the default browser instead of AgentDeck's Browser tab.</summary>
    internal static readonly string[] OwnBrowser = ["browser_open", "browser_read", "browser_click", "browser_type", "browser_key", "browser_devtools", "open_website"];

    /// <summary>The sentence a saved agent's prelude ends on: its soul, memory and skills all come before it.</summary>
    private const string PreludeEnd = "To remember something for future chats, add one ```memory block";
    /// <summary>The same for a member of a project team (TeamPersona).</summary>
    internal const string TeamPreludeEnd = "To retain a fact for yourself in this project, use a fenced memory block.";

    /// <summary>
    /// The background cut to the model's real context (room is in characters, about a quarter of the context in tokens). A saved
    /// agent's prelude stays whole while it leaves a quarter of the room for the newest messages; otherwise the middle goes.
    /// </summary>
    internal static string Background(string context, int room)
    {
        if (room <= 0 || context.Length <= room) return context;
        var head = room / 4; // AgentDeck puts the summary and newest messages near the end
        var mark = context.IndexOf(PreludeEnd, StringComparison.Ordinal);
        if (mark < 0) mark = context.IndexOf(TeamPreludeEnd, StringComparison.Ordinal);
        if (mark >= 0 && context.IndexOf('\n', mark) is var end and >= 0) head = Math.Clamp(end + 1, head, room - room / 4);
        return context[..head] + "\n[...]\n" + context[^(room - head)..];
    }

    private static JsonArray Tools(WorkspaceSession session, bool desktop)
    {
        var tools = DeckTools.Definitions(DeckNames(session, desktop));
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

    private static async Task<ProviderProcess> WorkerAsync(UltronOptions o, string model, string home, RuntimeAttestation? managed, CancellationToken ct)
    {
        // A new port or key (the managed server restarted) gives a new key here, so a worker holding the old key is replaced, never reused.
        var key = string.Join('\n', o.Source, o.Python, model, o.BaseUrl, o.Secret, o.Desktop, home, managed?.Pid, managed?.StartUtc.Ticks, managed?.Port, managed?.KeyFingerprint, managed?.ContextTokens);
        if (worker is not null && workerKey == key) return worker;
        Stop();
        Directory.CreateDirectory(home);
        var started = new ProviderProcess(o.Python, home, ["-X", "utf8", Path.Combine(AppContext.BaseDirectory, "Ultron", "host.py")],
            WorkerEnvironment(managed), withoutConnectorSecrets: true, killTree: false);
        worker = started; workerKey = key;
        var bridge = OnSubscription(o) ? (Subscription(o)?.ToString() ?? "auto").ToLowerInvariant() : null;
        await started.SendAsync(new { type = "init", source = o.Source, home, endpoint = managed is null && bridge is null ? o.BaseUrl : "", model, api_key = managed is not null || bridge is not null || o.Secret is null ? null : Connectors.Unprotect(o.Secret), ollama = UsesOllama(o), desktop = o.Desktop, managed = managed is not null, bridge }, ct);
        using var ready = JsonDocument.Parse(await started.ReadLineAsync(ct) ?? throw await started.FailureAsync("Ultron", ct));
        if (ready.RootElement.Str("type") != "ready") throw new InvalidOperationException("Ultron could not start: " + TextSafety.Clean(ready.RootElement.Str("message") ?? "no details"));
        return started;
    }

    /// <summary>The managed runtime's address and key reach the worker through its environment, or its private stdin pipe when the server restarted mid-run: never argv, the init message, prompts or logs.</summary>
    private static Dictionary<string, string> WorkerEnvironment(RuntimeAttestation? managed)
    {
        var env = new Dictionary<string, string> { ["PYTHONDONTWRITEBYTECODE"] = "1", ["GMAIL_ADDRESS"] = "", ["GMAIL_APP_PASSWORD"] = "" };
        if (managed is not null) { env["AGENTDECK_ULTRON_ENDPOINT"] = managed.Endpoint.AbsoluteUri.TrimEnd('/'); env["AGENTDECK_ULTRON_KEY"] = managed.RevealKey(); }
        return env;
    }

    /// <summary>The context Ultron may plan for: its own wish, never more than the managed server was actually started with.</summary>
    internal static int ContextFor(RuntimeAttestation? managed) => managed is { ContextTokens: > 0 } m ? Math.Min(ContextTokens, m.ContextTokens) : ContextTokens;

    /// <summary>
    /// Everything a managed-GGUF Ultron run holds: the one local inference slot (the same one a GGUF chat takes, so Ollama and other models wait
    /// instead of killing or displacing the server) and a lease on the attested runtime. The slot is released while Ultron waits for an approval or
    /// a tool, because those need the GPU or other local models (a second take of the slot by this process would wait forever). The lease stays until
    /// one of them really needs the GPU (a local render, another local model): then this run gives it up and ResumeAsync starts the server again.
    /// </summary>
    internal sealed class ManagedHold : IDisposable
    {
        /// <summary>Takes the shared slot. Replaceable so tests need no lock file.</summary>
        internal static Func<CancellationToken, Task<IDisposable>> Slot { get; set; } = ct => OllamaClient.AcquireInferenceSlotAsync(ct, RuntimeAttestation.Gguf);
        private IDisposable? slot;
        private RuntimeAttestation.Lease? lease;
        public RuntimeAttestation Runtime { get; private set; } = null!;
        public bool HoldsSlot => slot is not null;
        private static readonly AsyncLocal<ManagedHold?> mine = new();
        /// <summary>The hold of the Ultron run this code works for, set in RunAsync. It flows into that run's tools and approvals and no other chat's.</summary>
        internal static ManagedHold? Mine { get => mine.Value; set => mine.Value = value; }

        public static async Task<ManagedHold> AcquireAsync(UltronOptions o, CancellationToken ct)
        {
            var hold = new ManagedHold();
            try
            {
                hold.slot = await Slot(ct);
                hold.Runtime = await ManagedAsync(o, ct);
                hold.lease = RuntimeAttestation.Acquire(hold.Runtime);
                return hold;
            }
            catch { hold.Dispose(); throw; }
        }

        public void Pause() { var held = slot; slot = null; held?.Dispose(); }

        /// <summary>Lets this run's own tool or approval take the GPU. Only while paused: a generating Ultron keeps its server.</summary>
        public void Yield() { if (slot is null) Interlocked.Exchange(ref lease, null)?.Dispose(); }

        /// <summary>Takes the slot again. After Yield the server is started again if it was stopped, and the new runtime is returned so the worker can move to it.
        /// Otherwise checks the same server process still runs, and returns null.</summary>
        public async Task<RuntimeAttestation?> ResumeAsync(UltronOptions o, CancellationToken ct)
        {
            slot = await Slot(ct);
            if (lease is null)
            {
                var before = Runtime;
                try { Runtime = await ManagedAsync(o, ct); lease = RuntimeAttestation.Acquire(Runtime); }
                catch { Pause(); throw; }
                return ReferenceEquals(before, Runtime) ? null : Runtime;
            }
            if (RuntimeAttestation.ForModel(o.Model) is not { } live || live.Pid != Runtime.Pid || live.StartUtc != Runtime.StartUtc)
            {
                Pause();
                throw new InvalidOperationException($"{o.Model} was restarted while Ultron waited, so this run cannot continue. Try again.");
            }
            return null;
        }

        public void Renew() => lease?.Renew();
        public void Dispose() { Pause(); var held = lease; lease = null; held?.Dispose(); }
    }

    /// <summary>Makes sure the managed server is up for this model and still attested, or says why not. Never returns a runtime that failed Classify.</summary>
    private static async Task<RuntimeAttestation> ManagedAsync(UltronOptions o, CancellationToken ct)
    {
        if (RuntimeAttestation.EnsureRunning is not { } ensure) throw new InvalidOperationException(ManagedBlocker(o) ?? "AgentDeck cannot start the managed GGUF runtime in this build.");
        await ensure(o.Model, ct);
        return RuntimeAttestation.ForModel(o.Model) is { } live && RuntimeAttestation.Classify(live.Endpoint) == EndpointClass.AttestedManaged ? live
            : throw new InvalidOperationException($"{o.Model} did not start under AgentDeck's managed runtime, so Ultron will not use it. Try again.");
    }

    /// <summary>Starts the worker with these options and nothing else, so a broken install shows up in Settings and not in a chat.</summary>
    internal static async Task CheckAsync(UltronOptions options, string home, CancellationToken ct)
    {
        Validate(options);
        await Gate.WaitAsync(ct);
        ManagedHold? hold = null;
        try
        {
            if (OnSubscription(options)) await UltronBridge.VerifyAnyAsync(Subscription(options) is { } only ? [only] : [Agent.Codex, Agent.Claude], Path.Combine(home, "subscription"), ct);
            hold = IsManagedGguf(options) ? await ManagedHold.AcquireAsync(options, ct) : null;
            var managed = hold?.Runtime;
            await WorkerAsync(options, UsesOllama(options) ? await OllamaClient.PrepareContextModelAsync(options.Model, "ultron", ContextTokens, ct) : managed?.ModelName ?? options.Model, home, managed, ct);
        }
        catch { Stop(); throw; }
        finally { hold?.Dispose(); Gate.Release(); }
    }

    internal static async Task<AgentResult> RunAsync(string context, Action<string> delta, CancellationToken ct)
    {
        var session = WorkspaceSession.Current.Value ?? throw new InvalidOperationException("Ultron requires an active AgentDeck task.");
        var options = session.Ultron ?? throw new InvalidOperationException("Set up Ultron in Settings, under Ultron.");
        var home = session.UltronHome ?? throw new InvalidOperationException("No Ultron data folder was assigned.");
        Validate(options);
        // Checked again at dispatch: the address may have changed hands since the run was planned.
        if (DelegationChain.Current.LocalOnly && !OnThisPc(options)) throw new InvalidOperationException("This chat is set to local models only, and Ultron's model address could not be verified as running on this PC, so nothing was sent.");
        await Gate.WaitAsync(ct);
        IDisposable? slot = null;
        ManagedHold? hold = null; // a managed GGUF run: the shared inference slot plus a lease, so nothing else restarts or displaces the server
        using var bridge = OnSubscription(options) ? new UltronBridge(session.UltronPicks ?? [new UltronPick(Subscription(options) ?? Agent.Codex, [], "medium")], Path.Combine(home, "subscription"), session.UltronSpeaker) : null;
        var settled = false; // the worker finished its turn, so the next message can reuse it
        try
        {
            var ollama = UsesOllama(options);
            if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
            if (IsManagedGguf(options)) hold = await ManagedHold.AcquireAsync(options, ct);
            ManagedHold.Mine = hold;
            var managed = hold?.Runtime;
            var (named, room) = ollama ? await OllamaClient.UltronModelAsync(options.Model, ContextTokens, ct) : (managed?.ModelName ?? options.Model, ContextFor(managed));
            var process = await WorkerAsync(options, named, home, managed, ct);
            DesktopControl.MarkUltron(session);
            var background = Background(context, room);
            if (background != context) AgentActivity.Report(ActivityKind.Connector, "Ultron · left out part of a long background to fit the model");
            await process.SendAsync(new { type = "run", chat = session.ProjectId, context = background, prompt = session.Goal, tools = Tools(session, options.Desktop), drop = OwnBrowser, screen_only = session.ScreenControl, speaker = session.UltronSpeaker }, ct);
            while (await process.ReadLineAsync(ct) is { } line)
            {
                hold?.Renew();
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
                        slot?.Dispose(); slot = null; hold?.Pause();
                        var (ok, why) = session.Approve is null ? (false, "Error: this task cannot ask for approval.") : await session.Approve(item.Str("title") ?? "Ultron", item.Str("detail") ?? "", item.True("ask"));
                        if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
                        var moved = hold is null ? null : await hold.ResumeAsync(options, ct);
                        await process.SendAsync(new { type = "reply", ok, why, endpoint = moved?.Endpoint.AbsoluteUri.TrimEnd('/'), api_key = moved?.RevealKey() }, ct);
                        break;
                    }
                    case "call":
                    {
                        slot?.Dispose(); slot = null; hold?.Pause();
                        string text;
                        try
                        {
                            var args = JsonNode.Parse(item.Get("args").GetRawText()) as JsonObject ?? [];
                            var name = item.Str("name") ?? "";
                            if (name == "agent_start") hold?.Yield(); // as for ask_agent below
                            if (name != AskAgent) text = await session.CallAsync(name, args, ct);
                            else
                            {
                                AgentActivity.Report(ActivityKind.Connector, "Ultron · " + AskAgent);
                                hold?.Yield(); // that agent's own tool calls come back over a pipe, where Mine is not set
                                text = session.Delegate is null ? "Error: no other agent is available." : await session.Delegate(args["task"]?.ToString() ?? "", ct);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or JsonException or UnauthorizedAccessException or ArgumentException or IOException) { text = "Error: " + TextSafety.Clean(ex.Message); }
                        if (ollama) slot = await OllamaClient.AcquireInferenceSlotAsync(ct);
                        var moved = hold is null ? null : await hold.ResumeAsync(options, ct);
                        await process.SendAsync(new { type = "reply", text = text.Length > 14000 ? text[..14000] + "\n[truncated]" : text, endpoint = moved?.Endpoint.AbsoluteUri.TrimEnd('/'), api_key = moved?.RevealKey() }, ct);
                        break;
                    }
                    case "complete":
                    {
                        // A model turn for GPT or Claude on the user's subscription.
                        object reply;
                        try
                        {
                            if (bridge is null) throw new InvalidOperationException("Ultron asked for a subscription model it was not set up with.");
                            var (message, input, output) = await bridge.CompleteAsync(item.Get("messages"), item.Get("tools"), ct);
                            reply = new { type = "reply", message, input, output };
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException) { reply = new { type = "reply", error = TextSafety.Clean(ex.Message) }; }
                        await process.SendAsync(reply, ct);
                        break;
                    }
                    case "error":
                        settled = true;
                        throw new InvalidOperationException("Ultron: " + Redact(item.Str("message") ?? "the run failed", options, hold?.Runtime));
                    case "done":
                    {
                        settled = true;
                        var answer = TextSafety.Answer(item.Str("text") ?? "").Trim();
                        if (answer.Length == 0) throw new InvalidOperationException("Ultron returned no answer.");
                        if (session.Needs is { Tools: true, ExecutionRequired: true } && session.SuccessfulCalls == 0 && !item.True("declined") && !answer.EndsWith('?'))
                            throw new UnexecutedToolTaskException("Ultron answered without carrying out any action. No success was recorded.");
                        return new AgentResult(Redact(answer, options, hold?.Runtime), item.Int("input"), item.Int("output"));
                    }
                }
            }
            throw await process.FailureAsync("Ultron", ct);
        }
        finally
        {
            if (!settled) Stop(); // cancelled or crashed half way: never reuse a worker with an answer still in its pipe
            slot?.Dispose();
            hold?.Dispose();
            Gate.Release();
        }
    }

    private static string Redact(string text, UltronOptions o, RuntimeAttestation? managed = null)
    {
        if (managed is not null) text = text.Replace(managed.RevealKey(), "[redacted]");
        return TextSafety.Clean(o.Secret is null ? text : text.Replace(Connectors.Unprotect(o.Secret), "[redacted]"));
    }
}
