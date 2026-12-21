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
        TestWindow.IdlePc();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-projects", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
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
            w.SetProjectAgents(chat.Id, ["z"]);
            Check(w.StartsProjectPlan(chat,"Automatic",ask), "A deliberate solo Auto assignment keeps the planner");
            w.SaveProjectTeam(chat.Id,team);
            Check(w.SwarmMembers().Select(a => a.Id).SequenceEqual(team.Members), "Project swarm excludes unassigned profiles");
            Check(w.StartsProjectPlan(chat,"Automatic",ask) && w.ProjectRoster(child).SequenceEqual(team.Members) && !w.TeamScoped(other.Id), "Explicit team inherited only in same family");
            w.SaveProjectTeam(other.Id,team);
            w.RememberTeam(agent,"```memory\nprivate fact here\n```",child.Id);
            Check(w.TeamPersona(agent,chat.Id).Contains("private fact here") && !w.TeamPersona(agent,other.Id).Contains("private fact here") && !w.TeamPersona(smith,child.Id).Contains("private fact here"), "Private memory scoped by family and member");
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
                turn.Approve(chat.Id,false);
                Check(w.EffectiveRoster().Models.Contains(venice) && !UsagePreference.ForAuto(w.Effective(),w.EffectiveRoster()).Models.Any(),
                    "Explicit Venice approval works for one turn without enabling paid Auto");
            }
            Check(!w.EffectiveRoster().Models.Any(), "Venice approval expires before the next turn");
            return Task.CompletedTask;
        }, new Settings(SetupComplete:true, UpdateNotify:false, AutoSkills:false));
    }
}
