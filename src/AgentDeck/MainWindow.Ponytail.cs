using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private static readonly string[] PonyLevels = ["off", "lite", "full", "ultra"];
    private static bool PonyPath(string path) => Path.GetFileName(Path.GetDirectoryName(path))?.Equals("ponytail", StringComparison.OrdinalIgnoreCase) == true;

    private string PonyInstructions(string mode)
    {
        var skill = AttachableSkills().FirstOrDefault(s => s.Name == "ponytail" && !HiddenSkillPaths.Contains(s.Path));
        var rules = skill is null ? "Use the smallest complete change. Reuse existing code, prefer standard libraries, and verify the result." : CapabilityRegistry.Instructions(skill);
        return "Coding tasks only. Ignore this section for non-coding work.\n" + rules +
            "\nThe current Ponytail mode for this turn is " + mode + ". " + (mode switch
            {
                "lite" => "Implement the request and briefly mention a simpler alternative.",
                "ultra" => "Challenge unnecessary requirements and propose a smaller solution while meeting explicit requirements.",
                _ => "Use the simplest complete implementation and check affected callers."
            });
    }

    private void SetPony(string mode)
    {
        if (project is null) return;
        if (!PonyLevels.Contains(mode)) { ComposerStatus.Text = "Choose off, lite, full or ultra."; return; }
        store.Save("pony-mode:" + project.Id, mode);
        ShowPony(true);
        ComposerStatus.Text = $"Ponytail {mode} for this chat. Applies to the next coding request.";
    }

    private sealed record PonyUsage(int Turns = 0, long Tokens = 0, int Reports = 0, double Seconds = 0);
    private void SavePonyUsage(string id, TimeSpan duration, long tokens, int reports)
    {
        var old = store.Load("pony-stats:" + id, new PonyUsage());
        store.Save("pony-stats:" + id, new PonyUsage(old.Turns + 1, old.Tokens + tokens, old.Reports + reports, old.Seconds + duration.TotalSeconds));
        if (project?.Id == id && PonyPanel.Visibility == Visibility.Visible) ShowPony(true, false);
    }

    private void ShowPony(bool open, bool save = true)
    {
        if (project is null) return;
        if (save) store.Save("pony-open:" + project.Id, open);
        PonyPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;
        var mode = store.Load("pony-mode:" + project.Id, "");
        PonyButtons.Children.Clear();
        void Add(string title, Action action, string tip, bool selected = false)
        {
            var b = new Button { Content = title, ToolTip = tip, Padding = new Thickness(8, 3, 8, 3), MinHeight = 26, FontSize = 13 };
            if (!selected) b.Style = (Style)FindResource("QuietButton");
            else { b.Background = (Brush)FindResource("Text"); b.Foreground = (Brush)FindResource("Canvas"); }
            b.Click += (_, _) => action();
            PonyButtons.Children.Add(b);
        }
        PonyButtons.Children.Add(new TextBlock { Text = "Ponytail", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 9, 0) });
        foreach (var level in PonyLevels) Add(level, () => SetPony(level), level switch
        {
            "lite" => "Build it and name the simpler alternative.",
            "full" => "Use the smallest complete change and verify it.",
            "ultra" => "Also challenge unnecessary scope.",
            _ => "Disable Ponytail for this chat."
        }, level == mode);
        Add("Copy", () => { if (entries.LastOrDefault(e => e.Author != "You" && e.Text.Length > 0) is { } reply) CopyText(reply.Text); }, "Copy the latest reply");
        Add("Review", () => PreparePony("review"), "Prepare a review of the latest changes");
        Add("Audit", () => PreparePony("audit"), "Prepare an audit of this project");
        Add("Board", () => ShowTool("Mission"), "Open the mission board");
        Add("Compact", () => { if (activeRun is null) Compact(); else ComposerStatus.Text = "Wait for the current run before compacting."; }, "Archive earlier messages and keep recent context");
        Add("×", () => ShowPony(false), "Hide panel without changing mode");
        var totals = store.Load("pony-stats:" + project.Id, new PonyUsage());
        var count = totals.Reports > 0 ? $"{totals.Tokens:N0} reported tokens" : "Tokens unavailable";
        PonyStats.Text = (mode == "" ? "Auto · " : "") + $"{totals.Turns} turns  ·  {count}  ·  {TimeSpan.FromSeconds(totals.Seconds):g} elapsed";
    }

    private void PreparePony(string action)
    {
        var skill = AttachableSkills().FirstOrDefault(s => s.Name == "ponytail-" + action && !HiddenSkillPaths.Contains(s.Path));
        if (skill is not null && !selectedSkills.Contains(skill)) selectedSkills = [.. selectedSkills, skill];
        RefreshSkillsLabel();
        if (Prompt.Text.Length == 0) Prompt.Text = action == "review" ? "Review the latest changes and report concrete issues." : "Audit this project for unnecessary complexity and report findings.";
        Prompt.Focus();
    }
}
