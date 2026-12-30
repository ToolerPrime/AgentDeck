using System.IO;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum ToolTarget { Embedded, PersonalBrowser, RemoteComputer }
internal sealed record TaskNeeds(bool Browser, bool Vision, bool Files, bool Terminal, bool ImageGeneration, bool Routines, bool Edits, Tier Tier, ToolTarget Target, int ContextTokens = 0, bool Connector = false, bool ExecutionRequired = true, bool Desktop = false, bool AgentManagement = false, bool GitHub = false, bool Communications = false, bool Download = false, bool Explicit = false, bool Pdf = false,
    bool Research = false, bool CodeRun = false, bool Speech = false, string? NoExecutor = null, bool Mesh = false, bool SkillInstall = false, string? App = null, string? Lead = null, bool Globe = false, bool AppOnly = false,
    bool Settings = false, bool SkipDownloadReview = false, bool VideoGeneration = false, bool Seo = false, bool PreferUncensored = false, bool Brain = false)
{
    public bool NativeMail { get; init; }
    public bool Blender { get; init; }
    public bool Document { get; init; }
    /// <summary>Offers the tools for seeing, messaging and starting other agents.</summary>
    public bool Team { get; init; }
    /// <summary>Offers the search in saved memory and older messages. Part of the full kit only, so a plain chat is not routed as tool work.</summary>
    public bool Recall { get; init; }
    /// <summary>The answer may depend on parts of the chat that do not fit in the short history a small local model gets.</summary>
    public bool LongChat { get; init; }
    /// <summary>Offers a team run's members their shared inbox.</summary>
    public bool Inbox { get; init; }
    public string Subject { get; init; } = "general";
    public string Work => VideoGeneration || NoExecutor == "video generation" ? "video" : ImageGeneration ? "image" : Speech ? "speech" : Research ? "research"
        : Terminal || Edits || CodeRun ? "coding" : Connector || Communications ? "apps" : Browser ? "browser" : Vision ? "vision" : Subject;
    public bool Tools => Document || Team || Inbox || Brain || Seo || VideoGeneration || Settings || Globe || SkillInstall || Mesh || Speech || Browser || Files || Terminal || ImageGeneration || Routines || Connector || Desktop || AgentManagement || GitHub || Communications || Download || Target == ToolTarget.RemoteComputer;
    /// <summary>The one word the track record is kept under.</summary>
    public string Primary => Download ? "download" : Connector ? "apps" : Browser ? "browser" : Terminal ? "terminal" : Files ? "files" : Vision ? "vision" : Tools ? "tools" : "text";
    public string[] RequiredApps { get; private init; } = App is null ? [] : [App];

    // The catalog includes ordinary words and public websites. Only consider additional names
    // in an account or integration context, and prefer the longest name at each location.
    internal static string[] AppNames(string text, bool personalMail, bool drive, IEnumerable<AppInfo> catalog)
    {
        var found = new List<(int Start, int End, string Name)>();
        void Add(string name, string pattern)
        {
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success) found.Add((match.Index, match.Index + match.Length, name));
        }
        if (personalMail) Add(Regex.IsMatch(text, @"\boutlook\b", RegexOptions.IgnoreCase) ? "Outlook" : "Gmail", @"\b(?:my|our)\s+(?:e-?mails?|gmail|inbox|outlook|mail)\b");
        if (drive) Add("Google Drive", @"\b(?:google\s+)?drive\b");
        if (Regex.IsMatch(text, @"\b(count|find|list|search|show|check|open|read|send|update|add|look|access|connect|fetch|see|schedule|use|sync|pull|post|summari[sz]e|upload|copy|save|move|export|import|create|review)\b", RegexOptions.IgnoreCase))
        {
            Add("Gmail", @"(?<![\w@./])gmail(?!\w|\.\w)");
            Add("Google Calendar", @"\b(?:google|my|our) calendar\b");
            Add("Notion", @"(?<![\w@./])notion(?!\w|\.\w)");
            Add("Slack", @"(?<![\w@./])slack(?!\w|\.\w)");
            Add("Salesforce", @"(?<![\w@./])salesforce(?!\w|\.\w)");
            foreach (var app in catalog)
            {
                var name = app.Name;
                if (name.Length < 3 || name.Length > 80 || !text.Contains(name, StringComparison.OrdinalIgnoreCase)
                    || app.Slug is "github" or "google" or "drive" or "agentmail" or "googledrive" or "gmail" or "notion" or "slack" or "salesforce") continue;
                var literal = Regex.Escape(name);
                Add(name, $@"(?<![\w@./]){literal}(?![\w.-])(?=\s+(?:account|workspace|inbox|tickets?|deals?|contacts?|records?|invoices?|messages?|orders?|database|boards?|issues?|channels?)\b)");
                Add(name, $@"(?<=\b(?:my|our|via|using|connect to|connect|sync with|log into|sign into)\s){literal}(?!\w|\.\w)");
            }
        }
        var end = -1;
        var result = new List<string>();
        foreach (var item in found.OrderBy(x => x.Start).ThenByDescending(x => x.End))
        {
            if (item.Start < end) continue;
            end = item.End;
            if (!result.Contains(item.Name, StringComparer.OrdinalIgnoreCase)) result.Add(item.Name);
        }
        return [.. result];
    }

    internal static bool RentalLog(string text) => Regex.IsMatch(text,
        @"(?im)(?:\b[\w.-]+@C\.\d+:[~/]|/workspace/(?:[A-Za-z]:|[^\r\n]{0,300}\b(?:errno|no such file|not found)\b)|(?:no such file or directory|traceback|errno \d+)[^\r\n]{0,240}/workspace/)");
    internal static bool RentalFollowUp(string text, string? previous) =>
        previous != null && (RentalLog(previous) || PrivateRouting.RequestsGpuRender(previous)) &&
        Regex.IsMatch(text.Trim(), RequestStart + @"(?:(?:use|check|inspect|look through|list|open|search|read|run|fix|install|find)\b.{0,65}\b(?:files?|folders?|directories|directory|terminal|commands?|there|that|it|this)|do it|try again|continue|go ahead|retry)[.!?]*$", RegexOptions.IgnoreCase) &&
        !Regex.IsMatch(text, @"\b(?:this pc|my pc|windows|locally|local computer)\b", RegexOptions.IgnoreCase);

    internal const string RemoteShell = "rental shell";
    internal const string MissingShell = "No terminal is connected to the rented GPU. Pairing a model only connects inference. Nothing ran on this PC.";
    internal const string MissingTarget = "Which program should I install, and where? The terminal runs on this Windows PC.";
    internal string? BlockedShell => NoExecutor switch { RemoteShell => MissingShell, "install target" => MissingTarget, _ => null };
    private const string RequestStart = @"^(?:please\s+)?(?:(?:can|could|would|will) you\s+)?(?:please\s+)?(?:also\s+)?";
    private const string InstallFollowUp = RequestStart + @"install (?:it|this|that)(?: for me)?(?: please)?[.!?]*$";

    // Only a standalone continuation inherits work. "Start a new blog" is a new task.
    internal static bool Continuation(string text) => Regex.IsMatch(text.Trim(), InstallFollowUp, RegexOptions.IgnoreCase) || Regex.IsMatch(text.Trim(),
        @"^(?:please\s+)?(?:try (?:it |that )?again|retry|continue|do it|go ahead|start|yes|pause it|resume it|change that|update it)(?: please)?[.!?]*$", RegexOptions.IgnoreCase);

    internal static string? PreviousTask(IEnumerable<Entry> conversation) =>
        conversation.Reverse().Where(e => e.Author == "You" && !e.Answer).Take(12)
            .FirstOrDefault(e => !Continuation(e.Text))?.Text;

    /// <summary>The words a request stands for: a bare "try again" means the task before it.</summary>
    internal static string Asked(string prompt, string? goal)
    {
        var text = prompt.Trim();
        return goal is null ? text : Continuation(text) ? goal.Trim()
            : Regex.IsMatch(text, @"^(try again|retry|continue|do it|go ahead|resume it|change that|update it)\b", RegexOptions.IgnoreCase) ? text + "\n" + goal : text;
    }

    // Pasted output, quoted lines, image prompts, a picked part of a page, a link's label, and any word that holds a link, an address or a file name.
    private static readonly Regex NotTheirs = new(@"```(?:.*```|.*)|^[ \t]*>[^\n]*|^(?:positive|negative):[^\n]*|\[Element on [^\n]*|\[[^\]\n]{0,500}\]\(\S*|(?<!\S)[^\s`]*(?:://|@|\w\.[a-z]{2})[^\s`]*",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Multiline);

    /// <summary>The part of a message its sender wrote, for words that turn a check off. The rest may come from an agent, a page, a program or a teammate, and so may every word of a question card's answer.</summary>
    internal static string OwnWords(string text) => text.Contains(MainWindow.AnswerMark, StringComparison.Ordinal) ? "" : NotTheirs.Replace(text, " ");

    /// <summary>The person asking for a browser of their own.</summary>
    internal static readonly Regex OwnBrowserWords = new(@"\bmy+ (?:own |real |regular )?(?:browser|chrome|brave|edge(?! (?:functions?|cases?|workers?|runtime|devices?|nodes?|config)))\b|\b(?:open|play|use|using|go|pull|put|watch)\b.{0,60}\b(?:brave|chrome|edge) browser\b|\b(?:open|play|put|pull|watch|go)\b.{0,60}\b(?:in|on|with|using) brave\b|\b(?:existing|personal) browser\b", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    public static TaskNeeds Analyze(string prompt, string? goal, bool images, int contextChars = 0)
    {
        var text = prompt.Trim();
        if (RentalLog(text))
            return new(false, images, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, ExecutionRequired: false);
        if (RentalFollowUp(text, goal) || (PrivateRouting.RequestsGpuRender(text) &&
            Regex.IsMatch(text, @"\b(?:files?|folders?|directories|directory|filesystem|workspace)\b", RegexOptions.IgnoreCase)))
            return new(false, images, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, NoExecutor: RemoteShell);
        if (Regex.IsMatch(text, InstallFollowUp, RegexOptions.IgnoreCase))
        {
            if (goal is null || !Regex.IsMatch(goal.Trim(), RequestStart + @"(?:install|reinstall)\s+", RegexOptions.IgnoreCase) ||
                goal.Contains('\n') || Regex.IsMatch(goal.Trim(), InstallFollowUp, RegexOptions.IgnoreCase))
                return new(false, images, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, NoExecutor: "install target");
            text = goal.Trim();
        }
        else text = Asked(text, goal);
        // A picture from ComfyUI is one job with words about anything in it ("a boy reading files"), so no other tool is read into them.
        var comfy = ComfyUi.Asks(text);
        // A request for research and illustrated articles still needs the agent and its sources.
        var mixedMedia = comfy && Has(@"\b(?:brain_search|second brain|search the web|browse|research (?:my |our |the )?competitors?|(?:write|draft|create|produce)\b.{0,48}\b(?:blog posts?|blogs?|articles?))\b");
        if (comfy && !mixedMedia) return new(false, images, false, false, true, false, false, Tier.Standard, ToolTarget.Embedded, (contextChars + 3) / 4, Explicit: ModelCatalog.Explicit().IsMatch(text));
        bool Has(string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var edit = Has(@"\b(fix|edit|change|implement|refactor|build|write|create)\b.{0,100}\b(code|app|component|repo|script|function|website|frontend|backend|file)\b");
        // A playable game is a software project. A trailer or script about one is a separate request.
        if (TaskFit.GameBuild(text)) edit = true;
        var scriptDraft = Has(@"\b(?:video|vsl|youtube|podcast|voiceover|ad|cartoon|film) scripts?\b|\bscript for (?:a |an |my |the )?(?:video|vsl|youtube|podcast|ad|film)\b")
            && !Has(@"\b(code|python|powershell|javascript|run|execute|repo|file)\b");
        if (scriptDraft) edit = false;
        // A document to hand over (PDF, Word, Excel, CSV): document_create makes it directly. "create a Word document file" is not a code edit.
        var document = Has(@"\b(create|make|build|generate|export|convert|give|send|save|turn|put|write|draft|produce|prepare|compile|format)\b.{0,60}\b(spreadsheets?|excel|xlsx|csv|word doc(ument)?s?|word files?|docx|pdfs?|documents?)\b")
            || Has(@"\b(as|into|in|to) an? (pdf|word doc(ument)?|word file|docx|spreadsheet|excel (file|sheet|workbook)|xlsx|csv)\b");
        // An input document is not a promised export. Keep the tool available for ambiguous requests.
        var export = document && !Has(@"\b(?:summary|chart|graph|analysis|report|list|overview|description|presentation|slides?)\b.{0,20}\b(?:of|from|using|about|based on)\b.{0,30}\b(?:pdf|csv|xlsx|spreadsheet|document)s?\b|\b(?:send|give)\s+(?:me\s+)?(?:the|my|this|that|existing)\s+(?:pdf|csv|xlsx|document)s?\b")
            && (!Has(@"\bdownload\b") || Has(@"\b(?:export|convert|create|generate|compile)\b"));
        if (document && !Has(@"\b(code|app|component|repo|script|function|website|frontend|backend|class|module)\b")) edit = false;
        // "create a logo for my app" is a picture, not a code edit: a coding word must not take the image tool away.
        if (edit && Has(@"\b(generate|draw|make|cre+a+te+|design)\b.{0,30}\b(image|picture|pic|logo|illustration|thumbnail|poster|icon|banner)\b") && !Has(@"\b(code|component|repo|script|function|frontend|backend|file|page|css|html)\b")) edit = false;
        var generate = mixedMedia || !edit && !scriptDraft && (Has(@"\blocal image creation\b|\b(generate|draw|render|make|cre+a+te+|design)\b.{0,70}\b(image|picture|pic|illustration|logo|thumbnail|artwork|poster|wallpaper|portrait|headshot|comic strip|cartoon(?! (?:video|clip|movie|animation))|photo of)\b|\b(?:need|want|get|do|give me|show me)\s+(?:me\s+)?(?:a|an|some)\s+(?:[\w-]+\s+){0,4}(image|picture|pic|illustration|logo|thumbnail|artwork|poster|wallpaper|portrait|headshot|comic strip|cartoon(?! (?:video|clip|movie|animation))|photo)\b|\bdraw me an?\b|\b(image ?gen|image generation)\b.{0,20}\b(skill|tool)\b.{0,20}\b(to|for|and)\b")
            || Has(@"^\s*(please )?(draw|paint|sketch) (me )?(a|an|the|my)\b(?! (conclusion|comparison|distinction|line between|blank))"));
        var browser = Has(@"\b(scrape|browse|look up|look online|search online|find online|google|search the web|visit|open the site|research|verify online|check online)\b|\bsearch for\b(?!.{0,60}\b(?:files?|folders?|repo|code|codebase|project|inbox|e-?mails?|gmail|drive|chats?)\b)") || Has(@"https?://")
            || Has(@"\b(open|go to|pull up|put on|play|navigate to|load)\b.{0,60}\b(in|on|with) (?:the |my |your |agentdeck'?s? )*(browser|br(?:ow|wo|o)s?w?e?r|site|website)\b")
            // A site named by its address or a well-known name: "open facebook.com", "pull up YouTube".
            || Has(@"\b(open|go to|pull up|bring up|load|visit|navigate to)\b (?:up )?(?:the )?([\w-]+\.(com|org|net|io|ai|dev|gov|edu|co|tv|app|us)\b|(facebook|youtube|reddit|instagram|amazon|netflix|wikipedia|linkedin|tiktok|ebay|twitch|google maps)\b)")
            // A verb plus a well-known site: "search on ebay for a ps5", "find a drill on amazon".
            || Has(@"\b(search|shop|buy|order|find|look)\b.{0,40}\bon\b\W{0,3}(www\.)?(amazon|ebay|walmart|target|best ?buy|etsy|youtube|reddit|zillow|redfin|craigslist|google|wikipedia|linkedin|indeed|costco|home depot|lowe'?s|newegg|aliexpress)\b")
            || Has(@"\b(check|search)\s+(www\.)?(amazon|ebay|walmart|target|best ?buy|etsy|youtube|reddit|zillow|redfin|craigslist|google|wikipedia|linkedin|indeed|costco|home depot|lowe'?s|newegg|aliexpress)\b")
            || Has(@"\b(news|prices|weather|listings|rates|scores?)\b.{0,30}\b(right now|today|tonight|tomorrow|this week|currently)\b")
            || Has(@"\b(current|latest|this week|today|tonight|tomorrow|right now|up.to.date|recent)\b.{0,100}\b(information|sources|documentation|release|reports?|availability|news|prices|weather|listings|trends|rates|channels|videos)\b");
        // SEO and AEO work: keyword ideas, SERPs, rank checks, AI Overviews and citations. seo_harvest, and the browser for what it cannot reach.
        var seo = !Smart.DraftOnly(text) && Has(@"\b(seo|serps?|keyword research|keyword ideas|rank(ing)? check|check (my |our |the )?rank(ing)?s?|backlinks?|competitors?'? (seo|rankings?|keywords?)|aeo|geo audit|answer engine|ai overviews?|share of voice|ai citations?|people also ask|on-?page (audit|seo|check))\b");
        if (seo) browser = true;
        var explains = Has(@"^\s*(how (do|does|can i|to)|what (is|are)|explain|describe|teach me)\b");
        // Fetching a file is real execution: a model that can only talk must never be handed it. No link given means the agent has to find one first.
        var download = !edit && Has(@"\b(download|fetch and save|save a copy of)\b") && !explains;
        if (download && !Has(@"https?://")) browser = true;
        var files = edit || Has(@"\b(read|inspect|list|open|review|check|scan|audit|examine|explore|summari[sz]e|look (?:at|through|into|in)|go through)\b.{0,50}\b(files?|folders?|repo|repository|directory|codebase|project)\b");
        var directInstall = Has(RequestStart + @"(?:install|reinstall|uninstall)\s+(?!.*\b(?:skills?|connectors?|extensions?|plugins?)\b)[\w.]+");
        var directShell = Has(RequestStart + @"(?:use (?:my |the |a )?(?:terminal|powershell|cmd|command prompt)|(?:run|execute|check)\s+(?:git|python3?|node|npm|dotnet|pip3?|nvidia-smi|ollama|ffmpeg|pwsh|cmd|ipconfig|ping|winget|whoami|systeminfo|curl|docker)|ssh (?:to|into))\b");
        if ((directInstall || directShell) && goal is not null && PrivateRouting.RequestsGpuRender(goal)
            && !PrivateRouting.RequestsGpuRender(text) && !Has(@"\b(?:this pc|my pc|windows|locally|local computer)\b"))
            return new(false, images, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, NoExecutor: RemoteShell);
        var terminal = !explains && (directInstall || directShell || Has(@"\b(run|execute)\b.{0,50}\b(command|script|tests?|build|powershell|terminal)\b"));
        // A bare reference site survives pastes that lose their link target. Blender
        // jobs need a workspace and an executor, not just a descriptive text reply.
        var blender = !explains && Has(@"\bblender\b") &&
            Has(@"\b(?:into blender|(?:in|using|with) blender\b.{0,80}\b(?:model|make|build|create|import|export|render)|(?:import|export|model|make|build|create|convert|recreate|render)\b.{0,100}\b(?:in|using|with) blender)\b");
        if (blender)
        {
            files = terminal = true;
            browser |= Has(@"(?:^|\s)(?:[a-z0-9-]+\.)+[a-z]{2,12}(?:/|\s|$)");
        }
        // Everyday requests (watch a movie, book a table, install an app) that need a tool without naming it.
        var intents = Intents.Match(text);
        if (intents.Any(i => i.Browser)) browser = true;
        if (intents.Any(i => i.Download) && !edit && !explains) download = true;
        if (intents.Any(i => i.Terminal) && !edit && !explains) terminal = true;
        // "Remind me what we decided" asks about the past.
        const string remind = @"remind me(?! (?:again )?(?:what|how|why|who|where|which)\b)";
        var scheduledRequest = Has(@"^\s*(schedule|" + remind + @"|(?:create|make|set up) (?:a |an |the )?routine(?: to | for | that |$))");
        if (scheduledRequest && !Has(@"\b(now|first|also)\b")) edit = false;
        var routines = scheduledRequest || !edit && Has(@"\b(schedule|" + remind + @"|routines?|every (day|week|weekday|morning|monday|hour))\b");
        var brain = Has(@"\bbrain_search\b|\b(search|look up|find|check|query|do you have|in your|in my)\b.{0,70}\b(second brain|my wiki|my vault)\b");
        // "my drive" alone could mean a local disk. Require a cloud action or an explicit service.
        var drive = !explains && (Has(@"\b(?:sign|log)\s*in(?:to| to)?\s+(?:(?:my|our|the)\s+)?(?:google\s+)?drive\b")
            || Has(@"\b(?:google\s+drive|drive\.google\.com)\b.{0,100}\b(?:count|connect|use|copy|move|save|search|list|open|read|find|check|access|browse|show|view|see|upload|download|look)\b")
            || Has(@"\b(?:count|connect|use|copy|move|save|search|list|open|read|find|check|access|browse|show|view|see|upload|download|look)\b.{0,90}\b(?:google\s+drive|drive\.google\.com)\b")
            || Has(@"\b(?:my|our)\s+drive\b.{0,70}\b(?:uploaded|shared|shared with me)\b|\b(?:uploaded|shared)\b.{0,70}\b(?:my|our)\s+drive\b"));
        var connector = drive || Has(@"\b(send|read|search|update|add|check)\b.{0,80}\b(email|gmail|slack|notion|calendar|google drive|crm|salesforce)\b") || Connectors.All.Any(c => !(brain && c.Id == "brain") && Regex.IsMatch(text, @"\b" + Regex.Escape(c.Name) + @"\b", RegexOptions.IgnoreCase)) // whole word: "forgot" is not the Orgo connector
            || Has(@"\b(connect|hook up|sign in to|log ?in to)\b.{0,20}\b(my|an?|the|our)\b") || Connectors.ConnectedNames.Any(n => n.Length > 2 && Regex.IsMatch(text, @"\b" + Regex.Escape(n) + @"\b", RegexOptions.IgnoreCase));
        var desktop = Has(@"\b(remote into|control my (computer|desktop|pc|screen|mouse)|use my (computer|desktop|pc)|take over my (screen|computer|desktop|pc|mouse)|computer use|on my (screen|desktop|pc)|click.{0,35}desktop|open.{0,35}desktop app|(in|using|open) (the )?(excel|word|powerpoint|outlook|notepad|file explorer|quickbooks|photoshop|paint|teams desktop|calculator|settings app)\b)") || !edit && !generate && Surfaces.OnScreen(text);
        // Scheduling describes future work; the scheduled prompt is analyzed again when it actually runs.
        if (routines && !edit && !Has(@"\b(now|first|also)\b")) { browser = false; files = false; terminal = false; generate = false; connector = false; download = false; }
        // Playing music or a podcast needs the user's real, logged-in browser (Spotify, YouTube Music), not the in-app tab, so it routes to a capable agent instead of a local text model.
        var target = Has(@"\b(remote computer|remote browser|home computer.*browser|home pc.*browser)\b") ? ToolTarget.RemoteComputer
            : intents.Any(i => i.Name == "listen") || OwnBrowserWords.IsMatch(text) ? ToolTarget.PersonalBrowser : ToolTarget.Embedded;
        var tier = Smart.Heuristic(text).Item1;
        if (browser || files || terminal || routines || generate || connector || download || document) tier = (Tier)Math.Max((int)tier, (int)Tier.Standard);
        var management = Has(@"\b(add|attach|learn|change|update|rename|connect|call yourself)\b.{0,70}\b(skill|skills|connection|connections|your name|your role|yourself)\b");
        // The wider agent toolkit (what ChatGPT, Claude, Grok, Gemini, Venice and Manus offer), mapped onto what AgentDeck can run.
        var research = !routines && Has(@"\b(deep research|research report|in[- ]depth (report|analysis|research)|comprehensive (report|overview|analysis)|literature review|market research|due diligence|compare .{0,40}sources|find everything)\b");
        var codeRun = !routines && (Has(@"\b(analy[sz]e|chart|graph|plot|visuali[sz]e|pivot|regression|statistics|summari[sz]e)\b.{0,60}\b(data|dataset|csv|spreadsheet|excel|xlsx|table|numbers|sales|metrics)\b")
            || Has(@"\b(create|make|build|generate|export|convert)\b.{0,60}\b(powerpoint|pptx|slide deck|slides)\b"));
        var reasoning = Has(@"\b(prove|proof|derive|derivation|solve (this|the|for)|integral|equation|step.by.step|optimi[sz]e|big.o|complexity|puzzle|logic problem)\b");
        var speech = !routines && (Has(@"\b(read (this|it|that) (aloud|out loud)|text.to.speech|tts|voice ?over|narrat(e|ion)|say (this|it) out loud|audio version)\b")
            || Has(@"\b(make|create|generate|record|produce)\b.{0,40}\b(audio|voice|mp3|wav|spoken)\b.{0,30}\b(file|clip|recording|message|saying|that says|of)\b"));
        var makeMedia = !blender && !edit && !routines && !scriptDraft;
        string? noExecutor = makeMedia && Has(@"\b(generate|make|create|render|produce|animate)\b.{0,60}\b(video|clip|animation|reel|short film|movie)\b") ? "video generation"
            : makeMedia && Has(@"\b(generate|make|create|compose|produce|write and produce)\b.{0,60}\b(song|music|beat|jingle|soundtrack|instrumental)\b") && !Has(@"\b(lyrics|playlist)\b") ? "music generation"
            : makeMedia && Has(@"\b(generate|make|create)\b.{0,40}\b(3d model|3d asset|mesh)\b") ? "3D generation" : null;
        // A creative app added from the Store makes the job possible: route it to the agents that carry connectors.
        var localVideo = noExecutor == "video generation" && !Has(@"\b(higgsfield|runway|fal|cloud)\b") && AgentDeck.VideoGeneration.LocalReady();
        if (!localVideo && noExecutor is not null && StoreCatalog.Connected(noExecutor)) { connector = true; noExecutor = null; }
        // No cloud video app, but ComfyUI is on this PC (or Higgsfield keys are saved): video_generate renders it.
        var video = makeMedia && (noExecutor == "video generation" || noExecutor is null && !connector && AgentDeck.VideoGeneration.Asks(text)) && (AgentDeck.VideoGeneration.LocalReady() || AgentDeck.Higgsfield.Ready);
        if (video) { noExecutor = null; tier = (Tier)Math.Max((int)tier, (int)Tier.Standard); }
        // "make a video from this picture" names a picture it already has; only an ask for both keeps the image tool.
        if (video && generate && !mixedMedia && !Has(@"\b(?:and|then)\b.{0,20}\b(?:turn|make|animate|use)\b|\bfirst\b")) generate = false;
        var mesh = Has(@"\b(which|what|best)\b.{0,30}\b(agent|model|device|computer|executor)s?\b.{0,60}\b(for|should|could|would|can|handle)\b")
            || Has(@"\b(compute mesh|peer compute|paired devices?|my (other )?(computers|devices)|mesh (nodes|status|jobs)|routing (for|of) (this|that))\b");
        if (research) browser = true;
        if (codeRun) terminal = true;
        if (Has(@"\b(?:do not|don't|never)\s+(?:use|open|run|execute|install|uninstall|reinstall)\b.{0,30}\b(?:powershell|terminal|shell|commands?|git|python)\b")) terminal = false;
        if (!explains && (terminal || Has(@"\b(?:install|reinstall|uninstall|terminal|ssh|execute|run)\b")) &&
            (PrivateRouting.RequestsGpuRender(text) || Has(@"\b(?:ssh|(?:h[12]00|a100|b200)(?:\s+nvl)?|gpu instance|vastai)\b")))
            return new(false, images, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, NoExecutor: RemoteShell);
        // A document alone needs document_create, not a shell: CodeRun offers the tool, terminal stays as the request had it.
        if (document && !routines) codeRun = true;
        if (scriptDraft && tier == Tier.Light) tier = Tier.Standard;
        if (research || reasoning) tier = Tier.Heavy;
        var github = Regex.IsMatch(Regex.Replace(text, @"https?://\S+", "", RegexOptions.IgnoreCase),
            @"\b(github|git (status|fetch|pull|push)|(?:sync|pull|push|fetch) (?:the |this |my )?(?:repo|repository|commits|changes))\b", RegexOptions.IgnoreCase);
        // "my email", "my inbox": the person's own mailbox, which needs an app connector (AgentMail is the agent's own inbox).
        var personalMail = !routines && !Has(@"\bagentmail\b") && Has(@"\b(my|our)\s+(e-?mails?|gmail|inbox|outlook|mail)\b");
        string[] apps = explains || management || routines || intents.Any(i => i.Name == "connector")
            ? [] : AppNames(text, personalMail, drive, Connectors.Catalog);
        // Reading Drive files alone needs no local project folder. Keep the local permission
        // requirement when the same task also names a local source or destination.
        if (drive && !edit && !Intents.NamesLocalPath(text))
            files = false;
        if (apps.Length > 0)
        {
            connector = true;
            tier = (Tier)Math.Max((int)tier, (int)Tier.Standard);
        }
        var communications = apps.Length == 0 && !personalMail && !drive && !routines && !management && !Has(@"\b(gmail|outlook|slack|notion|calendar|google drive|salesforce)\b") && Has(@"\b(agentmail|agentphone|emails?|inbox|sms|text message|phone call|call my|call the|send a text)\b");
        // A category with a clear leader in the 2026-12 model study (ModelCatalog.Leaders). Coding, browsing and general chat have none.
        string? lead = reasoning ? "math"
            : !generate && Has(@"\b(design|redesign|restyle|mock ?up|wireframe)\b.{0,60}\b(page|screen|ui|ux|interface|layout|website|site|app|component|dashboard)\b|\b(landing page|user interface|ui/ux)\b") ? "design"
            : Has(@"\b(twitter|tweets?|x\.com|x posts?|posts? on x|on x(?! ?axis))\b") ? "social"
            : Has(@"\b(fact.?check|is it true|true or false|debunk|verify (this|that|the|these) (claims?|statements?|facts?|quotes?))\b") ? "facts" : null;
        if (tier == Tier.Standard && (connector || browser) && apps.Length <= 1 && !research && !edit && !generate && !video &&
            !terminal && !routines && !download && !desktop && !seo && !files && !document && !images && TaskFit.Lookup(text))
            tier = Tier.Light;
        var inspectPhotos = connector && !generate && !routines &&
            Has(@"\b(open|inspect|view|verify|confirm|look at|review|check)\b.{0,65}\b(photos?|images?|pictures?)\b") &&
            !Has(@"\b(metadata only|filenames? only|count only|do not open|don't open)\b");
        var own = OwnWords(text);
        bool Own(string pattern) => Regex.IsMatch(own, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return new(browser || target != ToolTarget.Embedded, images || desktop || inspectPhotos, files, terminal, generate, routines, edit, tier, target, (contextChars + 3) / 4, connector && !management && !communications,
            !explains, desktop,
            management, github, communications, download, ModelCatalog.Explicit().IsMatch(text), false, research, codeRun, speech, noExecutor, mesh, !routines && intents.Any(i => i.Skill),
            apps.FirstOrDefault(), lead)
            // Live-world questions the Gods Eye View tools answer (aircraft, ships, satellites, fires, quakes, traffic) and anything put on its globe.
            { Blender = blender, Document = export && !routines && !edit, Subject = scriptDraft ? "writing" : TaskFit.Subject(text), RequiredApps = apps, VideoGeneration = video, Seo = seo, Brain = brain && !routines,
              // Only starting or closing one app: no screen or mouse needed.
              AppOnly = !browser && !connector && Regex.IsMatch(prompt, @"^\s*(please |can you |could you )?(open|launch|start|close|quit) (the |up |my )?[\w+.-]+( [\w+.-]+){0,2}[.!?]*\s*$", RegexOptions.IgnoreCase) && !Regex.IsMatch(prompt, @"\b(and|then|in|on|my (screen|desktop|computer|pc))\b", RegexOptions.IgnoreCase),
              // AgentDeck's own settings, named or implied: "add nexusmods to the trusted list", "turn off Jarvis", "trust nexusmods for downloads".
              Settings = Has(@"\b(agentdeck'?s?|your|my|the app'?s?)\s+(settings?|preferences)\b|\b(trusted (download )?sites?|trusted list|trust list|allow ?list)\b")
                  || Has(@"\b(un)?trust\b.{0,40}\b(sites?|domains?|downloads?|[\w-]+\.(com|org|net|io|dev|gg))\b")
                  || Has(@"\b(turn|switch) (on|off)\b.{0,40}\b(jarvis|voice|browser control|computer use|jev|auto ?skills|code mode|brain search|update notifications|chat capture)\b"),
              // "approve their downloads without my review": the person's own words switch off download cards for this one task.
              SkipDownloadReview = !Own(@"\b(don'?t|do not|never)\s+(auto\w*\s+)?(approve|accept|allow)\w*\b.{0,20}\bdownloads?\b|\b(don'?t|do not|never)\s+download\w*\b.{0,60}\bwithout\b")
                  && (Own(@"\bauto(matically|-)?\s*(approve|accept|allow)\w*\b.{0,40}\b(downloads?|files?|them|everything)\b")
                      || Own(@"\b(approve|accept|allow)\s+(all|every|any|each)\s+(of\s+)?(the\s+|their\s+|these\s+|those\s+)?downloads?\b")
                      || Own(@"\bdownload\w*\b.{0,200}\bwithout (asking|(my )?review(ing)?|(my )?approval|confirm\w*|prompting|checking with me)\b")),
              Globe = Has(@"\bgod'?s?.?eye\b|\bon the globe\b|\b(aircraft|flights?|planes?|ships?|vessels?|satellites?|wildfires?|earthquakes?|live traffic)\b.{0,80}\b(near|over|overhead|around|above|my area|right now|passing|flying)\b") };
    }
    public string Describe() => string.Join(", ", new[] { Brain ? "Second Brain search" : null, Download ? "file download" : null, Browser ? "live browser" : null, Vision ? "vision" : null, Files ? "project files" : null, Terminal ? "terminal" : null, ImageGeneration ? "image generation" : null, VideoGeneration ? "video generation" : null, Seo ? "SEO harvest" : null, Routines ? "routines" : null, Connector ? "connected apps" : null, Communications ? "agent email and phone" : null, Pdf ? "long PDF" : null, Explicit ? "uncensored model" : null, Globe ? "Gods Eye" : null,
        Research ? "deep research" : null, Settings ? "AgentDeck settings" : null, CodeRun ? "code run for data or documents" : null, Speech ? "voice audio" : null }.OfType<string>()) is { Length: > 0 } tools ? tools : "text";
}
internal sealed record WorkspaceAccess(bool Browser = false, bool Files = false, bool Terminal = false, bool ImageGeneration = false, bool Routines = false, bool PersonalBrowser = false, bool RemoteComputer = false, bool Connectors = false, bool Desktop = false);
internal sealed record CapabilityRoute(Agent Agent, LocalModel? Model, string Reason)
{
    public (Agent Agent, LocalModel? Model) Choice => (Agent, Model);
    public string Describe() => $"{(Model is { } m ? m.Name + " · " + m.Device + (UsagePreference.Price(m) is { } price ? " · " + price : "") : Agent switch { Agent.Gemini => "Gemini CLI", Agent.Grok => "Grok Build", _ => Agent + " · subscription" })} · {Reason}";
}

internal static class CapabilityRouter
{
    // A saved agent's tool-capable provider runs its own browser and app work.
    // Keep automatic selection for unavailable providers and explicit routing modes.
    internal static Settings ForSavedTools(Settings settings, Roster roster, TaskNeeds needs, string? thinker)
    {
        if (!(needs.Browser || needs.Connector) || needs.Explicit ||
            settings.Mode is "Manual assignment" or "GPT only" or "Claude only" or "Local-first" or "Subscription-saving")
            return settings;
        return Thinker.Parse(thinker)?.Agent switch
        {
            Agent.Claude when roster.Claude && !settings.ClaudePaused && !needs.Vision && !needs.Pdf && settings.ClaudeCreditsOff
                => settings with { Mode = "Claude only" },
            Agent.Codex when roster.Codex && !settings.CodexPaused => settings with { Mode = "GPT only" },
            _ => settings
        };
    }

    // Explicit single-model agents retain the chosen model. The roster already enforces turn privacy/device policy.
    internal static LocalModel ResolvePinnedModel(Settings settings, Roster roster, TaskNeeds needs, string name)
    {
        if (settings.Mode is "GPT only" or "Claude only")
            throw new InvalidOperationException($"The selected model conflicts with {settings.Mode} mode. Nothing was sent.");
        var exact = roster.Models.Where(m => m.Id == name || m.Label == name).ToArray();
        var matches = exact.Length > 0 ? exact : roster.Models.Where(m => m.Name == name).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"Selected model {name} is unavailable or ambiguous on the allowed devices. Nothing was sent.");
        var pinned = matches[0];
        if (Exclusion(pinned, settings, needs) is { } reason)
            throw new InvalidOperationException($"Selected model {pinned.Label} cannot take this request ({reason}). No substitute was used.");
        return pinned;
    }

    public static CapabilityRoute Select(Settings settings, Roster roster, TaskNeeds needs, WorkspaceAccess access, IReadOnlyList<Assignment> history, DateTimeOffset now, bool explicitPick = false)
    {
        CheckAccess(needs, access);
        if (!explicitPick && settings.Mode != "Manual assignment") roster = UsagePreference.ForAuto(settings, roster);
        return SelectEligible(settings, roster, needs, history, now, explicitPick);
    }
    internal static void CheckAccess(TaskNeeds needs, WorkspaceAccess access)
    {
        if (needs.BlockedShell is { } reason) throw new InvalidOperationException(reason);
        if (needs.NoExecutor is { } kind) throw new InvalidOperationException($"No {kind} tool is connected yet. Open the Store (bag icon, top bar) and connect a {kind} app such as Runway or fal.ai, then ask again. Images, voice audio, research, data analysis and documents work now.");
        if (needs.Desktop && !access.Desktop) throw new InvalidOperationException("Computer use is off. Turn it on in Settings, Computer and browser, to let agents use apps on this PC.");
        if (needs.Browser && !access.Browser) throw new InvalidOperationException("Enable browser tools in Settings to perform this live research task.");
        if (needs.Target == ToolTarget.PersonalBrowser && !access.PersonalBrowser) throw new InvalidOperationException("Enable access to your browser in Settings. Your browser will ask before connecting.");
        if (needs.Target == ToolTarget.RemoteComputer && !access.RemoteComputer) throw new InvalidOperationException("Pair a remote device and obtain its browser/computer-control permission in Settings.");
        if (needs.Files && !access.Files) throw new InvalidOperationException("Choose a project folder before reading or editing its files.");
        if (needs.Terminal && !access.Terminal) throw new InvalidOperationException("Terminal tools are not enabled for this task.");
        if (needs.ImageGeneration && !access.ImageGeneration) throw new InvalidOperationException("Sign in to Codex to make images on your ChatGPT plan, or set up an image provider in Settings, Devices and sharing. A chat set to local models only needs a provider on this PC.");
        if (needs.Routines && !access.Routines) throw new InvalidOperationException("Routine tools are unavailable in this workspace.");
        // Signed in to AgentDeck: the agent raises a Connect card (app_connect) instead of failing.
        if (needs.Connector && Cloud.Session is null && !Connectors.Personal)
            foreach (var app in needs.RequiredApps)
                if (!Connectors.Covers(app)) throw new AppNotConnectedException(app);
        if (needs.Connector && !access.Connectors) throw new InvalidOperationException("Connect the required app in Connectors before requesting actions in that app.");
    }
    /// <summary>Why this model cannot take this task, or null when it can. The single list of hard limits.</summary>
    internal static string? Exclusion(LocalModel m, Settings settings, TaskNeeds needs) =>
        settings.LocalPaused && m.Source != Venice.Source ? "local models are paused"
        : settings.OffModels?.Contains(m.Id) == true || settings.OffModels?.Contains(m.Name) == true ? "turned off in Settings"
        : needs.Explicit && !ModelCatalog.Uncensored(m.Name) ? "filtered model; explicit requests go to an uncensored one"
        : needs.Pdf ? "long PDFs go to Codex, which opens the extracted text itself"
        : !m.Completion ? "cannot chat"
        : needs.Connector && !needs.NativeMail ? "connected apps need Codex or Claude"
        : needs.Globe ? "Gods Eye tools need Codex or Claude"
        : needs.Vision && !m.Vision ? "cannot read images"
        : needs.Tools && !m.Capabilities.Contains("tools") ? "missing execution tools"
        : (m.ContextTokens == 0 ? 8192 : m.ContextTokens) < needs.ContextTokens + 2048 ? "context too small for this task"
        : null;

    /// <summary>Every executor and why it was left out, for the routing inspector.</summary>
    internal static IEnumerable<(string Name, string? Excluded)> Consider(Settings settings, Roster roster, TaskNeeds needs, DateTimeOffset now)
    {
        yield return ("Codex", !roster.Codex ? "not signed in or not available" : settings.CodexPaused ? "paused in Settings" : needs.Explicit ? "filtered model" : null);
        yield return ("Claude", !roster.Claude ? "not signed in or not available" : settings.ClaudePaused ? "paused in Settings" : needs.Vision ? "this adapter takes text only"
            : needs.Explicit ? "filtered model" : needs.Pdf ? "no file tools to open the PDF text" : null);
        yield return ("Gemini CLI", !roster.Gemini ? "not installed or not signed in" : !ReadOnlyTask(needs) ? "read-only: no AgentDeck tools or images" : null);
        yield return ("Grok Build", !roster.Grok ? "not installed or not signed in" : !ReadOnlyTask(needs) && !GrokCanTool(settings, needs)
            ? (settings.GrokTools ? "no images, PDFs, connected apps or uncensored work" : "read-only: turn on Grok tools in Settings") : null);
        foreach (var m in roster.Models)
            yield return (m.Label, Exclusion(m, settings, needs) ?? (RouteStats.Current.Rested(m.Id, needs.Primary, now) ? "rested: failed this kind of task 3 times this week" : null));
    }

    /// <summary>Gemini CLI and Grok Build run read-only with their own web search: text questions only, no AgentDeck tools or images.</summary>
    /// <summary>Grok Build with AgentDeck's tools (Settings toggle): tool work on this PC only, never images, vision, PDFs, connectors, the globe or uncensored work.</summary>
    internal static bool GrokCanTool(Settings s, TaskNeeds n) => s.GrokTools && n.Tools && n.Target != ToolTarget.RemoteComputer && !n.Globe && !n.ImageGeneration && !n.Vision && !n.Pdf && !n.Explicit && !n.Connector;

    internal static bool ReadOnlyTask(TaskNeeds needs) => !needs.Vision && !needs.Explicit && !needs.Pdf && needs.Target == ToolTarget.Embedded && !(needs with { Browser = false }).Tools;

    /// <summary>The category leader from the model study when one is available and able, else null (balanced routing decides).</summary>
    internal static CapabilityRoute? Lead(Settings settings, Roster roster, TaskNeeds needs)
    {
        if (needs.Lead is not { } category || !ModelCatalog.Leaders.TryGetValue(category, out var lead)) return null;
        foreach (var agent in lead.Order)
            if (agent switch
            {
                Agent.Codex => roster.Codex && !settings.CodexPaused && !needs.Explicit,
                Agent.Claude => roster.Claude && !settings.ClaudePaused && settings.ClaudeCreditsOff && !needs.Vision && !needs.Explicit && !needs.Pdf,
                Agent.Gemini => roster.Gemini && ReadOnlyTask(needs),
                Agent.Grok => roster.Grok && (ReadOnlyTask(needs) || GrokCanTool(settings, needs)),
                _ => false,
            })
                return new(agent, null, $"{needs.Describe()}; {category} leader: {lead.Why}");
        return null;
    }

    /// <summary>Drops this PC's unloaded models that will not fit in the GPU memory free right now, when anything else can take the task.</summary>
    internal static bool UsesThisGpu(LocalModel model) => model.Device == "This computer" ||
        model.Server is { Key: null } server && server.Base.IsLoopback;

    internal static Roster RefreshOllama(Roster roster, string[] loaded) => roster with
    {
        Models = roster.Models.Select(m => m.Source == "local" && m.ViaOllama
            ? m with { Loaded = loaded.Contains(m.Name, StringComparer.OrdinalIgnoreCase) || OllamaClient.HeldByAlias(m.Name, loaded) }
            : m).ToArray()
    };

    // The warm llama-server's weights are already in VRAM, so its model must not be counted as a cold load.
    internal static Roster RefreshGguf(Roster roster, string? warm) => roster with
    {
        Models = roster.Models.Select(m => m.GgufPath is { } path
            ? m with { Loaded = string.Equals(Path.GetFullPath(path), warm, StringComparison.OrdinalIgnoreCase) }
            : m).ToArray()
    };

    // A short text turn does not need the saved tool bridge's full-size weights.
    // Filter only automatic choices. Keep explicit models, tools and advanced tasks on the usual route.
    internal static LocalModel? SmallText(Settings settings, Roster roster, TaskNeeds needs, double freeGb)
    {
        if (needs.Tools || needs.Vision || needs.Explicit || needs.Pdf || needs.Research || needs.CodeRun ||
            needs.Edits || needs.Tier == Tier.Heavy || needs.ContextTokens > 14000) return null;
        return roster.Models.Where(m => m.Source == "local" && m.ViaOllama && m.Bytes is > 0 and <= 5368709120L &&
                m.Parameters >= 3 && ModelCatalog.RentalGb(m.Name) == 0 && Exclusion(m, settings, needs) == null &&
                !RouteStats.Current.Rested(m.Id, needs.Primary, DateTimeOffset.Now) &&
                (m.Loaded || OllamaClient.ContextCeiling(m, freeGb) >= needs.ContextTokens + 1536))
            .OrderByDescending(m => m.Loaded).ThenByDescending(ModelCatalog.Score).FirstOrDefault();
    }

    internal static Roster FitsGpu(Roster roster, double freeVramGb, bool cloud)
    {
        if (freeVramGb < 0) return roster; // no reading (CPU-only or non-NVIDIA): leave the choice alone
        var fits = roster.Models.Where(m => !UsesThisGpu(m) || m.Loaded || m.Bytes == 0 || m.Bytes / 1073741824d + 1.5 <= freeVramGb).ToArray();
        return cloud || fits.Any(m => m.Completion) ? roster with { Models = fits } : roster;
    }

    /// <summary>Codex or Claude can really take this task, by the same limits the router applies.</summary>
    internal static bool PlanReady(Settings s, Roster r, TaskNeeds n) => !n.Explicit &&
        (r.Codex && !s.CodexPaused || r.Claude && !s.ClaudePaused && s.ClaudeCreditsOff && !n.Vision && !n.Pdf);

    /// <summary>After a context overflow only a bigger window is worth a try. Ollama on this PC never gets more than 32K.</summary>
    internal static LocalModel[] LargerWindow(IEnumerable<LocalModel> models, LocalModel failed)
    {
        static int Window(LocalModel m) => m.ContextTokens == 0 ? 8192 : m.Source == "local" ? Math.Min(m.ContextTokens, 32768) : m.ContextTokens;
        return models.Where(m => Window(m) > Window(failed)).ToArray();
    }

    private static CapabilityRoute SelectEligible(Settings settings, Roster roster, TaskNeeds needs, IReadOnlyList<Assignment> history, DateTimeOffset now, bool explicitPick)
    {
        // Hard limits first: anything that cannot do the task is out before cost or speed is looked at.
        var able = roster.Models.Where(m => Exclusion(m, settings, needs) is null).ToArray();
        var stats = RouteStats.Current;
        // A model that keeps failing this kind of task sits out while something else can take it.
        var steady = able.Where(m => !stats.Rested(m.Id, needs.Primary, now)).ToArray();
        var local = steady.Length > 0 || roster.Codex && !settings.CodexPaused ? steady : able;
        // Quality first, then cost (VRAM GB on this PC; another machine's memory costs this PC nothing), then speed (latency, already-loaded),
        // with a nudge for what has proven itself here. So a rented or borrowed GPU wins over the same model squeezed onto this PC.
        double QualityFirst(LocalModel m) => ModelCatalog.Score(m) - (m.Source != "local" ? 0 : m.Bytes > 0 ? m.Bytes / 1073741824d : 8) * 0.5 - m.LatencyMs / 2000d + (m.Loaded ? 1 : 0) + stats.Score(m.Id, needs.Primary, now) * 4;
        var qualified = needs.Tier == Tier.Heavy ? local.Where(m => m.Parameters >= 20 || m.Parameters == 0).ToArray() : local;
        // Tool work needs a model that actually calls tools: below about 7B they tend to describe the action instead, so prefer larger ones.
        // Multi-step browsing (search, pick the link, click, verify) is still unreliable below about 9B.
        // With Codex or Claude on, tool work skips small local models altogether: they are slow at it and tend to ask instead of act.
        var cloud = PlanReady(settings, roster, needs) && settings.Mode is not ("Local-first" or "Subscription-saving" or "Manual assignment");
        // Below ~7B models tend to describe an action instead of doing it, and browsing is unreliable below ~9B, so auto-routing prefers
        // larger ones. It is a preference, not a capability wall (4B models do call tools, verified by probe): in Local-first or a manual
        // pick, honor the user's model with no floor so a small local model actually runs. Cloud still wins by quality ranking elsewhere.
        var autoFloor = settings.Mode is not ("Local-first" or "Manual assignment");
        var minimum = autoFloor ? (needs.Browser ? 8.5 : 7) : 0;
        var capable = needs.Tools || needs.Browser ? qualified.Where(m => m.Parameters == 0 || m.Parameters >= minimum || TaskFit.ProvenTool(m, needs, stats, now)).DefaultIfEmpty().Where(m => m is not null).Cast<LocalModel>().ToArray() : qualified;
        if (capable.Length == 0 && !((needs.Tools || needs.Browser) && cloud)) capable = qualified;
        bool Quick(LocalModel m) => !UsesThisGpu(m) || m.Loaded || (m.Parameters > 0 || m.Bytes > 0) && m.Parameters < 20 && m.Bytes < 16L * 1024 * 1024 * 1024;
        // When Auto chooses, a free model that can do the task always beats a paid API, and paid ones compete on price.
        var byPrice = !explicitPick && settings.Mode is not ("Quality-first" or "Manual assignment");
        if (byPrice && capable.Any(m => !UsagePreference.PaidApi(m)))
        {
            local = local.Where(m => !UsagePreference.PaidApi(m)).ToArray();
            capable = capable.Where(m => !UsagePreference.PaidApi(m)).ToArray();
        }
        LocalModel? Best(IEnumerable<LocalModel> from, Func<LocalModel, double> score)
        {
            var ranked = from.OrderByDescending(score).ToArray();
            return byPrice ? ranked.FirstOrDefault(m => !UsagePreference.PaidApi(m)) ?? TaskFit.Cheapest(ranked, needs.Tier) : ranked.FirstOrDefault();
        }
        if (needs.Explicit)
        {
            var routine = needs.Tier != Tier.Heavy && settings.Mode != "Quality-first";
            var pool = local.Length > 0 ? local : able;
            // Same rule as below: a paid API is available, not preferred over a free model that can do the task. A paid one always counts as quick, so without this it took routine turns from a local model that was not loaded.
            if (settings.Mode != "Quality-first" && pool.Any(m => !UsagePreference.PaidApi(m))) pool = pool.Where(m => !UsagePreference.PaidApi(m)).ToArray();
            var quick = pool.Where(Quick).ToArray();
            var best = routine && quick.Length > 0
                ? Best(quick, m => TaskFit.Score(m, needs, stats, now, false))
                : Best(pool, QualityFirst);
            return best is { } open ? new(Agent.Ollama, open, needs.Describe() + $"; uncensored model, {needs.Work} fit")
                // Going Dark prefers uncensored models; when none can do this task (vision, tools, context), another local model takes it rather than nothing.
                : needs.PreferUncensored ? SelectEligible(settings, roster, needs with { Explicit = false, PreferUncensored = false }, history, now, explicitPick)
                : throw new InvalidOperationException("No uncensored model can take this" + (roster.Models.Where(m => ModelCatalog.Uncensored(m.Name)).Select(m => Exclusion(m, settings, needs)).FirstOrDefault(r => r is not null) is { } why
                    ? $" (the uncensored ones here: {why})." : ". Install one in Ollama, for example: ollama pull huihui_ai/qwen3-abliterated:8b (it also handles browser tools)."));
        }
        if (needs.Pdf)
            return roster.Codex && !settings.CodexPaused ? new(Agent.Codex, null, needs.Describe() + "; Codex opens the extracted PDF text")
                : throw new InvalidOperationException("Long PDFs need Codex, which opens the extracted text file. Turn Codex on in Settings, or attach a shorter PDF.");
        // Don't wake a large GPU model for a routine task when a lighter route exists.
        if (needs.Tier != Tier.Heavy && settings.Mode != "Quality-first")
        {
            var quick = capable.Where(Quick).ToArray();
            // A size preference for browser agents must not force a cold start when
            // an eligible smaller worker is the only practical local route.
            if (!cloud && quick.Length == 0) quick = local.Where(Quick).ToArray();
            if (cloud || quick.Length > 0) capable = quick;
        }
        // Allowing paid APIs makes them available, not preferred over a free local model or a signed-in plan.
        if (settings.Mode != "Quality-first" && capable.Any(m => !UsagePreference.PaidApi(m)))
            capable = capable.Where(m => !UsagePreference.PaidApi(m)).ToArray();
        // A local model gets only part of a long chat and makes up the rest, so with Codex or Claude on, such a message goes to them.
        var unseen = needs.LongChat && cloud;
        var candidate = unseen ? null : Best(capable, m => TaskFit.Score(m, needs, stats, now, settings.Mode == "Quality-first"));
        var strict = settings.Mode is "GPT only" or "Claude only" or "Manual assignment";
        if (settings.Mode == "Manual assignment" && settings.ManualAgent == Agent.Ollama)
        {
            var pinned = able.FirstOrDefault(m => m.Id == settings.LocalModel || m.Name == settings.LocalModel);
            if (pinned is null) throw new InvalidOperationException("The manually selected model lacks a required capability, is disabled, or is unavailable. Choose a compatible model or Smart routing.");
            return new(Agent.Ollama, pinned, needs.Describe() + "; explicit compatible model");
        }
        if (!strict && needs.Tier != Tier.Heavy && UsagePreference.PlansAvailable(settings, roster, needs))
        {
            var plan = Coordinator.Route(settings, roster with { Models = [], Gemini = false, Grok = false }, history, needs.Vision, false, false, now);
            return new(plan.Agent, null, needs.Describe() + "; preferred signed-in plan");
        }
        // A category with a clear leader goes to it, ahead of the cheapest local model. Saving modes keep their own rules.
        if (!strict && settings.Mode is not ("Local-first" or "Subscription-saving") && Lead(settings, roster, needs) is { } led) return led;
        // Using this PC's apps means a screenshot every step: a local model's context fills in a few turns and it stops halfway, so with Codex
        // or Claude on, screen work goes to them. Local-first and Subscription-saving keep local models.
        var screenToCloud = needs.Desktop && cloud;
        // A signed-in Gemini CLI or Grok Build, within the same limits as when it leads a category.
        Agent? cli = roster.Gemini && ReadOnlyTask(needs) ? Agent.Gemini
            : roster.Grok && (ReadOnlyTask(needs) || GrokCanTool(settings, needs)) ? Agent.Grok : null;
        if (byPrice && !strict && cli is { } signedIn && candidate is not null && UsagePreference.PaidApi(candidate) && !PlanReady(settings, roster, needs))
            return new(signedIn, null, $"{needs.Describe()}; signed-in agent before a paid API");
        if (!strict && settings.Mode != "Quality-first" && candidate is not null && !screenToCloud
            && !(UsagePreference.PaidApi(candidate) && PlanReady(settings, roster, needs)) && (needs.Tier != Tier.Heavy || !roster.Codex && !roster.Claude || settings.Mode is "Local-first" or "Subscription-saving"))
            return new(Agent.Ollama, candidate, $"{needs.Describe()}; {needs.Work} fit, reliability and load cost");
        try
        {
            var chosen = Coordinator.Route(settings, roster with { Models = [] }, history, needs.Vision, false, false, now);
            return new(chosen.Agent, null, needs.Describe() + (unseen ? "; it is about more of this chat than a local model gets" : $"; {needs.Tier.ToString().ToLowerInvariant()} task or required tool capability"));
        }
        catch (InvalidOperationException) when (!strict && local.Length > 0)
        {
            var quickBackup = local.Where(Quick).ToArray();
            if (needs.Tier != Tier.Heavy && settings.Mode != "Quality-first" && quickBackup.Length > 0)
                candidate ??= Best(quickBackup, m => TaskFit.Score(m, needs, stats, now, false));
            candidate ??= Best(local, QualityFirst);
            return new(Agent.Ollama, candidate, $"{needs.Describe()}; best eligible available model, quality review recommended");
        }
        // Nothing else can take it: a signed-in Gemini CLI or Grok Build does.
        catch (InvalidOperationException) when (!strict && cli is { } only)
        {
            return new(only, null, $"{needs.Describe()}; the only signed-in agent that can take it");
        }
    }
}

/// <summary>A message needs an app no connection covers. The chat shows that app's Connect card and sends the message once it is connected.</summary>
internal sealed class AppNotConnectedException(string app)
    : InvalidOperationException($"Your {app} needs its connector. Connect {app} in the card in the chat, open Connect apps (top bar) or turn on Composio in Connectors.")
{
    public string App { get; } = app;
}
