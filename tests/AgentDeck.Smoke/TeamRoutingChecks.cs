using System.IO;
using System.Windows.Controls;
using AgentDeck;

// Who really gets the work when a project has assigned agents. SCRIPTED: a stand-in at the last step before a model is called records engine, exact model,
// role and count, and answers from canned text. Messages go in through the real composer. No model, CLI or API runs.
internal static class TeamRoutingChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    private sealed record Sent(Agent Agent, string? Model, string Kind, string Prompt, string? Endpoint, string? AgentId = null);
    private static readonly LocalModel Qwen = new("qwen3.5:9b", ["completion", "tools"]), Gemma = new("gemma:12b", ["completion", "tools"]), Nas = new("nas-model", ["completion", "tools"], Device: "NAS") { Source = "nas" };

    public static void Run()
    {
        Labels();
        LocalCodePrompts();
        TestWindow.IdlePc();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-team", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var sent = new List<Sent>();
        var downloads = new List<string>();
        Coordinator.Transport = (agent, model, prompt, schema, ct) =>
        {
            var kind = prompt.Contains("Decompose", StringComparison.Ordinal) ? "plan" : prompt.Contains("Independently", StringComparison.Ordinal) ? "review" : prompt.Contains("senior advisor", StringComparison.Ordinal) ? "advice"
                : prompt.Contains("A task in your project failed", StringComparison.Ordinal) ? "pivot" : prompt.Contains("\nTask: ", StringComparison.Ordinal) ? "task" : "other";
            lock (sent) sent.Add(new(agent, agent switch { Agent.Claude => ClaudeClient.Model.Value, Agent.Codex => CodexClient.Model.Value, Agent.Ollama => model?.Name, Agent.Hermes => WorkspaceSession.Current.Value?.Hermes?.Model, _ => null }, kind, prompt,
                WorkspaceSession.Current.Value?.Hermes?.BaseUrl, WorkspaceSession.Current.Value?.AgentId));
            return Task.FromResult(new AgentResult(kind switch
            {
                "plan" => """{"tasks":[{"id":"a","title":"First","objective":"List three points about the settings page","acceptance":"Three points","dependsOn":[],"role":"routine","worker":""},{"id":"b","title":"Second","objective":"List three points about the sidebar","acceptance":"Three points","dependsOn":[],"role":"routine","worker":""}]}""",
                "advice" => """{"approve":true,"advice":"Fine"}""", "review" => """{"accepted":true,"feedback":"Good"}""", "pivot" => """{"action":"skip","worker":"","instructions":""}""", _ => "Text result",
            }, 5, 5));
        };
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                await AssignedTeamsAsync(window, store, folder, sent);
                Resolver(window, store);
                await RefusalsAsync(window, store, folder, sent);
                await SwarmAsync(window, store, sent);
                await CodePersonaAsync(window, folder, sent);
                Drops(window);
                LocalText(window);
                Lessons(window, store);
            }, new Settings(CodexPaused: false, ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, UpdateNotify: false, AutoSkills: false)); // skills installed on this PC must not change what the checks measure
        }
        finally { Coordinator.Transport = null; }
    }

    /// <summary>--team-live model: three saved agents on one real local model. One leads, one reads a file with its tool, one reviews. Nothing leaves this PC.</summary>
    public static void Live(string name)
    {
        var folder = Directory.CreateTempSubdirectory("AgentDeck-team-live-").FullName;
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        File.WriteAllText(Path.Combine(work, "facts.txt"), "The Harbour Lamp opens at 06:40.\nIts keeper is called Oda.\n");
        TestWindow.Run(folder, async (window, store) =>
        {
            var model = (await OllamaClient.DiscoverAsync(default)).First(m => m.Name == name);
            var thinker = "Ollama · " + model.Name;
            Use(window, new(false, false, [model]), Profile("d", "Director", thinker, "Plans and checks the work"), Profile("r", "Reader", thinker, "Reads files in the project folder"), Profile("i", "Inspector", thinker, "Checks results against the evidence"));
            store.Save("project-run:live", new ProjectRunSettings("Automatic", 14, 100000, 0));
            window.Invoke("SaveLeadership", "live", new ProjectLeadership(LeadershipMode.LeadDirected, Lead: "Director", Reviewer: "Inspector", Local: LocalPolicy.Strict));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (status, notes) = await Send(window, store, new Project("live", "Live team", work, "", Agents: ["d", "r", "i"]), "Read the file facts.txt in the project folder and report the opening time and the keeper's name. Use one task.", []);
            var run = store.Load<ObjectiveRun?>("objective:live", null);
            Console.WriteLine($"{status} after {clock.Elapsed.TotalSeconds:0} s\n{notes}");
            foreach (var s in run?.Steps ?? []) Console.WriteLine($"TASK {s.Task.Id} by {s.Assigned}: {s.Task.Status}; tools: {s.Tools}; {s.Task.Result?.ReplaceLineEndings(" ")}");
            foreach (var e in run?.Events ?? []) Console.WriteLine($"  {e.Stage} | {e.Name} | {e.Detail[..Math.Min(150, e.Detail.Length)]}");
            Console.WriteLine("ANSWER " + run?.Answer);
            Check(run is { Status: "Completed", CloudCalls: 0 } && run.AuthorName == "Director" && run.Steps.All(s => s.Assigned != "Director" && s.Tools is not null and not "none") && run.Answer!.Contains("6:40") && run.Answer.Contains("Oda"),
                "LIVE: the lead planned, another agent read the file with its tool, and the result came back to the lead for the answer");
        }, new Settings(CodexPaused: true, ClaudePaused: true, SetupComplete: true, UpdateNotify: false, AutoSkills: false, PermissionMode: "Ask"), limit: TimeSpan.FromMinutes(4));
    }

    // A real Swarm run with scripted models: who is called, as whom, in which session, and what each one has read.
    private static async Task SwarmAsync(MainWindow window, DeckStore store, List<Sent> sent)
    {
        Use(window, new(true, true, [Qwen, Gemma]), Profile("q", "Quill", "Ollama · qwen3.5:9b", "Writes short texts"), Profile("x", "Lost", "Ollama · gone:1b", "Is not installed"), Profile("g", "Gem", "Ollama · gemma:12b", "Checks the numbers"));
        var mode = (ComboBox)window.FindName("RunMode");
        var before = mode.SelectedItem;
        var project = new Project("swarm-run", "Swarm run", null, "", Agents: ["q", "x", "g"]);
        window.SetProjectsForTests(project);
        mode.SelectedItem = "Swarm";
        try
        {
            var (status, _) = await Send(window, store, project, "Compare the settings page with the sidebar", sent);
            Sent[] calls; lock (sent) calls = sent.ToArray();
            Check(calls.Length == 2 && calls[0] is { Model: "qwen3.5:9b", AgentId: "q" } && calls[1] is { Model: "gemma:12b", AgentId: "g" },
                "SCRIPTED: each swarm member answers once, on its own model and in its own session (" + string.Join(", ", calls.Select(c => c.AgentId + "/" + c.Model)) + ") " + status);
            Check(calls[0].Prompt.Contains("Writes short texts") && !calls[0].Prompt.Contains("Checks the numbers") && calls[1].Prompt.Contains("Checks the numbers") && !calls[1].Prompt.Contains("Writes short texts"),
                "SCRIPTED: a swarm member is sent its own profile and no other member's");
            Check(!calls[0].Prompt.Contains("Text result") && calls[1].Prompt.Contains("Text result") && window.SwarmThread(project.Id).Any(m => m.Text.Contains("Lost could not answer")),
                "SCRIPTED: a later member reads what an earlier one answered, and one whose model is missing is named and skipped");
        }
        finally { mode.SelectedItem = before; }
    }

    // The real code step, in its own worktree of a throwaway repository, up to the point where the model would be called.
    private static async Task CodePersonaAsync(MainWindow window, string folder, List<Sent> sent)
    {
        var root = Path.Combine(folder, "repo");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "readme.txt"), "one");
        foreach (var args in new string[][] { ["init", "-q"], ["add", "."], ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "first"] })
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var git = System.Diagnostics.Process.Start(start)!;
            await git.WaitForExitAsync();
            if (git.ExitCode != 0) throw new InvalidOperationException("git " + args[0] + " failed");
        }
        var old = Coordinator.Transport;
        object? shape = null;
        WorkspaceSession? inside = null;
        Coordinator.Transport = (agent, model, prompt, schema, ct) =>
        {
            shape = schema;
            inside = WorkspaceSession.Current.Value;
            lock (sent) sent.Add(new(agent, null, "code", prompt, null));
            return Task.FromResult(new AgentResult("""{"summary":"Changed it\n```memory\n- The readme holds one word\n```","files":[{"path":"readme.txt","content":"two"}]}""", 1, 1));
        };
        var steps = new Dictionary<string, MainWindow.CodeStep>();
        try
        {
            lock (sent) sent.Clear();
            window.Field<System.Collections.IList>("agentProfiles").Add(Profile("quill", "Quill", "Codex"));
            var step = new ObjectiveStep(new WorkTask("a", "Change the readme", "Write two in readme.txt", "It says two", []), ObjectiveRole.Implementation);
            var result = await (Task<AgentResult>)window.Invoke("RunObjectiveStepAsync", new Project("code", "code", root, ""), "run", true, false, new ObjectiveProvider(Agent.Codex, "Quill", Persona: "Writes careful C#", AgentId: "quill"), step,
                "Write two in readme.txt", null, new[] { step }, steps, new System.Collections.Concurrent.ConcurrentDictionary<string, MainWindow.StepState>(), CancellationToken.None)!;
            Check(sent is [var one] && one.Prompt.StartsWith("You are Quill, a specialist agent") && one.Prompt.Contains("Writes careful C#") && one.Prompt.Contains("complete new content") && shape is not null && result.Text.Contains("Changed files: readme.txt"),
                "SCRIPTED: a coding task carries the agent's role and still asks for, and applies, the fixed edit format: " + result.Text.ReplaceLineEndings(" "));
            Check(inside is { Offers: false, Needs.Connector: false } && inside.Allowed.Length == 0, "SCRIPTED: a coding task's model runs in a session with no tools and no connectors");
            var memory = Path.Combine(folder, "agents", "quill", "MEMORY.md");
            Check(!result.Text.Contains("```memory") && !result.Text.Contains("holds one word") && File.Exists(memory) && File.ReadAllText(memory).Contains("The readme holds one word"),
                "SCRIPTED: a coding task's memory block is saved to the agent's own memory and kept out of the shared result");
            Check(File.ReadAllText(Path.Combine(root, "readme.txt")) == "one" && File.ReadAllText(Path.Combine(steps["a"].Worktree, "readme.txt")) == "two", "The edit is in the task's own worktree; the project's files are untouched");
        }
        finally
        {
            Coordinator.Transport = old;
            foreach (var made in steps.Values) await GitWorkspace.TryRemoveAsync(root, made.Worktree, window.Invoke("get_WorktreeStorage") as string ?? "");
        }
    }

    private static void LocalText(MainWindow window)
    {
        using var text = window.ObjectiveToolSession(new Project("p", "P", null, ""), false, new ObjectiveProvider(Agent.Ollama, "q", Qwen), null, null, "x", default);
        Check(text is { Needs.Tools: false } && text.Allowed.Length == 0, "Planning, review and summary calls to a local model have no tools, so they cannot click or download");
        var chrome = BrowserTool.Enabled;
        BrowserTool.Enabled = true; // the switch for the person's own Chrome is on, and a text call must still not get it
        try
        {
            foreach (var agent in new[] { Agent.Claude, Agent.Codex })
            {
                using var cloud = window.ObjectiveToolSession(new Project("p", "P", null, ""), false, new ObjectiveProvider(agent, "c"), null, null, "x", default);
                WorkspaceSession.Current.Value = cloud;
                Check(cloud is { Needs.Tools: false } && cloud.Allowed.Length == 0 && !BrowserTool.IncludeConnectors && !BrowserTool.AttachChrome && DeckTools.CodexServer.Contains("AGENTDECK_TOOL_CAPS = \"[]\""),
                    $"Planning, review and summary calls to {agent} start with no connectors, no Chrome and none of AgentDeck's tools");
            }
        }
        finally { WorkspaceSession.Current.Value = null; BrowserTool.Enabled = chrome; }
        window.SetProjectsForTests(new Project("strict", "strict", null, ""));
        window.Field<HashSet<string>>("localOnlyChats").Add("strict");
        var delegated = false; var why = "";
        try { window.AgentRoute(Profile("h", "Her", "Hermes"), false, ref delegated); } catch (InvalidOperationException ex) { why = ex.Message; }
        Check(why.Length > 0, "A local-only chat does not route to a Hermes that is not known to stay on this PC: " + why);
        window.Field<HashSet<string>>("localOnlyChats").Clear();
    }

    // What a local model is sent for a code task: the agent's identity and the task text are shortened apart.
    private static void LocalCodePrompts()
    {
        var intro = "You are Quill, a specialist agent on this project. SOUL-START\n" + string.Concat(Enumerable.Repeat("a line of the profile\n", 400)) + "PROFILE-END\n\n";
        var (text, leftOut) = MainWindow.LocalCodePrompt(intro, "TASK-START " + new string('t', 9000) + " TASK-END");
        Check(text.StartsWith("You are Quill") && text.Contains("SOUL-START") && !text.Contains("PROFILE-END") && text.Contains("was left out") && text.Contains("TASK-START") && text.EndsWith("TASK-END") && text.Length < 12200 && leftOut is not null,
            "A local code task keeps the start of a long agent profile and both ends of a long task, and names what was left out: " + leftOut);
        var (kept, cut) = MainWindow.LocalCodePrompt("You are Quill. Writes careful C#\n\n", new string('t', 9000));
        Check(kept.StartsWith("You are Quill. Writes careful C#\n\n") && cut == "the middle of the task text", "A long task no longer cuts into the agent's identity");
        Check(MainWindow.LocalCodePrompt("You are Quill.\n\n", "Do it") is ("You are Quill.\n\nDo it", null), "A short code task is sent whole");
    }

    // A finished run's lesson and decision blocks are saved once, also when the answer repeats one or the run is finished again.
    private static void Lessons(MainWindow window, DeckStore store)
    {
        const string lesson = "```field-guide\n- Check the sidebar width first\n```";
        WorkTask Task(string id, string result, string status = "Done") => new(id, id, "Do " + id, "Done", [], status, result);
        var run = new ObjectiveRun("lessons-run", "Compare", [new(Task("a", "Three points.\n" + lesson), ObjectiveRole.Routine), new(Task("b", "```decision\n- Keep the sidebar\n```\nDone."), ObjectiveRole.Routine),
            new(Task("c", "```finding\n- From a task that failed\n```", "Failed"), ObjectiveRole.Routine)], [], "Completed", Answer: "Summary.\n" + lesson);
        var blocks = MainWindow.RunLessons(run);
        Check(blocks.Length == 2 && blocks.Count(b => b.Contains("sidebar width")) == 1 && blocks.Any(b => b.StartsWith("```decision")), "A run's lesson blocks come from its finished tasks and its answer, each once");
        var root = Path.Combine(window.Library, "lesson-root");
        Directory.CreateDirectory(root);
        window.SetProjectsForTests(new Project("learn", "Learn", null, ""), new Project("private", "Private", root, ""));
        string Guide() => File.Exists(Path.Combine(window.Library, "FIELD_GUIDE.md")) ? File.ReadAllText(Path.Combine(window.Library, "FIELD_GUIDE.md")) : "";
        window.Invoke("LearnFromRun", run with { Id = "private-run" }, "private", true);
        Check(!Guide().Contains("sidebar width") && !File.Exists(Path.Combine(root, "DECISIONS.md")) && ProjectMemory.All(store, "private") is { Count: 2 } kept && kept.All(m => m.Local)
            && !ProjectMemory.Context(store, "private", "sidebar", cloud: true).Contains("sidebar") && ProjectMemory.Context(store, "private", "sidebar").Contains("sidebar width"),
            "Lessons and decisions from a local-only run stay out of the shared files and cloud prompts, and local models still get them");
        window.Invoke("LearnFromRun", run, "learn", false);
        window.Invoke("LearnFromRun", run, "learn", false);
        var guide = Guide();
        Check(guide.Split("Check the sidebar width first").Length == 2 && ProjectMemory.All(store, "learn").Count(m => m.Kind == "decision" && m.Text.Contains("Keep the sidebar")) == 1,
            "An Orchestrate run saves its lessons to the field guide and its decisions to project memory, once");
    }

    // The sidebar's own drop handler, with a drag as Windows would deliver it.
    private static void Drops(MainWindow window)
    {
        Use(window, new(true, true, [Qwen]), Profile("q", "Quill", "Ollama · qwen3.5:9b"));
        var project = new Project("drop", "Drop", null, "");
        window.SetProjectsForTests(project);
        string[] Drop(string id)
        {
            var target = new ListBoxItem { DataContext = window.Field<System.Collections.IList>("projects").Cast<Project>().Single() };
            var e = (System.Windows.DragEventArgs)typeof(System.Windows.DragEventArgs).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single()
                .Invoke([new System.Windows.DataObject("agent-id", id), System.Windows.DragDropKeyStates.None, System.Windows.DragDropEffects.Copy, target, new System.Windows.Point()]);
            e.RoutedEvent = System.Windows.DragDrop.DropEvent;
            e.Source = target;
            window.Invoke("ProjectDrop", target, e);
            return window.Field<System.Collections.IList>("projects").Cast<Project>().Single().Agents ?? [];
        }
        Check(Drop("gone").Length == 0 && Drop("q") is ["q"] && Drop("q") is ["q"] && Drop("gone") is ["q"], "Dropping an agent on a chat adds it once; an id that is no agent changes nothing");
    }

    private static void Labels()
    {
        (string Label, Agent Agent, string? Model)[] known =
        [
            ("Claude", Agent.Claude, null), ("Claude Code", Agent.Claude, null), ("Claude Opus", Agent.Claude, "opus"), ("Claude Sonnet", Agent.Claude, "sonnet"), ("Claude · claude-opus-5-5", Agent.Claude, "claude-opus-5-5"), ("Claude Opus 5.5", Agent.Claude, "claude-opus-5-5"),
            ("Codex", Agent.Codex, null), ("Codex · gpt-x", Agent.Codex, "gpt-x"), ("Grok Build", Agent.Grok, null), ("Grok · grok-4", Agent.Hermes, "grok-4"), ("Hermes", Agent.Hermes, null), ("Ultron", Agent.Ultron, null),
            ("Gemini CLI", Agent.Gemini, null), ("Factory droid", Agent.Droid, null), ("Ollama · qwen3.5:9b", Agent.Ollama, "qwen3.5:9b"), ("GGUF · x", Agent.Ollama, "GGUF · x"),
        ];
        foreach (var (label, agent, model) in known)
            if (Thinker.Parse(label) is not { Auto: false } t || t.Agent != agent || t.Model != model) throw new InvalidOperationException("Label misread: " + label);
        Check(Thinker.Parse(AgentKit.Auto) is { Auto: true }, "Every model label names one engine and one exact model");
        string?[] unknown = [null, "", "Cloude Opus", "claude opus", "Claude Opus 9", "Codexx", "Codex · ", "Grok", "Grok · ", "GPT-5", "Ollama", "Anthropic · x"];
        Check(unknown.All(l => Thinker.Parse(l) is null), "A malformed or unknown label is nothing, not Claude");
        Check(Thinker.Parse("Grok · grok-4")!.Cloud && Thinker.Parse("Grok Build")!.Cloud && !Thinker.Parse("Hermes")!.Cloud && new ObjectiveProvider(Agent.Hermes, "g", CloudModel: "grok-4") is { Cloud: true, Family: "grok" },
            "A named Grok model counts as a cloud call of the Grok family");
    }

    private static AgentProfile Profile(string id, string name, string thinker, string role = "") => new(id, name, thinker, Role: role);

    private static void Use(MainWindow window, Roster roster, params AgentProfile[] agents) { window.Field("roster", roster); var list = window.Field<System.Collections.IList>("agentProfiles"); list.Clear(); foreach (var a in agents) list.Add(a); }

    private static async Task<(string Status, string Notes)> Send(MainWindow window, DeckStore store, Project project, string text, List<Sent> sent)
    {
        window.SetProjectsForTests(project);
        store.Save("objective:" + project.Id, (ObjectiveRun?)null);
        var chat = (StackPanel)window.FindName("Conversation");
        var from = chat.Children.Count;
        lock (sent) sent.Clear();
        ((TextBox)window.FindName("Prompt")).Text = text;
        await (Task)window.Invoke("SubmitPromptAsync")!;
        return (((TextBlock)window.FindName("ComposerStatus")).Text, string.Join("\n", chat.Children.Cast<System.Windows.UIElement>().Skip(Math.Min(from, chat.Children.Count)).OfType<TextBlock>().Select(t => t.Text)));
    }

    private static async Task AssignedTeamsAsync(MainWindow window, DeckStore store, string folder, List<Sent> sent)
    {
        const string ask = "Compare the settings page with the sidebar and summarize both";
        Project Team(string id, params string[] agents) => new(id, id, null, "", Agents: agents);
        string Who() { lock (sent) return string.Join(", ", sent.Select(s => $"{s.Kind}:{s.Agent}/{s.Model}")); }

        // Two local agents, with Claude and Codex signed in: they may plan, never take a task.
        Use(window, new(true, true, [Qwen, Gemma]), Profile("q", "Quill", "Ollama · qwen3.5:9b", "Writes short texts"), Profile("g", "Gem", "Ollama · gemma:12b"));
        var (status, notes) = await Send(window, store, Team("t1", "q", "g"), ask, sent);
        Check(status.StartsWith("Completed") && sent.Count(s => s.Kind == "task") == 2 && sent.Where(s => s.Kind == "task").All(s => s.Agent == Agent.Ollama), "SCRIPTED: only the assigned agents take tasks (" + Who() + ") " + status);
        Check(sent.Count(s => s.Kind == "plan") == 1 && sent.Single(s => s.Kind == "plan").Agent == Agent.Codex && notes.Contains("plans first"), "SCRIPTED: with no lead named, Codex plans once and the person is told: " + notes);
        Check(sent.Where(s => s.Kind == "task" && s.Model == "qwen3.5:9b").All(s => s.Prompt.Contains("You are Quill") && s.Prompt.Contains("Writes short texts")), "SCRIPTED: an agent's role reaches its tasks");
        // A chat with agents on it and no saved team: each works as itself, as in its own chats.
        Directory.CreateDirectory(Path.Combine(folder, "agents", "q"));
        File.WriteAllText(Path.Combine(folder, "agents", "q", "SOUL.md"), "Quill speaks plainly.");
        File.WriteAllText(Path.Combine(folder, "agents", "q", "MEMORY.md"), "- The owner prefers short words (2026-01-01)");
        var self = window.PlanTeam(["q", "g"], new(), window.Effective(), false, "t1").Providers.Single(p => p.AgentId == "q").Persona ?? "";
        Check(self.Contains("Writes short texts") && self.Contains("Quill speaks plainly.") && self.Contains("The owner prefers short words") && self.Contains("```memory block"),
            "An agent working on a chat without a saved team carries its role, SOUL.md and MEMORY.md, and is told how to save a fact");

        // A named lead and reviewer keep their seats; nobody stands in for them.
        window.Invoke("SaveLeadership", "t2", new ProjectLeadership(LeadershipMode.LeadDirected, Lead: "Claude Opus 5.5", Reviewer: "Codex"));
        (status, _) = await Send(window, store, Team("t2", "q", "g"), ask, sent);
        Check(sent.Where(s => s.Kind == "plan").All(s => s is { Agent: Agent.Claude, Model: "claude-opus-5-5" }) && sent.Count(s => s.Kind == "plan") == 1 && sent.Where(s => s.Kind == "review").All(s => s.Agent == Agent.Codex) && sent.Any(s => s.Kind == "review")
            && sent.Where(s => s.Kind == "task").All(s => s.Agent == Agent.Ollama), "SCRIPTED: a named lead plans as exactly that model and the named reviewer reviews (" + Who() + ") " + status);
        window.Invoke("SaveLeadership", "t3", new ProjectLeadership(LeadershipMode.Advisor, Advisor: "Claude Opus 5.5"));
        (status, _) = await Send(window, store, Team("t3", "q", "g"), ask, sent);
        Check(sent.Any(s => s is { Agent: Agent.Claude, Kind: "advice" }) && sent.Where(s => s.Agent == Agent.Claude).All(s => s.Kind is "advice" or "review") && !sent.Any(s => s.Kind == "task" && s.Agent != Agent.Ollama), "SCRIPTED: a named advisor only advises and reviews, never plans, works or writes (" + Who() + ") " + status);
        window.Field("roster", new Roster(true, false, [Qwen, Gemma]));
        (status, notes) = await Send(window, store, Team("t2", "q", "g"), ask, sent);
        Check(sent.Count == 0 && (status + notes).Contains("Opus"), "SCRIPTED: an unavailable named lead stops the run before anything is sent: " + status);

        // One of the project's own agents in the lead seat, as itself.
        Use(window, new(true, true, [Qwen, Gemma]), Profile("q", "Quill", "Ollama · qwen3.5:9b", "Writes short texts"), Profile("d", "Project Director", "Ollama · gemma:12b", "Plans"));
        window.SetProjectsForTests(Team("t5", "q", "d"));
        Check(window.PlanTeam(["q", "d"], new(), window.Effective(), false, "t5").Notes.Any(n => n.Contains("Project Director is on this team but does not lead it")), "An agent called Director is not the lead until it is chosen, and the person is told");
        window.Invoke("SaveLeadership", "t5", new ProjectLeadership(LeadershipMode.LeadDirected, Lead: "Project Director", Reviewer: "Quill"));
        (status, notes) = await Send(window, store, Team("t5", "q", "d"), ask, sent);
        Check(sent.Where(s => s.Kind is "plan" or "synthesis").All(s => s.Model == "gemma:12b") && sent.Where(s => s.Kind is "task" or "review").All(s => s.Model == "qwen3.5:9b") && sent.Count(s => s.Kind == "task") == 2,
            "SCRIPTED: a project agent chosen as lead plans and writes up, and the other agent does the tasks and the review (" + Who() + ") " + status + notes);
        var kit = window.KitText(Profile("q", "Quill", "Ollama · qwen3.5:9b", "Writes short texts"), Team("t5", "q", "d"));
        Check(kit.Contains("qwen3.5:9b") && kit.Contains("Can run now: yes") && kit.Contains("Left out: nothing") && kit.Contains("Writes short texts"), "The inspector shows an agent's model, tools, what was left out and its real instructions");

        // Same name twice, and a name a seat already has.
        Use(window, new(true, true, [Qwen, Gemma]), Profile("a", "Codex", "Ollama · qwen3.5:9b"), Profile("b", "Twin", "Ollama · qwen3.5:9b"), Profile("c", "Twin", "Ollama · gemma:12b"));
        var same = window.PlanTeam(["a", "b", "c"], new(), window.Effective(), false);
        Check(same.Providers.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == same.Providers.Length && same.Workers!.Length == 3 && same.Workers.Contains("Twin (2)") && same.Workers.Contains("Codex (2)"), "Agents with the same display name stay separate workers: " + string.Join(", ", same.Workers!));

        // Strict local: nothing that can leave this PC, whatever it is called.
        Use(window, new(true, true, [Qwen, Gemma, Nas]), Profile("q", "Quill", "Ollama · qwen3.5:9b"), Profile("o", "Opus", "Claude Opus"), Profile("x", "Xai", "Grok · grok-4"), Profile("n", "Nas", "Ollama · nas-model"));
        window.Invoke("SaveLeadership", "t4", new ProjectLeadership(Local: LocalPolicy.Strict));
        (status, notes) = await Send(window, store, Team("t4", "q", "o", "x", "n"), ask, sent);
        Check(sent.Count > 0 && sent.All(s => s is { Agent: Agent.Ollama, Model: "qwen3.5:9b" }) && notes.Contains("Opus sits out") && notes.Contains("Xai sits out") && notes.Contains("Nas sits out"), "SCRIPTED: a strict-local team makes no call that could leave this PC (" + Who() + ") " + notes);
        var gateway = new ObjectiveProvider(Agent.Hermes, "Hermes");
        store.Save("hermes-runtime", new HermesOptions(On: true, Python: Environment.ProcessPath!, Source: folder, Model: "any", BaseUrl: "http://127.0.0.1:20128/v1"));
        Check(window.LocalBlocker(gateway) is not null && window.LocalBlocker(new(Agent.Ultron, "Ultron")) is not null && window.LocalBlocker(new(Agent.Ollama, "nas", Nas)) is not null && window.LocalBlocker(new(Agent.Ollama, "q", Qwen)) is null,
            "The last look before dispatch refuses a loopback gateway, an Ultron that is off and another PC's model in a local-only run");
        store.Save("hermes-runtime", new HermesOptions());

        // A coding project: the persona reaches a code step, and planning stays without tools.
        window.Invoke("SaveLeadership", "t4", new ProjectLeadership());
    }

    private static void Resolver(MainWindow window, DeckStore store)
    {
        store.Save("xai-key", (string?)null);
        Use(window, new(false, false, [Qwen]), Profile("q", "Quill", "Ollama · qwen3.5:9b"));
        bool Try(string thinker, out ObjectiveProvider? p, out string? why, bool localOnly = false) => window.TryAgentProvider(Profile("z", "Zed", thinker), localOnly, out p, out why);
        Check(!Try("Grok · grok-4", out _, out var why) && (why!.Contains("Hermes") || why.Contains("xAI API key")) && why.Contains("Grok"), "A named Grok model without its endpoint says what is missing and points to Grok Build: " + why);
        var run = Path.Combine(Path.GetTempPath(), "AgentDeck-fake-hermes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            // Stands for an installed Hermes: the two files Installed() looks for. Nothing in it can run.
            File.WriteAllText(Path.Combine(run, "run_agent.py"), ""); File.WriteAllText(Path.Combine(run, "python.exe"), "");
            store.Save("hermes-runtime", new HermesOptions(On: true, Python: Path.Combine(run, "python.exe"), Source: run, Model: "qwen3.5:9b"));
            Check(!Try("Grok · grok-4", out _, out why) && why!.Contains("xAI API key") && why.Contains("billed separately"), "Hermes without an xAI key refuses a named Grok model and says it is billed apart from the subscription");
            store.Save("xai-key", Connectors.Protect("not-a-real-key"));
            Check(Try("Grok · grok-4", out var grok, out _) && grok is { Agent: Agent.Hermes, CloudModel: "grok-4", Cloud: true } && !Try("Grok · grok-4", out _, out _, localOnly: true), "With Hermes and a key a named Grok model keeps its exact model, and a local-only project refuses it");
            using var session = window.ObjectiveToolSession(new Project("p", "P", null, ""), false, grok!, null, null, "x", default);
            Check(session?.Hermes is { Model: "grok-4", BaseUrl: Thinker.XaiUrl, Secret: not null } && Connectors.Unprotect(session.Hermes.Secret!) == "not-a-real-key", "The xAI key goes only to xAI's endpoint");
            Check(Try("Hermes", out var hermes, out _) && hermes is { Agent: Agent.Hermes, CloudModel: null, Cloud: false }, "Plain Hermes stays the model set up in Settings");
        }
        finally { store.Save("xai-key", (string?)null); store.Save("hermes-runtime", new HermesOptions()); Directory.Delete(run, true); }
        Check(!Try("Cloude Opus", out _, out why) && why!.Contains("not a model AgentDeck knows"), "A misspelled label is refused with the reason");
        Check(!Try(AgentKit.Auto, out _, out _) && !Try("Claude Opus", out _, out why) && why!.Contains("Claude") && !Try("Codex", out _, out _) && !Try("Ultron", out _, out _) && !Try("Ollama · gone:1b", out _, out why) && why!.Contains("gone:1b"), "Auto, signed-out, switched-off and missing models cannot join a team, each with its reason");
        var delegated = false;
        var refused = false;
        try { window.AgentRoute(Profile("z", "Zed", "Cloude Opus"), false, ref delegated); } catch (InvalidOperationException ex) { refused = ex.Message.Contains("nothing was sent"); }
        Check(refused, "A solo chat with an unknown label sends nothing instead of calling Claude");
    }

    private static async Task RefusalsAsync(MainWindow window, DeckStore store, string folder, List<Sent> sent)
    {
        Use(window, new(true, true, [Qwen]), Profile("q", "Quill", "Ollama · qwen3.5:9b"), new("old", "Old", "Claude Opus", Archived: true), Profile("bad", "Bad", "Cloude"));
        var (status, notes) = await Send(window, store, new Project("s1", "S1", null, "", Agents: ["gone-1", "gone-2"]), "Compare the settings page with the sidebar", sent);
        Check(sent.Count == 0 && status.Contains("no longer exist"), "SCRIPTED: a team whose agents were all deleted sends nothing and does not fall back to every model: " + status);
        (status, notes) = await Send(window, store, new Project("s2", "S2", null, "", Agents: ["old", "bad"]), "Compare the settings page with the sidebar", sent);
        Check(sent.Count == 0 && status.Contains("none of this project's agents can run") && notes.Contains("Old sits out") && notes.Contains("Bad sits out"), "SCRIPTED: archived and unknown agents are named, and no paid model takes over");
        (status, notes) = await Send(window, store, new Project("s3", "S3", null, "", Agents: ["q", "gone"]), "Compare the settings page with the sidebar", sent);
        Check(sent.Any(s => s.Kind == "task") && notes.Contains("no longer exist"), "SCRIPTED: a partly stale team runs with who is left and says so");

        // The whole context, with AgentDeck's own lead-in, is what counts toward 20,000.
        var project = new Project("s4", "S4", null, "", Agents: ["q"]);
        window.SetProjectsForTests(project);
        store.Save("entries:s4", new List<Entry>());
        int Length(string text) => ((string)window.Invoke("BuildContext", text, new List<Attachment>(), 26000)!).Length;
        const string start = "Compare the settings page with the sidebar and summarize both. ";
        foreach (var total in new[] { 19_999, 20_000, 20_001 })
        {
            window.SetProjectsForTests(project);
            window.Field<System.Collections.IList>("entries").Clear();
            window.Field("freshContext", true);
            var text = start;
            for (var i = 0; i < 4 && Length(text) != total; i++) text = start + new string('x', Math.Max(1, text.Length - start.Length + total - Length(text)));
            var size = Length(text);
            window.Field("freshContext", true);
            (status, _) = await Send(window, store, project, text, sent);
            if (total > 20_000) Check(size == total && sent.Count == 0 && status.Contains("Not sent") && status.Contains("20,001"), $"SCRIPTED: {size:N0} characters is refused before anything is sent, and the team is not swapped for one model: {status}");
            else Check(size == total && sent.Any(s => s.Kind == "task") && sent.Where(s => s.Kind == "task").All(s => s.Agent == Agent.Ollama), $"SCRIPTED: {size:N0} characters still goes to the team ({sent.Count} calls) {status}");
        }
    }
}
