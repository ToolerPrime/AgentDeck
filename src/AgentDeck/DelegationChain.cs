namespace AgentDeck;

/// <summary>
/// Who is already working on a delegated job, carried to every child process in environment variables. An agent that
/// AgentDeck starts (Codex, Claude Code, Gemini, Grok, droid) is stamped into the chain; when one of them calls the MCP
/// tool delegate_task, the depth goes up by one. So "Claude asks Codex, Codex asks Claude" stops at the second hop, the
/// chain never gets deeper than <see cref="MaxDepth"/>, and a local-only chain cannot reach a cloud agent. Children
/// inherit the variables and cannot remove them: the parent sets them on the process it starts. Stopped holds the provider
/// families the run's project stopped ("stop using Claude"), so delegate_task cannot reach them either.
/// </summary>
internal sealed record DelegationChain(int Depth, string[] Visited, bool LocalOnly, string[]? Stopped = null)
{
    public const string DepthVar = "AGENTDECK_DELEGATION_DEPTH", ChainVar = "AGENTDECK_DELEGATION_CHAIN", LocalVar = "AGENTDECK_LOCAL_ONLY", StoppedVar = "AGENTDECK_DELEGATION_STOPPED";
    public const int MaxDepth = 3;
    public static readonly string[] CliAgents = ["codex", "claude", "gemini", "grok", "droid"];

    public static DelegationChain From(Func<string, string?> env) => new(
        Math.Clamp(int.TryParse(env(DepthVar), out var d) ? d : 0, 0, 99),
        (env(ChainVar) ?? "").Split('>', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.ToLowerInvariant()).Distinct().ToArray(),
        env(LocalVar) == "1",
        (env(StoppedVar) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } stopped ? stopped : null);

    /// <summary>Set for the async flow of a run in a local-only chat, so agents it starts inherit local-only without a process-wide variable.</summary>
    public static readonly AsyncLocal<bool> LocalOnlyRun = new();
    public static readonly AsyncLocal<bool> RentalsAllowed = new();

    /// <summary>Set for the async flow of a run in a project with stopped provider families, like LocalOnlyRun.</summary>
    public static readonly AsyncLocal<string[]?> StoppedRun = new();

    public static DelegationChain Current
    {
        get
        {
            var chain = From(Environment.GetEnvironmentVariable);
            if (LocalOnlyRun.Value && !chain.LocalOnly) chain = chain with { LocalOnly = true };
            return StoppedRun.Value is { Length: > 0 } stopped ? chain with { Stopped = [.. chain.Stopped ?? [], .. stopped] } : chain;
        }
    }

    /// <summary>Why this chain may not hand work to target, or null when it may. Target is a CLI agent id or "local".</summary>
    public string? Refusal(string target)
    {
        target = target.ToLowerInvariant();
        if (Depth >= MaxDepth) return $"Delegation depth limit reached ({Depth} of {MaxDepth}). Finish this part yourself or report the blocker to the user.";
        if (CliAgents.Contains(target) && Visited.Contains(target)) return $"{target} is already working on this job ({string.Join(" > ", Visited)}). Delegating back to it would loop.";
        if (LocalOnly && target != "local") return "This job is limited to local models, so a cloud agent cannot take it.";
        // A CLI agent's id is its family name (Leadership.FamilyOf), and every local model is the family "local".
        if (Stopped?.Contains(target, StringComparer.OrdinalIgnoreCase) == true) return $"The user stopped {target} for this project, so it takes no delegated work. Use another agent or do this part yourself.";
        return null;
    }

    /// <summary>The chain one level down, after this process delegates to target.</summary>
    public DelegationChain Child(string target, bool localOnly) =>
        new(Depth + 1, CliAgents.Contains(target.ToLowerInvariant()) ? [.. Visited, target.ToLowerInvariant()] : Visited, LocalOnly || localOnly, Stopped);

    /// <summary>Writes this chain into a child's environment, adding the agent being started.</summary>
    public void Stamp(IDictionary<string, string?> env, string? command = null)
    {
        var visited = command is not null && CliAgents.Contains(command) && !Visited.Contains(command) ? [.. Visited, command] : Visited;
        env[DepthVar] = Depth.ToString();
        if (visited.Length > 0) env[ChainVar] = string.Join('>', visited); else env.Remove(ChainVar);
        if (LocalOnly) env[LocalVar] = "1"; else env.Remove(LocalVar);
        if (Stopped is { Length: > 0 }) env[StoppedVar] = string.Join(',', Stopped); else env.Remove(StoppedVar);
    }

    /// <summary>Makes this chain the one this process passes on, and returns a handle that puts the old one back.</summary>
    public IDisposable Apply()
    {
        var saved = new[] { DepthVar, ChainVar, LocalVar, StoppedVar }.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var env = new Dictionary<string, string?>();
        Stamp(env);
        foreach (var key in saved.Keys) Environment.SetEnvironmentVariable(key, env.GetValueOrDefault(key));
        return new Restore(saved);
    }

    private sealed class Restore(Dictionary<string, string?> saved) : IDisposable
    {
        public void Dispose() { foreach (var (key, value) in saved) Environment.SetEnvironmentVariable(key, value); }
    }
}
