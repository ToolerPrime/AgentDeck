using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    internal static WorkTask[]? ReadPlan(string raw)
    {
        var text = TextSafety.Answer(raw).Trim();
        if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase) && text.EndsWith("```")) text = text[7..^3].Trim();
        if (!text.StartsWith('{')) return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.Get("tasks") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() is < 1 or > TaskGraph.MaxTasks) return null;
            var tasks = new List<WorkTask>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.Str("id") is not { } id || item.Str("title") is not { } title || item.Str("objective") is not { } objective || item.Str("acceptance") is not { } acceptance) return null;
                var dependencies = item.Get("dependsOn").Items().Select(x => x.GetString() ?? "").ToArray();
                tasks.Add(new(id, title, objective, acceptance, dependencies));
            }
            TaskGraph.Validate(tasks);
            return tasks.ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private FrameworkElement WorkPlanCard(WorkTask[] tasks)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = $"Task plan · {tasks.Length} task{(tasks.Length == 1 ? "" : "s")}", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var task in tasks)
        {
            var section = new StackPanel { Margin = new Thickness(0, 12, 0, 4) };
            section.Children.Add(new TextBlock { Text = task.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            section.Children.Add(new TextBlock { Text = task.Objective, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
            if (task.DependsOn.Length > 0)
                section.Children.Add(new TextBlock { Text = "After: " + string.Join(", ", task.DependsOn.Select(id => tasks.First(t => t.Id == id).Title)), FontSize = 12, Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
            section.Children.Add(new Expander { Header = "Completion criteria", Foreground = (Brush)FindResource("Muted"), Content = new TextBlock { Text = task.Acceptance, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) } });
            System.Windows.Automation.AutomationProperties.SetName(section, task.Title);
            body.Children.Add(section);
        }
        return new Border { Tag = "work-plan", Child = body };
    }

    internal static string DisplayAuthor(string author) => System.Text.RegularExpressions.Regex.Replace(author.Replace("Ultron / ", "Watts / ").Replace("Codex · Codex · ", "Codex · ").Replace("Claude · Claude · ", "Claude · "), @"Task [a-z0-9-]+ · ", "Task · ");
}
