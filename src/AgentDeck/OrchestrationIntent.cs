using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Where a message came from. Only the user's own typing, voice or the authenticated phone/mesh owner may change
/// orchestration policy. A webpage, file, tool result or worker output is data and never a directive.</summary>
internal enum MessageOrigin { User, Voice, Remote, Tool, Web, File, Worker }

/// <summary>Turns the user's own chat message into an <see cref="OrchestrationDirective"/> ("have Opus orchestrate this and use
/// Sonnet for the boring stuff"), or null for an ordinary task. Per-run routing commands ("have Codex handle this", "switch to
/// Claude", "use only local models", "/delegate") stay with <see cref="RoutingIntent"/> and return null here. Names come back raw
/// ("Opus", "Qwen", "Gemma9000"); <see cref="Leadership"/> resolves them and reports blockers.</summary>
internal static partial class OrchestrationIntent
{
    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string G = @"(§\d+(?:\s*(?:,|and|&|\+|plus)\s*§\d+)*)";

    private static bool CanDirect(MessageOrigin origin) => origin is MessageOrigin.User or MessageOrigin.Voice or MessageOrigin.Remote;

    /// <summary>Null = not an orchestration message.</summary>
    public static OrchestrationDirective? Parse(string message, IReadOnlyList<ModelCandidate> catalog, MessageOrigin origin = MessageOrigin.User)
    {
        if (!CanDirect(origin) || Gate(message, catalog) is not { } text) return null;
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon > 0 && Core(text[..colon], catalog) is { Question: false } head)
            return head.Task.Length == 0 ? head with { Task = text[(colon + 2)..].Trim() } : Core(text, catalog);
        return Core(text, catalog);
    }

    // Normalizes and refuses what is never ours: empty, quoted or pasted text, slash commands and RoutingIntent messages.
    private static string? Gate(string message, IReadOnlyList<ModelCandidate> catalog)
    {
        var text = Regex.Replace((message ?? "").Replace('\u2019', '\'').Replace('\u2018', '\''), @"\s+", " ").Trim();
        if (text.Length == 0 || text[0] is '"' or '\'' or '>' or '`' or '/' or '\u201C') return null;
        var choices = catalog.Select(c => c.Choice).Concat(["Claude", "Codex", "Gemini CLI", "Grok Build"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return RoutingIntent.Parse(text, choices) is null ? text : null;
    }

    // ---- vocabulary ----

    private static readonly HashSet<string> KnownWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "opus", "sonnet", "haiku", "fable", "claude", "codex", "gpt", "chatgpt", "openai", "gemini", "grok", "qwen", "llama", "gemma",
        "mistral", "deepseek", "phi", "hermes", "ultron", "watts", "droid", "ollama", "kimi", "glm", "minimax",
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "with", "as", "at", "by", "it", "its", "this", "that", "these", "those",
        "i", "me", "my", "you", "your", "we", "us", "our", "he", "she", "they", "them", "ai", "auto", "automatic", "local", "locally", "cloud",
        "model", "models", "agent", "agents", "lead", "leader", "work", "plan", "review", "project", "task", "all", "any", "one", "use", "have",
        "let", "get", "make", "keep", "stop", "only", "just", "not", "no", "yes", "ok", "okay", "please", "now", "then", "but", "so", "is", "are",
        "be", "do", "does", "can", "will", "should", "would", "could", "what", "which", "who", "how", "why", "if", "unless", "from", "up",
        "cheaper", "cheap", "other", "others", "best", "boring", "stuff", "usage", "final", "every", "each", "gguf", "cli", "build",
    };

    private static readonly HashSet<string> UsageNouns = new(StringComparer.OrdinalIgnoreCase)
        { "usage", "credits", "credit", "quota", "tokens", "limit", "limits", "budget", "subscription", "allowance" };

    private static readonly HashSet<string> RoleNext = new(StringComparer.OrdinalIgnoreCase)
    {
        "lead", "leads", "orchestrate", "orchestrates", "orchestrator", "manage", "coordinate", "review", "check", "take", "to", "plan",
        "should", "can", "will", "as", "only", "for", "handle", "do", "and",
    };

    private sealed record Mention(string Raw, int Start, int End, bool Known, bool Usage)
    {
        public string[] FamilyWords => Leadership.Families(Raw) is { Length: > 0 } f ? f : Leadership.Families(Raw.Split(' ')[0]);
    }

    private static readonly Regex TokenRx = new(@"[A-Za-z0-9]+(?:[._:\-'][A-Za-z0-9]+)*", RegexOptions.CultureInvariant);

    private static List<Mention> Mentions(string clause, IReadOnlyList<ModelCandidate> catalog)
    {
        var tokens = TokenRx.Matches(clause).ToList();
        var found = new List<Mention>();
        string Bare(string t) => t.EndsWith("'s", StringComparison.OrdinalIgnoreCase) ? t[..^2] : t;
        for (var i = 0; i < tokens.Count; i++)
        {
            var word = Bare(tokens[i].Value);
            var start = tokens[i].Index;
            bool UsageAfter(int next) => next < tokens.Count && UsageNouns.Contains(tokens[next].Value);
            if (i + 1 < tokens.Count && !StopWords.Contains(word) && clause.AsSpan(tokens[i].Index + tokens[i].Length, tokens[i + 1].Index - tokens[i].Index - tokens[i].Length).SequenceEqual(" ")
                && Bare(tokens[i + 1].Value) is var second && !StopWords.Contains(second) && !UsageNouns.Contains(second)
                && Leadership.Resolve(word + " " + second, catalog) is not null)
            {
                found.Add(new Mention(word + " " + second, start, tokens[i + 1].Index + Bare(tokens[i + 1].Value).Length, true, UsageAfter(i + 2)));
                i++;
                continue;
            }
            if (StopWords.Contains(word)) continue;
            var known = KnownWords.Contains(word) || (word.Length >= 3 && Leadership.Resolve(word, catalog) is not null);
            var unknown = !known && ((Regex.IsMatch(word, @"^[A-Za-z]+[0-9][A-Za-z0-9._\-]*$"))
                || (i > 0 && char.IsUpper(word[0]) && i + 1 < tokens.Count && RoleNext.Contains(tokens[i + 1].Value)));
            if (known || unknown) found.Add(new Mention(word, start, start + word.Length, known, UsageAfter(i + 1)));
        }
        return found;
    }

    // ---- clause patterns (run on the clause with each model mention masked as §n) ----

    private const string T = "(?:" + G + @"|(?:the\s+)?cloud(?:\s+models?)?|(?:paid|premium)\s+models?)";
    private const string Tail = @"(?:\s+(?:anymore|any\s+more|at\s+all|again|today|for\s+now|here|(?:for|in|on)\s+(?:this|the)\s+(?:project|repo|repository|work|task)|for\s+the\s+rest\s+of\s+(?:this|the)\s+project))*";

    private static Regex P(string pattern) => new("^" + pattern.Replace("<G>", G).Replace("<T>", T).Replace("<TAIL>", Tail), Ci);

    private static readonly Regex[] LeadPatterns =
    [
        P(@"(?:have|let|get|make|ask)\s+<G>\s+(?:to\s+)?(?:take\s+(?:the\s+)?(?:lead|charge)|lead|orchestrat\w*|manage|coordinate|direct|plan\s+everything|be\s+(?:in\s+charge|the\s+(?:lead|leader|orchestrator|boss|manager)))\b"),
        P(@"(?:i\s+want|i'd\s+like|i\s+would\s+like)\s+<G>\s+to\s+(?:lead|orchestrat\w*)"),
        P(@"(?:switch|change|move|set|hand|pass)\s+(?:the\s+)?(?:lead|leader|orchestrator|leadership|reins)\s+(?:over\s+)?to\s+<G>"),
        P(@"(?:make|put|set|name|pick|choose)\s+<G>\s+(?:as\s+)?(?:the\s+)?(?:lead|leader|orchestrator|in\s+charge|boss)"),
        P(@"use\s+<G>\s+as\s+(?:the\s+|my\s+|your\s+)?(?:lead|leader|orchestrator|manager|boss)"),
        P(@"<G>\s+(?:should|can|will|must|shall)\s+(?:be\s+the\s+)?(?:lead|orchestrat\w*|take\s+(?:the\s+)?lead|be\s+in\s+charge)"),
    ];

    // Only these verbs let a lead clause carry a piece of work ("let Opus lead the refactor"); "manage the deploy" is a task, not a directive.
    private static readonly Regex StrongLead = new(@"\b(?:lead|orchestrat\w*|charge)\b", Ci);

    private static readonly Regex[] WorkerPatterns =
    [
        P(@"(?:have|let|get|ask)\s+<G>\s+(?:to\s+)?(?:handle|do|take\s+care\s+of|work\s+on|grind|churn|tackle|build|write|implement|execute)\b"),
        P(@"use\s+<G>\s+(?:for\s+(?:the\s+)?(?:boring|grunt|routine|simple|easy|bulk|rest|heavy|implementation|execution|coding)|as\s+(?:the\s+|my\s+)?(?:workers?|subagents?|grunts?))"),
        P(@"<G>\s+(?:can|should|will)\s+(?:handle|do)\s+(?:the\s+)?(?:boring|grunt|bulk|rest|routine|simple)"),
    ];

    // Explicit advisor wording, or the "only for planning and review" form (checked by AdvisorScope). "Use Opus for planning the schema" is a task.
    private static readonly Regex[] AdvisorPatterns =
    [
        P(@"(?:use|keep|make|set|have|let)\s+<G>\s+(?:only\s+|just\s+)?as\s+(?:an?\s+|the\s+|my\s+|our\s+)?(?:advisor|adviser|consultant|mentor)\b"),
        P(@"<G>\s+as\s+(?:an?\s+|the\s+|my\s+|our\s+)?(?:advisor|adviser|consultant|mentor)\b"),
        P(@"(?:have|let|get)\s+<G>\s+advise\b"),
        P(@"<G>\s+(?:should|can|will|must)\s+(?:advise|be\s+(?:an?\s+|the\s+|my\s+)?(?:advisor|adviser))\b"),
    ];

    private static readonly Regex AdvisorOnlyFor = P(@"(?:use|keep|save|reserve)\s+<G>\s+(?:only\s+|just\s+)?(?:for|at|to\s+do)\s+(?<what>.+)$");
    private static readonly Regex AdvisorWhat = new(@"^(?:the\s+|your\s+|my\s+)?(?:(?:planning|plans?|architecture|design|reviews?|reviewing|final|advice|guidance|and|&|\+|,|\s)+)$", Ci);
    private static readonly Regex PlanCue = new(@"\b(?:planning|plans?|architecture|design)\b", Ci);
    private static readonly Regex ReviewCue = new(@"\b(?:review|reviews|reviewing)\b", Ci);
    private static readonly Regex AdviceCue = new(@"\b(?:advice|guidance)\b", Ci);

    private static readonly Regex[] ReviewerPatterns =
    [
        P(@"(?:use|have|let|get|ask|want)\s+<G>\s+(?:to\s+)?(?:review|check|verify|double-?check|audit|critique|proofread|look\s+over|validate)\b(?<of>.*)$"),
        P(@"use\s+<G>\s+as\s+(?:the\s+|my\s+)?(?:reviewer|verifier|checker|auditor)\b(?<of>)"),
        P(@"<G>\s+(?:should|can|will|to)\s+(?:review|check|verify)\b(?<of>.*)$"),
    ];

    // What a reviewer is pointed at: nothing/a pronoun (the latest answer), "what Claude wrote", or a short noun phrase. Not "why the build fails", not "X and fix Y".
    private static readonly Regex ReviewPronoun = new(@"^(?:it|this|that|them|everything|the\s+(?:work|result|results|output|answer|response))$", Ci);
    private static readonly Regex ReviewWhat = new(@"^what\s+.+\s+(?:wrote|did|made|built|changed|produced|generated|created|added)$", Ci);
    private static readonly Regex ReviewNoun = new(@"^(?:(?:the|this|that|these|those|its|their|my|our|his|her)\s+\S.*|[\w.\-]+(?:'s)?\s+(?:work|output|code|changes|answer|patch|diff))$", Ci);
    private static readonly Regex ReviewReject = new(@"\b(?:and|then|also|but|plus|so|why|how|whether|if|because|for|in|on|from|with|to|against|about|of)\b", Ci);

    private static readonly Regex[] StopPatterns =
    [
        P(@"(?:stop|quit|don'?t|do\s+not|never)\s+(?:using|use|calling|call|spending|spend|burning|burn|relying\s+on|rely\s+on)\s+(?:(?:any\s+)?more\s+|any\s+)?<T>(?:\s+(?:usage|credits?|quota|tokens|budget|allowance))?<TAIL>$"),
        P(@"no\s+more\s+<T>(?:\s+(?:usage|credits?|quota|tokens|budget|allowance))?<TAIL>$"),
    ];

    private static readonly Regex CloudWord = new(@"\b(?:cloud(?:\s+models?)?|paid|premium)\b", Ci);
    private static readonly Regex StrictLocal = new(@"\b(?:strictly|only|entirely|fully|completely)\s+(?:use\s+)?local(?:ly)?\b|\blocal(?:ly)?\s+only\b|\bnever\s+(?:use|touch|call|send\s+(?:anything\s+)?to)\s+(?:the\s+)?(?:cloud|online|internet)|\bno\s+cloud\b|\bnothing\s+leaves\b", Ci);
    private static readonly Regex PreferLocal = new(@"\bkeep\s+(?:it|this|that|things|everything|the\s+work|the\s+project|this\s+project)\s+(?:mostly\s+|mainly\s+)?local\b|\blocal\s+(?:first|unless)\b|\bprefer\s+local\b|\b(?:finish|continue|carry\s+on|do\s+the\s+rest|keep\s+going|stay)\s+(?:this\s+|it\s+)?(?:with|on|using)\s+local\b|\buse\s+local\s+(?:models?\s+)?(?:first|where|when|unless|for\s+(?:the\s+)?(?:rest|most))", Ci);
    private static readonly Regex KeepGoingRx = new(@"\bkeep\s+(?:the\s+)?(?:current\s+|existing\s+|this\s+)?(?:work|task|job|run|project|it)\s+going\b|\bkeep\s+going\b|\bfinish\s+(?:with|using|it|this|the\s+(?:work|job|task|project)|up)\b|\bcarry\s+on\b|\bdon'?t\s+(?:restart|start\s+over)\b|\bwithout\s+restarting\b|\bcontinue\s+(?:with|the)\b", Ci);
    private static readonly Regex StrongDecompose = new(@"\bsub-?agents?\b|\bfor\s+(?:each|every)\s+(?:part|piece|step|task|section)\b|\bdecompose\b", Ci);
    private static readonly Regex WeakDecompose = new(@"\bbreak\s+(?:up|down)\b|\bsplit\s+(?:up\s+)?(?:the\s+)?(?:work|project|task)\b", Ci);
    private static readonly Regex AutoCue = new(@"^(?:pick\s+(?:the\s+)?best|you\s+(?:decide|choose|pick)|choose\s+(?:the\s+)?best|go\s+automatic)\b", Ci);
    private static readonly Regex RevertCue = new(@"^(?:(?:go|switch|change|set\s+it)\s+)?back\s+to\s+(?:automatic|auto)\b|^revert\s+(?:back\s+)?to\s+(?:automatic|auto|default|normal)\b|^reset\s+(?:the\s+)?(?:lead|leadership|orchestration|routing)\b", Ci);
    private static readonly Regex HeadroomCue = new(@"\b(?:plenty|lots|tons|loads|a\s+lot)\s+of\s+(?:[\w§]+\s+){0,2}(?:usage|credits?|quota|tokens|budget|headroom)\b|\bheadroom\b", Ci);
    private static readonly Regex CheapWorkersCue = new(@"^(?:let|have|get)\s+the\s+(?:cheaper|cheap|other|remaining|smaller|local)\s+(?:agents?|models?)\s+(?:do|handle)\b", Ci);
    private static readonly Regex StandingCue = new(@"\b(?:from\s+now\s+on|always|by\s+default|going\s+forward|in\s+future|for\s+all\s+(?:my\s+)?projects|all\s+(?:of\s+)?my\s+projects|my\s+projects)\b", Ci);
    private static readonly Regex TaskScopeCue = new(@"\b(?:just|only)\s+(?:for\s+)?(?:this\s+(?:task|message|request|one|time)|once)\b|\bfor\s+this\s+(?:task|message|request)\b", Ci);
    private static readonly Regex ProjectScopeCue = new(@"\b(?:project|every|each|all)\b", Ci);
    private static readonly Regex PrefixRx = new(@"^(?:ok(?:ay)?|so|well|please|now|also|and|then|but|can\s+you|could\s+you|would\s+you|will\s+you|i'?d\s+like\s+you\s+to|i\s+would\s+like\s+you\s+to|i\s+want\s+you\s+to|let'?s|go\s+ahead\s+and|from\s+now\s+on|always|by\s+default|going\s+forward|for\s+this\s+project|for\s+now|hey)\b[\s,]*", Ci);
    private static readonly Regex AddresseeRx = new(@"^(?:hey\s+)?(?:ultron|watts|jarvis|agentdeck|felix)\s*[,:]\s*", Ci);
    private static readonly Regex ClauseSplit = new(@"\s*;\s*|\s*,\s*(?=(?:let|have|use|keep|switch|make|finish|don't|do not|stop|pick|and|then|but|never|go|revert|put|get|ask)\b)|\s+and\s+(?=(?:use|have|let|keep|switch|make|finish|put|get|ask|don't|do not|stop|never)\b)|\s+but\s+|\s+then\s+", Ci);
    private static readonly Regex SentenceSplit = new(@"(?<=[.?!;])\s+", RegexOptions.CultureInvariant);
    private static readonly Regex PoliteRx = new(@"^(?:please\b|(?:can|could|would|will)\s+you\b|i\s+(?:want|need|would\s+like|'d\s+like)\b)", Ci);
    private static readonly Regex QuestionStart = new(@"^(?:what|which|who|how|why|should|shall|is|are|do|does|did|would|could|can|will)\b", Ci);
    private static readonly Regex QuestionSubject = new(@"\b(?:model|models|ai|agent|agents|llm|orchestrator|orchestrate|leader|lead|advisor)\b", Ci);
    private static readonly Regex QuestionAction = new(@"\b(?:lead|leads|orchestrat\w*|best|should|use|pick|choose|recommend|suited|better|handle|review|advisor|workers?)\b", Ci);

    // Words that may be left over after a pattern or cue consumed its part of a clause. Anything else reads as work.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "this", "that", "these", "those", "the", "a", "an", "it", "its", "my", "our", "your", "project", "projects", "repo", "work", "everything", "all",
        "stuff", "things", "thing", "boring", "grunt", "routine", "simple", "easy", "bulk", "rest", "remaining", "heavy", "of", "for", "now", "please",
        "too", "also", "and", "or", "ok", "okay", "so", "then", "as", "well", "going", "forward", "from", "on", "always", "here", "there", "instead",
        "current", "existing", "whole", "entire", "task", "tasks", "implementation", "execution", "coding", "parts", "part", "pieces", "piece", "cheaper",
        "cheap", "other", "others", "agents", "agent", "models", "model", "me", "us", "we", "thanks", "thank", "you", "i", "i've", "got", "left", "by",
        "default", "in", "future", "use", "using", "have", "let", "get", "make", "keep", "stay", "go", "finish", "continue", "carry", "strictly", "mostly",
        "mainly", "unless", "stuck", "first", "where", "when", "can", "possible", "prefer", "is", "be", "are", "to", "up", "with", "at", "every", "each",
        "lead", "leader", "ai", "local", "locally", "routing", "will", "should", "do",
    };

    private static readonly HashSet<string> QuestionVocab = new(StringComparer.OrdinalIgnoreCase)
    {
        "what", "which", "who", "whats", "should", "would", "could", "can", "will", "is", "are", "do", "does", "you", "i", "we", "us", "me", "my", "our",
        "the", "a", "an", "be", "best", "better", "good", "right", "ideal", "model", "models", "ai", "agent", "agents", "llm", "orchestrator", "orchestrate",
        "orchestrates", "lead", "leads", "leader", "use", "pick", "choose", "recommend", "suggest", "for", "this", "that", "it", "project", "work", "task",
        "job", "handle", "to", "on", "here", "think", "most", "suited", "suit", "advisor", "next", "now", "really", "please", "ok", "then", "so", "and", "or",
        "of", "in", "one",
    };
    private static readonly HashSet<string> QuestionReferent = new(StringComparer.OrdinalIgnoreCase) { "this", "it", "that", "project", "work", "task", "job", "here" };

    // Only a question about which model or agent should do this work or lead this project. "How do I review code with Claude?" is a task.
    private static bool AsksWhoShouldDoThis(string q, IReadOnlyList<ModelCandidate> catalog)
    {
        var mentions = Mentions(q, catalog);
        if (!QuestionAction.IsMatch(q) || !(QuestionSubject.IsMatch(q) || mentions.Count > 0)) return false;
        var own = mentions.SelectMany(x => x.Raw.Split(' ')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var words = TokenRx.Matches(q).Select(t => t.Value).Select(t => t.EndsWith("'s", StringComparison.OrdinalIgnoreCase) ? t[..^2] : t).Where(t => !own.Contains(t)).ToList();
        return words.All(QuestionVocab.Contains) && words.Any(QuestionReferent.Contains);
    }

    private enum Outcome { None, Full, Partial }

    private sealed class Acc
    {
        public string? Lead, Advisor, Reviewer, ReviewOf;
        public readonly List<string> Workers = [], Stop = [];
        public LocalPolicy? Local;
        public bool DecomposeStrong, DecomposeWeak, KeepGoing, Revert, AutoMode, Headroom, TaskScope, ProjectScope, LeadWork;
        public bool Any => Lead is not null || Workers.Count > 0 || Advisor is not null || Reviewer is not null || Local is not null || Stop.Count > 0
            || DecomposeStrong || Revert || AutoMode;
    }

    private static OrchestrationDirective? Core(string text, IReadOnlyList<ModelCandidate> catalog)
    {
        var original = text;
        text = AddresseeRx.Replace(text, "");
        var sentences = SentenceSplit.Split(text).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        bool IsQuestion(string s) => !PoliteRx.IsMatch(s) && (s.EndsWith('?') || QuestionStart.IsMatch(s));
        if (sentences.Count > 0 && sentences.All(IsQuestion))
            return AsksWhoShouldDoThis(string.Join(' ', sentences), catalog) ? new OrchestrationDirective(true) : null;
        var acc = new Acc();
        var leftovers = new List<string>();
        var standing = StandingCue.IsMatch(text);
        var unsure = false;
        foreach (var sentence in sentences.Where(s => !IsQuestion(s)))
        {
            var outcomes = ClauseSplit.Split(sentence.TrimEnd('.', '!', '?', ';')).Select(c => c.Trim()).Where(c => c.Length > 0)
                .Select(c => Analyze(c, catalog, acc)).ToList();
            if (outcomes.All(o => o == Outcome.None)) leftovers.Add(sentence);
            else if (outcomes.Any(o => o != Outcome.Full)) unsure = true; // part of it is orchestration, part reads as work: do not guess
        }
        if (!acc.Any || (unsure && !acc.LeadWork) || (acc.LeadWork && standing)) return null;
        var mode = acc.Lead is not null ? LeadershipMode.LeadDirected : acc.Advisor is not null ? LeadershipMode.Advisor
            : acc.Revert || acc.AutoMode ? LeadershipMode.Automatic : (LeadershipMode?)null;
        var scope = standing ? DirectiveScope.Standing
            : acc.LeadWork || acc.TaskScope || (acc.Reviewer is not null && acc.Lead is null && acc.Advisor is null && acc.Workers.Count == 0 && !acc.ProjectScope) ? DirectiveScope.Task
            : DirectiveScope.Project;
        var workers = acc.Workers.Where(w => !w.Equals(acc.Lead, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new OrchestrationDirective(false, acc.Lead, workers.Length > 0 ? workers : null, acc.Advisor, acc.Reviewer, mode, acc.Local,
            acc.Stop.Count > 0 ? acc.Stop.ToArray() : null, acc.DecomposeStrong || acc.DecomposeWeak, acc.KeepGoing, acc.Revert, acc.Headroom, scope,
            acc.LeadWork ? original : leftovers.Count > 0 ? string.Join(' ', leftovers) : "", ReviewOf: acc.ReviewOf ?? "");
    }

    /// <summary>Applies one clause to <paramref name="acc"/>. Full: patterns and cues consumed the whole clause. Partial: part of it was
    /// orchestration and the rest reads as work. None: nothing recognized.</summary>
    private static Outcome Analyze(string clause, IReadOnlyList<ModelCandidate> catalog, Acc acc)
    {
        while (PrefixRx.Match(clause) is { Success: true, Length: > 0 } pm && pm.Length < clause.Length) clause = clause[pm.Length..];
        var mentions = Mentions(clause, catalog);
        var masked = new System.Text.StringBuilder();
        var origs = new List<string>();
        var at = 0;
        for (var i = 0; i < mentions.Count; i++)
        {
            masked.Append(clause, at, mentions[i].Start - at).Append('§').Append(i);
            var from = mentions[i].Start;
            at = mentions[i].End;
            if (at < clause.Length && clause[at] == '\'') at = Math.Min(clause.Length, at + 2); // possessive "Claude's"
            origs.Add(clause[from..at]);
        }
        masked.Append(clause, Math.Min(at, clause.Length), clause.Length - Math.Min(at, clause.Length));
        var m = masked.ToString();

        // A "§3" the person typed themself ("review §3 of the contract") is not one of our masks: it has no entry, so it stays as written.
        static int Slot(Match x, int count) => int.TryParse(x.Groups[1].Value, out var n) && n < count ? n : -1;
        string Unmask(string s) => Regex.Replace(s, @"§(\d+)", x => Slot(x, origs.Count) is >= 0 and var n ? origs[n] : x.Value);
        List<Mention> Group(string g) => Regex.Matches(g, @"§(\d+)").Select(x => Slot(x, mentions.Count)).Where(n => n >= 0).Select(n => mentions[n]).Where(x => !x.Usage).ToList();

        var cut = new bool[m.Length];
        var seen = false;
        bool Cue(Regex rx)
        {
            var any = false;
            foreach (Match x in rx.Matches(m))
            {
                if (x.Length == 0) continue;
                any = true;
                for (var i = x.Index; i < x.Index + x.Length; i++) cut[i] = true;
            }
            seen |= any;
            return any;
        }
        void CutTo(int length) { for (var i = 0; i < length && i < cut.Length; i++) cut[i] = true; }
        bool Rest()
        {
            var chars = m.ToCharArray();
            for (var i = 0; i < chars.Length; i++) if (cut[i]) chars[i] = ' ';
            var rest = new string(chars);
            return !rest.Contains('§') && TokenRx.Matches(rest).All(t => Filler.Contains(t.Value));
        }

        if (Cue(HeadroomCue)) acc.Headroom = true;
        if (Cue(TaskScopeCue)) acc.TaskScope = true;
        if (ProjectScopeCue.IsMatch(m)) acc.ProjectScope = true;
        if (Cue(StrongDecompose)) acc.DecomposeStrong = true;
        if (Cue(WeakDecompose)) acc.DecomposeWeak = true;
        if (Cue(KeepGoingRx)) acc.KeepGoing = true;
        if (Cue(RevertCue)) { acc.Revert = true; return Rest() ? Outcome.Full : Outcome.Partial; }
        if (Cue(AutoCue)) acc.AutoMode = true;
        Cue(CheapWorkersCue);
        Cue(StandingCue);

        var strict = Cue(StrictLocal);
        if (strict) acc.Local = LocalPolicy.Strict;
        else if (Cue(PreferLocal)) acc.Local ??= LocalPolicy.Prefer;

        // Stop: only usage, spending or "stop using" wording about a provider, and nothing else in the clause.
        if (!strict && StopPatterns.Any(rx => rx.IsMatch(m)))
        {
            foreach (var f in mentions.SelectMany(x => x.FamilyWords).Concat(CloudWord.Matches(clause).SelectMany(x => Leadership.Families(x.Value.ToLowerInvariant()))))
                if (!acc.Stop.Contains(f)) acc.Stop.Add(f);
            return Outcome.Full;
        }

        foreach (var rx in LeadPatterns)
            if (rx.Match(m) is { Success: true } lm && Group(lm.Groups[1].Value).FirstOrDefault() is { } lead)
            {
                CutTo(lm.Length);
                seen = true;
                if (Rest()) { acc.Lead ??= lead.Raw; return Outcome.Full; }
                if (!StrongLead.IsMatch(lm.Value)) return Outcome.Partial;
                acc.Lead ??= lead.Raw; // "let Opus lead the refactor": the lead changes and the whole message stays the task
                acc.LeadWork = true;
                return Outcome.Partial;
            }
        foreach (var rx in AdvisorPatterns)
            if (rx.Match(m) is { Success: true } am && Group(am.Groups[1].Value).FirstOrDefault() is { } adv)
            {
                CutTo(am.Length);
                seen = true;
                if (!Rest()) return Outcome.Partial;
                acc.Advisor ??= adv.Raw;
                return Outcome.Full;
            }
        if (AdvisorOnlyFor.Match(m) is { Success: true } om && Group(om.Groups[1].Value).FirstOrDefault() is { } only)
        {
            var what = om.Groups["what"].Value.Trim();
            if (AdvisorWhat.IsMatch(what) && ((PlanCue.IsMatch(what) && ReviewCue.IsMatch(what)) || AdviceCue.IsMatch(what)))
            {
                CutTo(om.Length);
                seen = true;
                if (!Rest()) return Outcome.Partial;
                acc.Advisor ??= only.Raw;
                return Outcome.Full;
            }
        }
        foreach (var rx in ReviewerPatterns)
            if (rx.Match(m) is { Success: true } rm && Group(rm.Groups[1].Value).FirstOrDefault() is { } rev)
            {
                CutTo(rm.Length);
                seen = true;
                var target = Unmask(rm.Groups["of"].Value).Trim().TrimEnd('.', '!', '?', ',').Trim();
                var pronoun = target.Length == 0 || ReviewPronoun.IsMatch(target);
                if (!Rest() || (!pronoun && (target.Split(' ').Length > 8 || ReviewReject.IsMatch(target) || !(ReviewWhat.IsMatch(target) || ReviewNoun.IsMatch(target)))))
                    return Outcome.Partial;
                acc.Reviewer ??= rev.Raw;
                acc.ReviewOf ??= pronoun ? "" : target;
                return Outcome.Full;
            }
        foreach (var rx in WorkerPatterns)
            if (rx.Match(m) is { Success: true } wm)
            {
                CutTo(wm.Length);
                seen = true;
                if (!Rest()) return Outcome.Partial;
                foreach (var w in Group(wm.Groups[1].Value).Where(x => x.Known))
                    if (!acc.Workers.Contains(w.Raw, StringComparer.OrdinalIgnoreCase)) acc.Workers.Add(w.Raw);
                return Outcome.Full;
            }
        return !seen ? Outcome.None : Rest() ? Outcome.Full : Outcome.Partial;
    }

    // ---- optional LLM classifier ----

    /// <summary>JSON schema for an optional classifier. Its reply is only accepted through <see cref="FromStructured"/>.</summary>
    public static readonly string Schema = """
        {"type":"object","additionalProperties":false,"properties":{
         "question":{"type":"boolean"},
         "lead":{"type":["string","null"]},
         "workers":{"type":["array","null"],"items":{"type":"string"}},
         "advisor":{"type":["string","null"]},
         "reviewer":{"type":["string","null"]},
         "mode":{"type":["string","null"],"enum":["automatic","leadDirected","advisor",null]},
         "local":{"type":["string","null"],"enum":["any","prefer","strict",null]},
         "stop":{"type":["array","null"],"items":{"type":"string"}},
         "decompose":{"type":"boolean"},"keepGoing":{"type":"boolean"},"revert":{"type":"boolean"},"headroom":{"type":"boolean"},
         "scope":{"type":["string","null"],"enum":["task","project","standing",null]},
         "task":{"type":["string","null"]}},
         "required":["question"]}
        """;

    private static readonly HashSet<string> SchemaKeys = new(StringComparer.Ordinal)
        { "question", "lead", "workers", "advisor", "reviewer", "mode", "local", "stop", "decompose", "keepGoing", "revert", "headroom", "scope", "task" };

    /// <summary>Validates a classifier reply for the same message. Null when invalid. Every model name must literally occur in the
    /// message, a question carries no change, stop families must come from words in the message, and nothing it returns goes
    /// beyond what <see cref="Parse"/> could express.</summary>
    public static OrchestrationDirective? FromStructured(string json, string message, IReadOnlyList<ModelCandidate> catalog, MessageOrigin origin = MessageOrigin.User)
    {
        if (!CanDirect(origin) || Gate(message, catalog) is not { } text || string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => !SchemaKeys.Contains(p.Name))) return null;
            if (!Bool(root, "question", out var question) || !Bool(root, "decompose", out var decompose) || !Bool(root, "keepGoing", out var keep)
                || !Bool(root, "revert", out var revert) || !Bool(root, "headroom", out var headroom)) return null;
            if (!Str(root, "lead", out var lead) || !Str(root, "advisor", out var advisor) || !Str(root, "reviewer", out var reviewer)
                || !Str(root, "mode", out var modeText) || !Str(root, "local", out var localText) || !Str(root, "scope", out var scopeText) || !Str(root, "task", out var task)
                || !StrList(root, "workers", out var workers) || !StrList(root, "stop", out var stop)) return null;

            foreach (var name in new[] { lead, advisor, reviewer }.Concat(workers).OfType<string>())
                if (name.Length is 0 or > 60 || !text.Contains(name, StringComparison.OrdinalIgnoreCase)) return null;
            if (workers.Any(w => w.Length is 0 or > 60 || !text.Contains(w, StringComparison.OrdinalIgnoreCase))) return null;

            LeadershipMode? mode = modeText is null ? null : modeText.ToLowerInvariant() switch
                { "automatic" => LeadershipMode.Automatic, "leaddirected" => LeadershipMode.LeadDirected, "advisor" => LeadershipMode.Advisor, _ => throw new FormatException() };
            LocalPolicy? local = localText is null ? null : localText.ToLowerInvariant() switch
                { "any" => null, "prefer" => LocalPolicy.Prefer, "strict" => LocalPolicy.Strict, _ => throw new FormatException() };
            var scope = scopeText is null ? DirectiveScope.Project : scopeText.ToLowerInvariant() switch
                { "task" => DirectiveScope.Task, "project" => DirectiveScope.Project, "standing" => DirectiveScope.Standing, _ => throw new FormatException() };

            var allowed = AllowedFamilies(text, catalog);
            var families = stop.Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToArray();
            if (families.Any(f => !allowed.Contains(f))) return null;
            if (families.Length > 0 && !Regex.IsMatch(text, @"\b(?:don'?t|do not|never|stop|quit|no more|without|avoid)\b", Ci)) return null;

            var anyChange = lead is not null || workers.Count > 0 || advisor is not null || reviewer is not null || mode is not null || local is not null
                || families.Length > 0 || decompose || keep || revert || headroom;
            if (question) return anyChange || scopeText is not null || !string.IsNullOrEmpty(task) ? null : new OrchestrationDirective(true);
            if (!anyChange) return null;
            if (mode == LeadershipMode.LeadDirected && lead is null) return null;
            if (mode == LeadershipMode.Advisor && advisor is null) return null;
            if (revert && (lead is not null || advisor is not null || reviewer is not null || workers.Count > 0 || mode is not (null or LeadershipMode.Automatic))) return null;
            if (scope == DirectiveScope.Standing && !StandingCue.IsMatch(text)) return null;
            if (!string.IsNullOrWhiteSpace(task) && !text.Contains(task.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
            if (revert) mode = LeadershipMode.Automatic;
            return new OrchestrationDirective(false, lead, workers.Count > 0 ? workers.ToArray() : null, advisor, reviewer, mode, local,
                families.Length > 0 ? families : null, decompose, keep, revert, headroom, scope, task?.Trim() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { return null; }
    }

    private static HashSet<string> AllowedFamilies(string text, IReadOnlyList<ModelCandidate> catalog)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var words = TokenRx.Matches(text).Select(t => t.Value).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            foreach (var f in Leadership.Families(words[i])) set.Add(f);
            if (i + 1 < words.Count) foreach (var f in Leadership.Families(words[i] + " " + words[i + 1])) set.Add(f);
        }
        foreach (var c in catalog)
            if (words.Any(w => w.Length >= 3 && c.Choice.Equals(w, StringComparison.OrdinalIgnoreCase))) set.Add(c.Family);
        return set;
    }

    private static bool Bool(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var e)) return true;
        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = e.GetBoolean(); return true; }
        return e.ValueKind == JsonValueKind.Null;
    }

    private static bool Str(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null) return true;
        if (e.ValueKind != JsonValueKind.String) return false;
        value = e.GetString()?.Trim();
        if (string.IsNullOrEmpty(value)) value = null;
        return true;
    }

    private static bool StrList(JsonElement root, string name, out List<string> value)
    {
        value = [];
        if (!root.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null) return true;
        if (e.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in e.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString()?.Trim() is not { Length: > 0 } s) return false;
            value.Add(s);
        }
        return true;
    }
}
