using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>What the buttons under a plan message act on. Kept on this PC only: the message itself may sync to teammates, who must not get a buildable plan.</summary>
internal sealed record PlanCard(string EntryId, string Prompt, WorkTask[] Tasks, string? Root, string State = PlanCard.Open)
{
    public const string Open = "Open", Used = "Used", Replaced = "Replaced";
}

// Plan cards: build, edit, and keep their buttons through a redraw or a restart. Only the Build button starts anything.
public partial class MainWindow
{
    private const string PlanCardKey = "plan-cards:"; // ends in ":chat", so deleting the chat deletes its cards (DeckStore.DeleteFor)
    private const string PlanAuthor = "AgentDeck · Plan for review";
    private readonly Dictionary<string, WrapPanel> planRows = [];
    private readonly HashSet<string> planBuilding = [];
    private Action? planStarted; // called once when the approved plan's run has started

    internal static string PlanText(WorkTask[] tasks) => string.Join("\n\n", tasks.Select(t =>
        $"{t.Id}{(t.DependsOn.Length > 0 ? $" (after {string.Join(", ", t.DependsOn)})" : "")} · {t.Title}\n{t.Objective}\nDone when: {t.Acceptance}"));

    /// <summary>The plan without one task. Tasks that waited for it now wait for what it waited for.</summary>
    internal static WorkTask[] WithoutTask(WorkTask[] tasks, string id)
    {
        var gone = tasks.First(t => t.Id == id);
        return tasks.Where(t => t.Id != id)
            .Select(t => t with { DependsOn = t.DependsOn.SelectMany(d => d == id ? gone.DependsOn : [d]).Distinct().ToArray() }).ToArray();
    }

    private PlanCard[] PlanCards(string chat) => store.Load<PlanCard[]>(PlanCardKey + chat, []);
    private PlanCard? PlanAt(string chat, string entryId) => PlanCards(chat).FirstOrDefault(p => p.EntryId == entryId);
    private void SavePlanCards(string chat, IEnumerable<PlanCard> cards)
    {
        var all = cards.ToArray();
        store.Save(PlanCardKey + chat, all.TakeLast(5).ToArray());
        foreach (var dropped in all.SkipLast(5)) RefreshPlanRow(chat, dropped.EntryId);
    }

    private void AddPlanCard(string prompt, WorkTask[] tasks)
    {
        if ((RunChat.Value ?? project?.Id) is not { } chat) return;
        var entry = Stamp(new Entry(PlanAuthor, PlanText(tasks), []));
        // Saved before the message is drawn: drawing it is what adds the buttons.
        SavePlanCards(chat, PlanCards(chat).Append(new PlanCard(entry.Id!, prompt, tasks, projects.FirstOrDefault(p => p.Id == chat)?.Root)));
        AddEntry(entry);
    }

    private void AttachPlanCard(Entry entry, StackPanel card)
    {
        if (entry.Author != PlanAuthor || entry.Id is not { } id || project?.Id is not { } chat) return;
        // The text must still be this plan: what is on screen is what gets built.
        if (PlanAt(chat, id) is not { } plan || entry.Text != PlanText(plan.Tasks)) return;
        var row = planRows[id] = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        card.Children.Add(row);
        DrawPlanRow(row, chat, id);
    }

    private void DrawPlanRow(WrapPanel row, string chat, string entryId)
    {
        row.Children.Clear();
        if (PlanAt(chat, entryId) is not { } plan) return; // older than the last five plans in this chat
        if (planBuilding.Contains(entryId) || plan.State != PlanCard.Open)
        {
            row.Children.Add(new TextBlock { FontSize = 12, Text = planBuilding.Contains(entryId) ? "Building this plan…" : plan.State switch
            {
                PlanCard.Used => "This plan was built.",
                _ => "Replaced by an edited plan."
            } }.Themed(TextBlock.ForegroundProperty, "Muted"));
            return;
        }
        var build = new Button { Content = "Build this plan in a worktree", Margin = new Thickness(0, 0, 8, 0) };
        build.Click += async (_, _) => await BuildPlanAsync(chat, entryId);
        var edit = new Button { Content = "Edit plan", Style = (Style)FindResource("QuietButton") };
        edit.Click += (_, _) => EditPlan(chat, entryId);
        row.Children.Add(build);
        row.Children.Add(edit);
    }

    private void RefreshPlanRow(string chat, string entryId)
    {
        if (planRows.TryGetValue(entryId, out var row)) DrawPlanRow(row, chat, entryId);
    }

    private async Task BuildPlanAsync(string chat, string entryId)
    {
        if (project?.Id != chat || PlanAt(chat, entryId) is not { State: PlanCard.Open } plan) return;
        if (preparing || activeRun is not null) { ComposerStatus.Text = "This chat is busy. Build the plan when the current task finishes."; return; }
        if (project.Root != plan.Root) { ComposerStatus.Text = "This chat's folder changed after the plan was made. Ask for a new plan."; return; }
        if (!Directory.Exists(plan.Root)) { ComposerStatus.Text = "The folder this plan was made for is gone. Choose a folder and ask for a new plan."; return; }
        var typed = Prompt.Text;
        approvedPlan = (plan.Prompt, plan.Tasks);
        RunMode.SelectedItem = "Build";
        Prompt.Text = plan.Prompt;
        planBuilding.Add(entryId);
        RefreshPlanRow(chat, entryId);
        // Saved the moment the run starts, so closing the app during a build cannot bring the button back.
        planStarted = () =>
        {
            SavePlanCards(chat, PlanCards(chat).Select(p => p.EntryId == entryId ? p with { State = PlanCard.Used } : p));
            ClosePlans(r => r.Project == chat && r.Status == "Plan ready for review", "Plan approved");
        };
        try
        {
            // The composer goes back to what was being written, also when the build could not start: the card can still build it.
            await SubmitWithModeAsync(default, () =>
            {
                Prompt.Text = DraftAfterRoutine(typed, plan.Prompt, Prompt.Text);
                Prompt.CaretIndex = Prompt.Text.Length;
            });
        }
        finally
        {
            planBuilding.Remove(entryId);
            // An approval that was never used must not wait for a later message with the same words.
            if (ReferenceEquals(approvedPlan?.Tasks, plan.Tasks)) approvedPlan = null;
            planStarted = null;
            // No run: approval was cancelled or setup failed, so the plan can still be built.
            if (!closed) RefreshPlanRow(chat, entryId);
        }
    }

    /// <summary>Posts the edited plan as a new card and retires the old one, so a message teammates already have is never rewritten. Starts nothing.</summary>
    private void ReplacePlan(string chat, string entryId, WorkTask[] tasks)
    {
        if (project?.Id != chat) throw new InvalidOperationException("Open this plan's chat again to save it.");
        if (planBuilding.Contains(entryId) || PlanAt(chat, entryId) is not { State: PlanCard.Open } old)
            throw new InvalidOperationException("This plan was already built or replaced.");
        if (tasks.Any(t => string.IsNullOrWhiteSpace(t.Title))) throw new InvalidOperationException("Give every task a title.");
        TaskGraph.Validate(tasks);
        if (PlanText(tasks) == PlanText(old.Tasks)) return;
        var entry = Stamp(new Entry(PlanAuthor, PlanText(tasks), []));
        SavePlanCards(chat, PlanCards(chat).Select(p => p.EntryId == entryId ? p with { State = PlanCard.Replaced } : p)
            .Append(old with { EntryId = entry.Id!, Tasks = tasks }));
        AddEntry(entry);
        RefreshPlanRow(chat, entryId);
    }

    private void EditPlan(string chat, string entryId)
    {
        if (PlanAt(chat, entryId) is not { State: PlanCard.Open } plan) return;
        var tasks = plan.Tasks;
        var boxes = new Dictionary<string, (TextBox Title, TextBox Objective, TextBox Acceptance)>();
        var list = new StackPanel();
        static string Typed(TextBox box) => box.Text.Replace("\r\n", "\n").Trim();
        WorkTask[] Read() => tasks.Select(t => t with { Title = Typed(boxes[t.Id].Title), Objective = Typed(boxes[t.Id].Objective), Acceptance = Typed(boxes[t.Id].Acceptance) }).ToArray();
        void Draw()
        {
            list.Children.Clear();
            boxes.Clear();
            foreach (var task in tasks)
            {
                TextBox Field(string label, string text, bool lines)
                {
                    list.Children.Add(new TextBlock { Text = label, FontSize = 12 }.Themed(TextBlock.ForegroundProperty, "Muted"));
                    var box = new TextBox { Text = text, TextWrapping = TextWrapping.Wrap, AcceptsReturn = lines, MaxHeight = 180, Margin = new Thickness(0, 4, 0, 8),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    AutomationProperties.SetName(box, $"{label}, task {task.Id}");
                    list.Children.Add(box);
                    return box;
                }
                var head = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
                var remove = new Button { Content = "Remove", Style = (Style)FindResource("QuietButton"), IsEnabled = tasks.Length > 1 };
                AutomationProperties.SetName(remove, "Remove task " + task.Id);
                remove.Click += (_, _) => { tasks = WithoutTask(Read(), task.Id); Draw(); };
                DockPanel.SetDock(remove, Dock.Right);
                head.Children.Add(remove);
                head.Children.Add(new TextBlock { Text = task.Id + (task.DependsOn.Length > 0 ? $" (after {string.Join(", ", task.DependsOn)})" : ""),
                    FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                list.Children.Add(head);
                boxes[task.Id] = (Field("Title", task.Title, false), Field("Objective", task.Objective, true), Field("Done when", task.Acceptance, true));
            }
        }
        Draw();
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);
        var save = new Button { Content = "Save as a new plan", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("QuietButton") };
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(cancel);
        var foot = new StackPanel();
        foot.Children.Add(status);
        foot.Children.Add(actions);
        var body = new DockPanel { Margin = new Thickness(20) };
        var note = new TextBlock { Text = "Saving adds the edited plan to the chat. Nothing runs until you choose Build.", FontSize = 12, TextWrapping = TextWrapping.Wrap }.Themed(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(note, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        body.Children.Add(note);
        body.Children.Add(foot);
        body.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var dialog = new Window { Owner = LiveOwner(this), Title = "Edit plan", Width = 640, Height = 640, Background = (Brush)FindResource("Canvas"),
            Foreground = (Brush)FindResource("Text"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
        save.Click += (_, _) =>
        {
            try { ReplacePlan(chat, entryId, Read()); dialog.Close(); }
            catch (InvalidOperationException ex) { status.Text = ex.Message; }
        };
        dialog.ShowDialog();
    }
}
