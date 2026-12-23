using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentDeck;

/// <summary>Project orchestration around the scheduler: when a swarm starts, project memory, isolated code tasks that merge
/// without overwriting each other, and Mission Control showing the saved run state and changing it.</summary>
internal static class OrchestrationChecks
{
    public static async Task RunAsync(CancellationToken ct)
    {
        Check(!Orchestration.Starts("Automatic", "what time is it?") && !Orchestration.Starts("Automatic", "Fix the typo in README.md"),
            "Automatic keeps simple requests on one agent");
        Check(Orchestration.Starts("Automatic", "Ship the export feature:\n1. research how other apps export\n2. add the CSV writer\n3. write tests\n4. review security"),
            "Automatic starts a swarm for a request with several independent parts");
        Check(Orchestration.Starts("Hybrid", "Use multiple agents to compare these three libraries") && Orchestration.Starts("Swarm", "hi") &&
            !Orchestration.Starts("Single agent", "1. a thing to do\n2. another thing to do\n3. a third thing to do here, in parallel"),
            "Swarm always plans, Single agent never does, and an explicit ask for several agents counts");

        ObjectiveStep Done(string id, int minute, params string[] after) => new(new WorkTask(id, id, id, id, after, "Done"), ObjectiveRole.Implementation,
            Finished: DateTimeOffset.UnixEpoch.AddMinutes(minute));
        ObjectiveStep[] chain = [Done("last", 9, "mid"), Done("mid", 2, "first"), Done("first", 1), Done("other", 0)];
        var commits = chain.ToDictionary(s => s.Task.Id, s => new MainWindow.CodeStep("", "commit-" + s.Task.Id, []));
        Check(MainWindow.EarlierCommits(chain, chain[0], commits).Select(c => c.Commit).SequenceEqual(["commit-first", "commit-mid"]),
            "A code task starts from the commits of every task it builds on, oldest first, and no others");
        var claimed = new ObjectiveRun("r", "x", chain, [], "Completed", Feedback: "Good");
        Check(MainWindow.NotIntegrated(claimed, "Validation exited 1.") is { Status: "Needs correction", Feedback: "Validation exited 1. Good" } &&
            MainWindow.NotIntegrated(claimed with { Status = "Partial" }, "x").Status == "Partial", "Code that does not combine or validate is not reported as Completed");

        // A run that stopped on its budget is shown for review and can be resumed, so its tasks' commits outlive their worktrees.
        ObjectiveStep[] stopped = [Done("first", 1), new(new WorkTask("next", "next", "next", "next", ["first"]), ObjectiveRole.Implementation)];
        var made = new Dictionary<string, MainWindow.CodeStep> { ["first"] = new("", "commit-first", ["a.txt"], Integrated: true) };
        Check(MainWindow.EarlierCommits(stopped, stopped[1], MainWindow.KeptCodeSteps(new ObjectiveRun("r", "x", stopped, [], "Partial"), made)).Select(c => c.Commit).SequenceEqual(["commit-first"]) &&
            MainWindow.KeptCodeSteps(new ObjectiveRun("r", "x", chain, [], "Completed"), made).Count == 0,
            "A code run that stopped on its budget keeps its tasks' commits, so a resumed task builds on the code it depends on; a finished run keeps none");
        Check(MainWindow.TeamMode("Ask", "Full", "C:/project") == "Ask" && MainWindow.TeamMode("Build", "Full", "C:/project") == "Build" && MainWindow.TeamMode("Full", "Full", "C:/project") == "Full" &&
            MainWindow.TeamMode("Full", "Ask", "C:/project") == "Ask" && MainWindow.TeamMode("Full", "Full", null) == "Ask" && MainWindow.TeamMode(null, "Full", null) == "Ask",
            "A team task acts in the mode its run started in: a later Full does not stop it asking, and turning the mode down counts at once");

        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-orchestration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var gitProject = Directory.CreateDirectory(Path.Combine(folder, "git-project", ".git")).Parent!.FullName;
        Check(MainWindow.TeamEdits("Build", gitProject) && MainWindow.TeamEdits(null, gitProject) && !MainWindow.TeamEdits("Ask", gitProject) &&
            !MainWindow.TeamEdits("Build", folder) && !MainWindow.TeamEdits("Build", null), "Ask answers only: its team edits no copy of the project, in a Git folder too");
        using (var store = new DeckStore(Path.Combine(folder, "memory.db")))
        {
            ProjectMemory.Add(store, "alpha", "decision", "Use SQLite for the task table", "agent");
            ProjectMemory.Add(store, "alpha", "finding", "The exporter writes CSV through CsvWriter.cs", "qwen", "scan");
            ProjectMemory.Add(store, "alpha", "finding", "The exporter writes CSV through CsvWriter.cs", "qwen", "scan");
            ProjectMemory.Add(store, "alpha", "issue", "Unicode file names break the zip step", "agent");
            ProjectMemory.Add(store, "alpha", "instruction", "Never touch the billing module", "You");
            ProjectMemory.Add(store, "beta", "finding", "Beta's secret plan lives in plan.md", "agent");
            var alpha = ProjectMemory.Context(store, "alpha", "how does the CSV exporter work?");
            var beta = ProjectMemory.Context(store, "beta", "how does the CSV exporter work?");
            Check(ProjectMemory.All(store, "alpha").Count == 4, "A repeated memory item is stored once");
            Check(alpha.Contains("CsvWriter.cs") && alpha.Contains("Never touch the billing module") && alpha.Contains("Use SQLite") && !alpha.Contains("Beta's secret"),
                "A project's prompt gets its instructions, decisions and the relevant findings, and nothing from another project");
            Check(!beta.Contains("CsvWriter") && !beta.Contains("billing"), "Another project's memory stays out of this one");
            var ranked = ProjectMemory.Recall(ProjectMemory.All(store, "alpha"), "zip unicode names", 2, DateTimeOffset.Now);
            Check(ranked.FirstOrDefault()?.Kind == "issue", "Recall ranks the item that matches the request first");
            for (var i = 0; i < 3; i++) ProjectMemory.Add(store, "gamma", "instruction", $"rule {i} " + new string('y', 1400), "You");
            for (var i = 0; i < 10; i++) ProjectMemory.Add(store, "gamma", "decision", $"choice {i} " + new string('x', 300), "agent");
            ProjectMemory.Add(store, "gamma", "finding", "The zip exporter streams rows", "agent");
            var full = ProjectMemory.Context(store, "gamma", "zip exporter");
            Check(full.Length <= 3500 && full.Contains("rule 2 ") && full.Contains("choice 9 ") && full.Contains("zip exporter streams"),
                "A crowded project memory still sends the newest instruction, decision and the relevant finding");
            for (var i = 0; i < 420; i++) ProjectMemory.Add(store, "alpha", "note", $"note {i}", "agent");
            Check(ProjectMemory.All(store, "alpha").Count == 400 && ProjectMemory.All(store, "alpha").Any(m => m.Kind == "instruction"),
                "Memory is capped and keeps standing instructions when old notes fall off");
        }

        await IsolatedCodeAsync(folder, ct);
    }

    // Three tasks change the repository in their own worktrees. Two touch different files and both land; the third changes the
    // same lines as the first, so it is left out and nothing is half-applied or overwritten.
    private static async Task IsolatedCodeAsync(string folder, CancellationToken ct)
    {
        var repo = Path.Combine(folder, "repo");
        var storage = Path.Combine(folder, "worktrees");
        Directory.CreateDirectory(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a\n", ct);
        await File.WriteAllTextAsync(Path.Combine(repo, "b.txt"), "b\n", ct);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-q", "-m", "base");
        var head = await GitWorkspace.HeadCommitAsync(repo, ct);

        async Task<string> TaskCommit(string file, string content)
        {
            var tree = await GitWorkspace.CreateAtHeadAsync(repo, head, storage, ct);
            var box = new WorkerSandbox(tree, storage, null);
            box.Write(file, content);
            await GitWorkspace.CommitAsync(tree, storage, "task " + file, box.Changed, ct);
            return await GitWorkspace.HeadCommitAsync(tree, ct);
        }
        var first = await TaskCommit("a.txt", "a from task one\n");
        var second = await TaskCommit("b.txt", "b from task two\n");
        var clash = await TaskCommit("a.txt", "a from task three\n");
        var integration = await GitWorkspace.CreateAtHeadAsync(repo, head, storage, ct);
        await GitWorkspace.CherryPickAsync(integration, storage, first, ct);
        await GitWorkspace.CherryPickAsync(integration, storage, second, ct);
        var conflict = false;
        try { await GitWorkspace.CherryPickAsync(integration, storage, clash, ct); }
        catch (InvalidOperationException) { conflict = true; }
        string Read(string tree, string file) => File.ReadAllText(Path.Combine(tree, file)).Replace("\r\n", "\n"); // checkouts may use CRLF
        Check(conflict && Read(integration, "a.txt") == "a from task one\n" && Read(integration, "b.txt") == "b from task two\n"
            && Git(integration, "status", "--porcelain").Trim().Length == 0,
            "Parallel code tasks merge one at a time; a conflicting task is left out and overwrites nothing");
        Check(Read(repo, "a.txt") == "a\n", "The user's own checkout is untouched by swarm tasks");
        await GitWorkspace.UnstageCommitsAsync(integration, storage, head, ct);
        var staged = Git(integration, "status", "--porcelain");
        Check(staged.Contains("M  a.txt") && staged.Contains("M  b.txt"), "The combined result waits as staged changes for the review card");
        // A resumed run applies a finished task's commit again, on a base that may already hold it.
        var resumed = await GitWorkspace.CreateAtHeadAsync(repo, head, storage, ct);
        await GitWorkspace.CherryPickAsync(resumed, storage, first, ct);
        var again = true;
        try { await GitWorkspace.CherryPickAsync(resumed, storage, first, ct); }
        catch (InvalidOperationException) { again = false; }
        Check(again && Read(resumed, "a.txt") == "a from task one\n" && Git(resumed, "status", "--porcelain").Trim().Length == 0,
            "A task commit whose change is already in the copy applies again without a conflict");
    }

    /// <summary>Mission Control on a real window: it shows the saved run and memory, and its controls change the checkpoint.</summary>
    public static void RunUi(string folder)
    {
        using var store = new DeckStore(Path.Combine(folder, "mission.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true));
        store.Save("projects", new List<Project> { new("main", "Exporter", null, "General"), new("side", "Side session", null, "General", Parent: "main"), new("other", "Other", null, "General") });
        store.Save("selected-project", "side");
        WorkTask Task(string id, string status, params string[] after) => new(id, id, "Do " + id, id + " done", after, status, status == "Done" ? id + " output" : "boom");
        store.Save("objective:side", new ObjectiveRun("r1", "Build the exporter", [
            new(Task("scan", "Done"), ObjectiveRole.Routine, 1, Agent.Ollama, Assigned: "qwen3.5:9b"),
            new(Task("write", "Failed"), ObjectiveRole.Implementation, 3, Agent.Codex, Assigned: "Codex", TriedNames: ["qwen3.5:9b"]),
            new(Task("check", "Blocked", "write"), ObjectiveRole.Review)], [], "Partial", Calls: 5, CloudCalls: 2));
        var window = new MainWindow(store, folder);
        try
        {
            Check(window.FamilyOf("side") == "main" && window.FamilyOf("other") == "other", "A session shares its main project's memory family");
            window.Learn("Done.\n```finding\n- The exporter streams rows to keep memory flat\n```", "side");
            Check(ProjectMemory.All(store, "main").Any(m => m.Kind == "finding" && m.Text.Contains("streams rows")) && ProjectMemory.All(store, "other").Count == 0,
                "A finding block from an agent lands in its own project's memory only");
            ContinuityChecks.Chat(window, store);

            window.ShowTool("Mission", animate: false);
            string Texts() => string.Join("\n", Walk(window).OfType<TextBlock>().Select(t => t.Text));
            var shown = Texts();
            Check(shown.Contains("Mission Control") && shown.Contains("Partial") && shown.Contains("write · write") && shown.Contains("replaced: qwen3.5:9b") &&
                shown.Contains("5/24 calls") && shown.Contains("streams rows") && (shown.Contains("CPU") || shown.Contains("Measuring")),
                "Mission Control shows the saved run, its tasks, who did them, usage, hardware and project memory");
            bool HasButton(string text) => Walk(window).OfType<Button>().Any(b => b.Content as string == text);
            Check(HasButton("Retry") && !HasButton("Resume"), "A failed task offers Retry; with nothing left to run the run offers no Resume");
            var row = (WrapPanel)Walk(window).OfType<CheckBox>().Single(c => c.Content as string == "Keep for future runs").Parent;
            var (box, add) = (row.Children.OfType<TextBox>().Single(), row.Children.OfType<Button>().Single());
            box.Text = "Use Postgres";
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!window.TakesInstruction("side") && !window.TakesInstruction("other") && box.Text == "Use Postgres" && Texts().Contains("Not added") &&
                store.Load<ObjectiveRun?>("objective:side", null)!.Notes is null, "An instruction added when no run can read it stays in the box with the reason, and is not put on a finished run");

            window.ControlObjective("side", new ObjectiveControl("retry", "write"));
            var saved = store.Load<ObjectiveRun?>("objective:side", null)!;
            Check(saved.Steps.Single(s => s.Task.Id == "write").Task.Status == "Pending" && saved.Steps.Single(s => s.Task.Id == "check").Task.Status == "Pending" &&
                Texts().Contains("Pending") && HasButton("Resume"), "Retry from Mission Control reopens the task and its dependent, and the view offers Resume");
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.TakesInstruction("side") && box.Text.Length == 0 && !Texts().Contains("Not added") && store.Load<ObjectiveRun?>("objective:side", null)!.Notes is ["Use Postgres"],
                "An instruction added to a run that can resume is saved with it for the tasks still to run");
            using (var session = window.ObjectiveToolSession(new Project("p", "P", null, ""), false, new ObjectiveProvider(Agent.Ollama, "q", new LocalModel("fixture", ["completion", "tools"])), null, null, "x", default, "Build"))
                Check(session is { Permission: "Build" }, "A team task's tool session takes the mode its run started in, not the mode chip of the moment");
            window.ControlObjective("side", new ObjectiveControl("reassign", "write", "Claude Code"));
            Check(store.Load<ObjectiveRun?>("objective:side", null)!.Steps.Single(s => s.Task.Id == "write").Pinned == "Claude Code", "Reassigning a task saves the user's choice");

            window.SaveRunSettings("side", new ProjectRunSettings("Local only"));
            Check(window.IsLocalOnly("main") && window.IsLocalOnly("side") && !window.IsLocalOnly("other"), "A Local only project keeps all its chats on this PC, and only that project");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<object> Walk(object node)
    {
        yield return node;
        if (node is DependencyObject parent)
            foreach (var child in LogicalTreeHelper.GetChildren(parent))
                foreach (var item in Walk(child)) yield return item;
    }

    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
