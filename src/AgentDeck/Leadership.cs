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
    /// <summary>Provider family used for "stop using Claude" style rules: claude, codex, gemini, grok, droid, ultron, hermes, added agents, local.</summary>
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
    string Task = "",               // new work to run after applying, if the message also carried some; never a piece of a consumed clause
    string[]? Allow = null,         // provider families to allow again (Mission Control); never from untrusted text
    string ReviewOf = "",           // with Reviewer: what to review ("what Claude wrote", "the parser changes"); empty means the latest answer
    string[]? Escalate = null);     // Mission Control only: the subscriptions the lead may hand a task to while local models come first; empty clears it

/// <summary>A project's leadership policy, saved per project family under project-lead:{family}.</summary>
internal sealed record ProjectLeadership(
    LeadershipMode Mode = LeadershipMode.Automatic, string? Lead = null, string[]? Workers = null, string? Advisor = null,
    string? Reviewer = null, LocalPolicy Local = LocalPolicy.Any, string[]? Stopped = null, int AdvisorCalls = Leadership.DefaultAdvisorCalls,
    bool Headroom = false, DirectiveScope Scope = DirectiveScope.Project, int Version = 0, DateTimeOffset? Changed = null, string? Why = null,
    string[]? Escalate = null) // with LocalPolicy.Prefer: provider families a planned task may go to at once, inside the cloud call limit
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
        Agent.Ultron => "ultron", Agent.Hermes => "hermes", Agent.Acp => "added agents", _ => "local",
    };

    /// <summary>Maps a family word the user typed ("Claude", "anthropic", "GPT", "OpenAI", "cloud") to provider families.</summary>
    public static string[] Families(string typed) => typed.Trim().ToLowerInvariant() switch
    {
        "claude" or "anthropic" or "opus" or "sonnet" or "haiku" or "fable" or "claude code" => ["claude"],
        "codex" or "gpt" or "openai" or "chatgpt" => ["codex"],
        "gemini" or "google" => ["gemini"],
        "grok" or "xai" => ["grok"],
        "cloud" or "cloud models" or "paid" or "premium" => ["claude", "codex", "gemini", "grok", "droid", "added agents"],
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
            "gpt" or "openai" or "chatgpt" => "codex", "gemini" => "gemini cli", "grok" => "grok build", "claude code" => "claude", "watts" or "jarvis" => "ultron",
            var n => n,
        };
        bool Has(string? text, string word) => text is not null && Regex.IsMatch(text, @"(?<![a-z0-9])" + Regex.Escape(word) + @"(?![a-z])", RegexOptions.IgnoreCase);
        // A usable candidate wins over an unusable one with the same name, so a paused duplicate never hides a ready one.
        IEnumerable<ModelCandidate> Ordered(IEnumerable<ModelCandidate> found) => found.OrderByDescending(c => c.Usable).ThenByDescending(c => c.Parameters);
        return Ordered(catalog.Where(c => c.Choice.Equals(name, StringComparison.OrdinalIgnoreCase))).FirstOrDefault()
            ?? Ordered(catalog.Where(c => c.Choice.Equals(alias, StringComparison.OrdinalIgnoreCase) || c.Label.Equals(alias, StringComparison.OrdinalIgnoreCase))).FirstOrDefault()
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

    // Cost tiers for "the cheaper agents": local models, then standard cloud models, then premium ones (Opus, Fable).
    private static int Tier(ModelCandidate c) => !c.Cloud ? 0 : c.Premium ? 2 : 1;

    /// <summary>Candidates that may hold a role under the policy: usable, not in a stopped family, cloud only when the policy
    /// allows it. Lead and verifier favour capability (premium, then larger); workers favour cost (local, then larger).</summary>
    public static ModelCandidate[] Eligible(LeadRole role, IReadOnlyList<ModelCandidate> catalog, ProjectLeadership policy)
    {
        var usable = catalog.Where(c => c.Usable && !policy.Stops(c.Family) && !(c.Cloud && policy.Local == LocalPolicy.Strict));
        return (role is LeadRole.Worker
                ? usable.OrderBy(Tier).ThenByDescending(c => c.Parameters)
                : policy.Local == LocalPolicy.Prefer ? usable.OrderBy(c => c.Cloud).ThenByDescending(Tier).ThenByDescending(c => c.Parameters)
                : usable.OrderByDescending(Tier).ThenByDescending(c => c.Parameters))
            .ThenBy(c => c.Choice, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Applies one directive to the current policy. Pure and deterministic. A name that does not resolve, or resolves
    /// to a model that cannot work now or is ruled out by the policy, is reported with eligible alternatives and left out: it is
    /// never swapped for another model. A standing preference needs the user's confirmation before it is saved.</summary>
    public static LeadershipChange Apply(ProjectLeadership current, OrchestrationDirective d, IReadOnlyList<ModelCandidate> catalog, DateTimeOffset now)
    {
        var blockers = new List<string>();
        var alternatives = new List<string>();
        var next = current;
        if (d.Revert) next = next with { Mode = LeadershipMode.Automatic, Lead = null, Advisor = null, Reviewer = null, Workers = null };
        if (d.Local is { } local) next = next with { Local = local };
        if (d.Stop is { Length: > 0 } stop)
            next = next with { Stopped = (next.Stopped ?? []).Concat(stop.Select(f => f.ToLowerInvariant())).Distinct().ToArray() };
        if (d.Allow is { Length: > 0 } allow)
            next = next with { Stopped = (next.Stopped ?? []).Except(allow, StringComparer.OrdinalIgnoreCase).ToArray() is { Length: > 0 } rest ? rest : null };
        if (d.Headroom) next = next with { Headroom = true };
        if (d.Escalate is { } escalate) next = next with { Escalate = escalate.Length > 0 ? escalate.Distinct().ToArray() : null };

        ModelCandidate? Pick(string? typed, LeadRole role)
        {
            if (string.IsNullOrWhiteSpace(typed)) return null;
            var c = Resolve(typed, catalog);
            string? why = c is null ? $"No model called {typed.Trim()} is installed or configured in AgentDeck."
                : Problem(c) ?? (next.Stops(c.Family) ? $"{c.Label} is not used: you stopped {c.Family} for this project."
                : c.Cloud && next.Local == LocalPolicy.Strict ? $"{c.Label} runs in the cloud and this project is local only." : null);
            if (why is null) return c;
            blockers.Add(why);
            alternatives.AddRange(Eligible(role, catalog, next).Where(a => a.Choice != c?.Choice).Take(3).Select(a => a.Label));
            return null;
        }
        // A role chosen earlier is dropped only by the user's own rules (a stop, local only). A model that is paused or signed out
        // for now keeps its seat: the run refuses to start without it and says why, instead of the policy forgetting the choice.
        string? Known(string? choice) => choice is null ? null : catalog.FirstOrDefault(c => c.Choice == choice) is not { } c ? choice
            : !next.Stops(c.Family) && !(c.Cloud && next.Local == LocalPolicy.Strict) ? choice : null;

        var lead = Pick(d.Lead, LeadRole.Lead);
        if (lead is not null)
            next = next with
            {
                Lead = lead.Choice, Mode = d.Mode is LeadershipMode.Advisor ? LeadershipMode.Advisor : LeadershipMode.LeadDirected,
                Advisor = d.Mode is not LeadershipMode.Advisor && next.Advisor == lead.Choice ? null : next.Advisor, // it leads now, so it no longer advises
            };
        var advisor = Pick(d.Advisor, LeadRole.Advisor);
        if (advisor is not null)
        {
            if (next.Reviewer == advisor.Choice)
            {
                blockers.Add($"{advisor.Label} was the reviewer; it advises now, so AgentDeck picks an independent reviewer unless you name one.");
                next = next with { Reviewer = null };
            }
            // An advisor is never consulted about its own work: if it led, the cheaper executor now leads (chosen automatically).
            next = next with { Advisor = advisor.Choice, Mode = LeadershipMode.Advisor, Lead = next.Lead == advisor.Choice ? null : next.Lead };
            if (lead?.Choice == advisor.Choice) blockers.Add($"{advisor.Label} cannot advise on its own plan, so it advises and AgentDeck picks a cheaper executor.");
        }
        else if (d.Mode is LeadershipMode.Automatic && d.Lead is null && d.Advisor is null)
            next = next with { Mode = LeadershipMode.Automatic, Lead = null, Advisor = null };
        if (d.Workers is { Length: > 0 } workers)
        {
            var picked = workers.Select(w => Pick(w, LeadRole.Worker)).OfType<ModelCandidate>().Select(c => c.Choice).Distinct().ToArray();
            if (picked.Length > 0) next = next with { Workers = picked };
        }
        var reviewer = Pick(d.Reviewer, LeadRole.Verifier);
        if (reviewer is not null && reviewer.Choice == next.Lead)
            blockers.Add($"{reviewer.Label} leads this project, so it cannot also review its own answer. Name another reviewer, or change the lead first.");
        else if (reviewer is not null)
        {
            if (next.Advisor == reviewer.Choice)
            {
                blockers.Add($"{reviewer.Label} was the advisor; it reviews now, so it no longer advises.");
                next = next with { Advisor = null, Mode = next.Lead is null ? LeadershipMode.Automatic : LeadershipMode.LeadDirected };
            }
            next = next with { Reviewer = reviewer.Choice };
        }
        if (lead is not null && next.Reviewer == lead.Choice)
        {
            blockers.Add($"{lead.Label} was the reviewer; it leads now, so AgentDeck picks an independent reviewer unless you name one.");
            next = next with { Reviewer = null };
        }

        // A stop or local-only rule also applies to roles chosen earlier: those roles fall back to automatic, and the user hears it.
        foreach (var (role, choice) in new[] { ("lead", next.Lead), ("advisor", next.Advisor), ("reviewer", next.Reviewer) })
            if (choice is not null && Known(choice) is null)
            {
                var label = catalog.FirstOrDefault(c => c.Choice == choice)?.Label ?? choice;
                blockers.Add($"{label} no longer takes the {role} role under this policy; AgentDeck chooses one automatically.");
                next = role switch { "lead" => next with { Lead = null }, "advisor" => next with { Advisor = null }, _ => next with { Reviewer = null } };
            }
        if (next.Workers is { } kept) next = next with { Workers = kept.Where(w => Known(w) is not null).ToArray() is { Length: > 0 } ok ? ok : null };
        if (next.Mode == LeadershipMode.LeadDirected && next.Lead is null) next = next with { Mode = LeadershipMode.Automatic };
        if (next.Mode == LeadershipMode.Advisor && next.Advisor is null) next = next with { Mode = LeadershipMode.Automatic };

        next = next with { Scope = d.Scope, Version = current.Version + 1, Changed = now };
        var summary = Describe(next, catalog) + (d.KeepGoing ? " Work in progress continues; the change applies at the next safe checkpoint and finished tasks are kept." : "");
        next = next with { Why = summary.Length > 400 ? summary[..400] : summary };
        return new(next, blockers.Distinct().ToArray(), alternatives.Distinct().ToArray(), summary, NeedsConfirmation: d.Scope == DirectiveScope.Standing);
    }

    /// <summary>Maps the policy onto one run's providers. Named Claude models join as their own providers (replacing the harness
    /// default, so "Opus leads" runs Opus and not whatever Claude Code defaults to); named local models outside the default
    /// selection join too. Returns a refusal when a named lead, advisor or reviewer cannot take part: AgentDeck never starts the
    /// run with a different model in that seat. allowed applies the app's provider mode setting ("GPT only" and so on).</summary>
    public static (ObjectiveProvider[] Providers, RunLeadership Leadership, string? Refusal, string[] Notes) MapRun(ProjectLeadership policy,
        ObjectiveProvider[] providers, IReadOnlyList<ModelCandidate> catalog, bool localOnly, Func<Agent, bool> allowed, IReadOnlyList<LocalModel> models, string modeName)
    {
        var list = providers.ToList();
        var notes = new List<string>();
        ModelCandidate? Find(string name) => catalog.FirstOrDefault(c => c.Choice == name);
        bool Fits(ModelCandidate c) => c.Usable && !policy.Stops(c.Family) && !(localOnly && c.Cloud) && allowed(c.Harness);
        var named = new[] { policy.Lead, policy.Advisor, policy.Reviewer }.Concat(policy.Workers ?? []).OfType<string>().Distinct().ToArray();
        var claude = named.Select(Find).OfType<ModelCandidate>().Where(c => c is { Harness: Agent.Claude, ModelId: not null } && Fits(c)).ToArray();
        if (claude.Length > 0 && list.Any(p => p.Agent == Agent.Claude))
        {
            list.RemoveAll(p => p.Agent == Agent.Claude && p.AgentId is null && p.CloudModel is null && !named.Contains(p.Name));
            list.AddRange(claude.Select(c => new ObjectiveProvider(Agent.Claude, c.Choice, null, c.ModelId)));
        }
        foreach (var name in named.Where(n => list.All(p => p.Name != n)))
            if (Find(name) is { Harness: Agent.Ollama } local && Fits(local) &&
                models.FirstOrDefault(m => (m.Source == "local" ? m.Name : $"{m.Name} on {m.Device}") == name) is { } model)
                list.Add(new ObjectiveProvider(Agent.Ollama, local.Choice, model));
        string Why(string name) => Find(name) is { } c
            ? Problem(c) ?? (policy.Stops(c.Family) ? $"you stopped {c.Family} for this project" : localOnly && c.Cloud ? "this project runs on local models only"
                : !allowed(c.Harness) ? $"the {modeName} setting leaves it out" : $"{c.Label} is not available for project runs")
            : $"{name} is not installed or signed in";
        var seats = new[] { (policy.Mode == LeadershipMode.Advisor ? "executor" : "lead", LeadRole.Lead, policy.Lead),
            ("advisor", LeadRole.Advisor, policy.Mode == LeadershipMode.Advisor ? policy.Advisor : null), ("reviewer", LeadRole.Verifier, policy.Reviewer) };
        foreach (var (seat, role, name) in seats)
            if (name is not null && list.All(p => p.Name != name))
            {
                var alternatives = Eligible(role, catalog, policy).Where(c => c.Choice != name && list.Any(p => p.Name == c.Choice)).Take(3).Select(c => c.Label).ToArray();
                return (list.ToArray(), new RunLeadership(), $"{name} cannot be the {seat} for this run: {Why(name).TrimEnd('.')}. AgentDeck does not swap in another model for one you named." +
                    (alternatives.Length > 0 ? $" Available instead: {string.Join(", ", alternatives)}." : "") + " Name another one, or say \"go back to automatic\".", []);
            }
        foreach (var worker in (policy.Workers ?? []).Where(w => list.All(p => p.Name != w)))
            notes.Add($"{worker} is not available as a worker ({Why(worker).TrimEnd('.')}); other eligible workers take its tasks.");
        return (list.ToArray(), new RunLeadership(policy.Mode, policy.Lead, policy.Workers, policy.Advisor, policy.Reviewer, policy.Stopped,
            localOnly ? LocalPolicy.Strict : policy.Local, policy.AdvisorCalls, localOnly ? null : policy.Escalate), null, notes.ToArray());
    }

    /// <summary>One plain paragraph: who leads, advises, works and reviews, and the spending and locality rules.</summary>
    public static string Describe(ProjectLeadership p, IReadOnlyList<ModelCandidate> catalog)
    {
        string Name(string? choice) => choice is null ? "" : catalog.FirstOrDefault(c => c.Choice == choice)?.Label ?? choice;
        var parts = new List<string>
        {
            p.Mode switch
            {
                LeadershipMode.LeadDirected => $"{Name(p.Lead)} leads: it plans, checks the workers' results and writes the final answer.",
                LeadershipMode.Advisor => $"{Name(p.Advisor)} advises at planning and final review only (at most {Math.Clamp(p.AdvisorCalls, 0, MaxAdvisorCalls)} calls per run); " +
                    (p.Lead is null ? "a cheaper model chosen by AgentDeck does the work." : $"{Name(p.Lead)} does the work."),
                _ => "Automatic: AgentDeck (Watts when it is on) picks the lead and the workers for each part.",
            },
        };
        if (p.Workers is { Length: > 0 } w) parts.Add($"Preferred workers: {string.Join(", ", w.Select(Name))}.");
        if (p.Reviewer is not null) parts.Add($"{Name(p.Reviewer)} reviews independently and read-only.");
        if (p.Local == LocalPolicy.Strict) parts.Add("Local only: nothing leaves this PC.");
        else if (p.Local == LocalPolicy.Prefer) parts.Add("Local models first; cloud only after a local attempt fails." + (p.Escalate is { Length: > 0 } e ? $" The lead may also give a task straight to {string.Join(" or ", e)}, on your subscription and inside the cloud call limit." : ""));
        if (p.Stopped is { Length: > 0 } s) parts.Add($"No new calls to: {string.Join(", ", s)}.");
        if (p.Headroom) parts.Add("You said you have usage to spare; AgentDeck still keeps premium models off routine work and does not treat that as a measured quota.");
        parts.Add(p.Scope switch { DirectiveScope.Task => "For this request only.", DirectiveScope.Standing => "Saved as your standing preference.", _ => "For this project." });
        return string.Join(" ", parts);
    }

    /// <summary>Advice for "what model would be best for this?": a lead, up to two workers and a reviewer from another family,
    /// all eligible under the policy, with the reason. Changes nothing.</summary>
    public static string Recommend(IReadOnlyList<ModelCandidate> catalog, ProjectLeadership policy, bool complex)
    {
        var leads = Eligible(LeadRole.Lead, catalog, policy);
        if (leads.Length == 0) return "No model can take work right now: check Settings, Providers and the local model list.";
        var lead = leads[0];
        if (!complex) return $"For a single request, {lead.Label} is the strongest eligible model; a smaller local model is enough for quick, simple work. Say \"have {lead.Label} lead this\" to pin it.";
        var workers = Eligible(LeadRole.Worker, catalog, policy).Where(c => c.Choice != lead.Choice).Take(2).ToArray();
        var reviewer = Eligible(LeadRole.Verifier, catalog, policy).FirstOrDefault(c => c.Family != lead.Family && workers.All(w => w.Choice != c.Choice))
            ?? Eligible(LeadRole.Verifier, catalog, policy).FirstOrDefault(c => c.Choice != lead.Choice);
        return $"Recommended: {lead.Label} to lead (strongest eligible model for planning and review)" +
            (workers.Length > 0 ? $", {string.Join(" and ", workers.Select(c => c.Label))} for the bulk of the work (cheapest capable)" : "") +
            (reviewer is not null ? $", and {reviewer.Label} to review independently (a different model checks the result)" : "") +
            ". Nothing was started. Say \"have " + lead.Label + " lead this and use subagents\" to run it that way, or \"use " + lead.Label + " only for planning and final review\" for advisor mode.";
    }
}
