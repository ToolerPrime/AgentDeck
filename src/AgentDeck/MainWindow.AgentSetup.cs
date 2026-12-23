using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private Action<string[]>? agentMarkdownDrop;
    private FrameworkElement? agentMarkdownTarget;
    private bool ImportAgentDrop(string[] paths)
    {
        if (SettingsPanel.Visibility != Visibility.Visible || agentMarkdownDrop is null || agentMarkdownTarget?.IsDescendantOf(SettingsBody) != true) return false;
        agentMarkdownDrop(paths); return true;
    }
    private Capability[] AgentSkills(AgentProfile agent) => AttachableSkills().Concat((agent.Skills ?? []).Where(File.Exists)
        .Select(p => CapabilityRegistry.ReadSkill(p, "This agent")).OfType<Capability>()).DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(c => c.Name.StartsWith("agentdeck-", StringComparison.Ordinal)).ToArray();
    private AgentProfile PrepareAgent(AgentProfile agent)
    {
        var baseline = AgentKit.Seed(AgentFolder(agent)).Concat(agent.Zephyr ? ZephyrPlaybook.Seed(AgentFolder(agent)) : []);
        var role = agent.Role.Length > 0 ? AutoSkills.Pick(AgentKit.RoleQuery(agent.Role), AttachableSkills(), [], 4, threshold: 2).Select(c => c.Path) : [];
        return agent with { Skills = (agent.Skills ?? []).Concat(baseline).Concat(role).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }
    private void SaveAgent(AgentProfile agent)
    {
        var index = agentProfiles.FindIndex(a => a.Id == agent.Id);
        // Saving is not choosing who answers: the picker only follows its own agent through a rename.
        var picked = index >= 0 && AgentPick.SelectedItem as string == agentProfiles[index].Name;
        if (index < 0) agentProfiles.Add(agent); else agentProfiles[index] = agent;
        store.Save("agents", agentProfiles); RefreshAgents(picked ? agent.Name : null); RefreshOverview();
    }
    private void BeginAgentChat(AgentProfile agent)
    {
        RefreshAgents(agent.Name); NewChat();
        if (project is null) return;
        store.Save("goal:" + project.Id, new ChatGoal("recurring", agent.Role));
        WelcomeGoal.Children.Clear();
        AddEntry(new Entry(agent.Name + " · Setup", agent.Onboarding ? "Hi! What would you like to call me, and what do you want me to help you achieve? You can describe it naturally, like ‘Be Searchlight, my SEO and AEO agent.’"
            : $"I'm {agent.Name}. My goal is {agent.Role}. I've prepared my baseline skills and matched role skills. You can change my skills and connections here or in Edit agent.\n\n" + AgentConnectionStatus(agent) +
                (agent.Zephyr ? "\nUse /bids to refresh the website and /bid ID for details. Edit agent to exchange workspace JSON.\n/demand bridge inspection finds past buyers. /grants corrosion checks funding. Use public keywords only." : "") +
                (string.IsNullOrWhiteSpace(agent.Starter) ? "\n\nWhat should I work on first?" : "\n\nSuggested first task: " + agent.Starter), []));
    }
    private string AgentConnectionStatus(AgentProfile agent) => string.Join("\n", (agent.Connections ?? AgentKit.Connections).Select(id =>
        (Connectors.All.FirstOrDefault(c => c.Id == id)?.Name ?? id) + ": " + (id is "agentmail" or "agentphone" ? CommunicationStatus(id == "agentmail" ? "email" : "phone", agent) : id == Connectors.PhoneHarness ? Connectors.OnPath(id) ? "Installed" : "Needs installation" : Connectors.Active.Any(c => c.Id == id) ? "Enabled; task adapter must have access" : id == "obsidian" ? "Optional plugin off. Local notes need no key." : id == "brain" ? "Check Settings > Second brain. No key required." : "Needs sign-in or an API key")));

    private bool HandleAgentSetup(string prompt)
    {
        if (ActiveAgent is not { Id: not "model", Onboarding: true } agent) return false;
        AddEntry(new Entry("You", prompt, draft.ToArray())); Prompt.Clear(); draft.Clear(); RefreshDraft();
        var name = AgentKit.NameFrom(prompt);
        if (name is not null && name != SmartRouting && !agentProfiles.Any(a => a.Id != agent.Id && a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) agent = agent with { Name = name };
        var nameOnly = name is not null && System.Text.RegularExpressions.Regex.IsMatch(prompt.Trim().Trim('.', '!'), @"^(?:(?:call (?:you|yourself)|your name is|name you|you are|be)\s+)?" + System.Text.RegularExpressions.Regex.Escape(name) + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!nameOnly) agent = agent with { Role = prompt.Trim() };
        var ready = !agent.Name.StartsWith("New agent", StringComparison.OrdinalIgnoreCase) && agent.Role.Length > 0;
        var why = "";
        if (ready && agent.Thinker == AgentKit.Auto) // pick a concrete stack from the role, unless the person already set one
        {
            var (think, work, add, reason) = RecommendAgentStack(agent.Role);
            agent = agent with { Thinker = think, Worker = work, Connections = (agent.Connections ?? AgentKit.Connections).Concat(add).Distinct().ToArray() };
            why = $"\n\nModels: {think}{(work is null or AgentKit.Auto ? "" : " → " + work)}. {reason}\nSay \u201cmake it uncensored\u201d or open Edit agent to change the models, skills or connections.";
        }
        agent = PrepareAgent(agent with { Onboarding = !ready }); SaveAgent(agent);
        AddEntry(new Entry(agent.Name + " · Setup", ready ? $"I'm {agent.Name}. I've matched skills to your role and kept the baseline research, task, memory and routine skills." + why + "\n\n" + AgentConnectionStatus(agent) + "\n\nWhat would you like me to work on first?"
            : agent.Role.Length == 0 ? $"I'm {agent.Name}. What is my role and your goal for me?" : "I've noted the role. What would you like to call me?", []));
        return true;
    }

    private string AgentManagementTool(string name, JsonObject args)
    {
        var scope = WorkspaceSession.Current.Value ?? throw new InvalidOperationException("No active agent task.");
        var agent = agentProfiles.FirstOrDefault(a => a.Id == scope.AgentId) ?? throw new InvalidOperationException("Choose a saved agent before changing its setup.");
        if (name == "agent_update")
        {
            var title = args["name"]?.GetValue<string>()?.Trim() ?? agent.Name;
            var role = args["role"]?.GetValue<string>()?.Trim() ?? agent.Role;
            if (title.Length is < 1 or > 80 || title == SmartRouting || role.Length > 4000 || agentProfiles.Any(a => a.Id != agent.Id && a.Name.Equals(title, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Use a unique name up to 80 characters and a role up to 4,000 characters.");
            agent = PrepareAgent(agent with { Name = title, Role = role, Onboarding = false }); SaveAgent(agent);
            return JsonSerializer.Serialize(new { agent.Name, agent.Role, skills = agent.Skills?.Length });
        }
        if (name == "agent_connect")
        {
            var id = args["connection"]?.GetValue<string>() ?? "";
            if (id.Equals("github", StringComparison.OrdinalIgnoreCase))
            {
                var chosen = args["repository"]?.GetValue<string>();
                var matches = GitLinks.Where(r => r.Id == chosen || r.Repo.Equals(chosen, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) return JsonSerializer.Serialize(new { selected = false, next = "Choose an exact connected repository id; multiple accounts or checkouts may share a repository name. Use the GitHub panel to add missing accounts or repos.", repositories = GitLinks.Select(r => new { r.Id, r.Repo, r.Account, r.Folder }) });
                agent = agent with { Repository = matches[0].Id }; SaveAgent(agent);
                return JsonSerializer.Serialize(new { selected = true, repository = matches[0].Repo, account = matches[0].Account, next = "New chats inherit this repository. The current chat keeps its own binding. No authentication was performed." });
            }
            if (!Connectors.All.Any(c => c.Id == id) && id != Connectors.PhoneHarness && !Connectors.Active.Any(c => c.Id == id)) throw new InvalidOperationException("Choose a known connection from the connection catalog.");
            agent = agent with { Connections = (agent.Connections ?? AgentKit.Connections).Append(id).Distinct().ToArray() }; SaveAgent(agent);
            return JsonSerializer.Serialize(new { selected = id, status = AgentConnectionStatus(agent), next = "Use Connectors to authenticate missing accounts. No account was authenticated by this selection." });
        }
        var source = args["skill"]?.GetValue<string>() ?? "";
        string path;
        if (AgentSkills(agent).FirstOrDefault(c => c.Name.Equals(source, StringComparison.OrdinalIgnoreCase)) is { Portable: true } skill) path = skill.Path;
        else if (scope.Attachments.FirstOrDefault(a => a.Name.Equals(source, StringComparison.OrdinalIgnoreCase)) is { } attachment) path = AgentKit.Import(AgentFolder(agent), attachment.Path, true);
        else throw new InvalidOperationException("Choose an exact catalog skill name or the filename of a Markdown attachment you supplied in this task.");
        agent = agent with { Skills = (agent.Skills ?? []).Append(path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() }; SaveAgent(agent);
        return JsonSerializer.Serialize(new { attached = path, agent.Name });
    }
}
