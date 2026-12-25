namespace AgentDeck;

/// <summary>
/// One reading of an agent's saved model label ("Claude Opus", "Codex · gpt-5.5", "Grok · grok-4", "Ollama · qwen3.5:9b"). Solo chats,
/// project teams and /delegate all parse labels here, so a label means the same engine and model everywhere. A label nobody knows is
/// null and is never sent anywhere: it used to fall through to a paid Claude call.
/// </summary>
internal sealed record Thinker(Agent Agent, string? Model = null, bool Auto = false)
{
    internal const string XaiUrl = "https://api.x.ai/v1";

    /// <summary>"Grok · X": exactly model X on xAI's API through Hermes, billed to the xAI key. "Grok Build" is the CLI on a Grok subscription; the two never stand in for each other.</summary>
    public bool XaiApi => Agent == Agent.Hermes && Model is not null;
    public bool Cloud => XaiApi || Agent is Agent.Codex or Agent.Claude or Agent.Gemini or Agent.Grok or Agent.Droid or Agent.Acp
        || Model is { } served && (served.StartsWith("Venice · ", StringComparison.Ordinal) || served.StartsWith("OpenRouter · ", StringComparison.Ordinal));

    public static Thinker? Parse(string? label)
    {
        string? After(string prefix) => label!.StartsWith(prefix, StringComparison.Ordinal) && label[prefix.Length..].Trim() is { Length: > 0 } model ? model : null;
        return label switch
        {
            null => null,
            AgentKit.Auto => new(Agent.Ollama, Auto: true),
            "Claude" or "Claude Code" => new(Agent.Claude),
            "Claude Opus" => new(Agent.Claude, "opus"),
            "Claude Sonnet" => new(Agent.Claude, "sonnet"),
            "Codex" => new(Agent.Codex),
            "Ultron" => new(Agent.Ultron),
            "Hermes" => new(Agent.Hermes),
            "Factory droid" => new(Agent.Droid),
            "Gemini CLI" => new(Agent.Gemini),
            "Grok Build" => new(Agent.Grok),
            _ when After("Claude · ") is { } m => new(Agent.Claude, m),
            _ when After("Codex · ") is { } m => new(Agent.Codex, m),
            _ when After("Grok · ") is { } m => new(Agent.Hermes, m),
            _ when After("Ollama · ") is { } m => new(Agent.Ollama, m),
            _ when After(AcpClient.Prefix) is { } m => new(Agent.Acp, m),
            _ when After("GGUF · ") is not null => new(Agent.Ollama, label), // a GGUF model's name includes the prefix
            // A model served by LM Studio, Venice or OpenRouter: the pickers offer its roster label ("Venice · x @ Venice API (cloud)"), which is looked up as is.
            _ when After("Venice · ") is not null || After("OpenRouter · ") is not null || LocalServers.Known.Any(k => After(k.Profile + " · ") is not null) => new(Agent.Ollama, label),
            // The names project leadership uses: "Claude Opus 5.5".
            _ => ModelCatalog.Claude.FirstOrDefault(c => label == "Claude " + c.Label) is { Id: { } id } ? new(Agent.Claude, id) : null,
        };
    }
}
