using System.Text.Json.Nodes;
using AgentDeck;

/// <summary>seo_harvest on canned search pages and sites: organic positions, People also ask, the AI Overview and its citations, robot checks reported
/// not bypassed, rank lookups, on-page issues, links and proxies. AGENTDECK_SEO_LIVE=1 also fetches real pages.</summary>
internal static class SeoHarvestChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    const string GoogleSerp = """
        <html><body><div id="search"><div id="rso">
          <div class="MjjYud"><div data-hveid="1"><a href="https://www.selltohomepros.com/sell-fast"><h3>Sell Your House Fast in San Antonio</h3></a><div class="VwiC3b">Cash offer in 24 hours.</div></div></div>
          <div class="MjjYud"><div data-hveid="2"><a href="/url?q=https://example.org/guide&sa=U"><h3>Guide to selling</h3></a><div class="VwiC3b">Step by step.</div></div></div>
          <div class="MjjYud"><div data-hveid="3"><a href="https://maps.google.com/x"><h3>Maps</h3></a></div></div>
        </div></div>
        <div data-hveid="9" jscontroller="x"><div><h2><span>AI Overview</span></h2></div><div>Cash buyers close in 7 to 14 days. <a href="https://www.selltohomepros.com/how-it-works">Home Pros</a> <a href="https://zillow.com/a">Zillow</a></div></div>
        <div class="related-question-pair" data-q="How fast can I sell my house for cash?"><span>How fast can I sell my house for cash?</span></div>
        <div data-q="Is selling to a cash buyer worth it?"></div>
        <div id="bres"><a href="/search?q=we+buy+houses">we buy houses san antonio</a><a href="/search?q=cash">cash home buyers</a></div>
        </body></html>
        """;
    const string BingSerp = """
        <html><body><ol id="b_results"><li class="b_algo"><h2><a href="https://www.selltohomepros.com/">Home Pros</a></h2><div class="b_caption"><p>We buy houses.</p></div></li>
        <li class="b_algo"><h2><a href="https://other.com/">Other</a></h2><p>x</p></li></ol><div class="b_rs"><a href="/search?q=a">sell house as is</a></div></body></html>
        """;
    const string Captcha = "<html><body><form id=\"captcha-form\"></form>Our systems have detected unusual traffic from your computer network.</body></html>";
    const string Site = """
        <html lang="en"><head><title>Sell Your House Fast in San Antonio | Cash Offer in 24 Hours From a Local Buyer</title>
        <link rel="canonical" href="https://www.selltohomepros.com/"><meta property="og:title" content="x">
        <script type="application/ld+json">{"@context":"https://schema.org","@graph":[{"@type":"Organization","name":"Home Pros"},{"@type":"FAQPage"}]}</script></head>
        <body><h1>Sell fast</h1><h1>Twice</h1><h2>How it works</h2><p>We buy houses in any condition.</p><img src="a.jpg"><img src="b.jpg" alt="house">
        <a href="/about">About</a><a href="https://www.zillow.com/x" rel="nofollow">Zillow</a><a href="https://bbb.org/hp">BBB</a><a href="https://bbb.org/hp2">BBB 2</a></body></html>
        """;

    public static async Task RunAsync()
    {
        var g = SeoHarvest.ParseSerp(GoogleSerp, "sell my house fast san antonio", "google");
        Require(g.Organic.Length == 2 && g.Organic[0] is { Position: 1, Url: "https://www.selltohomepros.com/sell-fast", Snippet: "Cash offer in 24 hours." } && g.Organic[1].Url == "https://example.org/guide",
            "Google organic results keep their positions, unwrap /url?q= links and drop Google's own links");
        Require(g.PeopleAlsoAsk.SequenceEqual(["How fast can I sell my house for cash?", "Is selling to a cash buyer worth it?"]), "People also ask questions are captured");
        Require(g.AiOverview is { } ai && ai.StartsWith("Cash buyers close in 7 to 14 days") && g.AiCitations.Contains("https://www.selltohomepros.com/how-it-works") && g.AiCitations.Length == 2,
            "The AI Overview text and the pages it cites are captured (the AEO signal)");
        Require(g.Related.Contains("we buy houses san antonio"), "Related searches are captured");
        Require(SeoHarvest.ParseSerp(Captcha, "q", "google") is { Blocked: not null, Organic.Length: 0 }, "A robot check is reported as blocked, with no results invented");
        var b = SeoHarvest.ParseSerp(BingSerp, "q", "bing");
        Require(b.Organic.Length == 2 && b.Organic[0] is { Position: 1, Snippet: "We buy houses." } && b.Related.Contains("sell house as is"), "Bing results and related searches are parsed");
        static string BingOf(params string[] titles) => "<html><body><ol id=\"b_results\">" + string.Concat(titles.Select((t, i) => $"<li class=\"b_algo\"><h2><a href=\"https://site{i}.com/\">{t}</a></h2><p>{t}</p></li>")) + "</ol></body></html>";
        // Real titles Bing gave a script for this query on 2026-12-19: results for "we" alone.
        var junk = BingOf("WhatsApp Web", "WeTransfer | Send Large Files Fast", "WE Definition & Meaning - Merriam-Webster", "Wells Fargo Bank | Financial Services & Online Banking");
        Require(SeoHarvest.ParseSerp(junk, "we buy houses san antonio", "bing") is { Blocked: not null, Organic.Length: 0 }, "Off-topic results Bing serves to scripts are reported and dropped, never ranked");
        Require(SeoHarvest.ParseSerp(BingOf("We Buy Houses San Antonio | Cash Offer", "Sell My House Fast San Antonio", "Home buyers in San Antonio TX", "Weather"), "we buy houses san antonio", "bing") is { Blocked: null, Organic.Length: 4 },
            "Results that match the query are kept");
        var degraded = await SeoHarvest.SerpAsync("we buy houses san antonio", "google", 10, (u, _) => Task.FromResult(u.Host == "www.google.com" ? Captcha : junk), CancellationToken.None);
        Require(degraded is { Organic.Length: 0 } && degraded.Blocked!.Contains("browser_open"), "When both engines fail the agent is told to read the page in AgentDeck's browser");

        Require(SeoHarvest.Suggestions("""["sell my house",["sell my house fast","sell my house for cash"]]""").SequenceEqual(["sell my house fast", "sell my house for cash"]), "Autocomplete JSON gives suggestions");
        Require(SeoHarvest.Owns("https://blog.selltohomepros.com/x", "selltohomepros.com") && !SeoHarvest.Owns("https://notselltohomepros.com/", "selltohomepros.com"), "A domain owns its subdomains, not look-alikes");

        var pages = new Dictionary<string, string> { ["www.google.com"] = Captcha, ["www.bing.com"] = BingSerp, ["www.selltohomepros.com"] = Site,
            ["suggestqueries.google.com"] = """["q",["sell my house fast","how to sell my house"]]""", ["api.bing.com"] = """["q",["sell my house fast","sell house as is"]]""" };
        Task<string> Fake(Uri u, CancellationToken _) => Task.FromResult(pages[u.Host]);
        var rank = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "rank", ["domain"] = "https://www.selltohomepros.com", ["queries"] = new JsonArray("sell my house fast", "we buy houses") }, [], CancellationToken.None, Fake);
        Require(rank.Contains("\"position\": 1") && rank.Contains("google: the engine showed") && rank.Contains("\"engine\": \"bing\"") && rank.Contains("never invent rankings", StringComparison.OrdinalIgnoreCase),
            "Rank check: a blocked Google falls back to Bing, says so, and finds the domain's position");
        var kw = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "keywords", ["query"] = "sell my house" }, [], CancellationToken.None, Fake);
        Require(kw.Contains("how to sell my house") && kw.Contains("sell house as is") && kw.Contains("\"questions\""), "Keyword ideas merge Google and Bing and pull out question keywords");
        var on = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "onpage", ["url"] = "www.selltohomepros.com" }, [], CancellationToken.None, Fake);
        Require(on.Contains("over 60") && on.Contains("no meta description") && on.Contains("2 H1 headings") && on.Contains("\"FAQPage\"") && on.Contains("1 of 2 images have no alt text"), "On-page audit finds title, meta, H1, schema and alt-text issues");
        var links = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "links", ["url"] = "https://www.selltohomepros.com/" }, [], CancellationToken.None, Fake);
        Require(links.Contains("\"internal_links\": 1") && links.Contains("\"domain\": \"bbb.org\"") && links.Contains("\"nofollow\": true"), "Links groups outbound links by domain and flags nofollow");

        Require(ProxyRotation.Proxy("1.2.3.4:8080") is not null && ProxyRotation.Proxy("http://u:p@proxy.example.com:3128") is not null && ProxyRotation.Proxy("proxy.example.com") is null && ProxyRotation.Proxy("ftp://x:21") is null,
            "Proxies must be host:port (optionally with a sign-in); anything else is refused");
        var rotation = new ProxyRotation(["1.1.1.1:1", "2.2.2.2:2"]);
        Require(rotation.Next()!.Port != rotation.Next()!.Port && new ProxyRotation([]).Next() is null, "Proxies are used in turn; none means a direct connection");
        var localRefused = false;
        try { await SeoFetch.ReadAsync(new Uri("http://127.0.0.1:9/"), new ProxyRotation([]), CancellationToken.None); }
        catch (InvalidOperationException) { localRefused = true; }
        Require(localRefused, "SEO fetch refuses this PC and the LAN, proxy or not");

        foreach (var ask in new[] { "check my rankings for sell my house fast", "do keyword research for cash home buyers", "is my site in the AI Overview for we buy houses", "run an on-page SEO audit of selltohomepros.com" })
            Require(TaskNeeds.Analyze(ask, null, false) is { Seo: true, Browser: true } n && WorkspaceSession.Names(n, null).Contains("seo_harvest") && DeckTools.IsReadOnly("seo_harvest"), "SEO request gets seo_harvest (read-only): " + ask);
        Require(!TaskNeeds.Analyze("make a 5 second video of a cat", null, false).Seo, "Other work is not SEO");
        Require(SkillStack.All.First(s => s.Name == "SEO and search") is { } stack && stack.Keywords.Contains("aeo") && stack.Role.Contains("seo_harvest") && stack.Role.Contains("Searchlight"), "The Searchlight stack names AEO and the seo_harvest workflow");

        // DataForSEO: the paid engine is only used when named, and its items map onto the same report as the free engines.
        var dfs = System.Text.Json.JsonDocument.Parse("""
            {"tasks":[{"status_code":20000,"result":[{"items":[
              {"type":"ai_overview","items":[{"text":"Cash buyers close fast."}],"references":[{"url":"https://a.example/guide"}]},
              {"type":"organic","rank_group":1,"title":"Sell fast","url":"https://www.selltohomepros.com/","description":"We buy houses"},
              {"type":"people_also_ask","items":[{"title":"How fast can I sell?"}]},
              {"type":"organic","rank_group":2,"title":"Other","url":"https://b.example/","description":""},
              {"type":"related_searches","items":["we buy houses san antonio"]}]}]}]}
            """).RootElement;
        var parsed = DataForSeo.Parse(dfs, "sell my house fast");
        Require(parsed is { Engine: "dataforseo", Blocked: null, AiOverview: "Cash buyers close fast." } && parsed.Organic.Length == 2 && parsed.Organic[0].Position == 1 && parsed.PeopleAlsoAsk.Single() == "How fast can I sell?" && parsed.AiCitations.Single() == "https://a.example/guide" && parsed.Related.Single() == "we buy houses san antonio",
            "DataForSEO items map to organic positions, People also ask, the AI Overview and its citations, and related searches");
        Require(DataForSeo.Parse(System.Text.Json.JsonDocument.Parse("""{"tasks":[{"status_code":40200,"status_message":"Payment Required."}]}""").RootElement, "q").Blocked == "dataforseo: Payment Required.",
            "A DataForSEO error (out of credit) is reported, never turned into empty results");
        var paidBefore = SeoHarvest.Paid;
        var paidCalls = 0;
        try
        {
            SeoHarvest.Paid = (query, count, ct) => { paidCalls++; return Task.FromResult(parsed); };
            var ranked = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "rank", ["domain"] = "selltohomepros.com", ["queries"] = new JsonArray("sell my house fast"), ["engine"] = "dataforseo" }, [], CancellationToken.None, (_, _) => throw new InvalidOperationException("no page fetch"));
            Require(paidCalls == 1 && ranked.Contains("\"position\": 1") && ranked.Contains("\"engine\": \"dataforseo\""), "engine dataforseo ranks through the paid API, with no page fetch");
            await SeoHarvest.RunAsync(new JsonObject { ["action"] = "serp", ["query"] = "x" }, [], CancellationToken.None, (_, _) => Task.FromResult("<html><body><div id=\"search\"></div></body></html>"));
            Require(paidCalls == 1, "Without engine dataforseo the paid API is never called");
        }
        finally { SeoHarvest.Paid = paidBefore; }

        if (Environment.GetEnvironmentVariable("AGENTDECK_SEO_LIVE") == "1")
        {
            var live = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "keywords", ["query"] = "sell my house fast" }, [], CancellationToken.None);
            Require(live.Contains("sell my house fast"), "LIVE: autocomplete answered: " + live.Split('\n').Skip(1).FirstOrDefault());
            var page = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "onpage", ["url"] = "https://www.selltohomepros.com/" }, [], CancellationToken.None);
            Require(page.Contains("\"title\""), "LIVE: on-page audit of selltohomepros.com ran");
            var serp = await SeoHarvest.RunAsync(new JsonObject { ["action"] = "serp", ["query"] = "sell my house fast san antonio" }, [], CancellationToken.None);
            Console.WriteLine("LIVE serp (first 600 chars): " + serp[..Math.Min(600, serp.Length)]);
        }
    }
}
