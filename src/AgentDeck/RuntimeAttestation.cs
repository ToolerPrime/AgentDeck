using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal enum EndpointClass { AttestedManaged, OllamaDefault, UnknownLoopback, Remote }

/// <summary>
/// AgentDeck's own record of a model runtime it spawned itself (today: the managed llama-server, kind "gguf"). A local-only chat may trust an
/// endpoint because AgentDeck started the process behind it, not because the address is on loopback: a loopback port can also be a gateway
/// (OmniRoute) that forwards to cloud providers. The bearer key is held in memory for the child environment and is never part of ToString or a fingerprint.
/// </summary>
internal sealed class RuntimeAttestation
{
    internal const string Gguf = "gguf";
    internal const string ModelPrefix = "GGUF · ";
    internal const int OllamaPort = 11434;
    private readonly string key;

    private RuntimeAttestation(string kind, int pid, DateTime startUtc, string executable, string modelFile, int port, string key, int contextTokens)
    {
        Kind = kind; ContextTokens = contextTokens; Pid = pid; StartUtc = startUtc; Executable = executable; ModelFile = modelFile; Port = port; this.key = key;
        KeyFingerprint = Fingerprint(key);
    }

    public string Kind { get; }
    public int Pid { get; }
    public DateTime StartUtc { get; }
    public string Executable { get; }
    public string ModelFile { get; }
    public string Scheme => "http";
    public string Host => "127.0.0.1";
    public int Port { get; }
    /// <summary>The context size the server was started with, or 0 when unknown. Callers size their prompts to this, not to what they would like.</summary>
    public int ContextTokens { get; }
    /// <summary>First 16 hex characters of a salted SHA-256 of the key. Identifies a start for comparison; cannot be reversed into the key.</summary>
    public string KeyFingerprint { get; }
    public Uri Endpoint => new($"http://127.0.0.1:{Port}/v1");
    /// <summary>The name the model has in AgentDeck's model list (the same text LocalInference.DiscoverAsync builds).</summary>
    public string ModelName => ModelPrefix + Path.GetFileNameWithoutExtension(ModelFile);

    /// <summary>The bearer key, for the child process environment only.</summary>
    internal string RevealKey() => key;
    public override string ToString() => $"{Kind} pid={Pid} model={Path.GetFileName(ModelFile)} {Scheme}://{Host}:{Port} key={KeyFingerprint}";

    internal static string Fingerprint(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("agentdeck-runtime-attestation\n" + key)))[..16];

    // ---- registry ----
    private static readonly object Gate = new();
    private static readonly List<RuntimeAttestation> Live = [];
    private static readonly Dictionary<int, List<Lease>> Leases = [];

    /// <summary>When the process with this id started, or null when it is not running. Replaceable so tests need no real process.</summary>
    internal static Func<int, DateTime?> StartTimeOf { get; set; } = DefaultStartTime;
    internal static Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    internal static TimeSpan LeaseLife { get; set; } = TimeSpan.FromMinutes(20);

    private static DateTime? DefaultStartTime(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.HasExited ? null : p.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    /// <summary>
    /// Records a runtime AgentDeck just started. Call it once the server answers its health check. Refuses a program outside the managed runtime
    /// folder, a process that is not running, and anything that is not on 127.0.0.1. A later start on the same port replaces the earlier record.
    /// </summary>
    internal static RuntimeAttestation Register(string kind, int pid, string executable, string runtimeFolder, string modelFile, int port, string key, int contextTokens = 0)
    {
        if (kind != Gguf) throw new ArgumentException("Only the managed GGUF runtime can be attested.", nameof(kind));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("A runtime without a bearer key cannot be attested.", nameof(key));
        var exe = Path.GetFullPath(executable); var folder = Path.GetFullPath(runtimeFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!exe.StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The runtime is not in AgentDeck's pinned runtime folder.");
        var start = StartTimeOf(pid) ?? throw new InvalidOperationException("The runtime process is not running.");
        var record = new RuntimeAttestation(kind, pid, start, exe, modelFile, port, key, Math.Max(contextTokens, 0));
        lock (Gate)
        {
            Live.RemoveAll(r => r.Pid == pid || r.Port == port);
            Live.Add(record);
        }
        return record;
    }

    /// <summary>Forgets a runtime (it stopped). Leases on it are dropped with it.</summary>
    internal static void Clear(int pid)
    {
        lock (Gate) { Live.RemoveAll(r => r.Pid == pid); Leases.Remove(pid); }
    }

    internal static void ResetForTests()
    {
        lock (Gate) { Live.Clear(); Leases.Clear(); }
        StartTimeOf = DefaultStartTime; Clock = () => DateTime.UtcNow; LeaseLife = TimeSpan.FromMinutes(20); ListenersOn = DefaultListeners;
    }

    private bool Running() => StartTimeOf(Pid) is { } started && started == StartUtc;

    /// <summary>The live attested runtime serving this model, or null. A record whose process ended or was replaced does not count.</summary>
    internal static RuntimeAttestation? ForModel(string modelName)
    {
        lock (Gate) return Live.LastOrDefault(r => string.Equals(r.ModelName, modelName, StringComparison.OrdinalIgnoreCase) && r.Running());
    }

    /// <summary>
    /// Sorts a model endpoint. AttestedManaged needs the literal address 127.0.0.1 (the host name "localhost" is a name lookup that can resolve
    /// to ::1 or a hosts-file entry, so it is UnknownLoopback), the recorded port and a process that still runs with the recorded start time.
    /// OllamaDefault needs a loopback address whose port is held, on every loopback and wildcard socket (IPv4 and IPv6), by an Ollama process
    /// on this PC. Something on port 11434 is not proof: a gateway can listen there and forward to the cloud. A program that names itself
    /// ollama.exe still passes, so this guards against a mistaken or forwarding setup, not a hostile program on this PC.
    /// </summary>
    internal static EndpointClass Classify(Uri endpoint)
    {
        if (endpoint.Scheme == "http" && endpoint.Host == "127.0.0.1" && endpoint.UserInfo.Length == 0)
        {
            RuntimeAttestation[] records; lock (Gate) records = [.. Live];
            if (records.Any(r => r.Port == endpoint.Port && r.Running())) return EndpointClass.AttestedManaged;
        }
        if (!endpoint.IsLoopback) return EndpointClass.Remote;
        return endpoint.Scheme == "http" && endpoint.UserInfo.Length == 0 && OllamaListening(endpoint.Port) ? EndpointClass.OllamaDefault : EndpointClass.UnknownLoopback;
    }

    // ---- who listens on a loopback port ----
    /// <summary>A process holding a TCP listening socket on loopback or on every address. Process is its image name without .exe, or empty when unknown.</summary>
    internal sealed record Listener(int Pid, string Process);

    /// <summary>The listeners that would take a connection to this port on 127.0.0.1 or ::1. Replaceable so tests need no real Ollama.</summary>
    internal static Func<int, Listener[]> ListenersOn { get; set; } = DefaultListeners;

    internal static bool IsOllamaProcess(string name) => name.StartsWith("ollama", StringComparison.OrdinalIgnoreCase);

    /// <summary>Inference servers that answer on this PC themselves. A tunnel (ssh, a VPN client) or a proxy on the same port is not one of them.</summary>
    internal static bool IsLocalInferenceProcess(string name) => IsOllamaProcess(name)
        || new[] { "llama-server", "llama-cpp-server", "lms", "LM Studio", "koboldcpp", "koboldcpp_cu12", "jan" }.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when something listens on this port and every listener a loopback client could reach is an Ollama process.</summary>
    internal static bool OllamaListening(int port) => ListenersOn(port) is { Length: > 0 } all && all.All(l => IsOllamaProcess(l.Process));

    /// <summary>An Ollama model name that Ollama itself forwards to ollama.com ("-cloud" or ":cloud").</summary>
    internal static bool RemoteModelName(string model) => model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase);

    private static Listener[] DefaultListeners(int port)
    {
        var found = new List<Listener>();
        if (!OperatingSystem.IsWindows()) return [];
        foreach (var family in new[] { 2 /* AF_INET */, 23 /* AF_INET6 */ })
        {
            var size = 0;
            _ = GetExtendedTcpTable(0, ref size, false, family, 3 /* TCP_TABLE_OWNER_PID_LISTENER */, 0);
            if (size <= 0) continue;
            size += 4096; // the table can grow between the two calls
            var table = Marshal.AllocHGlobal(size);
            try
            {
                // Unreadable means unknown, never empty: an unnamed listener fails every "only X listens here" check.
                if (GetExtendedTcpTable(table, ref size, false, family, 3, 0) != 0) { found.Add(new(-1, "")); continue; }
                var rows = Marshal.ReadInt32(table);
                var width = family == 2 ? 24 : 56; // MIB_TCPROW_OWNER_PID, MIB_TCP6ROW_OWNER_PID
                for (var i = 0; i < rows; i++)
                {
                    var row = table + 4 + i * width;
                    bool reachable; int at, pid;
                    if (family == 2)
                    {
                        var address = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(row, 4)));
                        reachable = address.Equals(IPAddress.Any) || IPAddress.IsLoopback(address);
                        at = NetworkPort(Marshal.ReadInt32(row, 8)); pid = Marshal.ReadInt32(row, 20);
                    }
                    else
                    {
                        var bytes = new byte[16]; Marshal.Copy(row, bytes, 0, 16);
                        var address = new IPAddress(bytes);
                        reachable = address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback);
                        at = NetworkPort(Marshal.ReadInt32(row, 20)); pid = Marshal.ReadInt32(row, 52);
                    }
                    if (at == port && reachable) found.Add(new(pid, ProcessName(pid)));
                }
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        return [.. found];
    }

    private static int NetworkPort(int raw) => (raw & 0xFF) << 8 | (raw >> 8) & 0xFF;

    private static string ProcessName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return ""; }
    }

    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(nint table, ref int size, bool order, int family, int tableClass, uint reserved);

    // ---- local-only dispatch ----
    private static readonly HttpClient Probe = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>
    /// Why sending private inference to this model now could leave this PC, or null when it stays here. Called at dispatch in a local-only run,
    /// after planning, because a port can change hands in between. Ollama must be the verified listener (Classify) and its own metadata for the
    /// model must name no remote host. A managed GGUF is AgentDeck's own attested runtime; a listed local server is loopback-only by construction.
    /// </summary>
    internal static async Task<string?> LocalDispatchBlockerAsync(LocalModel model, Uri ollama, CancellationToken ct)
    {
        if (model.Source != "local") return $"{model.Label} runs on another computer and this chat is local only.";
        if (model.GgufPath is not null) return null;
        if (model.Server is { } server)
        {
            // Loopback is not proof: an ssh tunnel or a cloud proxy can listen there. Every listener on the port must be a known local inference program.
            if (!server.Base.IsLoopback) return $"{model.Name} is served off this PC and this chat is local only.";
            return ListenersOn(server.Base.Port) is { Length: > 0 } all && all.All(l => IsLocalInferenceProcess(l.Process)) ? null
                : $"The program answering at {server.Base.Host}:{server.Base.Port} for {model.Name} could not be verified as an inference server on this PC (it may be a tunnel or a gateway), so this local-only chat did not send it anything.";
        }
        if (RemoteModelName(model.Name)) return $"{model.Name} is an Ollama cloud model, so it runs off this PC and this chat is local only.";
        if (Classify(ollama) != EndpointClass.OllamaDefault)
            return $"The program answering at {ollama.Host}:{ollama.Port} could not be verified as Ollama on this PC (it may be a gateway, or Ollama is not running), so nothing was sent. Start Ollama and try again.";
        try
        {
            using var reply = await Probe.PostAsync(new Uri(ollama, "api/show"), new StringContent(JsonSerializer.Serialize(new { model = model.Name }), Encoding.UTF8, "application/json"), ct);
            if (!reply.IsSuccessStatusCode) return $"Ollama could not describe {model.Name}, so this local-only chat did not send it anything.";
            using var info = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
            return info.RootElement.ValueKind == JsonValueKind.Object && (Named(info.RootElement, "remote_host") || Named(info.RootElement, "remote_model"))
                ? $"Ollama runs {model.Name} on a remote host, so it leaves this PC and this chat is local only." : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"Ollama could not describe {model.Name}, so this local-only chat did not send it anything.";
        }
        static bool Named(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 };
    }

    /// <summary>What a local-only chat may use: a runtime AgentDeck started, or a verified Ollama listener. Everything else fails closed.</summary>
    internal static bool IsLocal(EndpointClass c) => c is EndpointClass.AttestedManaged or EndpointClass.OllamaDefault;

    // ---- lease ----
    internal sealed class Lease : IDisposable
    {
        private readonly int pid; private DateTime expires; private bool released;
        internal Lease(int pid, DateTime expires) { this.pid = pid; this.expires = expires; }
        /// <summary>Pushes the expiry out again while the holder is still working. A forgotten lease runs out by itself.</summary>
        public void Renew() { lock (Gate) if (!released) expires = Clock() + LeaseLife; }
        internal bool Active(DateTime now) => !released && expires > now;
        public void Dispose() { lock (Gate) { released = true; if (Leases.TryGetValue(pid, out var list)) { list.Remove(this); if (list.Count == 0) Leases.Remove(pid); } } }
    }

    /// <summary>
    /// Marks this runtime as in use so the idle timer leaves it running. It is a count, not a lock: other GGUF calls still use the shared server at the same time.
    /// </summary>
    internal static Lease Acquire(RuntimeAttestation runtime)
    {
        lock (Gate)
        {
            var lease = new Lease(runtime.Pid, Clock() + LeaseLife);
            if (!Leases.TryGetValue(runtime.Pid, out var list)) Leases[runtime.Pid] = list = [];
            list.Add(lease);
            return lease;
        }
    }

    /// <summary>How many unexpired leases hold this process. The idle timer must not stop a runtime while this is above zero.</summary>
    internal static int LeaseCount(int pid)
    {
        lock (Gate) { var now = Clock(); return Leases.TryGetValue(pid, out var list) ? list.Count(l => l.Active(now)) : 0; }
    }

    internal static bool InUse(int pid) => LeaseCount(pid) > 0;

    /// <summary>
    /// Set by the owner of the managed server (LocalInference): starts it for this model name if needed, and returns once it is registered.
    /// Null means this build cannot start one, and Ultron reports that instead of guessing an endpoint.
    /// </summary>
    internal static Func<string, CancellationToken, Task>? EnsureRunning { get; set; } = LocalInference.EnsureRunningAsync;
}
