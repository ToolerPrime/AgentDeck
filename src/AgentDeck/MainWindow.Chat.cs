using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Chat extras: the "Used X, ran N commands" line, copy and reply on every message, and cards for files agents hand back.
public partial class MainWindow
{
    private readonly List<AgentUse> runActivity = [];
    internal readonly List<AgentUse> sessionActivity = [];
    private TextBlock? activityLine;

    private void InitChat()
    {
        void Used(AgentUse item) => Dispatcher.InvokeAsync(() => OnActivity(item));
        AgentActivity.Used += Used;
        Closed += (_, _) => AgentActivity.Used -= Used;
    }

    internal void OnActivity(AgentUse item)
    {
        runActivity.Add(item);
        sessionActivity.Add(item);
        if (activeRun is not null || RunChat.Value is not null) { RefreshOverview(); return; }
        if (activityLine is null)
        {
            activityLine = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 13, Margin = new Thickness(14, 0, 0, 10), TextTrimming = TextTrimming.CharacterEllipsis };
            Conversation.Children.Add(activityLine);
        }
        activityLine.Text = "⚡  " + AgentActivity.Summary(runActivity);
        activityLine.ToolTip = string.Join("\n", runActivity.Select(a => $"{a.Kind}: {a.Detail}"));
        RefreshOverview();
    }

    private void StartActivity()
    {
        runActivity.Clear();
        activityLine = null;
    }

    // One look for every action under a message: same stroke icon, size, spacing and theme color.
    internal Button ActionButton(string path, string tip, Action act, bool active = false)
    {
        var icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(path), Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = (Brush)FindResource(active ? "Mint" : "Text"), Opacity = active ? 1 : 0.7 };
        var button = new Button { Content = icon, Style = (Style)FindResource("QuietButton"), ToolTip = tip, Padding = new Thickness(0), Width = 28, Height = 28, MinWidth = 28, MinHeight = 28,
            Margin = new Thickness(0, 0, 2, 0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => act();
        return button;
    }

    // Double-click copies the whole thing (a message, an author or agent name) instead of one word, and selects it where text can be selected.
    // Dragging still selects part of a message.
    internal static Func<string, bool> CopyText = TryCopy; // tests swap this so they never touch the shared clipboard
    internal T CopyOnDoubleClick<T>(T element, Func<T, string> text) where T : UIElement
    {
        element.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2 || text(element).Trim() is not { Length: > 0 } value) return;
            (element as System.Windows.Controls.Primitives.TextBoxBase)?.SelectAll();
            ComposerStatus.Text = CopyText(value) ? "Copied." : "Copy failed. Try again.";
            e.Handled = true;
        };
        return element;
    }

    internal static string? MentionHandle(string? login) =>
        login is { Length: > 0 and <= 39 } && login[0] != '-' && login[^1] != '-' &&
        !login.Equals("agent", StringComparison.OrdinalIgnoreCase) && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? "@" + login : null;

    private FrameworkElement HumanHeader(Entry entry, bool mine)
    {
        var sender = string.IsNullOrWhiteSpace(entry.Sender) ? (mine ? settings.UserName : "Participant") : entry.Sender;
        var header = CopyOnDoubleClick(new TextBlock
        {
            Text = Header(entry with { Sender = sender }), FontSize = 12, MaxWidth = bubbleMax,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 0, 14, 6),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left
        }.Themed(TextBlock.ForegroundProperty, "Muted"), t => t.Text);
        if (mine || !IsCloud(project?.Team)) return header;

        var bar = new WrapPanel { MaxWidth = bubbleMax, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(header);
        void ActionLink(string label, string tip, Action action)
        {
            var button = Quiet(label);
            button.ToolTip = tip;
            button.Margin = new Thickness(0, 0, 6, 4);
            button.Padding = new Thickness(6, 1, 6, 1);
            button.FontSize = 12;
            System.Windows.Automation.AutomationProperties.SetName(button, tip);
            button.Click += (_, _) => action();
            bar.Children.Add(button);
        }
        if (MentionHandle(entry.Sender) is { } handle)
            ActionLink("@ Mention", $"Mention {handle} in this shared chat", () =>
            {
                if (!Prompt.Text.StartsWith(handle + " ", StringComparison.OrdinalIgnoreCase))
                    Prompt.Text = handle + " " + Prompt.Text;
                Prompt.CaretIndex = Prompt.Text.Length;
                Prompt.Focus();
            });
        if (CanReviewSharedRequest(entry))
            ActionLink("Review with agent", $"Review {sender}'s request with your agent", () => ReviewSharedRequest(entry));
        return bar;
    }

    // Copy and reply under each message; faint until the pointer is over the message.
    private FrameworkElement MessageActions(Entry entry)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(ActionButton("M9,9 H20 V20 H9 Z M5,15 V4 H15", "Copy", () =>
        {
            ComposerStatus.Text = TryCopy(TextSafety.Answer(entry.Text)) ? "Copied." : "Copy failed. Try again.";
        }));
        bar.Children.Add(ActionButton("M9,14 L4,9 L9,4 M4,9 H14 A6,6 0 0 1 14,21 H11", "Reply", () => ReplyTo(entry)));
        return bar;
    }

    // Quotes the message into the composer so the agent knows exactly what you mean.
    internal void ReplyTo(Entry entry)
    {
        var text = TextSafety.Answer(entry.Text).Trim();
        var quote = string.Join("\n", Cap(text, 400).Split('\n').Take(6).Select(l => "> " + l));
        var handle = entry.Author == "You" && IsCloud(project?.Team) && entry.Origin != machine ? MentionHandle(entry.Sender) : null;
        Prompt.Text = (handle is null ? $"> {entry.Author}:\n" : handle + "\n") + quote + "\n\n" + Prompt.Text;
        Prompt.CaretIndex = Prompt.Text.Length;
        Prompt.Focus();
    }

    [GeneratedRegex(@"(?<![\w/])[A-Za-z]:[\\/][^\s""'<>|*?\r\n`]+\.[A-Za-z0-9]{1,8}\b")]
    private static partial Regex FilePaths();

    internal static string[] HandedFiles(string text) =>
        FilePaths().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ')', ';')).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Take(8).ToArray();

    private void AddFileCards(Panel card, string raw)
    {
        var files = HandedFiles(raw);
        var old = card.Children.OfType<FrameworkElement>().FirstOrDefault(x => x.Tag as string == "files");
        if (old?.ToolTip as string == string.Join("|", files)) return;
        if (old is not null) card.Children.Remove(old);
        if (files.Length == 0) return;
        var panel = new WrapPanel { Tag = "files", ToolTip = string.Join("|", files) };
        ToolTipService.SetIsEnabled(panel, false);
        foreach (var file in files) panel.Children.Add(FileCard(file));
        card.Children.Add(panel);
    }

    // A file an agent made: open it, show it in its folder, or save a copy somewhere else.
    internal FrameworkElement FileCard(string path)
    {
        var info = new FileInfo(path);
        var grid = new DockPanel();
        var kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        grid.Children.Add(new Border { Width = 36, Height = 40, CornerRadius = new CornerRadius(8), Background = (Brush)FindResource("Line"), Margin = new Thickness(0, 0, 12, 0),
            Child = new TextBlock { Text = kind.Length > 4 ? kind[..4] : kind, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Muted"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        DockPanel.SetDock(grid.Children[0], Dock.Left);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Button Act(string glyph, string name, Action act)
        {
            var b = new Button { Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 6, 8, 6), ToolTip = name,
                Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 } };
            System.Windows.Automation.AutomationProperties.SetName(b, $"{name} {info.Name}");
            b.Click += (_, _) =>
            {
                try { act(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { ComposerStatus.Text = ex.Message; }
            };
            return b;
        }
        if (FileViewer.Supports(path)) actions.Children.Add(Act("\uE8FF", "View", () => FileViewer.Show(this, path)));
        actions.Children.Add(Act("", "Open", () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })));
        actions.Children.Add(Act("", "Show in folder", () => Process.Start("explorer.exe", $"/select,\"{path}\"")));
        actions.Children.Add(Act("", "Save a copy", () =>
        {
            var save = new Microsoft.Win32.SaveFileDialog { FileName = info.Name };
            if (save.ShowDialog(this) == true) File.Copy(path, save.FileName, true);
        }));
        DockPanel.SetDock(actions, Dock.Right);
        grid.Children.Add(actions);
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = info.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path });
        name.Children.Add(new TextBlock { Text = Size(info.Exists ? info.Length : 0), Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
        grid.Children.Add(name);
        return new Border { Child = grid, Background = (Brush)FindResource("Control"), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 10, 8, 10),
            Margin = new Thickness(0, 10, 8, 0), MinWidth = 280, MaxWidth = 420 };
    }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} kB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    private const string HandOffHint = "To hand the user a finished file (document, audio, video, image, anything), save it on this PC and write its full path on its own line; AgentDeck shows it as a card with Open and Show in folder.\n";
}
