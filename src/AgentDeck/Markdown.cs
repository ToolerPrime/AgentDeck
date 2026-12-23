using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace AgentDeck;

/// Renders the small markdown subset agents write (headings, bullets, bold, italic, inline code) into a FlowDocument.
/// <summary>Streaming text fades in word by word: segment i starts at Starts[i] (an index into the rendered text) and is Ages[i] of the way to fully shown.</summary>
internal sealed class Fade(int[] starts, double[] ages, Color color)
{
    public const double Millis = 320;
    private readonly Dictionary<int, Brush> brushes = [];
    public int First => starts[0];
    public int Segment(int position) { var i = Array.BinarySearch(starts, position); return i >= 0 ? i : ~i - 1; }
    public int End(int segment) => segment + 1 < starts.Length ? starts[segment + 1] : int.MaxValue;
    public Brush? Brush(int segment)
    {
        if (segment < 0) return null;
        if (brushes.TryGetValue(segment, out var made)) return made;
        var brush = new SolidColorBrush(color) { Opacity = ages[segment] };
        brush.BeginAnimation(System.Windows.Media.Brush.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(Math.Max(1, (1 - ages[segment]) * Millis))));
        return brushes[segment] = brush;
    }
}

internal static partial class Markdown
{
    [GeneratedRegex(@"\*\*(.+?)\*\*|__(.+?)__|`([^`]+)`|(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?!\w)")]
    private static partial Regex Inline();

    [GeneratedRegex(@"^(#{1,4})\s+(.*)$|^(\s*)([-*•]|\d+[.)])\s+(.*)$")]
    private static partial Regex Block();

    public static FlowDocument Render(string text, Brush codeBackground, Fade? fade = null,
        IReadOnlyList<(string Title, Uri Url)>? sources = null, Action<Uri>? openSource = null)
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0) };
        var offset = 0;
        var lines = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (i + 1 < lines.Length && line.Contains('|') && lines[i + 1].Contains('-')
                && ReadTable(lines, ref i, ref offset, codeBackground, fade, sources, openSource) is { } table)
            {
                doc.Blocks.Add(table);
                continue;
            }
            var lineStart = offset;
            offset += line.Length + 1;
            var p = new Paragraph { Margin = new Thickness(0) };
            var block = Block().Match(line);
            var body = line;
            if (block.Success && block.Groups[1].Success)
            {
                body = block.Groups[2].Value;
                p.FontSize = MainWindow.ChatSize + (block.Groups[1].Length <= 2 ? 2 : 1);
                p.FontWeight = FontWeights.SemiBold;
                p.Margin = new Thickness(0, 10, 0, 5);
            }
            else if (block.Success)
            {
                var bullet = block.Groups[4].Value;
                p.Margin = new Thickness(14 + block.Groups[3].Length * 6, 0, 0, 0);
                p.TextIndent = -14;
                p.Inlines.Add(new Run(char.IsDigit(bullet[0]) ? bullet + " " : "•  "));
                body = block.Groups[5].Value;
            }
            if (body.Length == 0) p.LineHeight = 9;
            CellInlines(p.Inlines, body, codeBackground, fade, lineStart + Math.Max(0, line.IndexOf(body, StringComparison.Ordinal)), sources, openSource);
            doc.Blocks.Add(p);
        }
        return doc;
    }

    [GeneratedRegex(@"^:?-{3,}:?$")]
    private static partial Regex Divider();

    // Keep the source position of each cell for the same streaming fade as normal paragraphs.
    private static List<(string Body, int Start)> Cells(string line)
    {
        var cells = new List<(string, int)>();
        var start = line.Length - line.TrimStart().Length;
        var end = line.TrimEnd().Length;
        if (start < end && line[start] == '|') start++;
        for (var i = start; i <= end; i++)
        {
            if (i < end && line[i] == '\\') { i++; continue; }
            if (i < end && line[i] == '`' && line.IndexOf('`', i + 1) is var close && close > i) { i = close; continue; }
            if (i < end && line[i] != '|') continue;
            if (i == end && i == start) break;
            var raw = line[start..i];
            cells.Add((raw.Trim().Replace(@"\|", "|"), start + raw.Length - raw.TrimStart().Length));
            start = i + 1;
        }
        return cells;
    }

    private static Table? ReadTable(string[] lines, ref int index, ref int offset, Brush tint, Fade? fade,
        IReadOnlyList<(string Title, Uri Url)>? sources, Action<Uri>? openSource)
    {
        var headings = Cells(lines[index]);
        var rules = Cells(lines[index + 1]);
        if (headings.Count == 0 || headings.Count != rules.Count || rules.Any(r => !Divider().IsMatch(r.Body))) return null;
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 6) };
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        for (var col = 0; col < headings.Count; col++)
            table.Columns.Add(new TableColumn { Width = new GridLength(headings.Count == 2 && col == 1 ? 2 : 1, GridUnitType.Star) });

        void Row(List<(string Body, int Start)> cells, int position, bool header)
        {
            var row = new TableRow();
            group.Rows.Add(row);
            row.FontSize = MainWindow.ChatSize - 1;
            if (header) row.FontWeight = FontWeights.SemiBold;
            for (var col = 0; col < rules.Count; col++)
            {
                var rule = rules[col].Body;
                var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = !rule.EndsWith(':') ? TextAlignment.Left
                    : rule.StartsWith(':') ? TextAlignment.Center : TextAlignment.Right };
                if (col < cells.Count)
                    CellInlines(paragraph.Inlines, cells[col].Body, tint, fade, position + cells[col].Start, sources, openSource);
                row.Cells.Add(new TableCell(paragraph)
                {
                    Padding = new Thickness(0, 8, 9, 8), BorderBrush = tint, BorderThickness = new Thickness(0, 0, 0, header ? 1 : 0.5)
                });
            }
        }

        Row(headings, offset, true);
        offset += lines[index].Length + lines[index + 1].Length + 2;
        index++;
        while (index + 1 < lines.Length && lines[index + 1].Contains('|'))
        {
            var cells = Cells(lines[index + 1]);
            if (cells.Count == 0 || cells.Count > headings.Count) break; // never discard extra content
            Row(cells, offset, false);
            offset += lines[++index].Length + 1;
        }
        return table;
    }

    // ShowAnswer has extracted links as numbered sources. Never launch a raw cell value.
    [GeneratedRegex(@"\[(\d+)\]")]
    private static partial Regex Reference();

    private static void CellInlines(InlineCollection target, string text, Brush tint, Fade? fade, int start,
        IReadOnlyList<(string Title, Uri Url)>? sources, Action<Uri>? openSource)
    {
        var at = 0;
        if (sources is { Count: > 0 } && openSource is not null)
            foreach (Match marker in Reference().Matches(text))
            {
                if (!int.TryParse(marker.Groups[1].Value, out var n) || n < 1 || n > sources.Count) continue;
                var uri = sources[n - 1].Url;
                if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) continue;
                var title = sources[n - 1].Title;
                var named = title.Length > 0 && text[at..marker.Index].EndsWith(title + " ", StringComparison.Ordinal);
                var begin = named ? marker.Index - title.Length - 1 : marker.Index;
                AddInlines(target, text[at..begin], tint, fade, start + at);
                var brand = ToolProgress.Site(uri.AbsoluteUri);
                if (named && fade is null && brand != "Browser")
                {
                    var icon = Brand.Badge(brand, 16);
                    icon.Margin = new Thickness(0, 0, 4, 0);
                    target.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
                }
                var link = new Hyperlink(new Run(named ? title : marker.Value)) { ToolTip = uri.AbsoluteUri,
                    FontWeight = FontWeights.SemiBold, TextDecorations = null };
                link.SetResourceReference(TextElement.ForegroundProperty, "Mint");
                System.Windows.Automation.AutomationProperties.SetName(link, $"Open source {n}: {sources[n - 1].Title}");
                link.Click += (_, e) => { e.Handled = true; openSource(uri); };
                target.Add(link);
                at = marker.Index + marker.Length;
            }
        AddInlines(target, text[at..], tint, fade, start + at);
    }

    internal static void AddInlines(InlineCollection inlines, string text, Brush codeBackground, Fade? fade = null, int start = 0)
    {
        var at = 0;
        foreach (Match m in Inline().Matches(text))
        {
            if (m.Index > at) Plain(inlines, text[at..m.Index], start + at, fade);
            Inline styled = m.Groups[1].Success || m.Groups[2].Success ? new Bold(new Run(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))
                : m.Groups[3].Success ? new Run(m.Groups[3].Value) { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = MainWindow.ChatSize - 0.5, Background = codeBackground }
                : new Italic(new Run(m.Groups[4].Value));
            if (fade?.Brush(fade.Segment(start + m.Index + m.Length - 1)) is { } brush) styled.Foreground = brush;
            inlines.Add(styled);
            at = m.Index + m.Length;
        }
        if (at < text.Length) Plain(inlines, text[at..], start + at, fade);
    }

    // Plain text split where fade segments begin, so each newly revealed word fades in on its own.
    private static void Plain(InlineCollection inlines, string text, int start, Fade? fade)
    {
        if (fade is null || start + text.Length <= fade.First) { inlines.Add(new Run(text)); return; }
        var at = 0;
        while (at < text.Length)
        {
            var segment = fade.Segment(start + at);
            var end = Math.Clamp((segment < 0 ? fade.First : fade.End(segment)) - start, at + 1, text.Length);
            var run = new Run(text[at..end]);
            if (fade.Brush(segment) is { } brush) run.Foreground = brush;
            inlines.Add(run);
            at = end;
        }
    }
}
