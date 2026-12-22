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
            Check(w.TeamPersona(agent with { Skills = [skill] },chat.Id).Contains("Last step of the long skill."), "A team member gets an ordinary long skill");
            w.SaveProjectTeam(chat.Id,null);
            Check(!w.TeamScoped(child.Id), "Disable team for whole family");
            var venice = new LocalModel("Venice · venice-uncensored", ["completion","tools"], Source: Venice.Source, Device: "Venice API (cloud)")
                { Server = new("Venice", Venice.Base, "venice-uncensored", "fixture") };
            w.Field("roster", new Roster(false, false, [venice]));
            w.Field("settings", w.Field<Settings>("settings") with { GoingDark = true, AllowPaidApiAuto = false });
            using (var turn = new GoingDark.Turn(chat.Id,true))
            {
                w.SelectChoice(venice.Label);
                Check(w.ActiveAgent?.Thinker == venice.Label && !w.EffectiveRoster().Models.Any(),
                    "Dark picker preserves Venice without granting off-PC access");
                Check(w.Invoke("ConfirmDarkTurn", turn, chat, venice.Label, false) is false &&
                    !GoingDark.Turn.Cloud(chat.Id) && GoingDark.Turn.Device(chat.Id) is null &&
                    !w.EffectiveRoster().Models.Any() && !UsagePreference.ForAuto(w.Effective(),w.EffectiveRoster()).Models.Any(),
                    "Going Dark rejects a hosted model through the actual approval path");
            }
            Check(!w.EffectiveRoster().Models.Any(), "Venice remains unavailable after a rejected private turn");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
    }
}
