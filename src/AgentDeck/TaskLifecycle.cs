using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AgentDeck;

internal enum TaskState { Queued, Planning, AwaitingApproval, Running, Verifying, Review, Retrying, Succeeded, Partial, Blocked, Failed, Cancelled }

/// <summary>
/// Legal task state moves. Terminal states (Succeeded, Partial, Failed, Cancelled) only leave through an explicit user retry
/// (Failed/Cancelled/Partial -> Retrying -> Queued). Blocked is not terminal: it can be unblocked back to Queued or retried.
/// Succeeded is never reached straight from Running; work passes through Verifying so a claim is checked first.
/// Cancel: Running or Verifying -> Cancelled is legal only when the caller confirms the in-flight work was actually stopped
/// (stopConfirmed). Resume: after a restart any in-flight state found in a checkpoint goes to Queued through <see cref="Recover"/>,
/// never to Succeeded, because nothing proves the interrupted work finished.
/// </summary>
internal static class TaskLifecycle
{
    private static readonly Dictionary<TaskState, TaskState[]> Table = new()
    {
        [TaskState.Queued] = [TaskState.Planning, TaskState.Running, TaskState.Blocked, TaskState.Cancelled],
        [TaskState.Planning] = [TaskState.AwaitingApproval, TaskState.Running, TaskState.Blocked, TaskState.Failed, TaskState.Cancelled],
        [TaskState.AwaitingApproval] = [TaskState.Planning, TaskState.Running, TaskState.Blocked, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Running] = [TaskState.Verifying, TaskState.Review, TaskState.Retrying, TaskState.Partial, TaskState.Blocked, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Verifying] = [TaskState.Succeeded, TaskState.Partial, TaskState.Review, TaskState.Retrying, TaskState.Blocked, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Review] = [TaskState.Succeeded, TaskState.Partial, TaskState.Retrying, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Retrying] = [TaskState.Queued, TaskState.Running, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Blocked] = [TaskState.Queued, TaskState.Retrying, TaskState.Failed, TaskState.Cancelled],
        [TaskState.Failed] = [TaskState.Retrying],
        [TaskState.Cancelled] = [TaskState.Retrying],
        [TaskState.Partial] = [TaskState.Retrying],
        [TaskState.Succeeded] = [],
    };

    public static bool IsTerminal(TaskState state) => state is TaskState.Succeeded or TaskState.Partial or TaskState.Failed or TaskState.Cancelled;

    private static bool NeedsStop(TaskState from, TaskState to) => to == TaskState.Cancelled && from is TaskState.Running or TaskState.Verifying;

    public static bool CanMove(TaskState from, TaskState to, bool stopConfirmed = false) =>
        Table[from].Contains(to) && (!NeedsStop(from, to) || stopConfirmed);

    /// <summary>Returns the new state, or throws when the move is illegal.</summary>
    public static TaskState Move(TaskState from, TaskState to, bool stopConfirmed = false)
    {
        if (!Table[from].Contains(to)) throw new InvalidOperationException($"Illegal task move {from} -> {to}.");
        if (NeedsStop(from, to) && !stopConfirmed) throw new InvalidOperationException($"Cancelling {from} work needs a confirmed stop.");
        return to;
    }

    /// <summary>State to resume from after a restart: in-flight work is requeued, settled work is kept.</summary>
    public static TaskState Recover(TaskState saved) =>
        saved is TaskState.Planning or TaskState.AwaitingApproval or TaskState.Running or TaskState.Verifying or TaskState.Review or TaskState.Retrying
            ? TaskState.Queued
            : saved;

    /// <summary>
    /// Old string statuses (WorkTask.Status). Case-insensitive. Pending, Interrupted and any unknown or empty string map to Queued:
    /// the safe choice is to run the task again, never to treat it as done. Running also loads as Running; use Recover after a restart.
    /// </summary>
    public static TaskState FromLegacy(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "running" => TaskState.Running,
        "done" => TaskState.Succeeded,
        "failed" => TaskState.Failed,
        "cancelled" or "canceled" => TaskState.Cancelled,
        "blocked" => TaskState.Blocked,
        _ => TaskState.Queued,
    };

    /// <summary>Legacy string for a state. Nothing unfinished or unverified is ever written as Done; Partial is written as Failed so dependents stay blocked.</summary>
    public static string ToLegacy(TaskState state) => state switch
    {
        TaskState.Succeeded => "Done",
        TaskState.Failed or TaskState.Partial => "Failed",
        TaskState.Cancelled => "Cancelled",
        TaskState.Blocked => "Blocked",
        TaskState.Running or TaskState.Planning or TaskState.AwaitingApproval or TaskState.Verifying or TaskState.Review => "Running",
        _ => "Pending",
    };
}

internal enum Verification { Attempted, Completed, Verified, Failed, Unknown }

/// <summary>One observed fact. Summary is already redacted and bounded.</summary>
internal sealed record Evidence(string Kind, string Summary, string? Reference, DateTimeOffset At);

internal abstract record Postcondition;
internal sealed record FileExists(string Path) : Postcondition;
internal sealed record FileContains(string Path, string Text) : Postcondition;
internal sealed record FileHash(string Path, string Sha256) : Postcondition;
internal sealed record DownloadMatches(string Path, long? ExpectedBytes, string? Sha256, string AllowedRoot) : Postcondition;
/// <summary>Fed with an observed exit code by the caller; the verifier never runs anything.</summary>
internal sealed record CommandSucceeded(string Label, int ExitCode = 0) : Postcondition;
internal sealed record ChangedFiles(string[] Expected) : Postcondition;

/// <summary>Where the verifier gets facts. A null answer means "cannot observe", which yields Unknown.</summary>
internal interface IVerificationObserver
{
    bool? Exists(string path);
    string? ReadText(string path);
    string? Sha256(string path);
    long? Length(string path);
    int? ExitCode(string label);
    IReadOnlyCollection<string>? Changed();
}

/// <summary>Reads the real filesystem, confined to a root; anything outside the root is unobservable.</summary>
internal sealed class FileSystemObserver(string root, IReadOnlyDictionary<string, int>? exitCodes = null, IReadOnlyCollection<string>? changed = null) : IVerificationObserver
{
    private const int MaxText = 1 << 20;
    private readonly string _root = Path.GetFullPath(root);

    private string? Resolve(string path)
    {
        var full = Path.GetFullPath(path, _root);
        return Verifier.IsUnder(full, _root) ? full : null;
    }

    public bool? Exists(string path) => Resolve(path) is { } p ? File.Exists(p) : null;

    public string? ReadText(string path)
    {
        if (Resolve(path) is not { } p || !File.Exists(p)) return null;
        using var stream = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[(int)Math.Min(stream.Length, MaxText)];
        var read = stream.Read(buffer, 0, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    public string? Sha256(string path)
    {
        if (Resolve(path) is not { } p || !File.Exists(p)) return null;
        using var stream = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public long? Length(string path) => Resolve(path) is { } p && File.Exists(p) ? new FileInfo(p).Length : null;
    public int? ExitCode(string label) => exitCodes is not null && exitCodes.TryGetValue(label, out var code) ? code : null;
    public IReadOnlyCollection<string>? Changed() => changed;
}

/// <summary>
/// Turns a worker's claim into a verification level. No postconditions: Completed (a claim, never Verified). Any failed postcondition:
/// Failed. Otherwise any unobservable one: Unknown. Only all-passing observed postconditions give Verified.
/// A command exit code alone does not verify a code task: the caller must also supply acceptance postconditions (files, content,
/// hashes, changed files) that describe the goal, because a command can exit 0 and still miss the goal.
/// </summary>
internal static class Verifier
{
    private enum Outcome { Passed, Failed, Unknown }

    public static bool IsUnder(string full, string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return (full + Path.DirectorySeparatorChar).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static (Verification Result, Evidence[] Evidence) Check(IEnumerable<Postcondition> postconditions, IVerificationObserver observer)
    {
        var list = postconditions.ToArray();
        if (list.Length == 0)
            return (Verification.Completed, [new Evidence("claim", "Worker reported completion with no postcondition to check.", null, DateTimeOffset.UtcNow)]);
        var evidence = new List<Evidence>();
        var outcomes = new List<Outcome>();
        foreach (var condition in list)
        {
            var (outcome, kind, summary, reference) = Evaluate(condition, observer);
            outcomes.Add(outcome);
            evidence.Add(new Evidence(kind, Bound(summary), reference is null ? null : Bound(reference), DateTimeOffset.UtcNow));
        }
        var result = outcomes.Contains(Outcome.Failed) ? Verification.Failed : outcomes.Contains(Outcome.Unknown) ? Verification.Unknown : Verification.Verified;
        return (result, evidence.ToArray());
    }

    private static string Bound(string text)
    {
        var clean = TextSafety.Clean(text);
        return clean.Length <= 300 ? clean : clean[..300];
    }

    private static (Outcome, string, string, string?) Evaluate(Postcondition condition, IVerificationObserver o)
    {
        switch (condition)
        {
            case FileExists f:
                return o.Exists(f.Path) is { } exists
                    ? (exists ? Outcome.Passed : Outcome.Failed, "file-exists", exists ? "File exists." : "File is missing.", f.Path)
                    : (Outcome.Unknown, "file-exists", "Could not observe the file.", f.Path);
            case FileContains f:
                if (o.Exists(f.Path) is null) return (Outcome.Unknown, "file-contains", "Could not observe the file.", f.Path);
                if (o.Exists(f.Path) == false) return (Outcome.Failed, "file-contains", "File is missing.", f.Path);
                return o.ReadText(f.Path) is { } text
                    ? (text.Contains(f.Text, StringComparison.Ordinal) ? Outcome.Passed : Outcome.Failed, "file-contains", text.Contains(f.Text, StringComparison.Ordinal) ? "File has the expected text." : "File lacks the expected text.", f.Path)
                    : (Outcome.Unknown, "file-contains", "Could not read the file.", f.Path);
            case FileHash f:
                if (o.Exists(f.Path) == false) return (Outcome.Failed, "file-hash", "File is missing.", f.Path);
                return o.Sha256(f.Path) is { } hash
                    ? (string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase) ? Outcome.Passed : Outcome.Failed, "file-hash", string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase) ? "Hash matches." : "Hash does not match.", f.Path)
                    : (Outcome.Unknown, "file-hash", "Could not hash the file.", f.Path);
            case DownloadMatches d:
                if (!IsUnder(Path.GetFullPath(d.Path, d.AllowedRoot), d.AllowedRoot))
                    return (Outcome.Failed, "download", "Path is outside the allowed folder; refused.", d.Path);
                if (o.Exists(d.Path) == false) return (Outcome.Failed, "download", "Downloaded file is missing.", d.Path);
                if (o.Exists(d.Path) is null) return (Outcome.Unknown, "download", "Could not observe the download.", d.Path);
                if (d.ExpectedBytes is { } want)
                {
                    if (o.Length(d.Path) is not { } got) return (Outcome.Unknown, "download", "Could not read the size.", d.Path);
                    if (got != want) return (Outcome.Failed, "download", $"Size {got} differs from expected {want}.", d.Path);
                }
                if (d.Sha256 is { } sha)
                {
                    if (o.Sha256(d.Path) is not { } got256) return (Outcome.Unknown, "download", "Could not hash the download.", d.Path);
                    if (!string.Equals(got256, sha, StringComparison.OrdinalIgnoreCase)) return (Outcome.Failed, "download", "Hash does not match.", d.Path);
                }
                return (Outcome.Passed, "download", "Download matches.", d.Path);
            case CommandSucceeded c:
                return o.ExitCode(c.Label) is { } code
                    ? (code == c.ExitCode ? Outcome.Passed : Outcome.Failed, "command", $"Exit code {code}, expected {c.ExitCode}.", c.Label)
                    : (Outcome.Unknown, "command", "No exit code was observed.", c.Label);
            case ChangedFiles c:
                if (o.Changed() is not { } changed) return (Outcome.Unknown, "changed-files", "Could not observe changed files.", null);
                var missing = c.Expected.Where(e => !changed.Contains(e, StringComparer.OrdinalIgnoreCase)).ToArray();
                return (missing.Length == 0 ? Outcome.Passed : Outcome.Failed, "changed-files", missing.Length == 0 ? "All expected files changed." : $"{missing.Length} expected file(s) did not change.", string.Join(", ", missing));
            default:
                return (Outcome.Unknown, "unknown", "Unsupported postcondition.", null);
        }
    }
}

/// <summary>Records an irreversible action (send, delete, pay) before it runs and refuses an automatic repeat of the same key.</summary>
internal sealed class IrreversibleGuard
{
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public static string Key(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts)))).ToLowerInvariant();

    /// <summary>True when the action may run now. A repeat of a recorded key needs checkedWhatAlreadyHappened.</summary>
    public bool TryBegin(string key, bool checkedWhatAlreadyHappened = false)
    {
        lock (_gate)
        {
            if (_started.Contains(key) && !checkedWhatAlreadyHappened) return false;
            _started.Add(key);
            return true;
        }
    }

    public bool WasStarted(string key) { lock (_gate) return _started.Contains(key); }
}
