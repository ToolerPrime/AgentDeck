using System.IO;
using AgentDeck;

/// <summary>Project decision history and provider-independent continuation: the record, recall, context, checkpoint and handoff.
/// Temp folders only, no model and no app window.</summary>
internal static class ContinuityChecks
{
    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-continuity", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var store = new DeckStore(Path.Combine(folder, "memory.db"));
            Records(store);
            Parser();
            Context(store);
            Checkpoints(store);
            Notes(folder);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static void Notes(string folder)
    {
        var wiki = Directory.CreateDirectory(Path.Combine(folder, "wiki", "projects")).FullName;
        File.WriteAllText(Path.Combine(wiki, "orchard-planner.md"), "---\ntitle: Orchard\nupdated: 2026-03-04\n---\n# Orchard\n- The storage folder is large.\n## Decisions\n- Storage uses SQLite because it is one file.\n");
        File.WriteAllText(Path.Combine(wiki, "harbour.md"), "# Harbour\n- Decision: storage uses Postgres because of reporting.\n");
        File.WriteAllText(Path.Combine(wiki, "loose-notes.md"), "---\nproject: Orchard\n---\n- Decision (2026-01-02): colours stay green because the client asked.\n");
        var found = ProjectMemory.FromNotes(folder, ["Orchard", null], "storage");
        Check(found is { Reason: { } reason, Link: { } link } && reason.Contains("one file") && link.EndsWith("orchard-planner.md") && found.At.Year == 2026 && ProjectMemory.Explain(found, "storage").Answer.Contains("your note orchard-planner.md"),
            "With nothing in project memory, a decision comes from the project's own wiki note, with the note as its source");
        Check(ProjectMemory.FromNotes(folder, ["Orchard"], "colours")?.Text.StartsWith("colours stay green") == true && ProjectMemory.FromNotes(folder, ["Orchard"], "reporting") is null
            && ProjectMemory.FromNotes(folder, ["Meadow"], "storage") is null && ProjectMemory.FromNotes(null, ["Orchard"], "storage") is null, "Another project's notes are never quoted, and front matter can assign a note to a project");
    }

    /// <summary>The chat and voice entry point in a real (unshown) window, on a project "main" with sessions.</summary>
    internal static void Chat(MainWindow window, DeckStore store)
    {
        Check(window.TryProjectRecall("record a decision about storage: use SQLite because it is one file", out var recorded) && recorded.Source?.Link?.StartsWith("chat:side@") == true,
            "A decision recorded in chat keeps the chat and time it came from");
        Check(window.TryProjectRecall("what did we decide about storage?", out var told) && told.Answer.Contains("use SQLite") && told.Speak.Contains("it is one file") && !told.Speak.Contains('\n') &&
            !window.TryProjectRecall("undo that", out _) && !window.TryProjectRecall("why did the build fail", out _), "Recall answers with a sentence to say, and leaves other asks alone");
        bool Stays(string said) => (bool)window.Invoke("AsksRecord", said)!;
        Check(Stays("why did we choose SQLite?") && Stays("record a decision about colours: green") && !Stays("undo that") && !Stays("what's on my calendar today"), "A spoken question about a decision is asked in the open project; other spoken requests keep their own chat");
        Check(window.TryProjectRecall("change the decision about storage to use Postgres", out _) && window.TryProjectRecall("undo that", out _) &&
            ProjectMemory.All(store, "main").Single(i => i.Topic == "storage" && i.Active).Text == "use SQLite", "A change made in chat can be undone right after");
        Check(window.TryProjectRecall("forget the decision about storage", out _) && ProjectMemory.All(store, "main").All(i => i.Topic != "storage" || !i.Active) &&
            window.TryProjectRecall("why did we choose SQLite", out var none) && none.Answer.StartsWith("Nothing is recorded") &&
            window.TryProjectRecall("undo the last memory change", out _), "Forget and undo work from chat, and a forgotten decision reads as not recorded");
    }

    private static void Records(DeckStore store)
    {
        store.Save(ProjectMemory.Key("old"), new[] { new { Id = "a1", Kind = "decision", Text = "Use tabs", Source = "agent", At = DateTimeOffset.Now, TaskId = (string?)null, Local = false } });
        var old = ProjectMemory.All(store, "old");
        Check(old is [{ Active: true, ByUser: false, Reason: null, Topic: null, Pinned: false }] && ProjectMemory.Context(store, "old", "tabs").Contains("Use tabs"),
            "Memory saved before decision records loads unchanged and is still sent");

        MemoryItem Decide(string project, string text, string source = "You", string? topic = null, string? reason = null) =>
            ProjectMemory.Record(store, project, text, source, topic: topic, reason: reason, link: "chat:c1/e1")!;
        var first = Decide("a", "Use SQLite", topic: "database", reason: "it is one file");
        Check(Decide("a", "Use SQLite", topic: "database").Id == first.Id && ProjectMemory.All(store, "a").Count == 1, "Recording the same decision twice keeps one");
        var second = Decide("a", "Use Postgres", topic: "database");
        var third = Decide("a", "Use DuckDB", topic: "database");
        var all = ProjectMemory.All(store, "a");
        Check(all.Count == 3 && all.Single(i => i.Active).Id == third.Id && third.Supersedes == second.Id && second.Supersedes == first.Id && all[0].Status == "superseded",
            "A new decision on the same topic supersedes the old one and the history stays");
        var why = ProjectMemory.Why(all, "database");
        Check(why.Length == 3 && why[0].Id == third.Id && ProjectMemory.Explain(why[0], "database").Answer.Contains("No reason was recorded") &&
            ProjectMemory.Explain(first, null).Answer.Contains("Reason: it is one file."), "Why answers from the record, and says when no reason was recorded");
        Check(Decide("a", "Keep logs for a week because disks are small").Reason == "disks are small" && Decide("a", "Ship on Friday", "agent").Reason is null,
            "A reason is only what was written down, never filled in");
        Check(ProjectMemory.Why(ProjectMemory.All(store, "b"), "database").Length == 0 && ProjectMemory.Explain(null, "database").Answer == "Nothing is recorded in this project about database." &&
            !ProjectMemory.Context(store, "b", "database").Contains("DuckDB") && ProjectMemory.Handoff(store, "b", cloud: false) == "",
            "Another project sees none of it");

        var mine = Decide("u", "Use tabs for indentation", topic: "indentation");
        var theirs = Decide("u", "Use spaces for indentation", "agent");
        Check(theirs is { Status: "proposed", Topic: "indentation" } && ProjectMemory.All(store, "u").Single(i => i.Id == mine.Id).Active &&
            !ProjectMemory.Context(store, "u", "indentation").Contains("Use spaces"), "An agent's contradicting decision is only proposed, and not sent as a fact");
        Check(ProjectMemory.Record(store, "u", "Indentation is four wide", "import", authority: "import")!.Status == "proposed", "An import does not override the user either");
        var accepted = Decide("u", "Use spaces for indentation");
        Check(accepted.Active && ProjectMemory.All(store, "u").Single(i => i.Id == mine.Id).Status == "superseded" && !ProjectMemory.All(store, "u").Any(i => i.Id == theirs.Id),
            "The user saying the proposal makes it the decision");
        Check(Decide("u", "Use tabs for indentation", "agent").Id == mine.Id && ProjectMemory.All(store, "u").Single(i => i.Id == accepted.Id).Active,
            "An agent repeating a superseded decision does not bring it back");

        var gone = Decide("f", "The staging server is Falcon", "agent");
        Check(ProjectMemory.Forget(store, "f", gone.Id) && ProjectMemory.All(store, "f").Count == 0 && !store.Load(ProjectMemory.Key("f"), new List<MemoryItem>()).Any(i => i.Text.Contains("Falcon")),
            "Forget removes the content");
        Check(ProjectMemory.Add(store, "f", "decision", "the staging  server is falcon", "agent") is null &&
            ProjectMemory.Record(store, "f", "The staging server is Falcon", "import", authority: "import") is null, "The tombstone stops learning and import from adding it again");
        Check(ProjectMemory.Undo(store, "f") && ProjectMemory.All(store, "f").Single().Text == "The staging server is Falcon" && !ProjectMemory.Undo(store, "f"),
            "Undo brings the forgotten item back, one step");
        var before = Decide("f", "Deploy on Mondays", topic: "deploy");
        Decide("f", "Deploy on Tuesdays", topic: "deploy");
        Check(ProjectMemory.Undo(store, "f") && ProjectMemory.All(store, "f").Single(i => i.Topic == "deploy") is { Active: true } back && back.Id == before.Id,
            "Undo takes back a change and restores the decision it replaced");
        Check(ProjectMemory.Forget(store, "f", before.Id) && Decide("f", "Deploy on Mondays").Active, "The user can record again what was forgotten");

        var expired = Decide("x", "The API key rotates monthly");
        var revoked = Decide("x", "Deploys need two approvals");
        ProjectMemory.SetStatus(store, "x", expired.Id, "expired");
        ProjectMemory.SetStatus(store, "x", revoked.Id, "revoked");
        Check(ProjectMemory.Context(store, "x", "API key deploys approvals") == "" && ProjectMemory.Explain(ProjectMemory.Why(ProjectMemory.All(store, "x"), "approvals")[0], null).Answer.Contains("revoked"),
            "Expired and revoked decisions are never sent, and recall says what they are");

        var secret = Decide("s", "Use the token ghp_abcdefghijklmnopqrstuvwxyz0123456789 for CI");
        Check(!secret.Text.Contains("ghp_") && secret.Text.Contains("[redacted]"), "Secrets are scrubbed before they are saved");
    }

    private static void Parser()
    {
        Check(ProjectMemory.Parse("Why did we choose SQLite?") is { Verb: "why", Subject: "SQLite" } && ProjectMemory.Parse("why was that decided") is { Verb: "why", Subject: null } &&
            ProjectMemory.Parse("What did we decide about the database?") is { Verb: "why", Subject: "the database" } &&
            ProjectMemory.Parse("Change the decision about the database to Postgres because we need two writers.") is { Verb: "change", Subject: "the database", Value: "Postgres", Reason: "we need two writers", ThisRun: false } &&
            ProjectMemory.Parse("forget the decision about tabs") is { Verb: "forget", Subject: "tabs" } && ProjectMemory.Parse("Pin that decision") is { Verb: "pin", Subject: null } &&
            ProjectMemory.Parse("unpin the decision about tabs") is { Verb: "unpin" } && ProjectMemory.Parse("undo that") is { Verb: "undo" } &&
            ProjectMemory.Parse("record a decision about database: use SQLite because it is one file") is { Verb: "record", Subject: "database", Value: "use SQLite", Reason: "it is one file" } &&
            ProjectMemory.Parse("For this run only, change the decision about the database to Postgres") is { Verb: "change", ThisRun: true, Value: "Postgres" },
            "Plain requests about decisions are understood");
        string[] ordinary = ["why did the build fail", "forget it, use blue", "why did you choose that model?", "why is the sky blue", "change the color to blue because it is nicer",
            "pin the window on top", "forget the last message", "undo the last commit", "why did we lose the connection", "change the decision tree code to use a switch",
            "can you explain why did we choose Rust", "what did we decide to eat", "undo that change in main.cs", "for this run only, use Postgres",
            "why did we choose Rust and then rewrite it in Go", "forget about the tests for now", "record a video of the decision screen",
            "why did we choose Rust\nand fix the parser"];
        var caught = ordinary.Where(m => ProjectMemory.Parse(m) is not null).ToArray();
        Check(caught.Length == 0, $"{ordinary.Length} ordinary requests are left for the model: {string.Join(" | ", caught)}");
    }

    private static void Context(DeckStore store)
    {
        for (var i = 0; i < 20; i++) ProjectMemory.Record(store, "c", $"choice {i} " + new string('x', 400), "agent");
        var pinned = ProjectMemory.Record(store, "c", "Pinned choice: ship as one exe", "agent")!;
        ProjectMemory.Pin(store, "c", pinned.Id);
        ProjectMemory.Record(store, "c", "Newest choice: add dark mode", "agent");
        var text = ProjectMemory.Context(store, "c", "exe");
        Check(text.Length <= 3500 && text.IndexOf("Pinned choice", StringComparison.Ordinal) is var p and > 0 && p < text.IndexOf("Newest choice", StringComparison.Ordinal),
            $"Pinned decisions come first and the block stays under its cap ({text.Length} characters)");
        var used = ProjectMemory.UsedIn(ProjectMemory.All(store, "c"), text);
        Check(used.Any(i => i.Id == pinned.Id) && used.Length < 22, "The items used are exactly those in the prompt");

        ProjectMemory.Record(store, "l", "The private supplier is Northwind", "You", local: true);
        ProjectMemory.Record(store, "l", "The public palette is cobalt", "You");
        var cloud = ProjectMemory.Context(store, "l", "supplier palette", cloud: true);
        Check(!cloud.Contains("Northwind") && cloud.Contains("cobalt") && !ProjectMemory.Handoff(store, "l", cloud: true).Contains("Northwind") &&
            ProjectMemory.Context(store, "l", "supplier").Contains("Northwind"), "Local-only decisions stay out of cloud prompts and handoffs");

        var db = ProjectMemory.Record(store, "r", "Use SQLite", "You", topic: "database")!;
        ProjectMemory.JustThisRun("r", db.Id, "Use an in-memory store");
        var run = ProjectMemory.Context(store, "r", "database", runId: "run1");
        var again = ProjectMemory.Context(store, "r", "database", runId: "run1");
        var later = ProjectMemory.Context(store, "r", "database", runId: "run2");
        Check(run.Contains("For this run only") && run.Contains("in-memory") && !run.Contains("] Use SQLite") && again == run &&
            later.Contains("Use SQLite") && !later.Contains("in-memory") && ProjectMemory.All(store, "r").Single() == db,
            "A just-this-run change reaches one run and leaves the stored decision alone");

        // One agent's decision reaches the next in the same project, with its id, and no other project.
        var found = ProjectMemory.Add(store, "team", "decision", "Parse with System.Text.Json", "Codex", "plan")!;
        Check(ProjectMemory.Handoff(store, "team", cloud: true).Contains("id " + found.Id) && ProjectMemory.Handoff(store, "other-team", cloud: true) == "",
            "An agent handoff carries the decision ids, in this project only");
    }

    private static void Checkpoints(DeckStore store)
    {
        var decision = ProjectMemory.Record(store, "k", "Export as CSV", "You")!;
        WorkItem[] checklist = [new("Create the GitHub release", "done", "github"), new("Send the launch email", "unconfirmed", "call/1"),
            new("Publish the page", "done"), new("Upload the installer", "blocked", "call/2"), new("Write the changelog", "skipped")];
        Entry[] entries = [new("You", "Ship the CSV export", []), new("AgentDeck · Full mode", "Validation `dotnet test` exited 0\nok", []),
            new("Codex", "```question\nWhich delimiter?\n- comma\n```", [])];
        var downloads = new[] { new VerifiedDownload(@"C:\temp\tool.zip", 10, new string('a', 64), null, 1) };
        var saved = ProjectCheckpoint.Build(null, "Ship the CSV export with password=abcdefgh12345678", "feature/csv", new string('1', 40), ["Exporter.cs"],
            checklist, downloads, entries, null, [decision.Id], "Codex", "Failed", false, DateTimeOffset.Now);
        store.Save(ProjectCheckpoint.Key("k"), saved);
        var loaded = store.Load<ProjectCheckpoint?>(ProjectCheckpoint.Key("k"), null)!;
        Check(loaded.Done.Select(d => d.Evidence).SequenceEqual([$"verified download, sha256 {new string('a', 12)}", "tool receipt", "validation exit 0"]) &&
            loaded.Uncertain.Length == 2 && loaded.Failed is ["Upload the installer"] && loaded.Next == "Write the changelog" && loaded.Open is ["Which delimiter?"],
            "A checkpoint is built from the checklist, downloads and validation, with evidence for what was done");
        Check(!loaded.Goal.Contains("abcdefgh12345678"), "A checkpoint holds no secrets");

        var diffs = loaded.Differences("feature/csv", new string('2', 40), ["Exporter.cs", "Other.cs"]);
        Check(diffs.Length == 2 && diffs[0].Contains("222222222222") && diffs[1].Contains("Other.cs") && loaded.Differences("feature/csv", new string('1', 40), ["Exporter.cs"]).Length == 0,
            "Resume says what differs in the checkout, and nothing when it matches");
        var text = loaded.Text(diffs);
        var unknown = text[text.IndexOf("never replay:", StringComparison.Ordinal)..text.IndexOf("Already done", StringComparison.Ordinal)];
        Check(unknown.Contains("Send the launch email") && unknown.Contains("Publish the page") && !loaded.Next!.Contains("email") &&
            text.IndexOf("Send the launch email", StringComparison.Ordinal) == text.LastIndexOf("Send the launch email", StringComparison.Ordinal),
            "An action that may have happened is listed only as unknown, never as something to do");
        Check(text.Length + 3500 <= 6000, "Memory and handoff together stay within 6,000 characters");

        var handover = LimitHandoff.WithCheckpoint("Current user request:\nShip the CSV export", text);
        var receipt = LimitHandoff.Receipt(loaded, handover);
        Check(handover.Contains("Goal: " + loaded.Goal) && handover.Contains("Next step: Write the changelog") && handover.Contains(decision.Id) &&
            LimitHandoff.WithCheckpoint(handover, text) == handover && receipt.Passed == receipt.Total && receipt.Total == 4 && !receipt.Line.Contains("changelog"),
            "A handoff to another provider holds the goal, next step and decisions, and the receipt logs no content");
        Check(LimitHandoff.Receipt(loaded, "Current user request:\ncontinue").Passed == 0, "The receipt notices a prompt that got none of it");
        Check(ProjectCheckpoint.ResumeAsked("continue") && ProjectCheckpoint.ResumeAsked("Pick it up where we left off") && !ProjectCheckpoint.ResumeAsked("add a continue button"),
            "Only an ask to continue counts as resuming");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
