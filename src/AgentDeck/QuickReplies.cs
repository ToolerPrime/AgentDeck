using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Instant lines, like Iron Man's Jarvis: one shows (and is spoken) the moment you send, while the model works.
/// Small talk ("how are you", "thanks", "what time is it") is answered here outright, with no model call at all.</summary>
internal static partial class QuickReplies
{
    // Self-contained, format-constrained facts need neither workspace history nor card examples.
    internal static bool StandaloneFact(string prompt)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return prompt.Length <= 180 &&
            Regex.IsMatch(prompt.Trim(), @"^(?:what|which|who|when|where|how many)\b[^?\r\n]+\?\s*(?:answer|reply|respond) (?:with|in) (?:just |only )?(?:one word|a single word|one number|a number)[.!]?$", flags) &&
            !Regex.IsMatch(prompt, @"@|\b(i|my|our|your|we|me|you|it|this|that|those|these|they|he|she|his|her|their|above|earlier|previous|again|file|project|folder|document|conversation|chat|memory|according|mentioned|here|there|today|current|latest)\b", flags);
    }

    internal static bool WordTranslation(string prompt) => Regex.IsMatch(prompt.Trim(),
        @"^translate (?:the word )?['“”""]?[\p{L}-]+['“”""]? (?:into|to) [\p{L}-]+[.!?]?(?: (?:reply|answer) (?:with|in) one word[.!]?)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly (Regex When, string[] Lines)[] Acks =
    [
        (new(@"\b(e-?mail|gmail|inbox|outlook|unread)\b", RegexOptions.IgnoreCase), [
            "Checking your inbox now.", "Pulling up your email, sir.", "On it. Going through your mail.", "Opening Gmail. One moment.",
            "Scanning your inbox.", "Right away. Searching your email.", "Reading through your messages now.", "Give me a second with your inbox.",
            "Looking through your mail, sir.", "Fetching your email now."]),
        (new(@"\b(calendar|meeting|schedule|appointment|tomorrow|today'?s plan)\b", RegexOptions.IgnoreCase), [
            "Checking your calendar.", "Pulling up your schedule, sir.", "One moment. Looking at your day.", "Opening your calendar now.",
            "Let me see what's on the books.", "Reviewing your schedule.", "Checking your meetings now.", "Right away. Looking at your calendar.",
            "Scanning your week.", "Looking at your appointments, sir."]),
        (new(@"\b(search|look up|google|find out|research|latest|news)\b", RegexOptions.IgnoreCase), [
            "Searching now.", "Running that down, sir.", "On it. Searching the web.", "Looking into it.", "Give me a moment to dig.",
            "Pulling sources now.", "Checking the latest for you.", "Researching that now.", "Scouring the web, sir.", "Searching. Back in a moment."]),
        (new(@"\b(code|bug|fix|build|deploy|refactor|test|compile|error|crash)\b", RegexOptions.IgnoreCase), [
            "Opening the code now.", "On it. Reading the source.", "Looking at the code, sir.", "Tracing it now.", "Running it down in the codebase.",
            "Getting into the code.", "Checking the build.", "Digging into that bug.", "Starting on the fix.", "Reviewing the code now."]),
        (new(@"\b(git|github|repo|branch|commit|pull request|push|merge)\b", RegexOptions.IgnoreCase), [
            "Checking the repository.", "On it. Looking at GitHub.", "Pulling up the repo, sir.", "Reviewing the branch now.", "Checking git now.",
            "Looking at the commits.", "Opening the repository.", "Syncing up with GitHub.", "Reading the repo state.", "Right away. Checking git."]),
        (new(@"\b(file|folder|document|pdf|spreadsheet|download|open)\b", RegexOptions.IgnoreCase), [
            "Opening it now.", "Finding that file, sir.", "On it. Looking through your files.", "Pulling it up.", "Locating it now.",
            "Checking the folder.", "Reading the document.", "One moment. Opening the file.", "Getting it for you.", "Searching your files now."]),
        (new(@"\b(write|draft|compose|reply|respond|text|message|post)\b", RegexOptions.IgnoreCase), [
            "Drafting it now.", "On it. Writing that up.", "Putting words together, sir.", "Starting the draft.", "Writing it now.",
            "Give me a moment to draft that.", "Composing now.", "Working up a draft.", "Writing. One moment.", "Drafting that for you, sir."]),
        (new(@"\b(price|cost|how much|numbers|revenue|sales|stats|report|analy[sz]e|compare)\b", RegexOptions.IgnoreCase), [
            "Running the numbers.", "Crunching that now, sir.", "Pulling the figures.", "Analyzing now.", "On it. Building the comparison.",
            "Working through the data.", "Checking the numbers.", "Give me a moment with the math.", "Pulling the report together.", "Calculating now."]),
        (new(@"^(what|who|when|where|why|how|is|are|do|does|can|could|should|will|would)\b", RegexOptions.IgnoreCase), [
            "One moment, let me check.", "Good question. Checking.", "Let me find out, sir.", "Looking into it now.", "Give me a second.",
            "Checking on that.", "Let me see.", "Finding the answer now.", "One moment, sir.", "Thinking it through."]),
    ];

    static readonly string[] General = [
        "On it.", "Right away, sir.", "Working on it.", "Consider it done. Starting now.", "Already on it.",
        "Give me a moment.", "Starting now.", "Understood. Working.", "Coming right up.", "On it, sir. One moment.",
    ];

    static readonly Random rng = new();
    static string last = "";

    /// <summary>The instant line for a task: matched to what it is about, never the same line twice in a row.</summary>
    public static string Ack(string prompt)
    {
        var lines = Acks.FirstOrDefault(a => a.When.IsMatch(prompt)).Lines ?? General;
        var pick = lines[rng.Next(lines.Length)];
        if (pick == last && lines.Length > 1) pick = lines[(Array.IndexOf(lines, pick) + 1) % lines.Length];
        return last = pick;
    }

    // One bounded binary operation only. Additional requests and unsupported syntax stay with the router.
    [GeneratedRegex(@"\A(?:(?:what is|what's|whats|how much is|calculate) )?(?<a>-?[0-9]{1,8}(?:\.[0-9]{1,4})?)(?: ?(?<op>[+*/÷×−-]) ?| (?<op>plus|minus|times|multiplied by|divided by) )(?<b>-?[0-9]{1,8}(?:\.[0-9]{1,4})?)(?:[?.!,]? (?:reply|respond|answer) with (?:just |only )?(?:the )?(?:number|answer))?(?:[?.!,]? no tools)?\z")]
    private static partial Regex Arithmetic();

    private static string? Calculate(string text)
    {
        var match = Arithmetic().Match(text);
        if (!match.Success) return null;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var a = decimal.Parse(match.Groups["a"].Value, culture);
        var b = decimal.Parse(match.Groups["b"].Value, culture);
        decimal? result = match.Groups["op"].Value switch
        {
            "+" or "plus" => a + b,
            "-" or "−" or "minus" => a - b,
            "*" or "×" or "times" or "multiplied by" => a * b,
            "/" or "÷" or "divided by" => b == 0 ? null : a / b,
            _ => null
        };
        return result?.ToString("0.############################", culture) ?? "Division by zero is undefined.";
    }

    /// <summary>A whole answer for small talk or arithmetic, or null when the prompt needs a model.</summary>
    public static string? Answer(string prompt, DateTimeOffset now, string name = "", string? agentName = null)
    {
        if (prompt.Length > 96) return null;
        var text = Regex.Replace(prompt.Trim().ToLowerInvariant().Replace('’', '\''), @"\s+", " ").TrimEnd('!', '?', '.', ',', ' ');
        if (text.Length == 0) return null;
        // Remove only whole greeting words. "history" and "hi, review this" are tasks.
        var addressed = "jarvis|agentdeck|buddy|bud|bro|man|mate|dude|girl|friend|there";
        if (!string.IsNullOrWhiteSpace(agentName))
            addressed += "|" + Regex.Escape(agentName.Trim().ToLowerInvariant());
        var rest = Regex.Replace(text, @"^(?:hey|hi|hello|yo|ok|okay)\b[\s,!]*", "");
        if (rest.Length < text.Length)
            rest = Regex.Replace(rest, $@"^(?:{addressed})(?:[\s,!]+|$)", "");
        else
            rest = Regex.Replace(rest, @"^(?:jarvis|agentdeck)\b[\s,!]*", "");
        var casual = Regex.Replace(rest, $@"[\s,!?]+(?:{addressed})$", "").TrimEnd('!', '?', '.', ',', ' ');
        if (casual is "how are you" or "how are ya" or "how you doing" or "how are you doing" or "how's it going" or "hows it going"
            or "what's up" or "whats up" or "sup" or "thanks" or "thank you" or "good morning" or "good evening" or "good afternoon")
            rest = casual;
        text = rest;
        if (Calculate(text) is { } answer) return answer;
        var you = name.Length > 0 ? name : "sir";
        string One(params string[] options) => options[rng.Next(options.Length)];
        return text switch
        {
            "" or "hi" or "hello" or "hey" or "yo" or "sup" or "what's up" or "whats up" =>
                One($"Hello, {you}. What can I do for you?", $"At your service, {you}.", "Here and ready. What do you need?", $"Good to hear from you, {you}. What's next?"),
            "how are you" or "how are ya" or "how are you doing" or "how's it going" or "hows it going" or "how you doing" =>
                One("Doing well! How about you?", "Pretty good. How’s it going?", "I’m good! How are you doing?"),
            "good morning" => One($"Good morning, {you}. What are we working on?", $"Morning, {you}. Ready when you are."),
            "good afternoon" => $"Good afternoon, {you}. What do you need?",
            "good evening" => $"Good evening, {you}. What can I do for you?",
            "good night" or "goodnight" => One($"Good night, {you}.", $"Rest well, {you}. I'll keep things running."),
            "thanks" or "thank you" or "thx" or "ty" or "thanks jarvis" or "thank you jarvis" or "appreciate it" =>
                One($"Anytime, {you}.", "My pleasure.", $"Always, {you}.", "Glad to help."),
            "who are you" or "what are you" => "I'm AgentDeck's assistant. I route your work to the right model and agents on this PC.",
            "what time is it" or "what's the time" or "whats the time" or "time" => $"It's {now:h:mm tt}, {you}.",
            "what's the date" or "whats the date" or "what day is it" or "what's today" or "date" => $"Today is {now:dddd, MMMM d}.",
            "never mind" or "nevermind" or "cancel" or "stop" => $"Understood, {you}. Standing by.",
            _ => null,
        };
    }
}
