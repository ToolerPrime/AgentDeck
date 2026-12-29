using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    internal static ToolProgress NativeProgress(string name, JsonObject args)
    {
        string? Arg(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;
        if (name == "gmail_lookup") return new("Gmail", "Filtering Gmail results locally");
        if (name == "terminal_run") return ToolProgress.Command(Arg("command") ?? "");
        var brand = name.Split('_')[0] switch
        {
            "browser" or "web" => ToolProgress.Site(Arg("url")),
            "github" => "GitHub",
            "terminal" => "Terminal",
            "file" or "files" => "Files",
            "computer" => "Desktop",
            _ => "Tools"
        };
        var label = name switch
        {
            "file_read" => "Reading a file",
            "browser_open" => "Opening a page",
            "web_read" => "Reading a page",
            "browser_download" or "download_file" => "Downloading a file",
            "brain_search" => "Searching Second Brain",
            "agent_update" => "Updating agent settings",
            "skill_find" => "Searching for skills",
            "skill_install" => "Installing a skill",
            _ => Doing(name, args)
        };
        if (label == "Working") label = "Using " + name.Replace('_', ' ');
        return new(brand, label);
    }

    private void Track(string id, ToolProgress step)
    {
        if (!live.TryGetValue(id, out var chat)) return;
        chat.BotOutputUntil = 0;
        chat.BotToolUntil = Environment.TickCount64 + 2000;
        if (step.Label != "Waiting for approval" && chat.Checklist.Update(step.Brand, step.Label == "Permission declined" ? "blocked" : "active")
            && project?.Id == id) DrawChecklist(chat);
        if (!chat.Used.Any(u => u.Brand == step.Brand)) chat.Used.Add(step);
        if (chat.Steps.LastOrDefault() == step)
        {
            if (project?.Id == id) ThinkingLabel.Text = step.Label;
            return;
        }
        chat.Steps.Add(step);
        if (chat.Steps.Count > 80) chat.Steps.RemoveAt(0);
        if (project?.Id == id && ThinkingRow.Visibility == Visibility.Visible) DrawProgress(step);
    }

    private FrameworkElement ProgressIcon(string brand, double size)
    {
        if (Brand.Slug(brand) is not null) return Brand.Badge(brand, size);
        var glyph = brand switch { "Terminal" => "\uE756", "Files" => "\uE8B7", "Desktop" => "\uE7F4", "Tools" => "\uE713", _ => "\uE774" };
        return new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = size - 2,
            VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Muted") };
    }

    private FrameworkElement StepSummary(ToolProgress[] steps)
    {
        var history = new StackPanel { Margin = new Thickness(12, 3, 0, 6) };
        foreach (var step in steps) history.Children.Add(StepLine(step));
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(ProgressIcon(steps[^1].Brand, 18));
        header.Children.Add(new TextBlock { Text = steps.Length == 1 ? "1 task step" : $"{steps.Length} task steps",
            Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8, 0, 0, 0), FontSize = 13 });
        return new Expander { Header = header, Content = history, Margin = new Thickness(0, 4, 0, 10) };
    }

    private void DrawProgress(ToolProgress step)
    {
        ThinkingDots.Visibility = Visibility.Collapsed;
        StepLogo.Visibility = Visibility.Visible;
        StepLogo.Content = ProgressIcon(step.Brand, 20);
        ThinkingLabel.Text = step.Label;
        if (ProgressSteps.Children.Count >= 80) ProgressSteps.Children.RemoveAt(0);
        ProgressSteps.Children.Add(StepLine(step));
        if (ProgressToggle.IsChecked == true) FollowEnd();
    }

    private DockPanel StepLine(ToolProgress step)
    {
        var line = new DockPanel { Margin = new Thickness(0, 4, 6, 4) };
        line.Children.Add(ProgressIcon(step.Brand, 16));
        line.Children.Add(new TextBlock { Text = step.Label, FontSize = 13, Margin = new Thickness(9, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("Muted") });
        return line;
    }
}
