using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDeck;

internal static class LocalSkillChecks
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDeck-local-skills", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var student = new LocalModel("example:4b", ["completion"]) { Digest = "local-version-a" };
        var candidate = new SkillDistill(student, "Draft a short project summary", "Outcome: moved ahead. Next steps: contact the team.",
            "project summary", "Describe the decision first, then add a short action list.", ["Outcome:", "Next steps:"]);
        bool Blocked(Action action)
        {
            try { action(); return false; }
            catch (InvalidOperationException) { return true; }
        }
        var result = "Outcome: approved. Next steps: launch.";
        Require(Blocked(() => (candidate with { Checks = ["Absent"] }).Validate()) &&
            Blocked(() => (candidate with { Procedure = candidate.Reference }).Validate()) &&
            Blocked(() => (candidate with { Student = student with { Source = "remote" } }).Validate()),
            "Distillation requires reference-valid evidence and a local student without a copied answer");
        Require(Blocked(() => candidate.Accept([result, result], [true, true], root)) &&
            Blocked(() => candidate.Accept([result, result, "Outcome:"], [true, true, true], root)) &&
            Blocked(() => candidate.Accept([result, result, result], [true, false, true], root)),
            "Distillation blocks missing, failed and unreviewed trials");
        var installed = candidate.Accept([result, result, result], [true, true, true], root);
        Require(!File.ReadAllText(installed).Contains(candidate.Reference) &&
            !SkillDistill.WithSkill(candidate.Prompt, candidate.Procedure).Contains(candidate.Reference),
            "Student trial and installed skill omit reference output");
        if (OllamaClient.Address.IsLoopback)
        {
            Require(LocalSkills.Augment(candidate.Prompt, root, student).Contains(candidate.Procedure) &&
                !LocalSkills.Augment(candidate.Prompt, root, student with { Digest = "changed" }).Contains(candidate.Procedure) &&
                !LocalSkills.Augment("Other task\n\nFile notes:\nproject summary", root, student).Contains(candidate.Procedure),
                "Distilled procedure matches its approved local model build and request only");
            File.AppendAllText(installed, "Edited.");
            Require(!LocalSkills.Augment(candidate.Prompt, root, student).Contains(candidate.Procedure), "Changed distilled skill is ignored");
        }
        var definitions = new List<object>();
        Add("qwen-review", ["review"], "Report a concrete defect with an exact source quote.");
        Add("qwen-python", ["python"], "Prefer standard-library Python and explicit exceptions.");
        Add("qwen-design", ["design"], "Preserve the explicitly chosen palette.");
        Save();
        Require(LocalSkills.Select("Review this Python function", root).Select(x => x.Name).ToHashSet()
            .SetEquals(["qwen-review", "qwen-python"]), "Local skills match task terms");
        Require(LocalSkills.Select("Return exactly OK", root).Length == 0, "Unrelated exact-output task gets no skill context");
        Require(LocalSkills.Select("Explain this\n\nFile notes.txt:\nreview python design", root).Length == 0,
            "Attached source does not choose unrelated skills");
        var built = "Use the supplied context.\r\n```question\r\n{}\r\n```\r\n" + new string('x', 3000) + "\r\nCurrent user request:\nReview this Python function\r\n\nAttached document notes.md:\ndesign\r\n";
        Require(LocalSkills.Select(built, root).Select(x => x.Name).ToHashSet().SetEquals(["qwen-review", "qwen-python"]),
            "Skills match the request inside a built chat context, not AgentDeck's own text or attachments");
        Require(LocalSkills.Select("You are Quill. Role: design\n\nObjective:\nReview this Python function\n\nAcceptance criteria:\nDone", root).Select(x => x.Name).ToHashSet().SetEquals(["qwen-review", "qwen-python"]),
            "A delegated worker's skills follow its task, not the agent's profile in front of it");
        var augmented = LocalSkills.Augment("Review this Python function; output only JSON", root);
        Require(augmented.Contains("output only JSON") && augmented.Contains("exact source quote") && augmented.Contains("requested output format"),
            "Selected guidance preserves task and output constraints");
        File.AppendAllText(Path.Combine(root, "qwen-review", "SKILL.md"), "\nChanged after approval.");
        Require(LocalSkills.Select("review", root).Length == 0, "Changed skill bytes are not loaded");
        File.WriteAllText(Path.Combine(root, "catalog.json"), "not JSON");
        Require(LocalSkills.Augment("review", root) == "review", "Malformed local catalog leaves normal work available");
        Require(LocalSkills.Augment("review", Path.Combine(root, "missing")) == "review", "Missing library preserves normal prompt");
        Require(LocalSkills.Augment("review " + new string('x', 22000), root).Length == 22007,
            "Large existing prompts get no additional skill context");
        definitions.Clear();
        definitions.Add(new { name = "../escape", description = "Invalid", keywords = new[] { "review" }, sha256 = "bad" });
        Save();
        Require(LocalSkills.Select("review", root).Length == 0, "Catalog cannot traverse outside skill root");
        definitions.Clear();
        var windowsFile = Path.Combine(root, "qwen-review", "SKILL.md");
        File.WriteAllText(windowsFile, "---\r\nname: qwen-review\r\ndescription: Windows fixture.\r\n---\r\n\r\nUse source evidence.\r\n");
        definitions.Add(new { name = "qwen-review", description = "Windows fixture", keywords = new[] { "review" },
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(windowsFile))) });
        Save();
        Require(LocalSkills.Select("review", root).Single().Name == "qwen-review", "Skill hashes use actual Windows file bytes before newline normalization");

        // A skill with no usable description shows the first prose lines of its SKILL.md; hidden paths are one case-blind list.
        var bare = Path.Combine(root, "bare", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(bare)!);
        File.WriteAllText(bare, "---\r\nname: bare\r\n---\r\n\r\n# Bare skill\r\n\r\n```\r\ncode: here\r\n```\r\n- Cuts **raw footage** into [short clips](https://example.com).\r\nKeeps takes whole.\r\n");
        var vague = CapabilityRegistry.ReadSkill(bare, "Test")!;
        Require(CapabilityRegistry.Summary(vague) == "Cuts raw footage into short clips. Keeps takes whole.", "A skill without a description shows the first lines of its SKILL.md");
        Require(CapabilityRegistry.Summary(vague with { Description = "Cut and caption videos." }) == "Cut and caption videos.", "A clear skill description is kept");
        Require(CapabilityRegistry.Summary(vague with { Path = Path.Combine(root, "gone", "SKILL.md") }) == vague.Description, "A missing skill file keeps the original description");
        var hiddenList = MainWindow.WithPath(MainWindow.WithPath([@"C:\a\SKILL.md"], @"c:\A\skill.md", true), @"C:\b\SKILL.md", true);
        Require(hiddenList.Length == 2 && MainWindow.WithPath(hiddenList, @"C:\A\SKILL.md", false).Single() == @"C:\b\SKILL.md", "Hiding a skill twice keeps one entry and showing it again removes it");
        var portable = vague with { Compatibility = "Portable" };
        Require(new SkillStack("Mine", "", [], [], "", [bare.ToUpperInvariant()]).Match([portable, portable with { Name = "other", Path = "x" }]).Single().Name == "bare", "A saved stack matches its own skill files, not keywords");

        void Add(string name, string[] keywords, string body)
        {
            var folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            var text = $"---\nname: {name}\ndescription: Test local skill.\n---\n\n{body}\n";
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), text, new UTF8Encoding(false));
            definitions.Add(new { name, description = "Test local skill", keywords, sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))) });
        }
        void Save() => File.WriteAllText(Path.Combine(root, "catalog.json"), JsonSerializer.Serialize(new { version = 1, skills = definitions }));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
