using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AgentDeck;

/// <summary>No unreadable text, in any theme: reads the colors of the text the window really draws against what is behind it.
/// Catches white on white, black on black and text that takes the wrong brush on a colored surface.</summary>
internal static class ContrastChecks
{
    private const double Floor = 4.5; // WCAG's minimum for normal text

    public static void Run() => TestWindow.Run(Path.Combine(Path.GetTempPath(), "AgentDeck-contrast", Guid.NewGuid().ToString("N")), ChecksAsync);

    private static Task ChecksAsync(MainWindow window, DeckStore store)
    {
        if (Appearance.Contrast(Colors.White, Colors.White) != 1 || Appearance.Contrast(Colors.White, Colors.Black) < 20.9) throw new InvalidOperationException("The contrast formula is wrong");
        var bad = new List<string>();
        var texts = 0;
        window.Field<List<AgentProfile>>("agentProfiles").AddRange([new("a1", "Felix", "Claude Opus", null, "Coder"), new("a2", "Victoria", "Codex", null, "Writer")]);
        window.Invoke("RefreshAgents", [null]);
        window.SetProjectsForTests(new Project("a", "Alpha", null, ""));
        foreach (var theme in Appearance.Themes)
        {
            var c = Appearance.Palette(theme).Select(h => Appearance.Parse(h)!.Value).ToArray();
            var mine = Appearance.Bubble(theme);
            void Pair(string what, Color text, Color back, double least) { if (Appearance.Contrast(text, back) is var r && r < least) bad.Add($"{theme}: {what} is {r:0.0}:1, needs {least}:1"); }
            for (var back = 0; back < 3; back++) { Pair("text", c[4], c[back], Floor); Pair("muted text", c[5], c[back], Floor); }
            Pair("button text on the accent", Appearance.OnAccent(theme), c[6], Floor);
            Pair("your message", mine.Text, mine.Fill, Floor);
            Pair("a link in your message", mine.Link, mine.Fill, Floor);

            // The bubble shapes follow the saved theme, so save it the way Settings does
            typeof(MainWindow).GetField("settings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, window.Field<Settings>("settings") with { Theme = theme });
            window.ApplyAppearance();
            window.Field<Panel>("Conversation").Children.Clear();
            window.Invoke("AddEntry", new Entry("You", "Check `this` and https://example.com/listing", []));
            window.Invoke("AddEntry", new Entry("Nova", "**Done.** See https://example.com/report\n\n| Page | After |\n|---|---|\n| Home | 1.9 s |\n\n```powershell\nnpm run build\n```", []));
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(1320, 820)); root.Arrange(new Rect(0, 0, 1320, 820)); root.UpdateLayout();
            Walk(root, c[0], theme, bad, ref texts);
            if (theme is not ("Grok Bot Light" or "Grok Bot Dark" or "Light" or "AgentDeck")) continue;
            window.Invoke("EditSettings", [null]);
            var body = window.Field<StackPanel>("SettingsBody");
            var list = (StackPanel)body.Children[0];
            foreach (var page in new[] { "Look and sound", "Keys and logins", "Providers", "Local models", "Routing", "Computer and browser", "Going Dark", "Ultron", "Hermes" })
            {
                RenderAudit.Press(list, page);
                root.Measure(new Size(1320, 820)); root.Arrange(new Rect(0, 0, 1320, 820)); root.UpdateLayout();
                Walk(window.Field<FrameworkElement>("SettingsPanel"), c[1], theme + ", " + page, bad, ref texts);
                RenderAudit.Press(body.Children.OfType<StackPanel>().First(p => p.Visibility == Visibility.Visible), "Back to settings");
            }
            window.Field<FrameworkElement>("SettingsPanel").Visibility = Visibility.Collapsed;
        }
        if (texts < Appearance.Themes.Length * 20) throw new InvalidOperationException($"Only {texts} texts were read, so the window did not draw");
        if (bad.Count > 0) throw new InvalidOperationException("Unreadable text:\n" + string.Join("\n", bad.Distinct()));
        Console.WriteLine($"PASS: Every text is readable on its background in all {Appearance.Themes.Length} themes ({texts} texts read)");
        return Task.CompletedTask;
    }

    private static void Walk(DependencyObject node, Color behind, string theme, List<string> bad, ref int texts)
    {
        if (node is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: < 0.05 } or UIElement { IsEnabled: false }) return;
        var fill = node switch { Border b => b.Background, Panel p => p.Background, Control k when k is not (TextBox or RichTextBox) => null, TextBlock t => t.Background, _ => null };
        if (fill is SolidColorBrush solid) behind = Over(solid.Color, solid.Opacity, behind);
        void Read(Brush? ink, string text, ref int count)
        {
            if (ink is not SolidColorBrush brush || string.IsNullOrWhiteSpace(text)) return;
            count++;
            if (Appearance.Contrast(Over(brush.Color, brush.Opacity, behind), behind) is var r && r < Floor) bad.Add($"{theme}: \"{text.Trim()[..Math.Min(40, text.Trim().Length)]}\" is {r:0.0}:1 ({brush.Color} on {behind})");
        }
        if (node is TextBlock block) Read(block.Foreground, block.Text, ref texts);
        else if (node is TextBox box) Read(box.Foreground, box.Text, ref texts);
        else if (node is RichTextBox rich)
            foreach (var run in Runs(rich.Document.Blocks)) Read(run.Foreground, run.Text, ref texts);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            // A disc or plate drawn first in a grid is what the letter after it sits on (an avatar).
            if (node is Grid && child is System.Windows.Shapes.Shape { ActualWidth: >= 20, Fill: SolidColorBrush disc }) behind = Over(disc.Color, disc.Opacity, behind);
            else Walk(child, behind, theme, bad, ref texts);
        }
    }

    private static IEnumerable<Run> Runs(object part) => part switch
    {
        Run run => [run],
        Span span => span.Inlines.SelectMany(Runs),
        Paragraph paragraph => paragraph.Inlines.SelectMany(Runs),
        BlockCollection blocks => blocks.SelectMany(Runs),
        System.Windows.Documents.List list => list.ListItems.SelectMany(i => Runs(i.Blocks)),
        Table table => table.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).SelectMany(x => Runs(x.Blocks)),
        _ => [],
    };

    private static Color Over(Color top, double opacity, Color under)
    {
        var a = top.A / 255d * opacity;
        byte Mix(byte t, byte u) => (byte)Math.Round(t * a + u * (1 - a));
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }
}
