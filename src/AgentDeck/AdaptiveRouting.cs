using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal enum FailureKind { None, MissingTool, PermissionDenied, Network, InvalidOutput, ContextLimit, UsageLimit, FalseClaim, Cancelled, OutOfMemory, Unknown, Stalled }
internal enum NextStep { Stop, RetrySame, SwitchRoute }

/// <summary>Turns an exception into a routing decision, so the same route never repeats a failure that cannot change.</summary>
internal static class RouteFailure
{
    public static FailureKind Classify(Exception ex)
    {
        if (ex is AggregateException { InnerExceptions.Count: > 0 } many) ex = many.InnerExceptions[0];
        var text = ex.Message;
        bool Has(params string[] terms) => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        return ex switch
        {
            OperationCanceledException { InnerException: TimeoutException } => FailureKind.Network, // an HttpClient timeout, not the person pressing Stop
            OperationCanceledException => FailureKind.Cancelled,
            UnexecutedToolTaskException => FailureKind.FalseClaim,
            StalledException => FailureKind.Stalled,
            DownloadVerificationException or JsonException => FailureKind.InvalidOutput,
            UnauthorizedAccessException => FailureKind.PermissionDenied,
            // A full GPU fails the same way on every retry and on every model that size or larger.
            _ when Has("out of memory", "cudaMalloc", "requires more system memory") => FailureKind.OutOfMemory,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => FailureKind.UsageLimit,
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => FailureKind.PermissionDenied,
            // Ollama answers 400 when a model is sent tools or images it cannot take.
            HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented } => FailureKind.MissingTool,
            HttpRequestException or SocketException => FailureKind.Network,
            _ when LimitHandoff.IsUsageLimit(text) => FailureKind.UsageLimit,
            _ when Has("does not support tools", "does not report the required capabilities", "outside this task's allowed capabilities", "supports text input") => FailureKind.MissingTool,
            _ when Has("output limit", "length limit", "context limit", "context length", "context window", "context budget", "too many tokens") => FailureKind.ContextLimit,
            _ when Has("declined", "permission", "not authorized", "approval") => FailureKind.PermissionDenied,
            IOException => FailureKind.Network,
            _ => FailureKind.Unknown
        };
    }

    /// <summary>A passing problem gets one more try on the same route; a missing ability never does.</summary>
    public static NextStep Next(FailureKind kind, int sameRouteRetries) => kind switch
    {
        FailureKind.Network or FailureKind.InvalidOutput => sameRouteRetries == 0 ? NextStep.RetrySame : NextStep.SwitchRoute,
        FailureKind.MissingTool or FailureKind.FalseClaim or FailureKind.ContextLimit or FailureKind.UsageLimit or FailureKind.OutOfMemory or FailureKind.Stalled => NextStep.SwitchRoute,
        _ => NextStep.Stop // permission, cancellation, unknown: never worked around
    };

    /// <summary>The same decision inside the attempt limits from Settings: attemptsUsed counts every try for this request,
    /// the first included. An agent that used its own tries moves on; a request that used them all stops.</summary>
    public static NextStep Next(FailureKind kind, int sameRouteRetries, int attemptsUsed, int maxPerAgent, int maxTotal)
    {
        if (attemptsUsed >= Math.Max(1, maxTotal)) return NextStep.Stop;
        var step = Next(kind, sameRouteRetries);
        return step == NextStep.RetrySame && sameRouteRetries + 1 >= Math.Max(1, maxPerAgent) ? NextStep.SwitchRoute : step;
    }

    /// <summary>Outages, permission refusals, plan limits and cancellations are not the executor's fault and do not lower its record.</summary>
    public static bool Blames(FailureKind kind) => kind is FailureKind.MissingTool or FailureKind.FalseClaim or FailureKind.InvalidOutput or FailureKind.ContextLimit or FailureKind.Unknown or FailureKind.Stalled;

    public static string Label(FailureKind kind) => kind switch
    {
        FailureKind.MissingTool => "missing tool or ability", FailureKind.PermissionDenied => "permission denied", FailureKind.Network => "temporary network error",
        FailureKind.InvalidOutput => "invalid output", FailureKind.ContextLimit => "context or output limit", FailureKind.UsageLimit => "usage limit reached",
        FailureKind.FalseClaim => "claimed the work without doing it", FailureKind.OutOfMemory => "not enough free GPU memory", FailureKind.Cancelled => "cancelled", FailureKind.Stalled => "went in circles without progress", _ => "unclassified error"
    };
}

/// <summary>
/// Which local models may still take a task after a local model acted wrongly (answered without acting, lacked a tool, went in circles)
/// while a paid route is on. Losing one local model is no proof another cannot do it, but guessing is costly, so the rule is narrow:
/// at most one switch, only to a different tool-capable local model that has verified successes for this kind of task on this PC,
/// only with time left, and only when the setting is on. Anything else leaves no local model, so the paid route takes the task next.
/// Failures a model cannot fix (permission, cancellation, unknown) never get here: RouteFailure.Next stops them.
/// </summary>
internal static class LocalFirstRecovery
{
    public static readonly TimeSpan MinimumLeft = TimeSpan.FromMinutes(2);

    public static LocalModel[] Keep(FailureKind kind, IEnumerable<LocalModel> remaining, LocalModel? failed, int localSwitchesUsed, bool enabled, TimeSpan left,
        Func<LocalModel, (int Completed, int Failed)> record)
    {
        if (!enabled || localSwitchesUsed > 0 || left < MinimumLeft || kind is not (FailureKind.FalseClaim or FailureKind.MissingTool or FailureKind.Stalled)) return [];
        return remaining.Where(m => m.Source == "local" && m.Id != failed?.Id && m.Capabilities.Contains("tools"))
            .Select(m => (Model: m, Record: record(m))).Where(c => c.Record.Completed > 0 && c.Record.Completed >= c.Record.Failed)
            .OrderByDescending(c => RouteStats.Score(c.Record.Completed, c.Record.Failed, 2)).ThenBy(c => c.Model.Bytes)
            .Take(1).Select(c => c.Model).ToArray();
    }
}

/// <summary>One finished attempt. Verified means tools really ran or AgentDeck checked the result itself; a plain text answer is unverified.</summary>
internal sealed record RouteOutcome(DateTimeOffset At, string Executor, string Capability, bool Completed, bool Verified, FailureKind Failure, double Seconds, int? Tokens, string? Work = null);

/// <summary>What each executor has actually managed on this PC, per kind of task. Kept in the SQLite journal.</summary>
internal sealed class RouteStats(IEnumerable<RouteOutcome> saved)
{
    public const string Native = "AgentDeck (built in)";
    public static RouteStats Current { get; set; } = new([]);
    private readonly List<RouteOutcome> items = saved.ToList();
    public IReadOnlyList<RouteOutcome> Items => items;

    public static string Key(Agent agent, LocalModel? model) => model is not null ? model.Id : agent.ToString();

    /// <summary>How the record is read. Changed only by PolicyGate, never by a single result.</summary>
    public RoutePolicy Policy { get; set; } = RoutePolicy.Default;

    public void Add(RouteOutcome outcome)
    {
        items.Add(outcome);
        if (items.Count > 2000) items.RemoveRange(0, items.Count - 2000);
    }

    /// <summary>Kinds of task AgentDeck can check for itself (a tool really ran, a download was verified). A plain text answer cannot be checked.</summary>
    public static bool Verifiable(string capability) => capability is "download" or "apps" or "browser" or "terminal" or "files" or "tools";

    /// <summary>A success for scoring: finished, and for a checkable kind of task also verified. Unverified completions count as neither success nor failure.</summary>
    public static bool Succeeded(RouteOutcome o) => o.Completed && (o.Verified || !Verifiable(o.Capability) || OwnTools(o.Executor));

    /// <summary>Cloud CLIs and engines like Hermes and Droid often work with their own built-in shell, file and browser tools, which AgentDeck cannot observe, so a missing
    /// AgentDeck tool call is no evidence against them. The verified-only rule applies to local models and adapters that use AgentDeck's tools.</summary>
    public static bool OwnTools(string executor) => executor is nameof(Agent.Codex) or nameof(Agent.Claude) or nameof(Agent.Gemini) or nameof(Agent.Grok) or nameof(Agent.Hermes) or nameof(Agent.Droid);

    public (int Completed, int Failed) Count(string executor, string capability, DateTimeOffset now, int? days = null)
    {
        var recent = items.Where(o => o.Executor == executor && o.Capability == capability && o.At >= now.AddDays(-(days ?? Policy.Days))).ToArray();
        return (recent.Count(Succeeded), recent.Count(o => !o.Completed && RouteFailure.Blames(o.Failure)));
    }

    /// <summary>Finished runs of a checkable kind of task that nothing confirmed. Kept apart from successes and failures.</summary>
    public int Unverified(string executor, string capability, DateTimeOffset now, int? days = null) =>
        items.Count(o => o.Executor == executor && o.Capability == capability && o.At >= now.AddDays(-(days ?? Policy.Days)) && o.Completed && !Succeeded(o));

    /// <summary>0 to 1. Starts at 0.5 with no history, and a couple of results move it only a little.</summary>
    public double Score(string executor, string capability, DateTimeOffset now)
    {
        var (completed, failed) = Count(executor, capability, now);
        return Score(completed, failed, Policy.Prior);
    }

    /// <summary>The prior is how many results it takes before the score moves far from 0.5.</summary>
    public static double Score(int completed, int failed, double prior) => (completed + prior / 2) / (completed + failed + prior);

    /// <summary>Three failures of ability in a week with no success: rested for this kind of task until the oldest ages out or it succeeds once.</summary>
    public bool Rested(string executor, string capability, DateTimeOffset now)
    {
        var week = items.Where(o => o.Executor == executor && o.Capability == capability && o.At >= now.AddDays(-7)).ToArray();
        return !week.Any(Succeeded) && week.Count(o => o.Failure is FailureKind.MissingTool or FailureKind.FalseClaim) >= 3;
    }
}

/// <summary>The learned part of routing: how strongly the track record counts (Prior) and how far back it looks (Days).
/// Kept apart from what the user said (RoutingPreferences) and from the hard limits (CapabilityRouter.Exclusion), which it cannot touch.</summary>
internal sealed record RoutePolicy(double Prior, int Days, DateTimeOffset Since)
{
    public const string StoreKey = "route-policy", PreviousKey = "route-policy-previous", GateJournal = "route-policy-gate";
    public static readonly RoutePolicy Default = new(2, 30, DateTimeOffset.MinValue);
    public bool Same(RoutePolicy other) => Prior == other.Prior && Days == other.Days;
    public override string ToString() => $"track record counts after about {Prior:0} results, looks back {Days} days";
}

/// <summary>Learning loop with a promotion gate. A candidate policy is fitted on the older three quarters of the record and
/// judged on the newest quarter it never saw: it replaces the active policy only when it predicts those held-out results
/// better. Every promotion keeps the previous policy for rollback.</summary>
internal static class PolicyGate
{
    public const int MinHeldOut = 20;
    public const double Margin = 0.002;
    private static readonly double[] Priors = [1, 2, 4, 8];
    private static readonly int[] Windows = [7, 14, 30, 60];

    public sealed record Verdict(bool Promote, RoutePolicy Candidate, double ActiveError, double CandidateError, int HeldOut, string Reason, DateTimeOffset At);

    /// <summary>Mean squared error of the score the policy would have given each picked result from what came before it. Lower is better.</summary>
    internal static double Error(RoutePolicy policy, RouteOutcome[] scored, Func<int, bool> pick)
    {
        var (sum, n) = (0d, 0);
        foreach (var group in Enumerable.Range(0, scored.Length).GroupBy(i => (scored[i].Executor, scored[i].Capability)))
        {
            var index = group.ToArray();
            for (var k = 0; k < index.Length; k++)
            {
                if (!pick(index[k])) continue;
                var from = scored[index[k]].At.AddDays(-policy.Days);
                int done = 0, failed = 0;
                for (var j = k - 1; j >= 0 && scored[index[j]].At >= from; j--) if (scored[index[j]].Completed) done++; else failed++;
                sum += Math.Pow(RouteStats.Score(done, failed, policy.Prior) - (scored[index[k]].Completed ? 1 : 0), 2);
                n++;
            }
        }
        return n == 0 ? 0 : sum / n;
    }

    public static Verdict Evaluate(RoutePolicy active, IEnumerable<RouteOutcome> history, DateTimeOffset now)
    {
        // Only results the executor answers for count, the same filter as RouteStats.Count.
        var scored = history.Where(o => o.Completed ? RouteStats.Succeeded(o) : RouteFailure.Blames(o.Failure)).OrderBy(o => o.At).ToArray();
        var cut = scored.Length * 3 / 4;
        var held = scored.Length - cut;
        if (held < MinHeldOut) return new(false, active, 0, 0, held, $"Not enough results to judge a change yet ({held} of {MinHeldOut} held-out results).", now);
        var candidate = (from prior in Priors from days in Windows select new RoutePolicy(prior, days, now)).OrderBy(p => Error(p, scored, i => i < cut)).First();
        return Decide(active, candidate, scored, cut, now);
    }

    /// <summary>The gate itself: a candidate replaces the active policy only if it is clearly better on the held-out results (index cut onward).</summary>
    internal static Verdict Decide(RoutePolicy active, RoutePolicy candidate, RouteOutcome[] scored, int cut, DateTimeOffset now)
    {
        var held = scored.Length - cut;
        var (was, could) = (Error(active, scored, i => i >= cut), Error(candidate, scored, i => i >= cut));
        if (candidate.Same(active)) return new(false, active, was, could, held, "The active policy already fits best.", now);
        return could < was - Margin
            ? new(true, candidate, was, could, held, $"Promoted: held-out error {was:0.000} to {could:0.000} over {held} results.", now)
            : new(false, candidate, was, could, held, $"Rejected: candidate held-out error {could:0.000} is not better than the active {was:0.000} over {held} results.", now);
    }
}

/// <summary>Why a run went where it went, in plain lines. Shown by the routing inspector.</summary>
internal sealed class RouteTrace(string task)
{
    private readonly List<string> lines = [];
    private readonly DateTimeOffset started = DateTimeOffset.Now;
    public string Task { get; } = task.Length > 140 ? task[..140] + "…" : task;
    public string? Result { get; private set; }
    public void Ok(string text) => lines.Add("[OK] " + text);
    public void Skip(string text) => lines.Add("[--] " + text);
    public void Fail(string text) => lines.Add("[!!] " + text);
    public void Finish(string result, int? tokens = null)
    {
        if (Result is not null) return;
        lines.Add("");
        if (tokens is not null) lines.Add($"Model tokens used: {tokens:N0}");
        lines.Add($"Time: {(DateTimeOffset.Now - started).TotalSeconds:0.0}s");
        lines.Add("Result: " + (Result = result));
    }
    public override string ToString() => TextSafety.Clean(new StringBuilder().AppendLine("TASK: " + Task).AppendLine().AppendJoin(Environment.NewLine, lines).ToString());
}
