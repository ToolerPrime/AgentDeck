using System.Text.Json;
using AgentDeck;

internal static class SmartChecks
{
    public static void Run()
    {
        var smart = new Settings(Mode: Smart.SmartMode);
        var max = new Settings(Mode: Smart.TokenMax);
        Require(Smart.Heuristic("summarize this changelog").Item1 == Tier.Light, "Simple verb is a Light task");
        Require(Smart.Heuristic("Refactor the auth flow and debug the race condition across the services, then explain the root cause in detail so the team can follow it up.").Item1 == Tier.Heavy, "Design and debugging words make a Heavy task");
        Require(Smart.Heuristic(new string('x', 4500)).Item1 == Tier.Heavy, "A very long prompt is Heavy");
        Require(Smart.Heuristic("When can I claim social security and how do I immigrate?").Item1 == Tier.Light, "Everyday words that only contain a heavy word stay Light");
        Require(ModelCatalog.CodexScore("gpt-6-luna") < ModelCatalog.CodexScore("gpt-6.3-astra") && ModelCatalog.GoodAt("gpt-6-luna") == "Quick, cheap tasks", "The small Codex model is shown as the cheap, quick one");

        var light = Smart.Decide(smart, Tier.Light, "rules", false, false);
        Require(light.ClaudeModel == "haiku" && light.CodexEffort == "low" && light.Style == "Terse", "Light task downgrades the model, effort and answer length");
        var heavy = Smart.Decide(smart, Tier.Heavy, "rules", false, false);
        Require(heavy.ClaudeModel == "opus" && heavy.CodexEffort == "high" && heavy.Style == "Normal", "Heavy task keeps the largest model");
        var capped = Smart.Decide(max, Tier.Heavy, "rules", false, false);
        Require(capped.ClaudeModel == "sonnet" && capped.Aggressive, "Token-max drops Heavy one size, never to the smallest");
        Require(Smart.Floor(light).ClaudeModel == "sonnet", "Planning and review stages never use the smallest model");
        Require(Smart.Decide(smart with { OutputStyle = "Detailed" }, Tier.Light, "rules", false, false).Style == "Detailed", "A chosen answer length overrides Auto");

        static JsonElement Reply(double score, double confidence, double noul) => JsonDocument.Parse(
            $"{{\"answers\":{{\"difficulty\":{{\"type\":\"score\",\"score\":{score},\"confidence\":{confidence}}},\"mechanical\":{{\"type\":\"noul\",\"noul\":{noul}}}}}}}").RootElement;
        Require(Smart.ParseJev(Reply(0.1, 0.9, 0.95), Tier.Standard) == (Tier.Light, true), "Confident Jev answer sets the tier and mechanical flag");
        Require(Smart.ParseJev(Reply(0.1, 0.3, 0.2), Tier.Standard) == (Tier.Standard, false), "Low-confidence Jev answer rounds up to the rules tier");
        var flags = JsonDocument.Parse("{\"answers\":{\"private\":{\"type\":\"noul\",\"noul\":0.85},\"script\":{\"type\":\"noul\",\"noul\":0.75}}}").RootElement;
        Require(Smart.ParseFlags(flags, smart with { JevPrivacy = true, CodeMode = true }) == (true, true), "Jev private and script flags read at their thresholds");
        Require(Smart.ParseFlags(flags, smart) == (false, false), "Jev private and script flags stay off while their switches are off");

        Require(Smart.Compact("a\r\n\r\n\r\n\r\nb  \nx\nx\nx\nx\n\u001b[31mred\u001b[0m", false) == "a\n\n\nb\nx\n[line repeated 4 times]\nred", "Compaction is lossless tidying");
        var log = string.Join('\n', Enumerable.Range(0, 900).Select(i => "line " + i));
        var trimmed = Smart.Compact(log, true);
        Require(trimmed.Contains("[580 lines omitted") && trimmed.EndsWith("line 899") && trimmed.StartsWith("line 0"), "Token-max trims the middle of long logs and says so");
        Require(Smart.Compact(log, false).Split('\n').Length == 900, "Normal compaction keeps every distinct line");
        static Capability Skill(string name, string description, string compatibility = "Portable") => new(name, description, "Claude user", "Skill", compatibility, "", "None", "None");
        var catalog = new[]
        {
            Skill("seo-audit", "Audit a website for technical SEO problems, crawlability and schema markup."),
            Skill("pdf-reading", "Extract text and tables from PDF documents."),
            Skill("commit-notes", "Write a clear git commit message from a diff."),
            Skill("seo-native", "Audit a website for technical SEO problems, crawlability and schema markup.", "Native"),
        };
        var picked = AutoSkills.Pick("Run a technical SEO audit of my website and check crawlability.", catalog, [], 2);
        Require(picked.Count == 1 && picked[0].Name == "seo-audit", "Auto-pick finds the matching portable skill and skips native ones");
        Require(AutoSkills.Pick("Write a poem about autumn leaves.", catalog, [], 2).Count == 0, "Auto-pick adds nothing when no skill fits");
        Require(AutoSkills.Pick("Run a technical SEO audit of my website.", catalog, [catalog[0]], 2).Count == 0, "Auto-pick never repeats a skill the user already chose");
        Require(AutoSkills.Pick("Run a technical SEO audit", catalog, [], 0).Count == 0, "Zero room picks nothing");
        Require(AutoSkills.Pick("Check this website", [Skill("site-notes", "Use this for a website.")], [], 2, threshold: 0).Count == 0, "A stop word never counts as a shared word");
        var defaults = AutoSkills.DefaultNames.Select(n => Skill(n, n == "find-skills" ? "Helps users discover and install agent skills." : "Fixture.")).ToArray();
        string[] Loaded(string ask) => AutoSkills.DefaultsFor(ask, TaskNeeds.Analyze(ask, null, false), defaults).Select(s => s.Name).ToArray();
        Require(Loaded("find me a skill for making slide decks").SequenceEqual(["find-skills"]), "Asking for a skill loads the default skill finder");
        Require(Loaded("What is the capital of France?").Length == 0, "Default skills stay unloaded when no task calls for them");
        Require(Loaded("add the notion connector").Length == 0, "A connector request does not load the skill finder");
        Require(WorkspaceSession.Names(TaskNeeds.Analyze("find me a skill for making slide decks", null, false), null).Contains("skill_find") && DeckTools.IsReadOnly("skill_find") && DeckTools.IsOpenWorld("skill_find"), "A skill request gets the read-only skills.sh search");
        Require(StoreCatalog.OpenSkill("vercel-labs/skills@find-skills") == ("vercel-labs/skills", "find-skills") && StoreCatalog.OpenSkill("a/b@c&calc") is null && StoreCatalog.OpenSkill("-g/b@c") is null && StoreCatalog.OpenSkill("slide decks") is null, "Only a plain owner/repo@skill reaches the skills installer");
        Require(StoreCatalog.SearchOnly("find me a skill for slides") && !StoreCatalog.SearchOnly("find and install a slides skill"), "A search finishes a find request, never an install request");
        var listed = StoreCatalog.OpenSkillList(JsonDocument.Parse("""{"skills":[{"id":"a/b/x","source":"a/b","skillId":"x","installs":5},{"id":"c/d/y","source":"c/d","skillId":"y","installs":9000},{"id":"e","source":"e","skillId":"bad name","installs":1}]}""").RootElement);
        Require(listed.StartsWith("c/d@y") && listed.Contains("a/b@x") && !listed.Contains("bad name"), "skills.sh results are ranked by installs and unusable ones dropped");
        Require(Smart.WithStyle("q", "Terse").StartsWith("q\n\n") && Smart.WithStyle("q", "Normal") == "q", "Output style only appends to the prompt");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
