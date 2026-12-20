using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AgentDeck;

/// <summary>Settings search over the built pages: every label, check box, choice, tooltip and accessible name is searchable text.</summary>
internal static class SettingsSearch
{
    internal const string FoldTag = "settings-fold";

    internal sealed record Hit(string Page, string Text, FrameworkElement Element);

    internal static IEnumerable<Hit> Find(IEnumerable<(string Title, FrameworkElement Page)> pages, string[] words)
    {
        bool Match(string text) => words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        foreach (var (title, page) in pages)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Match(title) && page is Panel { Children.Count: > 0 } p && p.Children[0] is FrameworkElement first && seen.Add(title))
                yield return new Hit(title, title, first);
            foreach (var (element, text) in Texts(page))
            {
                var line = text.ReplaceLineEndings(" ").Trim();
                if (line.Length == 0 || !Match(line) || !seen.Add(line)) continue;
                yield return new Hit(title, line.Length > 90 ? line[..87] + "..." : line, element);
            }
        }
    }

    // Walks the logical tree, so pages that are hidden (and rows folded shut) are searched too.
    private static IEnumerable<(FrameworkElement, string)> Texts(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is FrameworkElement fe)
            {
                var parts = new[]
                {
                    fe switch { TextBlock t => t.Text, ContentControl { Content: string s } => s, _ => null },
                    fe is ItemsControl items ? string.Join(" ", items.Items.OfType<string>()) : null,
                    fe.ToolTip as string,
                    fe is TextBlock ? null : AutomationProperties.GetName(fe),
                };
                foreach (var part in parts.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
                    yield return (fe, part!);
            }
            foreach (var inner in Texts(child)) yield return inner;
        }
    }

    /// <summary>Opens any folded row the element sits in, so it can be shown.</summary>
    internal static void Reveal(FrameworkElement element)
    {
        for (DependencyObject? p = element; p is not null; p = LogicalTreeHelper.GetParent(p))
            if (p is FrameworkElement { Tag: FoldTag } fold) fold.Visibility = Visibility.Visible;
    }

    /// <summary>The control to focus for a hit: the element itself, or the control it labels (a check box's text, a button's caption).</summary>
    internal static Control? Target(FrameworkElement element)
    {
        for (DependencyObject? p = element; p is not null; p = LogicalTreeHelper.GetParent(p))
            if (p is Control { Focusable: true } c and not ScrollViewer) return c;
        return null;
    }
}
