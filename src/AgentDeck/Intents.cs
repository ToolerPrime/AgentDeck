using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record Intent(string Name, Regex When, bool Browser, bool Terminal, bool Skill, string Hint, bool Download = false);

// Everyday requests that need a tool even though they never say "browser" or "terminal". Each one turns on the tool the job needs
// and adds one line telling the agent how to finish it, so "I want to watch Remember the Titans" ends with it playing, not a paragraph.
internal static class Intents
{
    private static Regex R(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // The whole request is to open Nexus Mods: nothing to download, so it must not be held to producing a file.
    private const string OpenModSite = @"\A\s*(?:(?:please|can you|could you)\s+)*(?:open(?:\s+up)?|go to|visit|pull up|bring up|load|launch|navigate to|take me to|show me)\s+(?:the\s+)?(?:https?://)?(?:www\.)?nexus\s*mods?(?:\.com(?:/\S*)?)?(?:\s+(?:web)?(?:site|page))?(?:\s+(?:in|on|with)\s+(?:\w+(?:'s)?\s+){0,3}(?:browser|tab))?(?:\s+(?:please|for me))?\W*\z";
    internal static readonly Intent[] All =
    [
        new("watch", R(@"\b(?:(?:want to|wanna|like to|let'?s|can i|help me|i'?m going to|gonna|time to)\s+(?:watch|stream)\b(?!\s+(?:out|for|the (?:logs?|build|files?|folder|output|tests?))\b)|(?:watch|stream)\b.{0,60}\b(?:movie|film|tv show|series|episode|season|documentary|trailer|the game|match|on (?:netflix|hulu|prime|disney|max|peacock|youtube|tubi)))"), true, false, false,
            "To watch something: find where it streams on justwatch.com (search the title), open the service the user has or a free legal one (Tubi, Pluto TV, Freevee, Kanopy, Hoopla, YouTube) in the Browser tab and start it. Say where it is playing and what it costs."),
        new("media", R(@"\b(open|pull up|put on|play|show me|find me|bring up|queue up|get me)\b.{0,60}\b(videos?|highlights?|clips?|youtube|reels?|tiktoks?|trailers?|livestream|live stream|podcast)\b"), true, false, false,
            "To show a video: search YouTube (or the site named) with browser_open, open the best match so it plays in AgentDeck's Browser tab, then say what is playing."),
        new("listen", R(@"\b(listen to|play|put on|throw on)\b.{0,60}\b(song|album|playlist|podcast|music|radio|track|artist|by)\b"), true, false, false,
            "To play music or a podcast: open it on YouTube (or the service the user names) in the Browser tab and press play."),
        new("shop", R(@"\b(buy(?!\s+or\b)|(?<!alphabetical )(?<!alphabetic )(?<!ascending )(?<!descending )(?<!chronological )(?<!numeric )(?<!numerical )(?<!reverse )(?<!in )(?<!sort )order(?! of\b)|purchase|shop for|find (me )?(a |the )?(cheapest|best price)|price (check|compare)|compare prices)\b"), true, false, false,
            "For shopping: compare real prices from a few stores in the Browser tab, put the best option in the cart if asked, and stop before checkout. The user pays and enters card details."),
        new("book", R(@"\b(book|reserve|get tickets?|buy tickets?)\b.{0,60}\b(flight|hotel|room|table|restaurant|tickets?|ride|uber|lyft|appointment|concert|show|game)\b"), true, false, false,
            "For bookings: find real options with times and prices in the Browser tab, fill in what you can, and stop before payment or final confirmation for the user."),
        new("local", R(@"\b(near me|nearby|directions to|how (do i|to) get to|open now|closest)\b"), true, false, false,
            "For places: use Google Maps in the Browser tab and give real names, distance, hours and a link."),
        new("live", R(@"\b(weather|forecast|score of|who won|stock price|share price|exchange rate|traffic|flight status|tracking number|track my (order|package))\b"), true, false, false,
            "This needs live data: look it up in the Browser tab and give the number with its source and time."),
        new("mod site", R(OpenModSite), true, false, false,
            "To open Nexus Mods: browser_open the address the user gave, or https://www.nexusmods.com. Download nothing unless asked."),
        new("mod", R(@"\A(?!" + OpenModSite + @")[\s\S]*?(?:\bnexus\s*mods?\b|\bnexusmods?\b|\b(?:mod|mods|modlist|mod list|load order)\b.{0,40}\b(?:skyrim|stardew|cyberpunk|fallout|oblivion|starfield|nexus|game)\b|\b(?:skyrim|stardew|cyberpunk|fallout|oblivion|starfield)\b.{0,40}\bmods?\b|\b(?:download|get|grab|install|find|pick|want|need|fetch|save)\b.{0,30}\bmods?\b|\b(?:\d+|a|an|some|few|several|couple|two|three|random)\s+(?:\w+\s+){0,3}mods?\b)"), true, false, false,
            "To get a game mod: download it with nexus_download {\"mod\": <id or mod URL>}, which fetches it headlessly through Nexus Premium (no browser, no countdown, works even for manager-only mods). If you do not have the mod id, find it first with browser_open/browser_read on nexusmods.com. Download any missing requirements the same way. Use the tools; never reply with a plan or a code block instead of calling them. Follow the qwen-nexus-mods steps if present.", Download: true),
        new("account", R(@"\b(sign up|log ?in to|fill (out|in)|apply for|submit (the|a|my) form|unsubscribe)\b"), true, false, false,
            "For forms and accounts: fill what you know in the Browser tab. The user types passwords, card numbers and one-time codes, and confirms the final submit."),
        new("install", R(@"\b(install|uninstall|reinstall)\b(?!.{0,40}\bskills?\b).{0,50}\b(app|apps|program|software|application|driver|tool|cli|chrome|firefox|vlc|spotify|discord|steam|zoom|python|node|git|vs ?code|7-?zip|obs)\b"), false, true, false,
            "For installing apps on Windows: use winget in the terminal (winget search <name>, then winget install --id <Id> -e --accept-package-agreements --accept-source-agreements). Confirm it installed with winget list."),
        new("open app", R(@"^\s*(open|launch|start)\s+(?!.*\b(browser|https?|site|website|page|link|file|files|folder|repo|project|tests?|build|server)\b)[\w .+-]{2,40}$"), false, true, false,
            "To open an app on this PC: Start-Process the app (for example Start-Process spotify, Start-Process excel). If it is a website, open it in the Browser tab instead."),
        new("find file", R(@"\b(find|where is|locate|search for)\b.{0,40}\b(my )?(file|files|folder|document|pdf|photo|photos|download|downloads|spreadsheet)\b"), false, true, false,
            "To find files on this PC: search with Get-ChildItem -Recurse -Filter in the user's folders (Documents, Desktop, Downloads) and list full paths."),
        new("skill", R(@"\b(install|add|get|find|download)\b.{0,40}\b(a |an |the )?skills?\b|\bskills? (for|to|that)\b"), false, false, true,
            "For skills: use skill_find where a guide says npx skills find, and compare install counts and publishers. If the user only asked to find one, show the best options with their pages and stop. If they asked to install one, use skill_install with the owner/repo@skill you chose (npx skills add), then say what it does."),
        new("connector", R(@"\b(install|add|get|find|download|connect|set up|setup|look|search)\b.{0,80}\b(mcp|mcps|connectors?)\b"), false, false, true,
            "To add an MCP server or connector: use connector_install with the app or service name; it searches AgentDeck's Store and the official MCP registry and switches the best match on. Then say what it can do and whether it needs a sign-in."),
    ];

    private static readonly Regex CloudDrive = R(@"\b(?:google\s+drive|drive\.google\.com)\b|\b(?:my|our) drive\b.{0,70}\b(?:uploaded|shared)\b|\b(?:uploaded|shared)\b.{0,70}\b(?:my|our) drive\b");
    private static readonly Regex LocalPath = R(@"\b(local|desktop|disk|pc|computer|repo|repository|project|directory|workspace|downloads)\b|[a-z]:[\\/]");
    internal static bool NamesLocalPath(string prompt) => LocalPath.IsMatch(prompt);
    // Using an existing connector to do work is different from looking for one to install.
    private static readonly Regex UsesConnector = R(@"\b(?:using|via|through|with|use|connect (?:my|our))\b.{0,55}\b(?:mcp|connectors?)\b|\b(?:mcp|connectors?)\b.{0,55}\b(?:check|find|list|read|send|count|search|show|open|review|fetch)\b");
    public static Intent[] Match(string prompt) => All.Where(i => i.When.IsMatch(prompt) && (i.Name switch
    {
        "open app" => !Regex.IsMatch(prompt, @"\b(?:[\w-]+\.(?:com|org|net|io|ai|dev|gov|edu|co|tv|app|us)|facebook|youtube|reddit|instagram|amazon|netflix|wikipedia|linkedin|tiktok|ebay|twitch|google maps|gmail|google drive)\b", RegexOptions.IgnoreCase),
        "find file" => !CloudDrive.IsMatch(prompt) || NamesLocalPath(prompt),
        "connector" => !UsesConnector.IsMatch(prompt),
        _ => true,
    })).ToArray();

    /// <summary>One line per matched scenario, added to the task so every engine finishes it the same way.</summary>
    public static string Hints(string prompt, bool ownBrowser = false) => Match(prompt) is { Length: > 0 } found ? "\nHow to finish this kind of request:\n" + string.Join("\n", found.Select(i => "- " + i.Hint))
        + (found.Any(i => i.Browser) && !ownBrowser ? "\n- Use AgentDeck's own Browser tab (browser_open). Never start an outside browser from the terminal, and never answer with only a link: open it." : "") + "\n" : "";
}
