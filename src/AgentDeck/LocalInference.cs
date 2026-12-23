using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal static class LocalInference
{
    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");

    public static string ModelDirectory => Path.Combine(DataDirectory, "models");

    private static string ServerPath => Path.Combine(DataDirectory, "runtime", "llama.cpp-b13097", "llama-server.exe");

    public static bool RuntimeInstalled => File.Exists(ServerPath);
    /// <summary>True while a managed server is held by a lease (Ultron). The idle timer must not stop it then.</summary>
    internal static bool ServerInUse(int pid) => RuntimeAttestation.InUse(pid);
    /// <summary>Folders on other drives that hold .gguf files, chosen when a model was installed there.</summary>
    public static string[] ExtraFolders { get; set; } = [];

    public static async Task<LocalModel[]> DiscoverAsync(CancellationToken ct)
    {
        var gguf = File.Exists(ServerPath)
            ? ExtraFolders.Prepend(ModelDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.gguf"))
                .Where(path => !Path.GetFileName(path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => new LocalModel($"GGUF · {Path.GetFileNameWithoutExtension(path)}", ["completion", "tools"], Bytes: new FileInfo(path).Length, Parameters: ParametersBillions(path), ContextTokens: AdvertisedContext(path)) { GgufPath = path })
                .ToArray()
            : [];

        var servers = LocalServers.Urls.Length == 0 ? Task.FromResult<LocalModel[]>([]) : LocalServers.DiscoverAsync(LocalServers.Urls, ct);
        var venice = Venice.DiscoverAsync(Vault.Key(Venice.KeyName), ct);
        var openRouter = OpenRouter.DiscoverAsync(Vault.Key(OpenRouter.KeyName), ct);
        // No shorter limit here than the caller's: starting Ollama from cold takes up to 10 seconds, and a 3 second cap hid every Ollama model.
        try
        {
            return CapabilityProbe.Apply([.. gguf, .. await servers, .. await venice, .. await openRouter, .. await OllamaClient.DiscoverAsync(ct)]);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException)
        {
            return CapabilityProbe.Apply([.. gguf, .. servers.IsCompletedSuccessfully ? servers.Result : [], .. venice.IsCompletedSuccessfully ? venice.Result : [], .. openRouter.IsCompletedSuccessfully ? openRouter.Result : []]);
        }
    }

    public static Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema = null) =>
        model.Server is not null ? LocalServers.RunAsync(model, prompt, images, delta, ct, schema)
        : model.GgufPath is null
            ? OllamaClient.RunAsync(model, prompt, images, delta, ct, schema)
            : RunGgufAsync(model.GgufPath, prompt, images, delta, ct, schema);

    /// <summary>Context the managed server loads. Tool schemas alone take several thousand tokens, so chat and tool work share one size and one warm server.</summary>
    internal const int ManagedContext = 16384;
    internal const int MaxStartRetries = 2;
    /// <summary>Model size in billions: the exact tensor count from the GGUF header, or the NB token in the file name when the header cannot be read.</summary>
    internal static double ParametersBillions(string path) =>
        GgufMetadata.ReadCached(path) is { ParameterCount: > 0 } meta ? Math.Round(meta.ParameterCount / 1e9, 1) : LocalServers.Size(Path.GetFileNameWithoutExtension(path));

    /// <summary>The context routing may count on: the managed default, never above what the model was trained for.</summary>
    internal static int AdvertisedContext(string path) =>
        GgufMetadata.ReadCached(path)?.ContextLength is { } trained and > 0 ? (int)Math.Min(ManagedContext, trained) : ManagedContext;

    /// <summary>Starts or reuses the warm server for a "GGUF · name" model and returns once it is attested, for agents that reach it
    /// over HTTP (Ultron). The name must be a plain file name in the model folders; anything with a path in it is refused.</summary>
    internal static async Task EnsureRunningAsync(string modelName, CancellationToken ct)
    {
        var name = modelName.StartsWith(RuntimeAttestation.ModelPrefix, StringComparison.Ordinal) ? modelName[RuntimeAttestation.ModelPrefix.Length..] : modelName;
        if (name.Length == 0 || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
            throw new InvalidOperationException("That is not a GGUF model name.");
        var path = ExtraFolders.Prepend(ModelDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)
            .Select(folder => Path.Combine(folder, name + ".gguf")).FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException($"No GGUF file named {name} is in AgentDeck's model folders.");
        using var server = await EnsureServerAsync(path, ct);
    }

    /// <summary>A context size the user chose for the managed server; null lets the planner decide.</summary>
    public static int? ContextOverride { get; set; }

    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly string[] FixedArgs = ["--parallel", "1", "--no-webui", "--no-slots", "--reasoning-budget", "0", "--jinja"];

    /// <summary>What decides whether a running server can be reused: the model file, the context size and the other launch arguments.</summary>
    internal sealed record ServerKey(string Model, int Context, string Args)
    {
        public static ServerKey Of(string path, int context, string[]? planArgs = null) =>
            new(Path.GetFullPath(path).ToUpperInvariant(), context, string.Join(' ', (planArgs ?? []).Concat(FixedArgs)));
    }

    /// <summary>Launch arguments the plan decides. With unmeasured GPU memory only the context is passed, as before the planner existed.
    /// Spellings checked against llama.cpp b13097 common/arg.cpp: -c/--ctx-size N, -ngl/--gpu-layers N|auto|all, -b/--batch-size N,
    /// -ctk/--cache-type-k and -ctv/--cache-type-v TYPE (q8_0 is allowed), -fa/--flash-attn on|off|auto (a quantized V cache needs it on).</summary>
    internal static string[] PlanArgs(RuntimePlan plan)
    {
        var args = new List<string> { "--ctx-size", plan.ContextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (!plan.Measured) return [.. args];
        args.AddRange(["--gpu-layers", plan.FullOffload ? "all" : (plan.GpuLayers ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        args.AddRange(["--batch-size", plan.BatchSize.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (plan.KvCacheType != "f16")
            args.AddRange(["--cache-type-k", plan.KvCacheType, "--cache-type-v", plan.KvCacheType, "--flash-attn", "on"]);
        return [.. args];
    }

    /// <summary>True when the server's own log says it ran out of memory while loading, so a smaller context is worth one more try.</summary>
    internal static bool LooksLikeAllocationFailure(string? log) =>
        !string.IsNullOrEmpty(log) && new[] { "out of memory", "failed to allocate", "unable to allocate", "ErrorOutOfDeviceMemory", "ErrorOutOfHostMemory", "cudaMalloc failed", "failed to create context", "failed to load model" }
            .Any(marker => log.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static (long? FreeVram, long FreeRam) FreeMemory() => OperatingSystem.IsWindows() ? FreeMemoryWindows() : (null, long.MaxValue / 2);

    private static (long? FreeVram, long FreeRam) FreeMemoryWindows()
    {
        const double Gb = 1073741824d;
        long? vram = null;
        try { if (HardwareSampler.Vram() is { Free: >= 0 } v) vram = (long)(v.Free * Gb); } catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException or DllNotFoundException) { }
        var ram = ComputeHost.Memory().Available;
        return (vram, ram > 0 ? (long)(ram * Gb) : long.MaxValue / 2);
    }

    /// <summary>True when a server that exited before it answered should be started again on a new port.</summary>
    internal static bool ShouldRetryStart(int attempt, bool exitedEarly) => exitedEarly && attempt < MaxStartRetries;

    internal sealed class ServerExitedException(string message) : InvalidOperationException(message);

    /// <summary>A running llama-server and the client that talks to it. Http carries the loopback address and the random bearer key.</summary>
    internal sealed class ManagedServer(Process process, HttpClient http, ServerKey key) : IDisposable
    {
        private int users;
        private readonly int pid = process.Id;
        public Process Proc { get; } = process;
        /// <summary>Loopback port and bearer key, kept only to attest this process for local-only policy (RuntimeAttestation). Never logged.</summary>
        public int Port { get; init; }
        internal int Pid => pid;
        internal string BearerKey { get; init; } = "";
        public HttpClient Http { get; } = http;
        public ServerKey Key { get; } = key;
        public DateTime LastUsed { get; private set; } = DateTime.UtcNow;
        public int? RequestedContext { get; init; }
        private readonly StringBuilder errorTail = new();
        /// <summary>The last few KB of the server's error output, kept only to tell an out-of-memory exit from other failures. Never logged.</summary>
        public string ErrorTail { get { lock (errorTail) return errorTail.ToString(); } }
        public void AppendError(string line)
        {
            lock (errorTail) { errorTail.AppendLine(line); if (errorTail.Length > 8192) errorTail.Remove(0, errorTail.Length - 4096); }
        }
        public int Users => Volatile.Read(ref users);
        public bool Alive
        {
            get { try { return !Proc.HasExited; } catch (InvalidOperationException) { return false; } }
        }

        public ManagedServer Enter() { Interlocked.Increment(ref users); LastUsed = DateTime.UtcNow; return this; }

        /// <summary>The server stays up; only this request's claim on it ends.</summary>
        public void Dispose() { LastUsed = DateTime.UtcNow; Interlocked.Decrement(ref users); }

        public void Kill()
        {
            RuntimeAttestation.Clear(pid); // a stopped server is never local evidence again
            try
            {
                if (!Proc.HasExited)
                    Proc.Kill(entireProcessTree: true);
                Proc.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            Proc.Dispose();
            Http.Dispose();
        }
    }

    private static readonly SemaphoreSlim StartGate = new(1, 1);
    private static ManagedServer? current;

    /// <summary>The model file the warm server holds, or null when none is running.</summary>
    internal static string? WarmModel => current is { Alive: true } running ? running.Key.Model : null;

    internal static int ToolWindow(LocalModel model)
    {
        if (model.Source == "local" && model.ViaOllama) return OllamaClient.PlannedContext(model);
        if (model.GgufPath is { } path && current is { } running &&
            running.Key.Model == Path.GetFullPath(path).ToUpperInvariant() && running.Alive)
            return running.Key.Context;
        return Math.Min(model.ContextTokens > 0 ? model.ContextTokens : 8192, 32768);
    }

    /// <summary>The warm server for this model, started (or restarted when the model or settings changed) if needed. Dispose the result when the request ends.</summary>
    internal static async Task<ManagedServer> EnsureServerAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(ServerPath) || !File.Exists(path))
            throw new InvalidOperationException("The portable runtime or GGUF file is missing. Refresh local models.");
        var modelKey = Path.GetFullPath(path).ToUpperInvariant();
        await StartGate.WaitAsync(ct);
        try
        {
            // Free GPU memory shrinks once the server is loaded, so a running server is reused on model and override alone; replanning would restart it.
            if (current is { } running && running.Key.Model == modelKey && running.RequestedContext == ContextOverride && running.Alive)
                return running.Enter();
            await StopWhenFreeAsync(force: true, ct); // a different model or settings: waits for an Ultron lease, which the slot alone does not cover
            var started = await StartAsync(path, ct);
            current = started;
            _ = WatchIdleAsync(started);
            return started.Enter();
        }
        finally { StartGate.Release(); }
    }

    private static async Task<ManagedServer> StartAsync(string path, CancellationToken ct)
    {
        var meta = GgufMetadata.ReadCached(path);
        var fileBytes = new FileInfo(path).Length;
        var (freeVram, freeRam) = FreeMemory();
        var requested = ContextOverride;
        var plan = RuntimePlanner.Plan(meta, fileBytes, freeVram, freeRam, requested);
        if (!plan.Fits)
            throw new InvalidOperationException("This model does not fit in memory: " + plan.Reason);
        var smallerTried = false;
        for (var attempt = 0; ; attempt++)
        {
            var args = PlanArgs(plan);
            var key = ServerKey.Of(path, plan.ContextTokens, args);
            var server = Launch(path, key, args, requested);
            try
            {
                await WaitUntilReadyAsync(server.Proc, server.Http, ct);
                // Attest: AgentDeck started this exact process (pid and start time) from the pinned runtime, on this port with this key.
                RuntimeAttestation.Register(RuntimeAttestation.Gguf, server.Proc.Id, ServerPath, Path.GetDirectoryName(Path.GetDirectoryName(ServerPath))!, path, server.Port, server.BearerKey, plan.ContextTokens);
                return server;
            }
            catch (ServerExitedException) when (!ct.IsCancellationRequested)
            {
                try { if (server.Proc.WaitForExit(2000)) server.Proc.WaitForExit(); } catch (InvalidOperationException) { } // lets the error output drain
                var oom = LooksLikeAllocationFailure(server.ErrorTail);
                server.Kill();
                if (oom && !smallerTried && RuntimePlanner.Smaller(plan, meta, fileBytes, freeVram, freeRam, requested) is { Fits: true } smaller)
                {
                    smallerTried = true; // one smaller plan only, no loop
                    plan = smaller;
                    attempt = -1;
                    continue;
                }
                if (!ShouldRetryStart(attempt, true)) throw; // most often the port was taken between ReservePort and the launch
            }
            catch
            {
                server.Kill();
                throw;
            }
        }
    }

    private static ManagedServer Launch(string path, ServerKey key, string[] planArgs, int? requested)
    {
        var apiKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var port = ReservePort();
        var start = new ProcessStartInfo(ServerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ServerPath)!
        };
        foreach (var variable in start.Environment.Keys.Where(name => name.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(variable);
        start.Environment["LLAMA_API_KEY"] = apiKey;
        foreach (var arg in new[] { "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--model", path }.Concat(planArgs).Concat(FixedArgs))
            start.ArgumentList.Add(arg);

        var process = ProcessJob.Start(start) ?? throw new InvalidOperationException("Could not start llama.cpp.");
        try
        {
            var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = Timeout.InfiniteTimeSpan
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var server = new ManagedServer(process, http, key) { RequestedContext = requested, Port = port, BearerKey = apiKey };
            process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) server.AppendError(line); };
            process.BeginErrorReadLine();
            return server;
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            process.Dispose();
            throw;
        }
    }

    /// <summary>Stops the warm server once nobody has used it for IdleTimeout. A request in flight keeps it alive.</summary>
    private static async Task WatchIdleAsync(ManagedServer server)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            await StartGate.WaitAsync();
            try
            {
                if (!ReferenceEquals(current, server) || !server.Alive)
                {
                    if (ReferenceEquals(current, server))
                    {
                        current = null;
                        server.Kill();
                    }
                    return;
                }
                // A lease (Ultron using the server over HTTP) counts as use, like a request in flight.
                if (server.Users == 0 && !ServerInUse(server.Proc.Id) && DateTime.UtcNow - server.LastUsed >= IdleTimeout)
                {
                    current = null;
                    server.Kill();
                    return;
                }
            }
            finally { StartGate.Release(); }
        }
    }

    /// <summary>How long a restart or GPU release waits for an attested lease (Ultron mid-run) before it refuses.</summary>
    internal static TimeSpan LeaseWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Waits until no lease holds this server, or throws once LeaseWait has passed. The idle timer already respects leases; this covers every other way to stop it.
    /// A tool or approval of the Ultron run that holds the lease does not wait: that run is paused for it and starts the server again afterwards.</summary>
    internal static async Task WaitUnleasedAsync(int pid, CancellationToken ct)
    {
        UltronClient.ManagedHold.Mine?.Yield();
        var until = DateTime.UtcNow + LeaseWait;
        while (RuntimeAttestation.InUse(pid))
        {
            if (DateTime.UtcNow >= until) throw new InvalidOperationException("Ultron is using the local model right now. Try again when it finishes.");
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Shutdown for a restart, model switch or GPU release: refuses while Ultron holds a lease on the running server. App exit calls Shutdown directly.</summary>
    internal static async Task StopWhenFreeAsync(bool force, CancellationToken ct)
    {
        if (Volatile.Read(ref current) is { } running) await WaitUnleasedAsync(running.Pid, ct);
        Shutdown(force);
    }

    /// <summary>Stops the warm server: on app exit (force), when another runtime takes the GPU, or before the next start with different settings.
    /// Without force a server that is answering a request is left running; it stops on idle instead of failing that request.</summary>
    internal static void Shutdown(bool force = false)
    {
        if (!force && Volatile.Read(ref current) is { Users: > 0 })
            return;
        Interlocked.Exchange(ref current, null)?.Kill();
    }

    private static async Task<AgentResult> RunGgufAsync(string path, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema)
    {
        if (images.Length != 0)
            throw new InvalidOperationException("This GGUF runtime supports text input.");
        if (!File.Exists(ServerPath) || !File.Exists(path))
            throw new InvalidOperationException("The portable runtime or GGUF file is missing. Refresh local models.");

        using var slot = await OllamaClient.AcquireInferenceSlotAsync(ct, "gguf");
        ct.ThrowIfCancellationRequested();
        using var server = await EnsureServerAsync(path, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                messages = new[] { new { role = "user", content = LocalSkills.Augment(prompt) } },
                stream = true,
                stream_options = new { include_usage = true },
                temperature = 0.2,
                max_tokens = 4096,
                response_format = schema is null ? null : new { type = "json_object", schema }
            }, options: new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            })
        };
        // Cancelling ct cancels this request only; llama-server notices the closed connection and stops generating, and stays warm.
        using var response = await server.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            throw new InvalidOperationException($"llama.cpp: {TextSafety.Clean(error.Get("error").Str("message") ?? response.StatusCode.ToString())}");
        }
        return await ReadCompletionAsync(response, delta, ct, structured: schema is not null);
    }

    /// <summary>One tool-calling step against the managed server, in the shape LocalWorkspace reads. llama-server runs with --jinja, so
    /// the model's own chat template renders the tools; a model whose template has none answers in prose, which the callers' checks catch.</summary>
    public static async Task<(JsonElement, int?, int?)> ToolChatAsync(LocalModel model, IEnumerable<object> messages, object[] tools, CancellationToken ct)
    {
        var path = model.GgufPath ?? throw new InvalidOperationException("This model is not a GGUF file run by AgentDeck.");
        var history = LocalServers.OpenAiHistory(messages);
        using var slot = await OllamaClient.AcquireInferenceSlotAsync(ct, "gguf");
        using var server = await EnsureServerAsync(path, ct);
        using var response = await server.Http.PostAsJsonAsync("v1/chat/completions", new { messages = history, tools, temperature = 0.2, max_tokens = 2048, stream = false }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"llama.cpp returned {(int)response.StatusCode}: {TextSafety.Clean(body.Length > 300 ? body[..300] : body)}");
        using var json = JsonDocument.Parse(body);
        // A step cut off at max_tokens can carry a half-written tool call or file, so it fails like Ollama's "length" stop does.
        if (json.RootElement.Get("choices").Items().FirstOrDefault().Str("finish_reason") == "length")
            throw new InvalidOperationException("The local model reached its output limit before finishing this step. Ask for a smaller change, or split the task.");
        var usage = json.RootElement.Get("usage");
        return (json.RootElement.Get("choices").Items().FirstOrDefault().Get("message").Clone(), usage.Int("prompt_tokens"), usage.Int("completion_tokens"));
    }

    /// <summary>The tool-calling step for this model: llama.cpp for a managed GGUF, the local server's, or Ollama's.</summary>
    internal static Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>> ChatFor(LocalModel model)
    {
        // Separate returns so each method group converts to the declared delegate type (OllamaClient.ChatAsync names its tuple fields).
        if (model.GgufPath is not null) return ToolChatAsync;
        if (model.Server is not null) return LocalServers.ToolChatAsync;
        return OllamaClient.ChatAsync;
    }

    internal static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    internal static async Task WaitUntilReadyAsync(Process server, HttpClient http, CancellationToken ct)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (!server.HasExited)
            {
                try
                {
                    using var response = await http.GetAsync("health", startup.Token);
                    if (response.IsSuccessStatusCode && !server.HasExited)
                        return;
                }
                catch (HttpRequestException) { }
                await Task.Delay(200, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("llama.cpp timed out loading the model.");
        }
        throw new ServerExitedException($"llama.cpp exited before loading the model (exit code {server.ExitCode}).");
    }

    internal static async Task<AgentResult> ReadCompletionAsync(HttpResponseMessage response, Action<string> delta, CancellationToken ct, string source = "llama.cpp", bool structured = false)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var text = new StringBuilder();
        int? input = null, output = null;
        string? finish = null;
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                // A template llama.cpp does not parse leaves <think> in the content. The finished reply is the answer alone, as with Ollama;
                // the streamed text keeps the tags, so the live view can hide open thinking.
                var answer = structured ? text.ToString() : TextSafety.Answer(text.ToString());
                if (string.IsNullOrWhiteSpace(text.ToString()) || finish != "length" && string.IsNullOrWhiteSpace(answer))
                    throw new InvalidOperationException($"{source} returned no answer.");
                if (finish == "length")
                {
                    if (structured) throw new InvalidOperationException("The model reached its output limit before finishing its structured reply. Try a smaller request or a different model.");
                    const string cut = "\n\n[The model reached its length limit, so this answer stops early. Ask it to continue.]";
                    answer = (answer + cut).TrimStart();
                    delta(cut);
                }
                return new AgentResult(TextSafety.Clean(answer), input, output);
            }
            using var document = JsonDocument.Parse(data);
            var chunk = document.RootElement;
            if (chunk.Get("error").Str("message") is string message)
                throw new InvalidOperationException($"{source}: {TextSafety.Clean(message)}");
            if (chunk.Get("choices").Items().FirstOrDefault().Get("delta").Str("content") is { Length: > 0 } content)
            {
                text.Append(content);
                delta(content);
            }
            finish = chunk.Get("choices").Items().FirstOrDefault().Str("finish_reason") ?? finish;
            input = chunk.Get("usage").Int("prompt_tokens") ?? input;
            output = chunk.Get("usage").Int("completion_tokens") ?? output;
        }
        throw new InvalidOperationException($"{source} stream ended before completion.");
    }
}
