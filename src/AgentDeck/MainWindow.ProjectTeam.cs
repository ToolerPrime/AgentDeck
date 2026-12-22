using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

internal sealed record ProjectTeam(string[] Members, string Goal, bool Suggest = true, string[]? Declined = null);
internal sealed record TeamGap(string Specialty, string? ExistingId, string Brief);

internal static class TeamCoverage
{
    // Compare a requested capability with profile roles and skill names. No background model calls.
    private static readonly (string Role, string Pattern)[] Roles =
    [
        ("Shield design", @"shields?|bucklers?"),
        ("Weapon design", @"swords?|weapons?|blades?"),
        ("Alchemy", @"potions?|alchemy"),
        ("Gap research", @"gap research|gaps?|unmet needs?|missing mods?"),
        ("Mod research", @"(?:top|trending|popular|best) mods?|mod research|mod scout"),
        ("Animation", @"animations?|animator|rigging"),
        ("3D modeling", @"3d model(?:ing|s|ling)?|blender|meshes"),
        ("Video production", @"videos?|video editing|remotion|cinematics?"),
        ("Sound design", @"sound design|sound effects|foley"),
        ("SEO", @"seo|search engine optimization"),
        ("Quality assurance", @"qa|quality assurance|playtest(?:ing)?|regression tests?")
    ];

    internal static TeamGap? Find(string request, ProjectTeam team, IEnumerable<AgentProfile> profiles)
    {
        if (!team.Suggest || string.IsNullOrWhiteSpace(request)) return null;
        var available = profiles.Where(a => !a.Archived).ToArray();
        foreach (var (role, pattern) in Roles)
        {
            bool Mentions(string text) => Regex.IsMatch(text, @"\b(?:" + pattern + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!Mentions(request) || team.Declined?.Contains(role) == true) continue;
            var matches = available.Where(a => Mentions(string.Join(" ", a.Name, a.Role,
                string.Join(" ", (a.Skills ?? []).Select(p => System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(p))?.Replace('-', ' ')))))).ToArray();
            if (matches.Any(a => team.Members.Contains(a.Id))) continue;
            return new(role, matches.FirstOrDefault()?.Id, $"Own {role.ToLowerInvariant()} for this project. Coordinate with the team, identify dependencies and verify deliverables. Recommend relevant skills and optional connectors.");
        }
        return null;
    }
}

public partial class MainWindow
{
    private ProjectTeam? TeamFor(string? id) => FamilyOf(id) is { } family
        ? store.Load<ProjectTeam?>("project-team:" + family, null) : null;
    internal bool TeamScoped(string? projectId) => TeamFor(projectId) != null;
    internal string[] ProjectRoster(Project owner)
    {
        if (TeamFor(owner.Id)?.Members is { } members) return members;
        var from = RosterOwner(owner);
        return OwnerGone(from) ? [] : from.Agents ?? [];
    }

    // A session with no agents of its own works with the ones assigned to its project's main chat, so every conversation in a
    // project has the same team. A session whose agents were all removed keeps an empty list of its own (SetProjectAgents).
    private Project RosterOwner(Project owner) =>
        owner.Agents is null && FamilyOf(owner.Id) is { } root && root != owner.Id && projects.FirstOrDefault(p => p.Id == root) is { } main ? main : owner;

    // A direct chat whose agent was deleted or archived is an ordinary chat again, not a project with a broken team.
    private bool OwnerGone(Project owner) => owner.Agents is [var id] && string.IsNullOrEmpty(owner.Team) &&
        !agentProfiles.Any(a => a.Id == id && !a.Archived) && !store.Load("assigned-workers:" + owner.Id, false);

    // Legacy direct chats also store their owner in Agents. A single Auto profile
    // is not a request to launch a planner when the composer says Smart routing.
    internal bool StartsProjectPlan(Project owner, string execution, string ask)
    {
        if (TeamScoped(owner.Id)) return true;
        if (ProjectRoster(owner).Length == 0 || LegacyDirect(owner)) return Orchestration.Starts(execution, ask);
        // Mission Control's Single agent keeps assigned agents (not a saved team) off the planner: one of them answers alone (SoloAssigned).
        return execution != "Single agent";
    }

    private bool LegacyDirect(Project owner) => RosterOwner(owner) is var from &&
        from.Agents is [var id] && string.IsNullOrEmpty(from.Team) && !store.Load("assigned-workers:" + from.Id, false) &&
        agentProfiles.Any(a => a.Id == id && !a.Archived && (a.Thinker == AgentKit.Auto || store.Load("agent-chat:" + id, "") == from.Id));

    /// <summary>With Execution set to Single agent, the first assigned agent of a project that has assigned agents and no saved team:
    /// it takes a Smart-routed message alone, so nobody outside the assigned agents answers. Null everywhere else.</summary>
    internal AgentProfile? SoloAssigned(Project owner) =>
        !TeamScoped(owner.Id) && RunSettingsFor(owner.Id).Execution == "Single agent" && !LegacyDirect(owner)
            ? ProjectRoster(owner).Select(id => agentProfiles.FirstOrDefault(a => a.Id == id && !a.Archived)).OfType<AgentProfile>().FirstOrDefault() : null;

    internal void SaveProjectTeam(string owner, ProjectTeam? next)
    {
        if (FamilyOf(owner) is not { } family) return;
        store.Save<ProjectTeam?>("project-team:" + family, next);
        if (FamilyOf(project?.Id) == family)
        {
            if (next != null) AgentPick.SelectedItem = SmartRouting;
            RefreshTeamHeader();
        }
        RefreshSidebar();
        KeepProjectSelected();
    }

    private void RefreshTeamHeader()
    {
        TeamSuggestion.Content = null;
        TeamButton.Content = TeamFor(project?.Id) is { } t ? $"Team · {t.Members.Length}" : "Team";
    }

    private void OpenProjectTeam(object sender, RoutedEventArgs e)
    {
        if (project == null || FamilyOf(project.Id) is not { } family) return;
        if (preparing || activeRun != null || routineRunning)
        {
            ComposerStatus.Text = "Wait for the current run to finish before changing the team.";
            return;
        }
        if (!string.IsNullOrEmpty(project.Team) || !string.IsNullOrEmpty(Current(family).Team))
        {
            ComposerStatus.Text = "Use a private project for an agent team. Invite manages shared rooms.";
            return;
        }
        var owner = Current(family);
        var saved = TeamFor(family);
        var ids = (saved?.Members ?? owner.Agents ?? []).ToHashSet();
        var body = SettingsBody;
        body.Children.Clear();
        SettingsTitle.Text = "Project team";
        body.Children.Add(Heading(owner.Name));
        body.Children.Add(Muted("All sessions in this project share one team, handoffs and project notes. Personal agent chats stay separate. Use Mission to change leadership and reviews."));
        var goal = new TextBox { Text = saved?.Goal ?? "", MaxLength = 800, MinHeight = 54, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        System.Windows.Automation.AutomationProperties.SetName(goal, "Project goal");
        body.Children.Add(Heading("Goal · leave blank for ongoing work"));
        body.Children.Add(goal);
        var hints = new CheckBox { Content = "Suggest missing specialists in chat", IsChecked = saved?.Suggest ?? true, Margin = new Thickness(0,10,0,8) };
        body.Children.Add(hints);
        var policy = LeadershipFor(owner.Id);
        body.Children.Add(Heading("Lead   " + (policy.Lead ?? "Automatic")));
        if (policy.Reviewer != null) body.Children.Add(Muted("Review   " + policy.Reviewer));
        var roster = new StackPanel { Margin = new Thickness(14,0,0,0) };
        body.Children.Add(new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1,0,0,0), Child = roster, Margin = new Thickness(6,6,0,0) });
        var candidates = new StackPanel();
        var feedback = Muted("");
        var save = Quiet("Save team");
        var build = Quiet("Build a specialist");
        var actions = new WrapPanel { Children = { save, build } };
        body.Children.Add(actions);
        body.Children.Add(feedback);
        body.Children.Add(Heading("Available agents"));
        body.Children.Add(candidates);
        void Draw()
        {
            roster.Children.Clear();
            candidates.Children.Clear();
            foreach (var a in agentProfiles.Where(a => !a.Archived))
            {
                var member = ids.Contains(a.Id);
                var row = new DockPanel { Margin = new Thickness(0,3,0,3) };
                var button = Quiet(member ? "Remove" : "Add");
                System.Windows.Automation.AutomationProperties.SetName(button, $"{button.Content} {a.Name}");
                button.Click += (_,_) => { if (!ids.Remove(a.Id)) ids.Add(a.Id); Draw(); };
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
                row.Children.Add(new StackPanel { Children = { new TextBlock { Text = a.Name + "  ·  " + Stack(a), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, Muted(Cap(a.Role, 160)) } });
                (member ? roster : candidates).Children.Add(row);
            }
            if (roster.Children.Count == 0) roster.Children.Add(Muted("Add an agent below or build your first specialist."));
        }
        Draw();
        ProjectTeam Draft() => new(agentProfiles.Where(a => !a.Archived && ids.Contains(a.Id)).Select(a => a.Id).ToArray(), goal.Text.Trim(), hints.IsChecked == true, saved?.Declined);
        save.Click += (_,_) =>
        {
            var team = Draft();
            if (team.Members.Length == 0) { feedback.Text = "Choose at least one worker."; return; }
            SaveProjectTeam(family, team);
            CloseSettings(this, new RoutedEventArgs());
            OfferTeamGap(team.Goal, false);
        };
        build.Click += (_,_) => BuildForTeam(family, Draft(), "Describe a specialist and the deliverable they own.");
        if (saved != null)
        {
            var notes = Quiet("Open team notes");
            notes.Click += (_,_) => Process.Start(new ProcessStartInfo(TeamMemoryFolder(family)) { UseShellExecute = true });
            actions.Children.Add(notes);
            var disable = Quiet("Stop using team");
            disable.Click += (_,_) => { SaveProjectTeam(family, null); CloseSettings(this, new RoutedEventArgs()); };
            actions.Children.Add(disable);
            if (saved.Declined?.Length > 0)
            {
                var reset = Quiet("Reset dismissed suggestions");
                reset.Click += (_,_) => { saved = saved with { Declined = [] }; feedback.Text = "Save team to restore suggestions."; };
                actions.Children.Add(reset);
            }
        }
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
    }

    private void BuildForTeam(string family, ProjectTeam team, string brief)
    {
        EditAgent(null, brief + (team.Goal.Length > 0 ? "\nProject goal: " + team.Goal : ""), (a, memory) =>
        {
            SaveProjectTeam(family, team with { Members = [.. team.Members.Append(a.Id).Distinct()] });
            RememberTeam(a, "```memory\n" + memory + "\n```", family);
            ComposerStatus.Text = $"{a.Name} joined the team. Review your draft and send when ready.";
        });
    }

    private bool OfferTeamGap(string request, bool sending)
    {
        if (project == null || TeamFor(project.Id) is not { } team || FamilyOf(project.Id) is not { } family ||
            TeamCoverage.Find(request, team, agentProfiles) is not { } gap) return false;
        var chat = project.Id;
        var match = agentProfiles.FirstOrDefault(a => a.Id == gap.ExistingId);
        var title = match == null ? $"Build a specialist for {gap.Specialty.ToLowerInvariant()}?" : $"Add {match.Name} for {gap.Specialty.ToLowerInvariant()}?";
        var yes = Quiet(match == null ? "Yes, open builder" : "Yes, add " + match.Name);
        var no = Quiet(sending ? "No, continue" : "Not now");
        var skip = Quiet("Dismiss for this project");
        var panel = new StackPanel { Children = { Heading(title), Muted("No current member lists this specialty. You can keep the existing team."), new WrapPanel { Children = { yes, no, skip } } } };
        TeamSuggestion.Content = panel;
        async void Choose(object sender, RoutedEventArgs e)
        {
            if (project?.Id != chat || TeamSuggestion.Content != panel) return;
            TeamSuggestion.Content = null;
            if (sender == yes && match == null) { BuildForTeam(family, team, gap.Brief); return; }
            if (sender == yes && match != null) SaveProjectTeam(family, team with { Members = [.. team.Members, match.Id] });
            if (sender == skip) SaveProjectTeam(family, team with { Declined = [.. team.Declined ?? [], gap.Specialty] });
            if (sending && Prompt.Text.Trim() == request) await SubmitAsync();
        }
        yes.Click += Choose;
        no.Click += Choose;
        skip.Click += Choose;
        return true;
    }
}
