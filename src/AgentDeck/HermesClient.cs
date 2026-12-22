using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal sealed record HermesOptions(bool On = false, string Source = "", string Python = "", string Model = "", string BaseUrl = "http://127.0.0.1:11434/v1", string? Secret = null, bool Auto = true);
internal static class HermesClient
{
    internal static bool Supports(TaskNeeds needs) => !needs.Vision && !needs.Connector && !needs.Edits && !needs.Desktop && needs.Target != ToolTarget.PersonalBrowser;
    internal static bool Installed(HermesOptions options) => File.Exists(options.Python) && File.Exists(Path.Combine(options.Source, "run_agent.py")) && BaseInterpreter(options.Python);
    /// <summary>
    /// A uv venv's python.exe only launches the Python named by "home" in pyvenv.cfg. When uv moves or removes that Python, every run fails with
    /// "uv trampoline failed to spawn Python child process". False then; true for a plain interpreter with no pyvenv.cfg.
    /// </summary>
    internal static bool BaseInterpreter(string python)
    {
        var config = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(python)) ?? "", "pyvenv.cfg");
        if (!File.Exists(config)) return true;
        var home = File.ReadLines(config).Select(l => l.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == "home")?[1].Trim();
        return string.IsNullOrEmpty(home) || File.Exists(Path.Combine(home, "python.exe"));
    }
    /// <summary>
    /// The program to start for a venv's python, and the venv to name to it. uv's venv python.exe is a trampoline that starts the "home" Python through a
    /// junction (cpython-3.14-... to cpython-3.14.4-...). Windows refuses that hop in some sessions (error 448, untrusted mount point), so the real
    /// interpreter is started instead with the venv in __PYVENV_LAUNCHER__: the same launch without the hop. Anything unusual keeps the venv's own python.
    /// </summary>
    internal static (string Exe, string? Venv) Interpreter(string python)
    {
        try
        {
            var config = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(python)) ?? "", "pyvenv.cfg");
            if (!File.Exists(config)) return (python, null);
            var home = File.ReadLines(config).Select(l => l.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == "home")?[1].Trim();
            if (string.IsNullOrEmpty(home) || Directory.ResolveLinkTarget(home, true) is not { } real) return (python, null);
            var exe = Path.Combine(real.FullName, "python.exe");
            return File.Exists(exe) ? (exe, python) : (python, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (python, null); }
    }
    /// <summary>The local model Hermes should use when the user has not chosen: their default if it can use tools, else the smallest capable one.</summary>
    internal static string? Pick(IReadOnlyCollection<LocalModel> models, string? preferred)
    {
        var able = models.Where(m => m.Completion && m.ViaOllama).ToArray(); // Hermes talks to Ollama, not the plain GGUF runtime or a local server
        var tools = able.Where(m => m.Capabilities.Contains("tools")).ToArray();
        return (tools.FirstOrDefault(m => m.Id == preferred || m.Name == preferred) ?? tools.Where(m => m.Parameters is 0 or >= 7).OrderBy(m => m.Bytes).FirstOrDefault()
            ?? tools.OrderByDescending(m => m.Bytes).FirstOrDefault() ?? able.OrderByDescending(m => m.Bytes).FirstOrDefault())?.Name;
    }
    // Hermes runs every model at 64K context. That cache is about the size of the weights again for an 8B model, so a 6 GB model needs
    // about 15 GB; past the card it spills to the CPU and runs for minutes. ponytail: weights x 2.5 approximates the 64K KV cache, read the model's
    // layer and head counts from api/show if a family proves far off.
    // A saved Hermes agent can use the same Ollama weights directly. Avoid the
    // 64K tool bridge on text turns and when its KV cache would spill to RAM.
    internal static bool PreferNative(LocalModel model, TaskNeeds needs, double availableGb, string? agentId = null) =>
        agentId != "model" && // Hermes picked in the model picker stays Hermes on every turn
        model is { Source: "local", ViaOllama: true, Completion: true } &&
        (!needs.Tools || model.Capabilities.Contains("tools")) &&
        (!needs.Tools || !HermesFits(model, availableGb));

    internal static bool HermesFits(LocalModel model, double vramGb) => model.Bytes > 0 && vramGb > 0 && model.Bytes / 1073741824d * 2.5 <= vramGb;

    internal static void Validate(HermesOptions options)
    {
        if (!options.On || !Path.IsPathFullyQualified(options.Source) || !Path.IsPathFullyQualified(options.Python) || !Installed(options)) throw new InvalidOperationException("Set up Hermes in Settings, under Hermes. Choose the Hermes source folder and its prepared Python interpreter using full paths.");
        if (string.IsNullOrWhiteSpace(options.Model)) throw new InvalidOperationException("Choose a model for Hermes in Settings, under Hermes.");
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var url) || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0 || url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)) throw new InvalidOperationException("Hermes needs an HTTPS model endpoint, or HTTP on loopback for a local model.");
    }
    /// <summary>True only for a model that runs on this PC. Another loopback port can be a gateway that forwards to cloud providers, and Ollama's "-cloud" models run remotely.
    /// The listener behind the address is checked each time (RuntimeAttestation.Classify), not only the port number.</summary>
    internal static bool OnThisPc(HermesOptions o) => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) && RuntimeAttestation.IsLocal(RuntimeAttestation.Classify(url))
        && !RuntimeAttestation.RemoteModelName(o.Model);

    /// <summary>Why Hermes cannot run under the current settings, or null.</summary>
    internal static string? Blocker(HermesOptions o, Settings settings, bool localOnly) =>
        !Installed(o) ? "Hermes is not set up yet (Settings, Hermes)."
        : settings.LocalPaused && OnThisPc(o) ? "Local models are paused in Settings."
        : localOnly && !OnThisPc(o) ? "This chat is set to local models only, and Hermes is set to a model that may run off this PC. Type /routing auto to allow it."
        : null;

    internal static JsonObject Config(bool localOllama = false)
    {
        var config = new JsonObject { ["mcp_servers"] = JsonNode.Parse("{" + DeckTools.ClaudeServers + "}"), ["agent"] = new JsonObject { ["max_turns"] = 24 }, ["memory"] = new JsonObject { ["memory_enabled"] = true }, ["tools"] = new JsonObject { ["tool_search"] = new JsonObject { ["enabled"] = "off" } } };
        config["mcp_servers"]![DeckTools.Server]!["timeout"] = 3600; // Hermes gives up after 300 s; video, downloads and cards waiting on a person take longer
        if (localOllama) config["model"] = new JsonObject { ["context_length"] = 64000, ["ollama_num_ctx"] = 64000 };
        return config;
    }
    internal static async Task<AgentResult> RunAsync(string prompt, Action<string> delta, CancellationToken ct)
    {
        var session = WorkspaceSession.Current.Value ?? throw new InvalidOperationException("Hermes requires an active AgentDeck task.");
        var options = session.Hermes ?? throw new InvalidOperationException("Configure Hermes runtime first."); Validate(options);
        // Checked again at dispatch: the address may have changed hands since the run was planned.
        if (DelegationChain.Current.LocalOnly && !OnThisPc(options)) throw new InvalidOperationException("This chat is set to local models only, and Hermes's model address could not be verified as running on this PC, so nothing was sent.");
        var home = session.HermesHome ?? throw new InvalidOperationException("No isolated Hermes profile was assigned.");
        Directory.CreateDirectory(home);
        using var lease = await LocalLease.AcquireAsync(Path.Combine(home, "agentdeck-runtime.lock"), ct);
        var localOllama = new Uri(options.BaseUrl).IsLoopback && new Uri(options.BaseUrl).Port == 11434;
        using var inference = localOllama ? await OllamaClient.AcquireInferenceSlotAsync(ct) : null;
        session.Drafts = ResearchDrafts.For(session);
        if (session.Drafts != null) prompt += ResearchDrafts.Guide(prompt, session.Goal);
        session.HermesHoldsInference = localOllama;
        try { return await RunBridgeAsync(session, options, home, localOllama, prompt, delta, ct); }
        finally { session.HermesHoldsInference = false; session.Drafts = null; }
    }

    private static async Task<AgentResult> RunBridgeAsync(WorkspaceSession session, HermesOptions options, string home,
        bool localOllama, string prompt, Action<string> delta, CancellationToken ct)
    {
        var runtimeModel = localOllama ? await OllamaClient.PrepareHermesModelAsync(options.Model, ct) : options.Model;
        // The private per-model alias is created for this bridge, never an arbitrary user model.
        // ComfyUI can reclaim its VRAM while Hermes is waiting on an image tool call.
        if (localOllama && runtimeModel.StartsWith("agentdeck-hermes-", StringComparison.Ordinal))
            OllamaClient.Owned.TryAdd(runtimeModel, 0);
        // JSON is a YAML subset. The profile contains only this task's expiring AgentDeck bridge.
        var config = Config(localOllama);
        await File.WriteAllTextAsync(Path.Combine(home, "config.yaml"), config.ToJsonString(), ct);
        var env = new Dictionary<string, string> { ["HERMES_HOME"] = home, ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["HERMES_YOLO_MODE"] = "0", ["HERMES_SAFE_MODE"] = "0", ["HERMES_IGNORE_USER_CONFIG"] = "0" };
        foreach (var key in Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(k => k.StartsWith("AGENTDECK_MCP_") || k is "AGENTMAIL_API_KEY" or "AGENTPHONE_API_KEY")) env[key] = "";
        var root = session.Root ?? home;
        var (python, venv) = Interpreter(options.Python);
        if (venv is not null) env["__PYVENV_LAUNCHER__"] = venv;
        using var process = new ProviderProcess(python, root, [Path.Combine(AppContext.BaseDirectory, "Hermes", "bridge.py"), options.Source, home, root], env);
        await process.WriteAndCloseAsync(JsonSerializer.Serialize(new { prompt, model = runtimeModel, base_url = options.BaseUrl,
            api_key = options.Secret is null ? null : Connectors.Unprotect(options.Secret), required_tools = session.Allowed.Length > 0,
            task_server = config["mcp_servers"]![DeckTools.Server],
            memory_scope = "agentdeck:" + (session.AgentId ?? "chat-" + session.ProjectId) }), ct);
        string? final = null; string? error = null; int? input = null, output = null; var code = -1;
        while (await process.ReadLineAsync(ct) is { } line)
        {
            JsonDocument parsed;
            try { parsed = JsonDocument.Parse(line); } catch (JsonException) { continue; }
            using (parsed)
            {
                if (session.Drafts?.Stuck == true)
                    throw new UnexecutedToolTaskException("Hermes repeated rejected image requests three times. Stopped before any more renders.");
                var item = parsed.RootElement;
                switch (item.Str("type"))
                {
                    case "text": if (item.Str("text") is { } text) delta(TextSafety.Clean(text)); break;
                    case "activity": AgentActivity.Report(ActivityKind.Connector, "Hermes · " + (item.Str("name") ?? "tool") + " · " + item.Str("stage")); break;
                    case "error": error = item.Str("message"); break;
                    case "result": final = item.Str("text"); code = item.Int("exit_code") ?? -1; input = item.Int("input"); output = item.Int("output"); break;
                }
            }
        }
        var exited = await process.ExitAsync(ct);
        if (exited != 0 || code != 0 || string.IsNullOrWhiteSpace(final))
        {
            var diagnostics = await process.Errors;
            var details = (error ?? "The runtime ended without a completed answer.") + " · " + diagnostics[^Math.Min(1600, diagnostics.Length)..];
            throw new InvalidOperationException("Hermes: " + Redact(details, options));
        }
        if (session.Needs is { Tools: true, ExecutionRequired: true } && session.SuccessfulCalls == 0 && !final.TrimEnd().EndsWith('?')) throw new UnexecutedToolTaskException("Hermes returned an action claim without executing an AgentDeck tool. No success was recorded.");
        session.Drafts?.Verify(final);
        if (localOllama) await OllamaClient.VerifyHermesContextAsync(runtimeModel, ct);
        return new AgentResult(Redact(final, options), input, output);
    }
    private static string Redact(string text, HermesOptions options) => TextSafety.Clean(options.Secret is null ? text : text.Replace(Connectors.Unprotect(options.Secret), "[redacted]"));
}
