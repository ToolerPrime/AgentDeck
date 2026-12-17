using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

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
        StartTimeOf = DefaultStartTime; Clock = () => DateTime.UtcNow; LeaseLife = TimeSpan.FromMinutes(20);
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
    /// OllamaDefault keeps today's rule: any loopback form on port 11434.
    /// </summary>
    internal static EndpointClass Classify(Uri endpoint)
    {
        if (endpoint.Scheme == "http" && endpoint.Host == "127.0.0.1" && endpoint.UserInfo.Length == 0)
        {
            RuntimeAttestation[] records; lock (Gate) records = [.. Live];
            if (records.Any(r => r.Port == endpoint.Port && r.Running())) return EndpointClass.AttestedManaged;
        }
        if (!endpoint.IsLoopback) return EndpointClass.Remote;
        return endpoint.Port == OllamaPort ? EndpointClass.OllamaDefault : EndpointClass.UnknownLoopback;
    }

    /// <summary>What a local-only chat may use: a runtime AgentDeck started, or Ollama on its default port. Everything else fails closed.</summary>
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
