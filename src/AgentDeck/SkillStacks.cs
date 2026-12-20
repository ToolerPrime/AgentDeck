namespace AgentDeck;

// A stack is a ready-made kit for one kind of work: the skills it pulls in (matched by name), the connectors it wants,
// and the role an agent built from it starts with. Skills are matched against what is installed on this PC.
// A stack the user saved lists its skill files in Paths instead of matching by keyword.
internal sealed record SkillStack(string Name, string Blurb, string[] Keywords, string[] Connectors, string Role, string[]? Paths = null)
{
    public Capability[] Match(IEnumerable<Capability> skills) => skills
        .Where(s => s.Portable && (Paths is null ? Keywords.Any(k => s.Name.Contains(k, StringComparison.OrdinalIgnoreCase)) : Paths.Contains(s.Path, StringComparer.OrdinalIgnoreCase)))
        .DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public static readonly SkillStack[] All =
    [
        new("Coding", "Write, review and ship code with tests and clean diffs.",
            ["ponytail", "code-review", "test-driven", "systematic-debugging", "git-workflow", "verification", "simplify", "coding-standards", "backend", "api-design"],
            ["composio"], "Software engineer. Reads the code first, makes the smallest change that works, tests it, and explains what changed."),
        new("Frontend and design", "Polished interfaces, design systems and UI reviews.",
            ["impeccable", "taste", "design", "frontend", "ui-ux", "web-design-guidelines", "minimalist", "make-interfaces", "emil", "accessibility", "playwright"],
            ["composio"], "Product designer and frontend engineer. Builds interfaces that feel finished and checks them in a real browser."),
        new("Marketing and content", "Posts, ads, emails and campaigns in your voice.",
            ["content", "marketing", "brand", "social", "humanizer", "article", "crosspost", "email", "carousel", "copy"],
            ["composio", "agentmail"], "Marketing lead. Writes in the brand's voice, plans campaigns and drafts posts, ads and emails ready to ship."),
        new("Video and motion", "Edit, caption and animate video from code.",
            ["video", "remotion", "hyperframes", "motion", "captions", "gsap", "sfx", "footage", "shotcraft"],
            [], "Video editor. Analyze attached references with REA Video. Cuts, captions and animates videos, and checks every render before handing it over."),
        new("SEO and search", "Searchlight: rankings, audits, schema and AI search (AEO) visibility.",
            ["seo", "aeo", "geo", "schema", "sitemap", "backlink", "serp", "firecrawl", "scrapling", "dataforseo", "ai-seo", "local", "maps", "programmatic", "technical", "content", "cluster", "sxo"],
            ["composio"], "Searchlight, SEO and AEO strategist. Harvests before giving opinions: seo_harvest for keyword ideas, SERPs, People also ask, rank checks and on-page audits, " +
            "and its Google AI Overview capture for answer-engine visibility; the browser to check ChatGPT and Perplexity citations. Cites every URL with the date, never invents a ranking, " +
            "and fixes the highest-impact items first. Uses scrapling from the terminal only when a site blocks the plain fetch, and never bypasses a CAPTCHA."),
        new("Research", "Deep research with sources, notes and summaries.",
            ["research", "deep-research", "search", "scrap", "firecrawl", "market", "osint", "youtube", "watch"],
            [], "Researcher. Finds primary sources, checks claims, and writes short answers with links."),
        new("Sales and outreach", "Leads, outreach sequences and follow-ups.",
            ["lead", "outreach", "sales", "investor", "offer", "pricing", "email-ops", "messages"],
            ["composio", "agentmail", "agentphone"], "Sales rep. Finds the right people, writes short personal outreach and follows up until there is an answer."),
        new("Docs and data", "Spreadsheets, PDFs, decks and documents.",
            ["xlsx", "docx", "pdf", "pptx", "deck", "markitdown", "dataviz", "dashboard", "spreadsheet", "doc"],
            ["composio"], "Analyst. Turns files and numbers into clean documents, sheets, decks and charts."),
        new("Personal assistant", "Calendar, inbox, notes and errands.",
            ["calendar", "email", "obsidian", "notion", "google-workspace", "morning", "recap", "task"],
            ["composio", "agentmail"], "Personal assistant. Keeps the calendar, inbox and notes in order and asks before sending anything.")
    ];
}
