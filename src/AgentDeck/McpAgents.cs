namespace AgentDeck;

/// <summary>A delegation target the MCP server resolved: the agent to run, or why it cannot take the job.</summary>
internal sealed record McpPick(string Id, string Label, Agent Agent, LocalModel? Model, string? Refusal);

/// <summary>
/// Maps a delegate_task target to an agent under the user's saved settings, for the MCP server. Hard limits only, in the
/// same order as the desktop: chain limits (depth, loop, local-only), then installed, then paused or credit-gated. A named
/// target that cannot run is refused with the reason; it is never swapped for a different agent.
/// </summary>
internal static class McpAgents
{
    private static readonly (string Id, string Label, Agent Agent, string Command)[] Cli =
        [("codex", "Codex", Agent.Codex, "codex"), ("claude", "Claude Code", Agent.Claude, "claude"),
         ("gemini", "Gemini CLI", Agent.Gemini, "gemini"), ("grok", "Grok Build", Agent.Grok, "grok")];

    private static string? Paused(string id, Settings s) => id switch
    {
        "codex" when s.CodexPaused => "Codex is paused in AgentDeck Settings.",
        "claude" when s.ClaudePaused || !s.ClaudeCreditsOff => "Claude Code is paused in AgentDeck Settings, or its usage-credits box is not confirmed.",
        _ => null
    };

    /// <summary>Runs on this PC or the user's own devices. Discovery also lists paid cloud APIs, which "local" must never reach.</summary>
    internal static bool OnUserHardware(LocalModel m) => !UsagePreference.PaidApi(m) && !RuntimeAttestation.RemoteModelName(m.Name);

    public static McpPick Resolve(string target, Settings settings, IReadOnlyList<LocalModel> local, DelegationChain chain, Func<string, string?> find)
    {
        var t = target.Trim().ToLowerInvariant();
        t = t switch { "gpt" or "openai" => "codex", "claude code" => "claude", "gemini cli" => "gemini", "grok build" => "grok", _ => t };
        var cli = Cli.FirstOrDefault(c => c.Id == t);
        if (cli.Id is not null)
        {
            var why = chain.Refusal(cli.Id) ?? (find(cli.Command) is null ? $"{cli.Label} is not installed on this PC." : Paused(cli.Id, settings));
            return new(cli.Id, cli.Label, cli.Agent, null, why);
        }
        var name = t is "local" or "" ? settings.LocalModel ?? "qwen3.5:9b" : target.Trim();
        bool Named(LocalModel m) => m.Completion && (m.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || m.Id.Equals(name, StringComparison.OrdinalIgnoreCase));
        var model = local.FirstOrDefault(m => Named(m) && OnUserHardware(m))
            ?? (t is "local" or "" ? local.FirstOrDefault(m => m.Completion && OnUserHardware(m) && settings.OffModels?.Contains(m.Name) != true) : null);
        var refusal = chain.Refusal("local")
            ?? (settings.LocalPaused ? "Local models are paused in AgentDeck Settings."
            : model is null && t is not ("local" or "") && local.Any(Named) ? $"{name} is a cloud model. Delegation to a local model only uses models on this PC or your own devices."
            : model is null ? $"No local model called '{name}' can take text jobs. Call list_agents."
            : settings.OffModels?.Contains(model.Name) == true || settings.OffModels?.Contains(model.Id) == true ? $"{model.Name} is turned off in AgentDeck Settings." : null);
        return new("local", model?.Name ?? name, Agent.Ollama, model, refusal);
    }

    public static IEnumerable<string> Describe(Settings settings, IReadOnlyList<LocalModel> local, DelegationChain chain)
    {
        foreach (var cli in Cli)
        {
            var pick = Resolve(cli.Id, settings, local, chain, ToolPath.Find);
            yield return $"{cli.Id} ({cli.Label}): {(pick.Refusal is null ? "available" : "unavailable, " + pick.Refusal)} · read-only text and reasoning; no shell or file writes through delegation";
        }
        var mine = local.Where(m => m.Completion && OnUserHardware(m)).ToArray();
        foreach (var m in mine)
        {
            var pick = Resolve(m.Name, settings, local, chain, ToolPath.Find);
            yield return $"{m.Name} (local): {(pick.Refusal is null ? "available" : "unavailable, " + pick.Refusal)} · {string.Join(", ", m.Capabilities)}" +
                (m.ContextTokens > 0 ? $" · {m.ContextTokens:N0} token context" : "") + " · text only through delegation";
        }
        if (mine.Length == 0) yield return "local: no local models found. Start Ollama.";
    }
}
