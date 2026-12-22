using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>One thing in the Store. Count is lifetime downloads (skills) or monthly uses (connectors); 0 when the source has none.</summary>
internal sealed record StoreItem(string Kind, string Id, string Name, string Publisher, string Summary, long Count, string Category, string[] Tags,
    string? Icon = null, string? McpUrl = null, bool Official = false, DateTimeOffset Created = default, string? Page = null, string? Details = null);

/// <summary>An industry or job kit: skills found by search, connectors from the Store, and the role an agent built from it starts with.</summary>
internal sealed record StorePack(string Name, string Industry, string Blurb, string[] SkillSearches, string[] Connectors, string Role);

// Skills come from ClawHub (public catalog with download counts; Hermes installs from it too). Connectors are the official
// media servers pinned first, then popular official app servers, plus the official MCP registry for search and Newest.
internal static partial class StoreCatalog
{
    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(25), DefaultRequestHeaders = { { "User-Agent", "AgentDeck" } } };
    internal static readonly string[] SkillPeriods = ["All time", "Trending now", "Top rated", "Newest"];
    internal static readonly string[] ConnectorPeriods = ["Most used", "Newest"];

    // Verified in the official MCP registry (registry.modelcontextprotocol.io), 2026-12-11. All sign in in the browser.
    internal static readonly StoreItem[] Create =
    [
        new("connector", "runway", "Runway", "Runway (official)", "Generate and edit video, images, audio and 3D.", 0, "creative", ["Video", "3D", "Image editing"], null, "https://mcp.runwayml.com/mcp", true, Page: "https://runwayml.com"),
        new("connector", "fal", "fal.ai", "fal (official)", "Images, video, audio and 3D from hundreds of models, with editing and upscaling.", 0, "creative", ["Video", "3D", "Image editing", "Music"],
            "https://avatars.githubusercontent.com/u/74778219?s=400&v=4", "https://mcp.fal.ai/mcp-relay", true, Page: "https://fal.ai/mcp"),
        new("connector", "elevenlabs", "ElevenLabs", "ElevenLabs (official)", "Speech, music, sound effects and voice agents.", 0, "creative", ["Music", "Voice", "Transcription"], null, "https://api.us.elevenlabs.io/v1/mcp", true, Page: "https://elevenlabs.io/mcp"),
        new("connector", "assemblyai", "AssemblyAI", "AssemblyAI (official)", "Transcribe, summarize and analyze audio and video.", 0, "creative", ["Transcription"], null, "https://mcp.assemblyai.com/mcp", true, Page: "https://www.assemblyai.com/docs/mcp-server"),
        // Checked 2026-12-19: both answer MCP with 401 and publish OAuth protected-resource metadata, so they sign in in the browser.
        new("connector", "higgsfield", "Higgsfield", "Higgsfield (official)", "Video and images from Kling, Seedance, Veo, Wan and more, plus ads, motion presets and the editing room.", 0, "creative", ["Video", "Image editing"],
            null, "https://mcp.higgsfield.ai/mcp", true, Page: "https://higgsfield.ai/mcp"),
        new("connector", "dataforseo", "DataForSEO", "DataForSEO (official)", "Live Google and Bing results, keyword volumes, backlinks and on-page audits. Billed per request on your DataForSEO account.", 0, "research", ["SEO"],
            null, "https://mcp.dataforseo.com/mcp", true, Page: "https://dataforseo.com/model-context-protocol"),
        new("connector", "photoroom", "Photoroom", "usefulapi (third party)", "Remove backgrounds and edit product photos.", 0, "creative", ["Image editing"], null, "https://photoroom.usefulapi.io/mcp", Page: "https://usefulapi.io/photoroom/"),
    ];

    // Composer suggestions are local. Never send a draft or a private skill name to the marketplace.
    internal static string? SuggestPack(string prompt)
    {
        if (prompt.Length < 3) return null;
        var text = prompt[..Math.Min(prompt.Length, 500)];
        bool Has(string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (Has(@"\b(rea[ -]?video|video production|reference video|shot breakdown)\b")) return "Video production";
        if (Has(@"\b(compr|home pros|clozr|buyr)\b") && Has(@"\b(video|reel|demo|content|ad|thumbnail|explainer)s?\b")) return "Compr content";
        if (Has(@"\b(seo|aeo|serp|backlinks?|search console|ai citations?)\b")) return "Searchlight";
        if (Has(@"\b(elevenlabs|voice agents?|voiceovers?|text.to.speech|transcrib\w*)\b")) return "Voice studio";
        if (Has(@"\b(video|thumbnail|reel|comfyui)s?\b")) return "Content creator";
        if (Has(@"\b(marketing|campaign|advertising|social media)\b")) return "Marketing agency";
        if (Has(@"\b(comps|underwrite|real estate)\b")) return "Real estate investor";
        if (Has(@"\b(pull request|refactor|debug|github)\b")) return "Software team";
        return Has(@"\b(deep research|literature review)\b") ? "Research analyst" : null;
    }

    internal static Capability[] PackSkills(StorePack pack, IEnumerable<Capability> skills) =>
        pack.SkillSearches.Select(q => q.Replace(' ', '-')).Select(q => skills.Where(s => s.Portable && s.Path.Length > 0 &&
            (s.Name.Equals(q, StringComparison.OrdinalIgnoreCase) || s.Name.StartsWith(q + "-", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => s.Name.Equals(q, StringComparison.OrdinalIgnoreCase)).ThenByDescending(s => s.Ecosystem == "Second Brain")
            .FirstOrDefault()).OfType<Capability>().DistinctBy(s => s.Name).ToArray();

    internal static readonly StorePack[] Packs =
    [
        new("Searchlight", "SEO and AEO", "Audit rankings, citations and schema. DataForSEO is optional and billed per request.",
            ["seo-audit", "aeo", "schema"], ["dataforseo", "composio"], SkillStack.All.First(s => s.Name == "SEO and search").Role),
        new("Voice studio", "Voice", "Local speech and transcription first. Connect ElevenLabs for hosted voice agents.",
            ["text-to-speech", "transcription", "voice agent"], ["elevenlabs"],
            "Use local speech and transcription tools first. Use ElevenLabs only when requested or approved for a hosted voice task."),
        new("Video production", "Media", "Analyze a local reference with REA Video, plan original shots and edit with Remotion.",
            ["rea-video", "remotion-video-creation", "video-editing", "video-shotcraft"], ["elevenlabs", "higgsfield"],
            "Use REA Video on attached references. Ask for an MP4 if missing. Use original assets and local tools first. Ask before paid renders."),
        new("Compr content", "Media", "Product demos, reels and explainers. Use local ComfyUI and speech first.",
            ["compr-content", "rea-video", "remotion-video-creation", "video-editing"], ["elevenlabs", "higgsfield"],
            "Create Compr and Home Pros content. Use local speech and ComfyUI for images and video first. Ask before using a paid service."),
        new("Real estate investor", "Real estate", "Comps, deal analysis, seller outreach, contracts and follow-ups.", ["real estate", "property", "contract", "crm", "lead"], ["composio"],
            "Acquisitions assistant. Pulls comps, runs the numbers, drafts seller messages and keeps every lead followed up."),
        new("Marketing agency", "Marketing", "Campaigns, ads, social posts, SEO and reporting.", ["marketing", "seo", "social media", "copywriting", "ads"], ["runway", "elevenlabs", "dataforseo", "higgsfield", "composio"],
            "Marketing lead. Plans campaigns, writes in the brand voice and ships posts, ads and reports."),
        new("Content creator", "Media", "Video, voiceover, thumbnails, captions and posting.", ["video", "youtube", "thumbnail", "captions", "music"], ["runway", "higgsfield", "fal", "elevenlabs", "assemblyai"],
            "Creator's producer. Scripts, records voiceovers, cuts video, makes thumbnails and captions, and schedules posts."),
        new("E-commerce store", "Retail", "Product photos, listings, support replies and inventory.", ["shopify", "ecommerce", "product", "customer support", "inventory"], ["photoroom", "fal", "composio"],
            "Store manager. Writes listings, cleans product photos, answers customers and watches stock."),
        new("Software team", "Technology", "Code review, tests, GitHub, docs and releases.", ["github", "code review", "testing", "documentation", "debug"], [],
            "Software engineer. Reads the code first, makes the smallest change that works and tests it."),
        new("Sales team", "Sales", "Prospecting, outreach sequences, CRM updates and call notes.", ["sales", "prospecting", "outreach", "crm", "email"], ["composio", "assemblyai"],
            "Sales rep. Finds the right people, writes short personal outreach and logs every touch."),
        new("Legal and contracts", "Legal", "Contract review, clause checks, NDAs and summaries.", ["contract", "legal", "nda", "compliance", "pdf"], ["composio"],
            "Legal assistant. Reviews contracts against the playbook and flags what needs a lawyer."),
        new("Finance and bookkeeping", "Finance", "Invoices, expenses, reconciliations and reports.", ["finance", "invoice", "accounting", "spreadsheet", "expense"], ["composio"],
            "Bookkeeper. Keeps invoices, expenses and reports tidy and asks before moving money."),
        new("Research analyst", "Research", "Deep research, sources, summaries and briefs.", ["research", "search", "summarize", "arxiv", "news"], [],
            "Researcher. Finds primary sources, checks claims and writes short briefs with links."),
        new("Podcast and video studio", "Media", "Transcripts, show notes, clips, music beds and dubbing.", ["podcast", "transcription", "audio", "video editing", "music"], ["assemblyai", "elevenlabs", "runway"],
            "Studio producer. Transcribes episodes, writes show notes, cuts clips and adds music and voice."),
        new("3D and game art", "Games", "3D models, textures, concept art and asset cleanup.", ["3d", "blender", "texture", "game", "concept art"], ["fal", "runway"],
            "Technical artist. Turns ideas into 3D assets, textures and concept art ready for the engine."),
        new("Customer support", "Service", "Inbox triage, help-desk replies, FAQs and escalations.", ["customer support", "helpdesk", "faq", "email", "ticket"], ["composio"],
            "Support lead. Answers customers fast and kindly and escalates what needs a person."),
    ];

    [GeneratedRegex(@"\b(music|song|beat|jingle|soundtrack|suno)\b", RegexOptions.IgnoreCase)] private static partial Regex MusicWords();
    [GeneratedRegex(@"\b(video|reel|clip|animation|youtube|tiktok|runway|veo|sora|higgsfield|kling)\b", RegexOptions.IgnoreCase)] private static partial Regex VideoWords();
    [GeneratedRegex(@"\b(3d|mesh|blender|gltf|glb|meshy|tripo)\b", RegexOptions.IgnoreCase)] private static partial Regex ThreeDWords();
    [GeneratedRegex(@"\b(image edit\w*|photo edit\w*|background removal|remove background|inpaint\w*|upscal\w*|retouch\w*|photoshop)\b", RegexOptions.IgnoreCase)] private static partial Regex EditWords();
    [GeneratedRegex(@"\b(transcri\w*|speech.to.text|whisper|subtitles?|captions?)\b", RegexOptions.IgnoreCase)] private static partial Regex TranscribeWords();
    [GeneratedRegex(@"\b(text.to.speech|tts|voice ?over|elevenlabs)\b", RegexOptions.IgnoreCase)] private static partial Regex VoiceWords();
    [GeneratedRegex(@"\b(image|images|picture|illustration|logo|thumbnail|flux|midjourney|stable diffusion)\b", RegexOptions.IgnoreCase)] private static partial Regex ImageWords();

    internal static readonly string[] MediaTags = ["Music", "Video", "3D", "Image editing", "Transcription"];

    internal static string[] TagsFor(string text) => new[]
    {
        MusicWords().IsMatch(text) ? "Music" : null, VideoWords().IsMatch(text) ? "Video" : null, ThreeDWords().IsMatch(text) ? "3D" : null,
        EditWords().IsMatch(text) ? "Image editing" : null, TranscribeWords().IsMatch(text) ? "Transcription" : null,
        VoiceWords().IsMatch(text) ? "Voice" : null, ImageWords().IsMatch(text) ? "Image" : null,
    }.OfType<string>().ToArray();

    private static long Long(this JsonElement node) => node.ValueKind == JsonValueKind.Number && node.TryGetInt64(out var v) ? v : 0;

    private static async Task<JsonElement> Get(string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{new Uri(url).Host} answered {(int)response.StatusCode}.");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct), new JsonDocumentOptions { AllowTrailingCommas = true }).RootElement.Clone();
    }

    private static StoreItem Skill(JsonElement s)
    {
        var owner = s.Str("ownerHandle") ?? s.Get("owner").Str("handle") ?? "";
        var slug = s.Str("slug") ?? "";
        var name = s.Str("displayName") ?? slug;
        var summary = s.Str("summary") ?? "";
        var stats = s.Get("stats");
        var downloads = stats.ValueKind == JsonValueKind.Object ? stats.Get("downloads").Long() : s.Get("downloads").Long();
        var category = s.Get("categories").Items().Select(c => c.GetString()).FirstOrDefault(c => c is not null) ?? "other";
        var created = s.Get("createdAt").Long() is > 0 and var ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : default;
        var details = s.Str("description") is { Length: > 0 } d && d != summary ? d : null;
        return new("skill", owner + "/" + slug, name, owner, summary, downloads, category!, TagsFor(name + " " + slug + " " + summary), Created: created,
            Page: $"https://clawhub.ai/{owner}/skills/{slug}", Details: details);
    }

    /// <summary>The top skills for a period and category, with the best music, video, 3D, image editing and transcription skills always in the list.</summary>
    internal static async Task<StoreItem[]> SkillsAsync(string period, string category, string query, CancellationToken ct, int count = 50)
    {
        if (query.Trim().Length >= 2)
            return (await Get($"https://clawhub.ai/api/v1/search?q={Uri.EscapeDataString(query.Trim())}&limit={count}", ct)).Get("results").Items().Select(Skill).ToArray();
        var sort = period switch { "Trending now" => "trending", "Top rated" => "stars", "Newest" => "createdAt", _ => "downloads" };
        var filter = category is "" or "All" ? "" : "&category=" + Uri.EscapeDataString(category);
        var top = (await Get($"https://clawhub.ai/api/v1/skills?sort={sort}&limit={Math.Max(count, 100)}&nonSuspiciousOnly=true{filter}", ct)).Get("items").Items().Select(Skill)
            .DistinctBy(s => s.Id).Take(count).ToList();
        if (filter.Length == 0 && period != "Newest")
            foreach (var tag in MediaTags.Where(t => !top.Any(s => s.Tags.Contains(t))))
            {
                // Search ranks by relevance; take the most-downloaded real match so every creative kind has a slot.
                var found = (await Get($"https://clawhub.ai/api/v1/search?q={Uri.EscapeDataString(tag.ToLowerInvariant())}&limit=10", ct)).Get("results").Items().Select(Skill)
                    .Where(s => s.Tags.Contains(tag)).OrderByDescending(s => s.Count).FirstOrDefault();
                if (found is not null) { if (top.Count >= count) top.RemoveAt(top.Count - 1); top.Add(found); }
            }
        return [.. top];
    }

    // Popular official hosted MCP servers, most used first. Smithery's API, the old source, shut down on 2026-10-31.
    // Each address answered an MCP initialize on 2026-12-17: an OAuth sign-in challenge, or open (Context7, Exa, Hugging Face, DeepWiki, Cloudflare docs).
    internal static readonly StoreItem[] Popular = Official(
        ("Notion", "Search, read and write pages and databases.", "https://mcp.notion.com/mcp", "https://www.notion.com"),
        ("Linear", "Find, create and update issues and projects.", "https://mcp.linear.app/mcp", "https://linear.app"),
        ("Slack", "Search and send messages in your workspace.", "https://mcp.slack.com/mcp", "https://slack.com"),
        ("Atlassian", "Jira issues and Confluence pages.", "https://mcp.atlassian.com/v1/mcp", "https://www.atlassian.com"),
        ("Figma", "Read designs, components and variables.", "https://mcp.figma.com/mcp", "https://www.figma.com"),
        ("Canva", "Create and edit designs.", "https://mcp.canva.com/mcp", "https://www.canva.com"),
        ("HubSpot", "Contacts, companies and deals in your CRM.", "https://mcp.hubspot.com/", "https://www.hubspot.com"),
        ("Stripe", "Customers, payments, invoices and docs.", "https://mcp.stripe.com", "https://stripe.com"),
        ("Supabase", "Databases, SQL, edge functions and logs.", "https://mcp.supabase.com/mcp", "https://supabase.com"),
        ("Asana", "Tasks, projects and goals.", "https://mcp.asana.com/v2/mcp", "https://asana.com"),
        ("monday.com", "Boards, items and updates.", "https://mcp.monday.com/mcp", "https://monday.com"),
        ("Sentry", "Errors, issues and releases.", "https://mcp.sentry.dev/mcp", "https://sentry.io"),
        ("Vercel", "Projects, deployments and logs.", "https://mcp.vercel.com", "https://vercel.com"),
        ("Airtable", "Read and write bases and records.", "https://mcp.airtable.com/mcp", "https://airtable.com"),
        ("Context7", "Current docs for libraries and frameworks.", "https://mcp.context7.com/mcp", "https://context7.com"),
        ("Hugging Face", "Search models, datasets and Spaces.", "https://huggingface.co/mcp", "https://huggingface.co"),
        ("Exa", "Web search built for agents.", "https://mcp.exa.ai/mcp", "https://exa.ai"),
        ("DeepWiki", "Ask questions about any public GitHub repository.", "https://mcp.deepwiki.com/mcp", "https://deepwiki.com"),
        ("Cloudflare Docs", "Search Cloudflare's documentation.", "https://docs.mcp.cloudflare.com/mcp", "https://developers.cloudflare.com"),
        ("PayPal", "Invoices, orders and payments.", "https://mcp.paypal.com/mcp", "https://www.paypal.com"),
        ("Square", "Payments, catalog, orders and customers.", "https://mcp.squareup.com/mcp", "https://squareup.com"),
        ("Intercom", "Conversations and contacts.", "https://mcp.intercom.com/mcp", "https://www.intercom.com"),
        ("Webflow", "Sites, pages and CMS content.", "https://mcp.webflow.com/mcp", "https://webflow.com"),
        ("Wix", "Sites, stores and bookings.", "https://mcp.wix.com/mcp", "https://www.wix.com"),
        ("Neon", "Serverless Postgres projects and queries.", "https://mcp.neon.tech/mcp", "https://neon.com"),
        ("Prisma", "Postgres databases and migrations.", "https://mcp.prisma.io/mcp", "https://www.prisma.io"),
        ("Netlify", "Sites, deploys and settings.", "https://netlify-mcp.netlify.app/mcp", "https://www.netlify.com"),
        ("ClickUp", "Tasks, docs and time tracking.", "https://mcp.clickup.com/mcp", "https://clickup.com"),
        ("Calendly", "Event types, bookings and availability.", "https://mcp.calendly.com", "https://calendly.com"),
        ("Miro", "Read and add to boards.", "https://mcp.miro.com/", "https://miro.com"),
        ("Dropbox", "Find, read and share files.", "https://mcp.dropbox.com/mcp", "https://www.dropbox.com"),
        ("Todoist", "Tasks and projects.", "https://ai.todoist.net/mcp", "https://www.todoist.com"),
        ("Attio", "CRM records, lists and notes.", "https://mcp.attio.com/mcp", "https://attio.com"),
        ("Close", "Leads, calls, emails and pipeline.", "https://mcp.close.com/mcp", "https://www.close.com"),
        ("Granola", "Meeting notes and transcripts.", "https://mcp.granola.ai/mcp", "https://www.granola.ai"),
        ("Fireflies", "Meeting transcripts and summaries.", "https://api.fireflies.ai/mcp", "https://fireflies.ai"),
        ("Jam", "Bug reports with logs and replays.", "https://mcp.jam.dev/mcp", "https://jam.dev"),
        ("Semgrep", "Scan code for security issues.", "https://mcp.semgrep.ai/mcp", "https://semgrep.dev"));

    // No use counts here (0 shows none); the list order is the ranking.
    private static StoreItem[] Official(params (string Name, string About, string Url, string Page)[] rows) =>
        [.. rows.Select(r => new StoreItem("connector", "official:" + r.Name.ToLowerInvariant(), r.Name, r.Name + " (official)", r.About, 0, "connector",
            TagsFor(r.Name + " " + r.About), null, r.Url, true, Page: r.Page))];

    /// <summary>Hosted servers from the official MCP registry that AgentDeck can connect to: https, streamable HTTP, no required headers.</summary>
    private static IEnumerable<StoreItem> RegistryRows(JsonElement doc) =>
        doc.Get("servers").Items()
            .Select(e => (Server: e.Get("server"), Meta: e.Get("_meta").Get("io.modelcontextprotocol.registry/official")))
            .Select(x => (x.Server, x.Meta, Url: x.Server.Get("remotes").Items().Where(r => r.Str("type") == "streamable-http" && r.Get("headers").ValueKind != JsonValueKind.Array)
                .Select(r => r.Str("url")).FirstOrDefault(u => u?.StartsWith("https://") == true && !u.Contains('{'))))
            .Where(x => x.Url is not null)
            .Select(x =>
            {
                var s = x.Server;
                var name = s.Str("title") ?? s.Str("name")!.Split('/')[^1];
                var about = s.Str("description") ?? "";
                return new StoreItem("connector", "registry:" + s.Str("name"), name, "MCP registry · " + s.Str("name")!.Split('/')[0], about, 0, "connector", TagsFor(name + " " + about),
                    s.Get("icons").Items().Select(i => i.Str("src")).FirstOrDefault(u => u?.StartsWith("https://") == true), x.Url,
                    Created: DateTimeOffset.TryParse(x.Meta.Str("publishedAt"), out var at) ? at : default, Page: s.Str("websiteUrl"));
            });

    private static (DateTime At, StoreItem[] Rows)? newest;

    /// <summary>Connectable servers published to the official MCP registry in the last two weeks, newest first.</summary>
    private static async Task<StoreItem[]> RegistryNewest(CancellationToken ct)
    {
        if (newest is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(15)) return cached.Rows;
        var since = Uri.EscapeDataString(DateTime.UtcNow.AddDays(-14).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
        var rows = new List<StoreItem>();
        string? cursor = null;
        for (var page = 0; page < 3; page++) // the registry pages alphabetically, so read a few pages and sort by date
        {
            var doc = await Get($"https://registry.modelcontextprotocol.io/v0.1/servers?limit=100&version=latest&updated_since={since}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
            rows.AddRange(RegistryRows(doc));
            cursor = doc.Get("metadata").Str("nextCursor");
            if (cursor is null) break;
        }
        var result = rows.DistinctBy(r => r.Id).OrderByDescending(r => r.Created).ToArray();
        newest = (DateTime.UtcNow, result);
        return result;
    }

    /// <summary>Hosted servers from the official MCP registry whose name matches; only ones with an https address AgentDeck can connect to.</summary>
    private static async Task<StoreItem[]> RegistrySearch(string query, CancellationToken ct) =>
        [.. RegistryRows(await Get($"https://registry.modelcontextprotocol.io/v0.1/servers?search={Uri.EscapeDataString(query)}&limit=40&version=latest", ct))];

    /// <summary>The official creative servers pinned first, then popular official servers (or the registry's newest). A search also looks in the official MCP registry.</summary>
    internal static async Task<StoreItem[]> ConnectorsAsync(string period, string query, CancellationToken ct, int count = 50)
    {
        var q = query.Trim();
        IEnumerable<StoreItem> list = Popular;
        if (q.Length >= 2)
        {
            bool Hit(StoreItem r) => (r.Name + " " + r.Summary + " " + r.Id).Contains(q, StringComparison.OrdinalIgnoreCase) || r.Tags.Any(t => t.Equals(q, StringComparison.OrdinalIgnoreCase));
            StoreItem[] more;
            try { more = await RegistrySearch(q, ct); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { more = []; } // registry down: the built-in matches still show
            var local = Create.Concat(list.OrderByDescending(r => r.Count)).Where(Hit).ToList();
            return [.. local.Concat(more.Where(m => !local.Any(l => l.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase)))).Take(count)];
        }
        if (period == "Newest") return [.. (await RegistryNewest(ct)).Take(count)];
        return [.. Create.Concat(list.Take(count - Create.Length))];
    }

    /// <summary>The MCP URL for a Store connector. Every listed connector carries its address.</summary>
    internal static Task<string> McpUrlAsync(StoreItem item, CancellationToken ct) =>
        Task.FromResult(item.McpUrl ?? throw new InvalidOperationException($"{item.Name} has no hosted MCP address."));

    internal static string ConnectorId(StoreItem item) => new(item.Name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    /// <summary>True when a creative connector that covers this kind of job ("video generation", "music generation", "3D generation") is switched on.</summary>
    internal static bool Connected(string kind)
    {
        var tag = kind.StartsWith("video") ? "Video" : kind.StartsWith("music") ? "Music" : "3D";
        return Create.Where(c => c.Tags.Contains(tag)).Any(c => Connectors.Active.Any(a => a.Id == ConnectorId(c)));
    }

    internal static string SkillFolder(string root, StoreItem item) => Path.Combine(root, item.Id.Split('/')[^1]);

    /// <summary>Where installed skills go: the shared folder Codex reads, Claude Code's, and this PC's Hermes when it is installed.</summary>
    internal static string[] SkillRoots()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hermes = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes", "skills");
        return new[] { Path.Combine(user, ".agents", "skills"), Path.Combine(user, ".claude", "skills"), Directory.Exists(hermes) ? hermes : null }.OfType<string>().ToArray();
    }

    // ---- skills.sh, the open skills directory Vercel's find-skills searches ----
    [GeneratedRegex(@"^(?<repo>[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_][A-Za-z0-9._-]{0,99})@(?<skill>[A-Za-z0-9][A-Za-z0-9._-]{0,80})$")]
    private static partial Regex OpenSkillId();
    internal static (string Repo, string Skill)? OpenSkill(string id) => OpenSkillId().Match(id.Trim()) is { Success: true } m ? (m.Groups["repo"].Value, m.Groups["skill"].Value) : null;

    /// <summary>"Find me a skill for X" is finished by a search; "install the X skill" is not.</summary>
    internal static bool SearchOnly(string ask) => Regex.IsMatch(ask, @"\b(find|search|look|recommend|which|what|is there|are there)\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(ask, @"\b(install|add|download|get)\b", RegexOptions.IgnoreCase);

    internal static string OpenSkillList(JsonElement reply)
    {
        var rows = reply.Get("skills").Items().Select(s => (Id: s.Str("source") + "@" + s.Str("skillId"), Page: "https://skills.sh/" + s.Str("id"), Installs: s.Get("installs") is { ValueKind: JsonValueKind.Number } n ? n.GetInt64() : 0))
            .Where(s => OpenSkill(s.Id) is not null).OrderByDescending(s => s.Installs).Select(s => $"{s.Id} · {s.Installs:N0} installs · {s.Page}").ToArray();
        return rows.Length == 0 ? "No skill on skills.sh matches. Try other words." : string.Join("\n", rows);
    }

    internal static async Task<string> FindOpenSkillsAsync(string query, CancellationToken ct) =>
        OpenSkillList(await Get($"https://skills.sh/api/search?q={Uri.EscapeDataString(query.Trim())}&limit=10", ct));

    /// <summary>Installs one skill for this user with Vercel's skills CLI, which runs its own audit check and keeps the skill updatable.</summary>
    internal static async Task<string> InstallOpenSkillAsync(string repo, string skill, CancellationToken ct)
    {
        var folder = Path.Combine(SkillRoots()[0], skill);
        if (Directory.Exists(folder)) throw new InvalidOperationException($"You already have a skill at {folder}. Remove it first to install another copy.");
        var start = new System.Diagnostics.ProcessStartInfo("cmd") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "/c", "npx", "-y", "skills", "add", repo, "--skill", skill, "-g", "-y" }) start.ArgumentList.Add(arg); // repo and skill passed OpenSkillId, so cmd sees no special characters
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("The skills installer did not start.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var error = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token); await Task.WhenAll(output, error); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
        if (File.Exists(Path.Combine(folder, "SKILL.md"))) return folder;
        var said = Regex.Replace(await error + "\n" + await output, @"\x1B\[[0-9;?]*[A-Za-z]", "").Trim();
        throw new InvalidOperationException($"{repo}@{skill} was not installed (Node.js is required). " + said[Math.Max(0, said.Length - 400)..]);
    }

    private const string StoreMark = ".agentdeck-store"; // holds the owner/slug of the Store skill that made the folder

    /// <summary>Downloads a skill's ZIP from ClawHub and unpacks it into every skill folder. Rejects paths that escape the folder and oversized archives.</summary>
    internal static async Task<string> InstallSkillAsync(StoreItem item, string[] roots, CancellationToken ct, HttpMessageInvoker? client = null)
    {
        var (owner, slug) = (item.Id.Split('/')[0], item.Id.Split('/')[^1]);
        if (!Regex.IsMatch(slug, @"^[a-z0-9][a-z0-9._-]{0,80}$", RegexOptions.IgnoreCase)) throw new InvalidOperationException("That skill has an unsafe name.");
        // Only a folder this same Store skill made may be written over; any other one is the user's own work or another publisher's skill.
        foreach (var folder in roots.Select(root => SkillFolder(root, item)).Where(Directory.Exists))
        {
            var mark = Path.Combine(folder, StoreMark);
            if (!File.Exists(mark) || File.ReadAllText(mark) != item.Id)
                throw new InvalidOperationException($"You already have a different skill at {folder}. Rename or remove it, then install {item.Name} again.");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://clawhub.ai/api/v1/download?slug={Uri.EscapeDataString(slug)}&owner={Uri.EscapeDataString(owner)}");
        using var response = await (client ?? http).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"ClawHub did not send {item.Name} ({(int)response.StatusCode}).");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidOperationException($"{item.Name} is larger than 8 MB; not installed.");
        using var zip = new ZipArchive(new MemoryStream(bytes));
        if (zip.Entries.Sum(e => e.Length) > 32L * 1024 * 1024 || zip.Entries.Count > 500) throw new InvalidOperationException($"{item.Name} unpacks too large; not installed.");
        if (!zip.Entries.Any(e => e.Name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException($"{item.Name} has no SKILL.md; not installed.");
        // Check every path before writing anything, so a bad archive leaves nothing behind.
        var files = roots.SelectMany(root =>
        {
            var target = Path.GetFullPath(SkillFolder(root, item)) + Path.DirectorySeparatorChar;
            return zip.Entries.Where(e => e.Name.Length > 0).Select(e => (Entry: e, Path: Path.GetFullPath(Path.Combine(target, e.FullName)), Target: target));
        }).ToArray();
        if (files.Any(f => !f.Path.StartsWith(f.Target, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException($"{item.Name} tried to write outside its folder; not installed.");
        foreach (var folder in roots.Select(root => SkillFolder(root, item))) // marked first, so an install that stops halfway can be retried
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, StoreMark), item.Id);
        }
        foreach (var (entry, path, _) in files.Where(f => !Path.GetFileName(f.Path).Equals(StoreMark, StringComparison.OrdinalIgnoreCase)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, true);
        }
        return roots[0];
    }
}
