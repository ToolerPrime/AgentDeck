using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>How a project's work is led. Separate from <see cref="ProjectRunSettings.Execution"/>, which decides whether a
/// request goes to the scheduler at all. Automatic: AgentDeck picks lead and workers. LeadDirected: the user's lead plans,
/// reviews worker output and writes the final answer; workers take the bulk. Advisor: a cheaper executor leads and asks a
/// senior model only at planning and final review (and optionally at a material pivot).</summary>
internal enum LeadershipMode { Automatic, LeadDirected, Advisor }

/// <summary>Any: no locality rule. Prefer: local models first, cloud only when stuck (and asked first when the project says
/// so). Strict: local only, never a cloud call or a relay of unknown provenance.</summary>
internal enum LocalPolicy { Any, Prefer, Strict }

/// <summary>How long a conversational change lasts: this one request, this project, or a standing preference the user confirmed.</summary>
internal enum DirectiveScope { Task, Project, Standing }

/// <summary>Why a named model can or cannot take work. Kept distinct so the user hears the real reason.</summary>
internal enum PickStatus { Available, Unavailable, Unauthorized, QuotaLimited, Unsupported }

/// <summary>The four project roles. One model may hold several, but an advisor or verifier is never the model it judges.</summary>
internal enum LeadRole { Lead, Worker, Advisor, Verifier }

/// <summary>One model the user can name, resolved from installed and configured providers (never a hard-coded list).
/// Choice is the composer pick it maps to ("Claude Opus", "Codex", "GGUF · Qwen3.5-4B"); Harness runs it; ModelId is the
/// exact model the harness is asked for ("opus", a Codex model id, a local model name) or null for the harness default.</summary>
internal sealed record ModelCandidate(string Choice, Agent Harness, string? ModelId, string Label, bool Cloud,
    PickStatus Status = PickStatus.Available, string? Reason = null, double Parameters = 0, bool Premium = false)
{
    /// <summary>Provider family used for "stop using Claude" style rules: claude, codex, gemini, grok, droid, ultron, hermes, local.</summary>
    public string Family => Leadership.FamilyOf(Harness);
    public bool Usable => Status == PickStatus.Available;
}

/// <summary>What one user message asked for about orchestration, as typed. Names are raw text; <see cref="Leadership.Apply"/>
/// resolves them against the live catalog. Built only from the user's own message (see OrchestrationIntent).</summary>
internal sealed record OrchestrationDirective(
    bool Question,                  // asks for advice ("what model would be best?"): answer, change nothing
    string? Lead = null,            // "have Opus orchestrate", "switch the lead to Opus"
    string[]? Workers = null,       // "have Sonnet and Qwen handle the boring stuff"
    string? Advisor = null,         // "use Opus only for planning and final review"
    string? Reviewer = null,        // "use Codex to review what Claude wrote"
    LeadershipMode? Mode = null,
    LocalPolicy? Local = null,      // "keep it local unless you get stuck" = Prefer; "local only" = Strict
    string[]? Stop = null,          // provider families to stop calling: "don't spend any more Claude usage"
    bool Decompose = false,         // "use subagents to break up the work"
    bool KeepGoing = false,         // "keep the current work going": change at the next safe checkpoint, do not restart
    bool Revert = false,            // "go back to automatic"
    bool Headroom = false,          // "I've got plenty of Claude usage left": a preference, never a measured quota
    DirectiveScope Scope = DirectiveScope.Project,
    string Task = "");              // the work to run after applying, if the message also carried a task

/// <summary>A project's leadership policy, saved per project family under project-lead:{family}.</summary>
internal sealed record ProjectLeadership(
    LeadershipMode Mode = LeadershipMode.Automatic, string? Lead = null, string[]? Workers = null, string? Advisor = null,
    string? Reviewer = null, LocalPolicy Local = LocalPolicy.Any, string[]? Stopped = null, int AdvisorCalls = Leadership.DefaultAdvisorCalls,
    bool Headroom = false, DirectiveScope Scope = DirectiveScope.Project, int Version = 0, DateTimeOffset? Changed = null, string? Why = null)
{
    public bool Stops(string family) => Stopped?.Contains(family, StringComparer.OrdinalIgnoreCase) == true;
}

/// <summary>The result of applying a directive: the new policy, what could not be honoured (with real reasons), eligible
/// alternatives the user can pick instead, and a one-paragraph confirmation. A blocked name is never swapped silently.</summary>
internal sealed record LeadershipChange(ProjectLeadership Next, string[] Blockers, string[] Alternatives, string Summary, bool NeedsConfirmation);

internal static partial class Leadership
{
    public const int DefaultAdvisorCalls = 2, MaxAdvisorCalls = 4;

    public static string FamilyOf(Agent harness) => harness switch
    {
        Agent.Claude => "claude", Agent.Codex => "codex", Agent.Gemini => "gemini", Agent.Grok => "grok", Agent.Droid => "droid",
        Agent.Ultron => "ultron", Agent.Hermes => "hermes", _ => "local",
    };

    /// <summary>Maps a family word the user typed ("Claude", "anthropic", "GPT", "OpenAI", "cloud") to provider families.</summary>
    public static string[] Families(string typed) => typed.Trim().ToLowerInvariant() switch
    {
        "claude" or "anthropic" or "opus" or "sonnet" or "haiku" or "fable" or "claude code" => ["claude"],
        "codex" or "gpt" or "openai" or "chatgpt" => ["codex"],
        "gemini" or "google" => ["gemini"],
        "grok" or "xai" => ["grok"],
        "cloud" or "cloud models" or "paid" or "premium" => ["claude", "codex", "gemini", "grok", "droid"],
        _ => [],
    };

    /// <summary>Resolves a typed model name against the live catalog. Exact choice or label first, then a model family word
    /// ("Opus" matches the candidate whose choice or model id contains opus), then a local model whose name contains it.
    /// Returns the match even when it is not usable, so the caller can report the real status; null when nothing matches.</summary>
    public static ModelCandidate? Resolve(string typed, IReadOnlyList<ModelCandidate> catalog)
    {
        var name = Regex.Replace(typed.Trim().TrimEnd('.', '!', ',', '?'), @"^(?:the\s+|claude\s+(?=opus|sonnet|haiku|fable))", "", RegexOptions.IgnoreCase).Trim();
        if (name.Length < 2) return null;
        var alias = name.ToLowerInvariant() switch
        {
            "gpt" or "openai" or "chatgpt" => "codex", "gemini" => "gemini cli", "grok" => "grok build", "claude code" => "claude",
            var n => n,
        };
        bool Has(string? text, string word) => text is not null && Regex.IsMatch(text, @"(?<![a-z0-9])" + Regex.Escape(word) + @"(?![a-z])", RegexOptions.IgnoreCase);
        // A usable candidate wins over an unusable one with the same name, so a paused duplicate never hides a ready one.
        IEnumerable<ModelCandidate> Ordered(IEnumerable<ModelCandidate> found) => found.OrderByDescending(c => c.Usable).ThenByDescending(c => c.Parameters);
        return Ordered(catalog.Where(c => c.Choice.Equals(alias, StringComparison.OrdinalIgnoreCase) || c.Label.Equals(alias, StringComparison.OrdinalIgnoreCase))).FirstOrDefault()
            ?? Ordered(catalog.Where(c => c.Cloud && (Has(c.Choice, alias) || Has(c.ModelId, alias) || Has(c.Label, alias)))).FirstOrDefault()
            ?? Ordered(catalog.Where(c => !c.Cloud && (c.Choice.Contains(alias, StringComparison.OrdinalIgnoreCase) || c.Label.Contains(alias, StringComparison.OrdinalIgnoreCase)))).FirstOrDefault();
    }

    /// <summary>A short reason the candidate cannot take work, in the user's terms, or null when it can.</summary>
    public static string? Problem(ModelCandidate c) => c.Status switch
    {
        PickStatus.Available => null,
        PickStatus.Unauthorized => $"{c.Label} is not signed in or not authorized{Detail(c)}.",
        PickStatus.QuotaLimited => $"{c.Label} is over its usage limit{Detail(c)}.",
        PickStatus.Unsupported => $"{c.Label} cannot do this kind of work{Detail(c)}.",
        _ => $"{c.Label} is not available{Detail(c)}.",
    };

    private static string Detail(ModelCandidate c) => string.IsNullOrWhiteSpace(c.Reason) ? "" : ": " + c.Reason!.TrimEnd('.');
}
