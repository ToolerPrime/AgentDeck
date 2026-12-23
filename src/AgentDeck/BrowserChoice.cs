using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>What the browser decision needs to know. Engine is null before the task has been routed: only the wording is judged then.</summary>
internal sealed record BrowserFacts(OwnBrowser Own, bool Access, bool ByDefault = false, bool ReadOnly = false, bool Dark = false, bool BuiltInOnly = false, Agent? Engine = null, bool HasTools = true);

/// <summary>ByDefault: the target came from the Settings default, so another engine settles it again. Note: one line for the person. Refusal: nothing is sent.</summary>
internal sealed record BrowserDecision(TaskNeeds Needs, string? Note = null, string? Refusal = null, bool ByDefault = false);

/// <summary>Which browser a chat request gets: AgentDeck's own Browser tab or the person's Chrome, Brave or Edge.</summary>
internal static partial class BrowserChoice
{
    // Whether the DEFAULT may send work to Claude, whose own-browser calls need their approval card (ClaudeApproval). False keeps the default
    // on the other engines; asking for the browser by name works either way.
    internal static bool OwnBrowserDefaultForClaude = true;

    private const string Word = @"br(?:ow|wo|o)s?w?e?r";
    private const string Others = "firefox|safari|opera|vivaldi"; // browsers AgentDeck cannot attach to
    private const string Lead = @"(?:\b(?:in|on|with|using|use|via|through|my)\s+|\()(?:my\s+)?(?:own\s+)?(?:google\s+|microsoft\s+|mozilla\s+)?";
    private const string Tail = @"(?=\s*(?:" + Word + @"|tab|window)?\s*(?:$|[.,;:!?)\n]|\b(?:and|then|to|for|please|so|instead|now|go|open|look|find|search|check|buy|order|book|play|watch";
    [GeneratedRegex(@"\b(?:agentdeck(?:'?s)?(?: own)?(?: (?:built[- ]?in|in[- ]?app))?|in[- ]?app|built[- ]?in|your(?: own)?) " + Word + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex BuiltIn();
    [GeneratedRegex(@"\b(?:don'?t|do not|never|not|without|instead of|rather than)\b[^.,;!?\n]{0,30}?\b(?:" + Word + @"|brave|chrome|edge|" + Others + @")\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negated();
    // "in Brave" at the end of a phrase, so "a brave new world" and "edge functions" are not browsers.
    [GeneratedRegex(Lead + @"(?<name>brave|chrome|(?<!\bon\s)edge)" + Tail + @")\b))", RegexOptions.IgnoreCase)]
    private static partial Regex Bare();
    // The same for work that has to be done on a page, where more words can follow ("in Chrome real quick") and other browsers count.
    [GeneratedRegex(Lead + @"(?<name>brave|chrome|firefox|vivaldi|(?<!\bon\s)(?:edge|safari|opera))" + Tail + @"|real|really|right|quick|quickly|asap|today|tonight|tomorrow|just|if|when|while|because|since|at|but|or|not|this|that|again|first|thanks?|thx|pls|plz)\b))", RegexOptions.IgnoreCase)]
    private static partial Regex Place();
    [GeneratedRegex(@"\b(?:brave|chrome|edge)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Names();
    [GeneratedRegex(@"\b(?:open|go to|visit|navigate|pull up|bring up|load|play|watch|put on|throw on|log ?in|sign ?in|buy|order|book|reserve|shop|search|find|look|check|browse|post|fill|submit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Browses();
    [GeneratedRegex(@"\b(?:css|html|javascript|typescript|extensions?|devtools|userscripts?|selenium|playwright|puppeteer|code|coding|component|api|sdk|cors|viewport|render(?:s|ing)?|cache|bug|debug|localhost)\b|\bhow (?:to|do|does|can)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Coding();

    private const string Sites = @"facebook|youtube|reddit|instagram|amazon|netflix|linkedin|tiktok|ebay|twitch|spotify|walmart|target|best ?buy|etsy|zillow|redfin|craigslist|indeed|costco|home depot|lowe'?s|newegg|aliexpress|google maps";
    private const string Polite = @"^\s*(?:(?:please|hey|ok|okay)[\s,]+)*(?:(?:can|could|would|will) you\s+)?(?:please\s+)?(?:go\s+)?";
    // A page to open, an account to act in, or a site named as the place to do it. Looking a fact up is not here: a search tool answers that.
    [GeneratedRegex(@"\b(?:open|go to|visit|navigate to|pull up|bring up|load)\b.{0,60}?(?:https?://|\b[\w-]+\.(?:com|org|net|io|ai|dev|gov|edu|co|tv|app|us)\b|\b(?:site|website|web ?page|" + Word + "|" + Sites + @")\b)"
        + @"|\b(?:log|sign) ?in(?:to| to)\b|\bfill (?:out|in)\b.{0,40}\b(?:form|application|page)\b|\badd\b.{0,40}\bto (?:my |the )?(?:\w+ )?(?:cart|basket)\b"
        + "|" + Polite + @"(?:buy|order|book|reserve|watch|play|put on|throw on)\b"
        + @"|\b(?:search|shop|find|look|check|buy|order|post|comment|message|reply)\b.{0,40}\bon\b\W{0,3}(?:my |the )?(?:" + Sites + @")\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PageWork();
    [GeneratedRegex(@"^\s*(?:what|who|when|where|why|how|which|is|are|does|did|do|tell me|explain)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Question();

    /// <summary>The request itself has to be done on a page, not looked up and not about code.</summary>
    internal static bool NeedsTab(string words) => PageWork().IsMatch(words) && !Coding().IsMatch(words) && !Question().IsMatch(words);

    /// <summary>Whether the engine can be given AgentDeck's tools for this task. Gemini CLI and a plain Grok Build answer in text only.</summary>
    internal static bool HasTools(Agent agent, LocalModel? model, Settings settings, TaskNeeds needs) => agent switch
    {
        Agent.Codex or Agent.Claude or Agent.Hermes or Agent.Ultron => true,
        Agent.Grok => CapabilityRouter.GrokCanTool(settings, needs),
        Agent.Ollama => model?.Capabilities.Contains("tools") == true,
        _ => false,
    };

    /// <summary>Claude and Codex attach to the person's browser themselves. For everyone else AgentDeck holds the connection (OwnBrowserClient).</summary>
    internal static bool Managed(Agent agent) => agent is not (Agent.Codex or Agent.Claude);

    /// <summary>The one place that picks the browser. Wording always wins; the Settings default only moves work that needs a page, and only once the engine is known,
    /// so it can never change which model runs. <paramref name="words"/> is TaskNeeds.Asked: the same text the needs were read from.</summary>
    internal static BrowserDecision Decide(TaskNeeds needs, string words, BrowserFacts facts)
    {
        if (needs.Target == ToolTarget.RemoteComputer || !needs.Browser) return new(needs);
        var builtIn = needs with { Target = ToolTarget.Embedded };
        var text = Negated().Replace(words, " ");
        var inside = BuiltIn().Match(text);
        var mine = TaskNeeds.OwnBrowserWords.Match(text);
        var bare = Browses().IsMatch(text) && !Coding().IsMatch(text) ? Bare().Match(text) : Match.Empty;
        if (!bare.Success && NeedsTab(text)) bare = Place().Match(text);
        var outside = mine.Success ? mine : bare;
        if (inside.Success && (!outside.Success || inside.Index <= outside.Index)) return new(builtIn);
        if (outside.Success)
        {
            var name = (Names().Match(outside.Value) is { Success: true } inWords ? inWords.Value : bare.Groups["name"].Value).ToLowerInvariant();
            if (name.Length > 0 && OwnBrowser.Find(name) is null)
                return new(needs, Refusal: $"You asked for {char.ToUpperInvariant(name[0])}{name[1..]}, which AgentDeck cannot use. Settings, Computer and browser, My own browser is set to {facts.Own.Name}, and Chrome, Brave and Edge can be picked there. Ask for {facts.Own.Name} instead. Nothing was sent.");
            if (OwnBrowser.Find(name) is { } asked && asked.Id != facts.Own.Id)
                return new(needs, Refusal: $"You asked for {asked.Name}, but Settings, Computer and browser, My own browser is set to {facts.Own.Name}. Change it to {asked.Name} there, then send this again. Nothing was sent.");
            if (facts.ReadOnly) return new(builtIn, $"This agent is read only, so it uses AgentDeck's browser instead of your {facts.Own.Name}.");
            if (facts.Dark) return new(builtIn, $"Going Dark is on, so this uses AgentDeck's browser instead of your {facts.Own.Name}.");
            if (facts.Access && facts.Own.NotReady is not null)
                return new(needs, Refusal: $"AgentDeck cannot connect to {facts.Own.Name}: remote debugging is off. Open {facts.Own.Name}, go to {facts.Own.InspectPage}, turn it on, then send this again. Nothing was sent.");
            return new(needs with { Target = ToolTarget.PersonalBrowser }); // with access off, CheckAccess says which setting to turn on
        }
        if (needs.Target == ToolTarget.PersonalBrowser)
        {
            if (TaskNeeds.OwnBrowserWords.IsMatch(words)) return new(builtIn); // named only to say no
            // Music and podcasts go to the person's browser by inference. Claude and Codex can fall back to the Browser tab themselves; the managed tools cannot.
            return facts.Engine is { } engine && Managed(engine) && facts.Own.NotReady is not null ? new(builtIn, Off(facts.Own)) : new(needs);
        }
        if (!facts.ByDefault || facts.Engine is not { } agent || facts.BuiltInOnly || facts.ReadOnly || facts.Dark || Negated().IsMatch(words) || !needs.ExecutionRequired || !NeedsTab(words)
            || needs.Edits || needs.Files || needs.Terminal || needs.Download || needs.Seo || needs.Routines || needs.ImageGeneration || needs.VideoGeneration || needs.Globe || needs.NativeMail || needs.RequiredApps.Length > 0)
            return new(needs);
        if (!facts.Access) return new(needs, "Using AgentDeck's browser: access to your own browser is off in Settings, Computer and browser.");
        if (!facts.HasTools) return new(needs, $"Using AgentDeck's browser: {agent switch { Agent.Gemini => "Gemini CLI", Agent.Grok => "Grok Build", _ => "this model" }} cannot use {facts.Own.Name}.");
        if (agent == Agent.Claude && !OwnBrowserDefaultForClaude) return new(needs, $"Using AgentDeck's browser: Claude uses your {facts.Own.Name} only when you ask for it by name.");
        return facts.Own.NotReady is not null ? new(needs, Off(facts.Own)) : new(needs with { Target = ToolTarget.PersonalBrowser }, ByDefault: true);
    }

    private static string Off(OwnBrowser own) => $"Using AgentDeck's browser: remote debugging is off in {own.Name}. Turn it on at {own.InspectPage}.";

    /// <summary>What the model is told about a task in the person's own browser; nothing for the built-in one, whose tools say it themselves.</summary>
    internal static string Context(TaskNeeds needs, Agent agent) => needs.Target != ToolTarget.PersonalBrowser ? ""
        : $"\nBrowser for this task: the person's own {BrowserTool.Own.Name}, signed in as them. " + (Managed(agent) ? "The browser_ tools act there, in a tab of their own. " : $"Use the {BrowserTool.Server} tools and work in a new tab. ") +
          "Do the task there and give what you found in the chat. If it cannot connect, say so and stop.";
}
