using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum FlightKind { Plan, Decision, Approval, Tool, Result, Verification, Failure, Escalation, Cost, LeadChange, PolicyChange }
internal enum FailureClass { Capability, Harness, PermissionDenial, Cancellation, ProviderOutage, Quota, Unknown }

/// <summary>
/// One timeline entry. Flat on purpose: each kind fills only its own fields. Tool entries carry the tool name, allowed, ok and
/// duration only; arguments, results, prompts and hidden reasoning are not fields and cannot be recorded.
/// </summary>
internal sealed record FlightEvent
{
    public FlightKind Kind { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    public int? Version { get; init; }
    public string[]? TaskIds { get; init; }
    public string[]? Deps { get; init; }
    public string? Role { get; init; }
    public string? Chosen { get; init; }
    public string[]? Ranked { get; init; }
    public string[]? Rejected { get; init; }
    public string? Tool { get; init; }
    public bool? Allowed { get; init; }
    public bool? Ok { get; init; }
    public long? Ms { get; init; }
    public string? Decision { get; init; }
    public string? Summary { get; init; }
    public string[]? EvidenceRefs { get; init; }
    public Verification? Verified { get; init; }
    public FailureClass? Class { get; init; }
    public string? FailureKindName { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public int? Calls { get; init; }
    public long? Tokens { get; init; }
    public int? CloudCalls { get; init; }
    public string? HardwareNote { get; init; }
    public string? Who { get; init; }

    public static FlightEvent Plan(int version, string[] taskIds, string[] deps) => new() { Kind = FlightKind.Plan, Version = version, TaskIds = taskIds, Deps = deps };
    public static FlightEvent Decide(string role, string chosen, string[] ranked, string[] rejectedWithReasons) => new() { Kind = FlightKind.Decision, Role = role, Chosen = chosen, Ranked = ranked, Rejected = rejectedWithReasons };
    public static FlightEvent Approve(string tool, string decision) => new() { Kind = FlightKind.Approval, Tool = tool, Decision = decision };
    public static FlightEvent ToolCall(string tool, bool allowed, bool ok, long ms) => new() { Kind = FlightKind.Tool, Tool = tool, Allowed = allowed, Ok = ok, Ms = ms };
    public static FlightEvent Result(string summary, string[]? evidenceRefs = null) => new() { Kind = FlightKind.Result, Summary = summary, EvidenceRefs = evidenceRefs };
    public static FlightEvent Verify(Verification level, string summary, string[]? evidenceRefs = null) => new() { Kind = FlightKind.Verification, Verified = level, Summary = summary, EvidenceRefs = evidenceRefs };
    public static FlightEvent Fail(FailureClass cls, string summary, FailureKind? kind = null) => new() { Kind = FlightKind.Failure, Class = cls, FailureKindName = kind?.ToString(), Summary = summary };
    public static FlightEvent Escalate(string from, string to, string reason) => new() { Kind = FlightKind.Escalation, From = from, To = to, Summary = reason };
    public static FlightEvent Cost(int calls, long? tokens, int cloudCalls, long elapsedMs, string? hardwareNote = null) => new() { Kind = FlightKind.Cost, Calls = calls, Tokens = tokens, CloudCalls = cloudCalls, Ms = elapsedMs, HardwareNote = hardwareNote };
    public static FlightEvent LeadChange(string from, string to, string reason) => new() { Kind = FlightKind.LeadChange, From = from, To = to, Summary = reason };
    public static FlightEvent PolicyChange(string summary) => new() { Kind = FlightKind.PolicyChange, Summary = summary, Who = "user message" };

    /// <summary>Maps the router's failure kind to a timeline class.</summary>
    public static FailureClass ClassOf(FailureKind kind) => kind switch
    {
        FailureKind.PermissionDenied => FailureClass.PermissionDenial,
        FailureKind.Cancelled => FailureClass.Cancellation,
        FailureKind.Network => FailureClass.ProviderOutage,
        FailureKind.UsageLimit => FailureClass.Quota,
        FailureKind.ContextLimit or FailureKind.OutOfMemory or FailureKind.FalseClaim => FailureClass.Capability,
        FailureKind.MissingTool or FailureKind.InvalidOutput => FailureClass.Harness,
        _ => FailureClass.Unknown,
    };
}

/// <summary>Append-only JSONL timeline, one file per run. Safe for many writer threads; text is redacted and bounded before it touches disk.</summary>
internal sealed partial class FlightRecorder(string folder)
{
    private const int MaxText = 500, MaxItems = 64;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex RunIdPattern();

    private string PathFor(string runId)
    {
        if (!RunIdPattern().IsMatch(runId ?? "")) throw new ArgumentException("Invalid run id.", nameof(runId));
        return Path.Combine(folder, runId + ".jsonl");
    }

    private static string? S(string? text)
    {
        if (text is null) return null;
        var clean = TextSafety.Clean(text);
        return clean.Length <= MaxText ? clean : clean[..MaxText];
    }

    private static string[]? S(string[]? items) => items?.Take(MaxItems).Select(i => S(i)!).ToArray();

    internal static FlightEvent Sanitize(FlightEvent e) => e with
    {
        TaskIds = S(e.TaskIds), Deps = S(e.Deps), Role = S(e.Role), Chosen = S(e.Chosen), Ranked = S(e.Ranked), Rejected = S(e.Rejected),
        Tool = S(e.Tool), Decision = S(e.Decision), Summary = S(e.Summary), EvidenceRefs = S(e.EvidenceRefs), FailureKindName = S(e.FailureKindName),
        From = S(e.From), To = S(e.To), HardwareNote = S(e.HardwareNote), Who = S(e.Who),
    };

    internal static bool Off; // Settings > Going Dark > stop the run recorder

    public void Record(string runId, FlightEvent e)
    {
        if (Off) return;
        var path = PathFor(runId);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Sanitize(e), Json) + "\n");
        lock (Gate)
        {
            Directory.CreateDirectory(folder);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    /// <summary>All parseable events in order. A torn or corrupt line is skipped.</summary>
    public IReadOnlyList<FlightEvent> Read(string runId)
    {
        var path = PathFor(runId);
        string[] lines;
        lock (Gate)
        {
            if (!File.Exists(path)) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = reader.ReadToEnd().Split('\n');
        }
        var events = new List<FlightEvent>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonSerializer.Deserialize<FlightEvent>(line, Json) is { } e) events.Add(e); }
            catch (JsonException) { }
        }
        return events;
    }

    /// <summary>Redacted JSON array of the run's events.</summary>
    public string Export(string runId) =>
        TextSafety.Clean(JsonSerializer.Serialize(Read(runId).Select(Sanitize), new JsonSerializerOptions(Json) { WriteIndented = true }));

    /// <summary>Deletes runs whose file is older than maxAge, then the oldest beyond maxRuns. Returns how many were removed.</summary>
    public int Prune(TimeSpan maxAge, int maxRuns)
    {
        if (!Directory.Exists(folder)) return 0;
        lock (Gate)
        {
            var files = new DirectoryInfo(folder).GetFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var cutoff = DateTime.UtcNow - maxAge;
            var doomed = files.Where(f => f.LastWriteTimeUtc < cutoff).ToList();
            doomed.AddRange(files.Except(doomed).Skip(Math.Max(0, maxRuns)));
            foreach (var f in doomed) { try { f.Delete(); } catch (IOException) { } }
            return doomed.Count;
        }
    }
}
