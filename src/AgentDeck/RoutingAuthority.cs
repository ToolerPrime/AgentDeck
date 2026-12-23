namespace AgentDeck;

/// <summary>One candidate offered to the routing authority: a stable identity (the provider's exact name), its provider
/// family, whether a call leaves this PC, and the caller's evidence-based base score (role fit, verified history with its
/// sample count, latency, context fit). NegativeInfinity means the evidence rules it out (for example rested after repeated
/// failures).</summary>
internal sealed record RouteOption(string Id, string Family, bool Cloud, double Score, int Samples = 0, int Order = 0); // Order breaks ties before Id

/// <summary>Hard rules for one decision. Everything here is policy, not preference: a rule that rejects a candidate always
/// wins over its score, and a user's pin wins over history but never over a hard rule.</summary>
internal sealed record RouteRules(
    string? Pinned = null,                                  // the user's or the lead's explicit pick for this decision
    IReadOnlyDictionary<string, string>? Excluded = null,   // id -> reason (already tried, suspended, the author of the work under review)
    string[]? StoppedFamilies = null,                       // "don't spend any more Claude usage"
    bool CloudAllowed = true, string CloudRefusal = "cloud call budget spent",
    LocalPolicy Local = LocalPolicy.Any,
    bool Escalated = false,                                 // a local attempt already failed for this work (Prefer allows cloud then)
    string[]? Preferred = null,                             // the user's named workers for this kind of work
    string? Proposed = null,                                // the planner's proposed worker for this task (advisory)
    string[]? Penalized = null,                            // for example the premium lead on routine work
    string? Handed = null);                                 // with LocalPolicy.Prefer: the authorised subscription the lead chose for this task, which need not wait for a local failure

internal sealed record RouteVerdict(string Id, double Score, string? Rejected = null);

/// <summary>A typed routing decision: the eligible candidates best first, every rejected candidate with its reason, and where
/// the final order came from (policy alone, a pin, or validated advice).</summary>
internal sealed record RouteDecision(string Role, RouteVerdict[] Ranked, RouteVerdict[] Rejected, string Source)
{
    public string? Chosen => Ranked.FirstOrDefault()?.Id;

    public string Explain(int max = 3)
    {
        var chosen = Chosen is { } id ? $"{id} for {Role} ({Source})" : $"no eligible provider for {Role}";
        var others = Ranked.Skip(1).Take(max - 1).Select(v => v.Id).ToArray();
        var text = chosen + (others.Length > 0 ? $"; next {string.Join(", ", others)}" : "");
        if (Rejected.Length > 0)
            text += "; ruled out " + string.Join(", ", Rejected.Take(max).Select(r => $"{r.Id} ({r.Rejected})")) + (Rejected.Length > max ? $" and {Rejected.Length - max} more" : "");
        return text;
    }
}

/// <summary>A structured recommendation from Ultron or a planner: candidate ids best first, why, and the risk it sees.
/// Advisory only: the authority keeps its own eligibility and rejects any id it did not already find eligible.</summary>
internal sealed record RouteAdvice(string[] Candidates, string Reason, string Risk = "");

/// <summary>
/// The one routing authority for project work: hard eligibility first (pin, exclusions, stopped provider families, local
/// policy, cloud budget, evidence that rules a candidate out), then ranking (base evidence score, the user's named workers,
/// the planner's proposal, penalties such as a premium lead on routine work). Manual lead selection, conversational changes,
/// the scheduler's roles and Ultron's recommendations all pass through here, so they share one definition of "eligible".
/// Deterministic: same inputs, same order (ties break by the caller's order, then id).
/// </summary>
internal static class RoutingAuthority
{
    public const double PreferredBonus = 6, ProposedBonus = 5, Penalty = 3, LocalFirst = 100;

    public static RouteDecision Decide(string role, IEnumerable<RouteOption> options, RouteRules rules)
    {
        var all = options.ToArray();
        var rejected = new List<RouteVerdict>();
        var eligible = new List<RouteOption>();
        foreach (var o in all)
        {
            var why = Refusal(o, rules);
            if (why is null) eligible.Add(o);
            else rejected.Add(new(o.Id, o.Score, why));
        }
        // Local preferred: while a local candidate can take the work, cloud waits until a local attempt has failed.
        if (rules.Local == LocalPolicy.Prefer && !rules.Escalated && eligible.Any(o => !o.Cloud))
        {
            foreach (var o in eligible.Where(o => o.Cloud && o.Id != rules.Handed).ToArray())
            {
                eligible.Remove(o);
                rejected.Add(new(o.Id, o.Score, "local preferred until a local attempt fails"));
            }
        }
        var ranked = eligible.Select(o => (Option: o, Verdict: new RouteVerdict(o.Id, Rank(o, rules))))
            .OrderByDescending(x => x.Verdict.Score).ThenBy(x => x.Option.Order).ThenBy(x => x.Option.Id).Select(x => x.Verdict).ToArray();
        var source = rules.Pinned is not null ? "pinned" : rules.Proposed is not null && ranked.FirstOrDefault()?.Id == rules.Proposed ? "planner proposal within policy" : "policy";
        return new(role, ranked, rejected.ToArray(), source);
    }

    /// <summary>Why a candidate is not eligible, or null. Order matters only for the reason shown.</summary>
    public static string? Refusal(RouteOption o, RouteRules rules)
    {
        if (rules.Pinned is { } pin && o.Id != pin) return $"pinned to {pin}";
        if (rules.Excluded?.TryGetValue(o.Id, out var reason) == true) return reason;
        if (rules.StoppedFamilies?.Contains(o.Family, StringComparer.OrdinalIgnoreCase) == true) return "stopped by the user";
        if (o.Cloud && rules.Local == LocalPolicy.Strict) return "local only";
        if (o.Cloud && !rules.CloudAllowed) return rules.CloudRefusal;
        if (double.IsNegativeInfinity(o.Score) && rules.Pinned is null) return "rested after repeated failures";
        return null;
    }

    private static double Rank(RouteOption o, RouteRules rules)
    {
        var score = double.IsNegativeInfinity(o.Score) ? -50 : o.Score; // only reachable for a pin, which overrides history
        if (rules.Preferred?.Contains(o.Id) == true) score += PreferredBonus;
        if (rules.Proposed == o.Id) score += ProposedBonus;
        if (rules.Penalized?.Contains(o.Id) == true) score -= Penalty;
        if (rules.Handed == o.Id) score += LocalFirst;
        else if (rules.Local == LocalPolicy.Prefer && o.Cloud) score -= LocalFirst; // escalated: cloud only after every local candidate
        return score;
    }

    /// <summary>Applies advice to a decision. Advised ids that the decision found eligible move to the front in the advised
    /// order; any other id (unknown, rejected, misspelled) is ignored and reported, so advice can never widen eligibility.</summary>
    public static (RouteDecision Decision, string[] Ignored) Advise(RouteDecision decision, RouteAdvice? advice)
    {
        if (advice is null || advice.Candidates.Length == 0) return (decision, []);
        var eligible = decision.Ranked.ToDictionary(v => v.Id);
        var accepted = advice.Candidates.Distinct().Where(eligible.ContainsKey).ToArray();
        var ignored = advice.Candidates.Distinct().Where(id => !eligible.ContainsKey(id)).ToArray();
        if (accepted.Length == 0) return (decision, ignored);
        var ranked = accepted.Select(id => eligible[id]).Concat(decision.Ranked.Where(v => !accepted.Contains(v.Id))).ToArray();
        return (decision with { Ranked = ranked, Source = "advice within policy" }, ignored);
    }
}
