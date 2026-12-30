namespace AgentDeck;

/// <summary>The chat so far in two sizes. A message is built and routed with the short one, and an engine with room for it gets the long one in its
/// place at the last step, so every fallback, swarm member and hand-over gets the size that fits whoever takes it. Cut says that the short one leaves out
/// part of the last messages, or that older ones had to be looked up.</summary>
internal sealed record LongHistory(string Short, Func<int, string> Long, bool Cut = false)
{
    internal static readonly AsyncLocal<LongHistory?> Current = new(); // set by BuildContext for the message being sent

    /// <summary>Characters of chat this engine takes. 0 keeps the short history: a small local model loses the request in more than that.</summary>
    private static int Room(Agent agent, LocalModel? model) => agent switch
    {
        Agent.Codex or Agent.Claude or Agent.Gemini or Agent.Grok or Agent.Droid => 40000,
        Agent.Hermes when WorkspaceSession.Current.Value?.Hermes is { } hermes && !HermesClient.OnThisPc(hermes) => 24000,
        Agent.Ollama when model is { ContextTokens: >= 32000 } && (model.Source is Venice.Source or OpenRouter.Source || model.Parameters >= 20 && !CapabilityRouter.UsesThisGpu(model)) => 24000,
        _ => 0,
    };

    /// <summary>The prompt with the long history where the engine has room for it. The whole stays within what a chat message may be, and Token-max keeps the short one.</summary>
    internal static string Fit(string prompt, Agent agent, LocalModel? model)
    {
        if (Current.Value is not { } history || Room(agent, model) is not (> 0 and var room) || Smart.Current.Value is { Aggressive: true }) return prompt;
        var cards = prompt.IndexOf(history.Short, StringComparison.Ordinal) >= 0;
        var text = cards ? history.Short : MainWindow.WithoutCards(history.Short); // ChatContext takes old cards out for some models
        var at = prompt.IndexOf(text, StringComparison.Ordinal);
        room = Math.Min(room, CapabilityRegistry.ChatChars - prompt.Length + text.Length - 600); // 600: the headings around it
        if (at < 0 || room <= text.Length) return prompt;
        var full = history.Long(room);
        return prompt.Remove(at, text.Length).Insert(at, cards ? full : MainWindow.WithoutCards(full));
    }
}
