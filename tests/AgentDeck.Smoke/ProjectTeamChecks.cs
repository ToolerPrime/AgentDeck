using AgentDeck;
using System.IO;
internal static class ProjectTeamChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            Console.WriteLine("PASS: " + message);
        }
        var agent = new AgentProfile("z", "Zephyr Bid Analyst", AgentKit.Auto);
        var smith = new AgentProfile("smith", "Shield designer", AgentKit.Auto);
        var team = new ProjectTeam(["z"], "Build mods");
        Check(TeamCoverage.Find("make shields", team, [agent]) is { ExistingId: null }, "Offer a missing specialist");
        Check(TeamCoverage.Find("make shields", team, [agent,smith])?.ExistingId == smith.Id, "Suggest existing specialist first");
        Check(TeamCoverage.Find("make shields", team with { Members = ["smith"] }, [smith]) == null &&
            TeamCoverage.Find("make shields", team with { Declined = ["Shield design"] }, [agent]) == null, "Respect covered and declined roles");
        Check(MainWindow.PullFilter("2026-01-01T00:00:00Z") == "at=gt.2026-01-01T00%3A00%3A00Z" &&
            Uri.UnescapeDataString(MainWindow.PullFilter("T|a\"b")) == "or=(at.gt.\"T\",and(at.eq.\"T\",id.gt.\"a\\\"b\"))",
            "Shared chat pages by time and id, so rows with the same time are not skipped");
        TestWindow.IdlePc();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-projects", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        TestWindow.Run(Path.Combine(folder, "sidebar"), (w, store) =>
        {
            var target = new Project("one", "Target", null, "General");
            var fallback = new Project("two", "Other", null, "General");
            w.SetProjectsForTests(target, fallback);
            w.RefreshSidebar();
            w.SidebarSearch.Text = "Target";
            Check(w.ProjectsList.Items.Count == 1 && w.ProjectsList.SelectedItem is Project { Id: "one" }, "Archive search shows only the target");
            w.NewChat();
            Check(w.Field<Project>("project").Id != target.Id && w.ProjectsList.SelectedItem is Project,
                "Archive search does not prevent opening a new chat");
            w.ProjectsList.SelectedItem = target;
            w.SidebarSearch.Text = "Target";
            w.ArchiveProject(target.Id, true);
            Check(w.ProjectsList.SelectedItem is Project selected && selected.Id != target.Id && w.Field<Project>("project").Id == selected.Id,
                "Archive fallback selects a visible conversation after archiving the only match");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
        TestWindow.Run(Path.Combine(folder, "fork"), (w, store) =>
        {
            var root = new Project("root", "Research", null, "General");
            w.SetProjectsForTests(root, root with { Id = "child", Parent = root.Id });
            w.RefreshSidebar();
            SidebarState.Collapsed.Add(root.Id);
            w.RefreshSidebar();
            w.Field<List<Entry>>("entries").Add(new Entry("You", "fixture", []));
            w.ForkChat();
            var active = w.Field<Project>("project");
            Check(active.Parent == root.Id && active.Id != "child" && w.ProjectsList.SelectedItem is Project selected &&
                selected.Id == active.Id && w.ProjectsList.Items.Contains(selected) &&
                store.Load<List<Entry>>($"entries:{active.Id}", []).Count == 1,
                "Fork opens a visible copy with its history inside a collapsed project");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
        TestWindow.Run(Path.Combine(folder, "handoff"), async (w, _) =>
        {
            var seen = new List<(bool Computer, bool ReadOnly, bool Clean)>();
            var blocked = false;
            Coordinator.Transport = async (_, _, _, _, ct) =>
            {
                var session = WorkspaceSession.Current.Value!;
                seen.Add((session.Allowed.Contains("computer_action"), session.IsReadOnly?.Invoke() == true, session.ApprovedSites.Count == 0));
                session.ApprovedSites.Add("fixture.invalid");
                if (seen.Count == 2 && session.IsReadOnly?.Invoke() == true)
                    blocked = (await session.CallAsync("browser_click", new(), ct)).Contains("read only");
                return new AgentResult("Fixture answer.", 1, 1);
            };
            try
            {
                w.Field("roster", new Roster(true, true, []));
                w.Field("agentProfiles", new List<AgentProfile> {
                    new("first", "First", "Codex", UseComputer: true), new("second", "Second", "Codex", Approvals: Approvals.ReadOnly) });
                w.SetProjectsForTests(new Project("handoff", "Test", folder, "General", Agents: ["first","second"]));
                w.RefreshSidebar();
                w.RunMode.SelectedItem = "Swarm";
                Check(w.SwarmMembers().Length == 2 && w.RunMode.SelectedItem is "Swarm", "Tool handoff starts with two participants");
                w.Prompt.Text = "Compare the advantages of two different ways to organize meeting notes.";
                await (Task)w.Invoke("SubmitPromptAsync")!;
                Check(seen.SequenceEqual([(true, false, true), (false, true, true)]),
                    "Tool handoff respects per-member tools, read-only policy and fresh approvals");
                Check(blocked, "Tool handoff blocks an action at the read-only tool gate");
            }
            finally { Coordinator.Transport = null; }
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
        TestWindow.Run(folder, (w, store) =>
        {
            var chat = new Project("chat", "Chat Dec 20, 2:47 PM", folder, "General", Agents: ["z"]);
            var child = chat with { Id = "child", Parent = chat.Id, Agents = null };
            var other = chat with { Id = "other", Agents = null };
            w.Field("agentProfiles", new List<AgentProfile> { agent, smith });
            w.SetProjectsForTests(chat, child, other);
            const string ask = "make a image of the rarest plant in the world";
            Check(TaskNeeds.Analyze(ask, null, false).ImageGeneration && !w.StartsProjectPlan(chat,"Automatic",ask), "Smart image request in legacy Zephyr chat skips planner");
            Check(w.StartsProjectPlan(chat,"Swarm",ask) && w.StartsProjectPlan(chat with { Agents = ["z","smith"] },"Automatic",ask), "Explicit swarm and assigned teams still plan");
            var needs = TaskNeeds.Analyze(ask, null, false);
            Check(MainWindow.ChatMode("Full", folder, needs.Edits) == "Ask" && MainWindow.ImageOnly(needs) &&
                !MainWindow.ImageOnly(needs with { Research = true }), "Full mode accepts direct image generation only for the standalone prompt");
            Check(!w.StartsProjectPlan(chat with { Id = "dead", Agents = ["gone"] }, "Automatic", ask) && w.ProjectRoster(chat with { Id = "dead", Agents = ["gone"] }).Length == 0,
                "A direct chat whose agent was deleted is an ordinary chat again");
            w.SetProjectAgents(chat.Id, ["z"]);
            Check(w.StartsProjectPlan(chat,"Automatic",ask), "A deliberate solo Auto assignment keeps the planner");
            w.SaveProjectTeam(chat.Id,team);
            Check(w.SwarmMembers().Select(a => a.Id).SequenceEqual(team.Members), "Project swarm excludes unassigned profiles");
            Check(w.StartsProjectPlan(chat,"Automatic",ask) && w.ProjectRoster(child).SequenceEqual(team.Members) && !w.TeamScoped(other.Id), "Explicit team inherited only in same family");
            w.SaveProjectTeam(other.Id,team);
            w.RememberTeam(agent,"```memory\nprivate fact here\n```",child.Id);
            Check(w.TeamPersona(agent,chat.Id).Contains("private fact here") && !w.TeamPersona(agent,other.Id).Contains("private fact here") && !w.TeamPersona(smith,child.Id).Contains("private fact here"), "Private memory scoped by family and member");
            w.RememberTeam(agent,"```memory\nprivate fact here\n```",child.Id);
            var notes = Directory.EnumerateFiles(w.TeamMemoryFolder(chat.Id), "MEMORY.md", SearchOption.AllDirectories).Single();
            Check(File.ReadAllLines(notes).Length == 1, "A repeated team fact is saved once");
            File.AppendAllLines(notes, Enumerable.Repeat("- " + new string('o', 300), 2000).Append("- newest team fact"));
            Check(w.TeamPersona(agent,chat.Id).Contains("newest team fact"), "Team notes past 512 KB still load their newest lines");
            var skill = Path.Combine(folder, "long-skill", "SKILL.md");
            Directory.CreateDirectory(Path.GetDirectoryName(skill)!);
            File.WriteAllText(skill, "---\nname: long-skill\ndescription: fixture\n---\n" + string.Concat(Enumerable.Repeat("Follow this step.\n", 500)) + "Last step of the long skill.\n");
            Check(w.TeamPersona(agent with { Skills = [skill] },chat.Id) is var skilled && skilled.Contains("Last step of the long skill."), "A team member gets an ordinary long skill");
            Check(skilled.IndexOf(UltronClient.TeamPreludeEnd, StringComparison.Ordinal) > skilled.IndexOf("Last step of the long skill.", StringComparison.Ordinal), "A team member's profile ends after its skills, where Ultron's background cut looks for the end");
            // Souls, skills that cannot be sent, project instruction files and appended notes.
            var soulFile = Path.Combine(folder, "agents", agent.Id, "SOUL.md");
            Directory.CreateDirectory(Path.GetDirectoryName(soulFile)!);
            File.WriteAllText(soulFile, "First rule: stay kind.\n" + string.Concat(Enumerable.Repeat("Another standing rule.\n", 400)) + "Last line of the soul.");
            var soulLeft = new List<string>();
            var longSoul = w.TeamPersona(agent with { Skills = [Path.Combine(folder, "gone-skill", "SKILL.md")] }, chat.Id, soulLeft);
            Check(longSoul.Contains("First rule: stay kind.") && !longSoul.Contains("Last line of the soul.") && longSoul.Contains(MainWindow.SoulCut) &&
                soulLeft.Any(l => l.Contains("SOUL.md")), "A long SOUL.md keeps its start in a team, and the cut is marked and reported");
            Check(soulLeft.Any(l => l.StartsWith("gone-skill", StringComparison.Ordinal)), "A team member's missing skill is reported, not dropped without a word");
            var skillsLost = new List<(string Name, string Why)>();
            Check(w.SentSkills(agent with { Skills = [skill, Path.Combine(folder, "gone-skill", "SKILL.md")] }, "## long-skill\nFollow this step.", skillsLost).SequenceEqual(new[] { "long-skill" }) &&
                skillsLost.Count == 1 && skillsLost[0].Name == "gone-skill" && w.SentSkills(agent with { Skills = [skill] }, "no skill text", skillsLost).Length == 0,
                "Only a skill whose text was sent counts as followed, and a missing one is named with the reason");
            var modelPick = new AgentProfile("model", "Some model", "Ollama · some-model");
            Check(w.AgentPrelude(modelPick, chat.Id) == "" && w.AgentPrelude(agent with { Skills = [skill] }, chat.Id, identityOnly: true) is var identity &&
                identity.Contains("First rule: stay kind.") && !identity.Contains("Last step of the long skill."),
                "A model picked by name has no shared soul or memory in a team, and a local worker gets the agent's identity without its skills");
            File.WriteAllText(Path.Combine(folder, "AGENTS.md"), "Run the unit tests before you finish.");
            File.Copy(Path.Combine(folder, "AGENTS.md"), Path.Combine(folder, "CLAUDE.md"));
            File.WriteAllText(Path.Combine(folder, "GEMINI.md"), "Gemini first rule.\n" + string.Concat(Enumerable.Repeat("More project detail here.\n", 400)) + "Gemini last rule.");
            var projectRules = MainWindow.ProjectRules(folder);
            Check(projectRules.Contains("AGENTS.md:\nRun the unit tests before you finish.") && !projectRules.Contains("CLAUDE.md:") && projectRules.Contains("grant no permission") &&
                projectRules.Contains("Gemini first rule.") && !projectRules.Contains("Gemini last rule.") &&
                projectRules.Contains($"[GEMINI.md is cut here. The rest is in {Path.Combine(folder, "GEMINI.md")}]") && MainWindow.ProjectRules(Path.Combine(folder, "no-such-folder")) == "",
                "Project instruction files are sent as labelled rules that grant no permission: the same text once, a long file cut at a marked line");
            Check(MainWindow.ProjectRules(folder, 0) is var pointers && pointers.Contains("GEMINI.md: not shown") && pointers.Contains(Path.Combine(folder, "GEMINI.md")) && !pointers.Contains("Gemini first rule."),
                "When a message has no room left, each project instruction file is still named with where it is");
            Check(w.MainContext(chat.Id).Contains("Run the unit tests before you finish."), "A project team gets the project's instruction files");
            w.SaveProjectTeam(chat.Id,null);
            Check(!w.TeamScoped(child.Id), "Disable team for whole family");
            Check(w.MainContext(chat.Id).Contains("Run the unit tests before you finish.") && w.AgentPrelude(modelPick, chat.Id) == "" &&
                w.AgentPrelude(agent, chat.Id) is var ownSoul && ownSoul.Contains("First rule: stay kind.") && ownSoul.Contains(MainWindow.SoulCut) && !ownSoul.Contains("Last line of the soul."),
                "Every model gets the project's instruction files, a model picked by name has no hidden memory, and a long SOUL.md keeps its start");
            foreach (var name in new[] { "AGENTS.md", "CLAUDE.md", "GEMINI.md" }) File.Delete(Path.Combine(folder, name));
            File.Delete(soulFile);
            var appended = Path.Combine(folder, "append-check.md");
            File.WriteAllText(appended, "# Memory");
            MainWindow.AppendLines(appended, ["- first fact"]);
            MainWindow.AppendLines(appended, ["- second fact"]);
            Check(File.ReadAllLines(appended).SequenceEqual(new[] { "# Memory", "- first fact", "- second fact" }), "A fact added to a file with no final line break starts on its own line");
            File.Delete(appended);
            var venice = new LocalModel("Venice · venice-uncensored", ["completion","tools"], Source: Venice.Source, Device: "Venice API (cloud)")
                { Server = new("Venice", Venice.Base, "venice-uncensored", "fixture") };
            w.Field("roster", new Roster(false, false, [venice]));
            w.Field("settings", w.Field<Settings>("settings") with { GoingDark = true, AllowPaidApiAuto = false });
            using (var turn = new GoingDark.Turn(chat.Id,true))
            {
                w.SelectChoice(venice.Label);
                Check(w.ActiveAgent?.Thinker == venice.Label && !w.EffectiveRoster().Models.Any(),
                    "Dark picker preserves Venice without granting off-PC access");
                Check(w.Invoke("ConfirmDarkTurn", turn, chat, venice.Label, false, null!) is false &&
                    !GoingDark.Turn.Cloud(chat.Id) && GoingDark.Turn.Device(chat.Id) is null &&
                    !w.EffectiveRoster().Models.Any() && !UsagePreference.ForAuto(w.Effective(),w.EffectiveRoster()).Models.Any(),
                    "Going Dark rejects a hosted model through the actual approval path");
            }
            Check(!w.EffectiveRoster().Models.Any(), "Venice remains unavailable after a rejected private turn");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
        // Project rules bind every route, "local models only" holds and does not leak, sessions share the project's agents,
        // and a phone message leaves the desktop draft alone.
        var rulesFolder = Path.Combine(folder, "rules");
        TestWindow.Run(rulesFolder, async (w, store) =>
        {
            var lone = new Project("lone", "Scratch pad", null, "General");
            var main = new Project("main", "Launch plan", null, "General", Agents: ["z", "smith"]);
            var session = main with { Id = "session", Name = "Side notes", Parent = main.Id, Agents = null };
            var apart = new Project("apart", "Private ideas", null, "General");
            w.Field("agentProfiles", new List<AgentProfile> { agent, smith });
            w.SetProjectsForTests(lone, main, session, apart);
            w.RefreshSidebar();

            // A message from the phone.
            var tray = w.Field<List<Attachment>>("draft");
            var typedFile = Path.Combine(rulesFolder, "notes.txt");
            File.WriteAllText(typedFile, "notes");
            w.Prompt.Text = "half a thought";
            tray.Add(new Attachment("notes.txt", typedFile, 5, 0, 0));
            w.Field("preparing", true);
            var refused = await w.RemoteSendAsync(lone.Id, "8 times 7");
            w.Field("preparing", false);
            Check(!refused.Started && refused.Status.Contains("busy") && w.Prompt.Text == "half a thought" && tray.Count == 1,
                "A phone message sent while AgentDeck is busy is refused with the reason, and the desktop draft stays");
            var phoned = await w.RemoteSendAsync(lone.Id, "8 times 7");
            var phoneChat = store.Load<List<Entry>>($"entries:{lone.Id}", []);
            Check(phoned.Started && w.Prompt.Text == "half a thought" && tray.Count == 1 && tray[0].Name == "notes.txt" &&
                phoneChat.Any(e => e.Author == "You" && e.Text == "8 times 7" && e.Attachments.Length == 0) && phoneChat.Any(e => e.Author != "You" && e.Text == "56"),
                "A phone message is sent alone and answered, and what was typed and attached on the desktop is still in the composer");
            w.Prompt.Clear();
            tray.Clear();

            // Sessions and Single agent.
            const string compare = "Compare the two launch plans and write up the tradeoffs";
            Check(w.ProjectRoster(session).SequenceEqual(new[] { "z", "smith" }) && w.ProjectRoster(session with { Agents = [] }).Length == 0 && w.ProjectRoster(apart).Length == 0,
                "A session works with its project's assigned agents until it has its own list, and an emptied list stays empty");
            Check(w.StartsProjectPlan(main, "Automatic", compare) && w.StartsProjectPlan(session, "Automatic", compare) && w.SoloAssigned(main) is null,
                "Assigned agents plan together by default, in the main chat and in a session");
            w.SaveRunSettings(main.Id, new ProjectRunSettings("Single agent"));
            Check(!w.StartsProjectPlan(main, "Single agent", compare) && !w.StartsProjectPlan(session, "Single agent", compare) &&
                w.SoloAssigned(main)?.Id == "z" && w.SoloAssigned(session)?.Id == "z" && w.SoloAssigned(apart) is null,
                "Single agent sends a project's request to its first assigned agent alone, with no planner");
            w.SaveRunSettings(main.Id, new ProjectRunSettings());
            Check(MainWindow.ImageBypass(false, 1, true, false)?.Contains("text only") == true && MainWindow.ImageBypass(false, 1, false, true)?.Contains("pick one agent") == true &&
                MainWindow.ImageBypass(false, 0, true, true) is null && MainWindow.ImageBypass(true, 1, true, true) is null && MainWindow.ImageBypass(false, 1, false, false) is null,
                "A picture for a lead run or a project team is refused before anything is sent, and an ordinary chat still takes it");

            // "Stop using Claude" and "strictly local" are project rules: they hold in the chat, its sessions and every route.
            w.Field("roster", new Roster(true, true, [], true, true));
            w.Field("project", main);
            Check(w.EffectiveRoster() is { Claude: true, Codex: true } && w.StopBlocker("Claude Opus") is null, "With no project rule a signed-in provider can be routed to");
            w.Invoke("SaveLeadership", main.Id, new ProjectLeadership(Stopped: ["claude"]));
            var afterStop = w.EffectiveRoster();
            Check(w.Effective().ClaudePaused && !afterStop.Claude && afterStop.Codex && afterStop.Gemini && afterStop.Grok &&
                w.StopBlocker("Claude Opus")?.Contains("Allow claude again") == true && w.RoutingBlocker("Claude")?.Contains("stopped claude") == true &&
                w.StopBlocker("Codex") is null && w.StopBlocker(AgentKit.Auto) is null,
                "A provider the project stopped is out of every route in its chat, and naming it is refused with the way to allow it again");
            w.Field("project", session);
            Check(!w.EffectiveRoster().Claude && w.LeadershipCatalog().Any(c => c.Choice == "Claude Code"), "The stop holds in the project's sessions, and the stopped provider can still be named to allow it again");
            w.Field("project", lone);
            Check(w.EffectiveRoster().Claude && w.StopBlocker("Claude Opus") is null, "One project's stop does not reach another chat");
            w.Invoke("SaveLeadership", main.Id, new ProjectLeadership(Local: LocalPolicy.Strict));
            w.Field("project", session);
            Check(w.ChatLocalOnly(main.Id) && w.ChatLocalOnly(session.Id) && !w.ChatLocalOnly(apart.Id) && w.IsLocalOnly(session.Id) && !w.EffectiveRoster().Codex &&
                w.RoutingBlocker("Codex")?.Contains("prefer local") == true && w.LeadershipCatalog().Any(c => c.Cloud),
                "A project set to strictly local keeps its chat and sessions off cloud models, says how to lift the rule, and still lists cloud models for that");
            w.Invoke("SaveLeadership", main.Id, new ProjectLeadership());

            // "Use only local models" in one chat stays out of prompts that may go to a cloud model.
            store.Save($"entries:{session.Id}", new List<Entry> { new("You", "Keep the cobalt figures private", []) });
            w.Invoke("KeepLocal", session.Id, true);
            w.Invoke("KeepLocal", apart.Id, true);
            Check(store.Load("local-only-chats", Array.Empty<string>()).Contains(session.Id), "A chat kept on local models is saved the moment it is set");
            w.Field("project", main);
            Check(!((string)w.Invoke("ProjectContext")!).Contains("cobalt"), "A session kept on local models is not background for a chat that may use a cloud model");
            w.Invoke("KeepLocal", main.Id, true);
            Check(((string)w.Invoke("ProjectContext")!).Contains("cobalt"), "The same session is background for a chat that also stays on local models");
            w.Invoke("KeepLocal", main.Id, false);
            w.Field("project", lone);
            Check(!w.MentionSent(apart) && w.MentionSkipped(apart)?.Contains("local models") == true && w.MentionDetail(apart).StartsWith("Project · not sent", StringComparison.Ordinal) &&
                w.MentionSent(main with { Id = "plain" }) && w.MentionSkipped(main with { Id = "plain" }) is null,
                "An @mention of a chat kept on local models brings nothing into a cloud turn, and the person is told why");
            ProjectMemory.Add(store, main.Id, "finding", "The cobalt supplier is Northwind", "agent", local: true);
            ProjectMemory.Add(store, main.Id, "finding", "The launch page uses the cobalt palette", "agent");
            var cloudMemory = ProjectMemory.Context(store, main.Id, "cobalt supplier and palette", cloud: true);
            Check(!cloudMemory.Contains("Northwind") && cloudMemory.Contains("palette") && ProjectMemory.Context(store, main.Id, "cobalt supplier and palette").Contains("Northwind"),
                "Project memory recorded in a local-only chat goes to local runs only");

            // A team's chats: @mentions and the shared Swarm thread.
            w.SaveProjectTeam(main.Id, team);
            Check(!w.MentionSent(main) && w.MentionSkipped(main) == "team chats are not shared with other chats" && w.MentionDetail(main).Contains("not sent"),
                "An @mention of a team chat from outside its project says it is not sent");
            w.Field("project", session);
            Check(w.MentionSkipped(main) is null && w.MentionDetail(main).Contains("already shared"), "Inside the team, the main chat is already background, and the @ menu says so");
            w.SwarmPost(session.Id, "You", "task", "Cobalt numbers stay on this PC");
            w.SwarmPost(main.Id, "You", "task", "Pick a launch date");
            Check(w.SwarmFile(session.Id) == w.SwarmFile(main.Id) && w.OwnSwarmFile(session.Id) is null && w.OwnSwarmFile(main.Id) == w.SwarmFile(main.Id) &&
                w.SwarmContext(main.Id, "Nova") is var cloudThread && !cloudThread.Contains("Cobalt numbers") && cloudThread.Contains("Pick a launch date") &&
                w.SwarmContext(session.Id, "Nova").Contains("Cobalt numbers"),
                "In a team's shared Swarm thread, what a local-only session wrote is read only by runs that stay on this PC");
            File.Delete(w.SwarmFile(main.Id));
            w.SaveProjectTeam(main.Id, null);

            // A hidden chat's Swarm thread is sealed like the rest of its messages.
            w.SwarmPost(apart.Id, "You", "task", "Name the amber project");
            w.HideProject(apart.Id, true);
            w.SwarmPost(apart.Id, "Felix", "result", "Call it Ember");
            var sealedLines = File.ReadAllLines(w.SwarmFile(apart.Id));
            Check(sealedLines.Length == 2 && sealedLines.All(l => l.StartsWith("dpapi:", StringComparison.Ordinal)) && !string.Concat(sealedLines).Contains("amber project") &&
                w.SwarmThread(apart.Id).Select(m => m.Text).SequenceEqual(new[] { "Name the amber project", "Call it Ember" }) && w.OwnSwarmFile(apart.Id) == w.SwarmFile(apart.Id),
                "A hidden chat's Swarm thread is encrypted on disk, earlier lines and new ones, still reads back, and is the file removed with the chat");
            w.HideProject(apart.Id, false);
            Check(File.ReadAllLines(w.SwarmFile(apart.Id)).All(l => l.StartsWith('{')) && w.SwarmThread(apart.Id).Count == 2, "Showing the chat again opens its Swarm thread");
            File.Delete(w.SwarmFile(apart.Id));

            // A fork of a local-only chat stays local only.
            w.Field("project", session);
            w.RefreshSidebar();
            w.ForkChat();
            var forked = w.Field<Project>("project");
            Check(forked.Id != session.Id && w.ChatLocalOnly(forked.Id) && store.Load("local-only-chats", Array.Empty<string>()).Contains(forked.Id),
                "A fork of a chat kept on local models is kept on local models too");
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
        TestWindow.Run(rulesFolder, (w, _) =>
        {
            Check(w.Field<HashSet<string>>("localOnlyChats").Contains("session") && w.ChatLocalOnly("session") && !w.ChatLocalOnly("lone"),
                "A chat kept on local models is still local only after AgentDeck restarts");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
    }
}
