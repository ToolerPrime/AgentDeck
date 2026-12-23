using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentDeck;

/// <summary>A result the agent shows as a card instead of prose, like Grok Bot's place, hotel, product and receipt cards.</summary>
internal sealed record RichCard(string Kind, string Title, string? Subtitle, string? Image, string? Price, double? Rating, int? Reviews, string? Url,
    (string Label, string Value)[] Fields, (string Name, string? Qty, string? Price)[] Items, string? Total);

public partial class MainWindow
{
    internal const string CardInstructions = "To show places, hotels, flights, products, events or receipts, add one ```card block holding a JSON object or array: " +
        "{\"kind\":\"place|hotel|flight|product|event|receipt\",\"title\":\"...\",\"subtitle\":\"...\",\"image\":\"https://...\",\"price\":\"$129\",\"rating\":4.6,\"reviews\":812," +
        "\"url\":\"https://...\",\"fields\":{\"Label\":\"value\"},\"items\":[{\"name\":\"...\",\"qty\":\"1\",\"price\":\"$9\"}],\"total\":\"$9\"}. Only use facts you found; leave out what you don't know.";

    [GeneratedRegex(@"```card[^\n]*\n([\s\S]*?)```")]
    private static partial Regex CardBlocks();

    internal static RichCard[] ReadCards(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
            return list.Where(e => e.ValueKind == JsonValueKind.Object).Select(ReadCard).OfType<RichCard>().Take(12).ToArray();
        }
        catch (JsonException) { return []; }

        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() is { Length: > 0 } s ? s.Trim() : null,
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;
        static RichCard? ReadCard(JsonElement e)
        {
            if (Text(e, "title") is not { } title) return null;
            var fields = e.TryGetProperty("fields", out var f) ? f.ValueKind switch
            {
                JsonValueKind.Object => f.EnumerateObject().Select(p => (p.Name, Text(f, p.Name) ?? "")).ToArray(),
                JsonValueKind.Array => f.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => (Text(x, "label") ?? "", Text(x, "value") ?? "")).ToArray(),
                _ => [],
            } : [];
            var items = e.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array
                ? i.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && Text(x, "name") is not null).Select(x => (Text(x, "name")!, Text(x, "qty"), Text(x, "price"))).Take(40).ToArray() : [];
            double? rating = e.TryGetProperty("rating", out var r) && r.TryGetDouble(out var d) && d is >= 0 and <= 5 ? d : null;
            int? reviews = e.TryGetProperty("reviews", out var n) && n.TryGetInt32(out var c) && c >= 0 ? c : null;
            return new RichCard((Text(e, "kind") ?? "item").ToLowerInvariant(), title, Text(e, "subtitle"), Safe(Text(e, "image")), Text(e, "price"), rating, reviews, Safe(Text(e, "url")),
                fields.Where(x => x.Item1.Length > 0 && x.Item2.Length > 0).Take(12).ToArray(), items, Text(e, "total"));
        }
        // Only web addresses: a card never opens a local program or file.
        static string? Safe(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.AbsoluteUri : null;
    }

    private FrameworkElement CardsPanel(RichCard[] cards)
    {
        var panel = new WrapPanel { Tag = "rich-cards", Margin = new Thickness(0, 10, 0, 0) };
        foreach (var card in cards) panel.Children.Add(CardView(card));
        return panel;
    }

    private Border CardView(RichCard card)
    {
        var body = new StackPanel();
        var kind = card.Kind switch { "place" => "Place", "hotel" => "Hotel", "flight" => "Flight", "product" => "Product", "event" => "Event", "receipt" => "Receipt", _ => "" };
        if (kind.Length > 0) body.Children.Add(new TextBlock { Text = kind.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Mint"), Margin = new Thickness(0, 0, 0, 4) });
        body.Children.Add(new TextBlock { Text = card.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (card.Subtitle is { } sub) body.Children.Add(new TextBlock { Text = sub, Foreground = (Brush)FindResource("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var line = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (card.Rating is { } rating)
            line.Children.Add(new TextBlock { Text = $"★ {rating:0.0}" + (card.Reviews is { } reviews ? $"  ({reviews:N0})" : ""), FontSize = 12.5, Margin = new Thickness(0, 0, 12, 0), Foreground = (Brush)FindResource("Text") });
        if (card.Price is { } price) line.Children.Add(new TextBlock { Text = price, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Mint") });
        if (line.Children.Count > 0) body.Children.Add(line);
        if (card.Fields.Length > 0)
        {
            var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var i = 0; i < card.Fields.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock { Text = card.Fields[i].Label, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 2, 12, 2) };
                var value = new TextBlock { Text = card.Fields[i].Value, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
                Grid.SetRow(label, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
                grid.Children.Add(label); grid.Children.Add(value);
            }
            body.Children.Add(grid);
        }
        if (card.Items.Length > 0)
        {
            var items = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var (name, qty, cost0) in card.Items)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var cost = new TextBlock { Text = cost0 ?? "", FontSize = 12, Margin = new Thickness(12, 0, 0, 0) };
                DockPanel.SetDock(cost, Dock.Right);
                row.Children.Add(cost);
                row.Children.Add(new TextBlock { Text = (qty is { } q ? q + " × " : "") + name, FontSize = 12, TextWrapping = TextWrapping.Wrap });
                items.Children.Add(row);
            }
            if (card.Total is { } total)
            {
                var sum = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                var amount = new TextBlock { Text = total, FontWeight = FontWeights.SemiBold, FontSize = 13 };
                DockPanel.SetDock(amount, Dock.Right);
                sum.Children.Add(amount);
                sum.Children.Add(new TextBlock { Text = "Total", FontWeight = FontWeights.SemiBold, FontSize = 13 });
                items.Children.Add(new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 4, 0, 0), Child = sum });
            }
            body.Children.Add(items);
        }
        if (card.Url is { } url)
        {
            var open = new Button { Content = "Open", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(12, 4, 12, 4), ToolTip = url };
            System.Windows.Automation.AutomationProperties.SetName(open, "Open " + card.Title);
            open.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            body.Children.Add(open);
        }
        var layout = new DockPanel();
        if (card.Image is { } image && !LocalOnly && !settings.GoingDark) // no outside fetch from a chat that promised none
        {
            var picture = new Border { Width = 96, Height = 96, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true, Background = (Brush)FindResource("Canvas") };
            try { picture.Child = new Image { Source = new BitmapImage(new Uri(image)) { DecodePixelWidth = 192 }, Stretch = Stretch.UniformToFill }; }
            catch (Exception ex) when (ex is UriFormatException or NotSupportedException or IOException) { }
            DockPanel.SetDock(picture, Dock.Left);
            layout.Children.Add(picture);
        }
        layout.Children.Add(body);
        var border = new Border
        {
            Child = layout, Width = card.Items.Length > 0 ? 360 : 300, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(14),
            Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
        };
        System.Windows.Automation.AutomationProperties.SetName(border, (kind.Length > 0 ? kind + ": " : "") + card.Title);
        return border;
    }

    /// <summary>"Remembered" card: the facts an agent saved to its memory this turn, like Grok Bot's learnings.</summary>
    private Border LearnedCard(string[] facts)
    {
        var list = new StackPanel();
        list.Children.Add(new TextBlock { Text = "Remembered for next time", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Mint"), Margin = new Thickness(0, 0, 0, 4) });
        foreach (var fact in facts) list.Children.Add(new TextBlock { Text = "• " + fact, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 1, 0, 1) });
        var card = new Border { Tag = "learned", Child = list, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(14),
            Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1) };
        System.Windows.Automation.AutomationProperties.SetName(card, "Remembered: " + string.Join("; ", facts));
        return card;
    }

    internal static string[] MemoryFacts(string output) => MemoryBlocks().Matches(output).SelectMany(m => m.Groups[1].Value.Split('\n'))
        .Select(x => x.Trim().TrimStart('-', ' ')).Where(x => x.Length > 0).ToArray();

    // Skill changes: what the agent's own files and skills looked like before the turn, so the turn can end with a diff card (Grok Bot's skill-change card).
    internal sealed record SkillFile(DateTime Written, string? Text);

    private IEnumerable<string> SkillFolders(AgentProfile agent) =>
        new[] { AgentFolder(agent) }.Concat((agent.Skills ?? []).Select(Path.GetDirectoryName).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The agent's own folders keep their text, for a line diff; every installed skill keeps only its write time (there can be hundreds).</summary>
    internal static Dictionary<string, SkillFile> SkillSnapshot(IEnumerable<string> ownFolders, IEnumerable<string> skillRoots)
    {
        var shot = new Dictionary<string, SkillFile>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var folder in ownFolders.Where(Directory.Exists))
                foreach (var file in Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "MEMORY.md").Take(200))
                {
                    var info = new FileInfo(file);
                    shot[file] = new(info.LastWriteTimeUtc, info.Length <= 256 * 1024 ? File.ReadAllText(file) : null);
                }
            foreach (var root in skillRoots.Where(Directory.Exists))
                foreach (var skill in Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "SKILL.md")).Where(File.Exists))
                    shot.TryAdd(skill, new(File.GetLastWriteTimeUtc(skill), null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return shot;
    }

    /// <summary>Markdown for the skill-change card, or null when nothing changed.</summary>
    internal static string? SkillChanges(Dictionary<string, SkillFile> before, Dictionary<string, SkillFile> after)
    {
        var lines = new List<string>(); var diffs = new StringBuilder();
        static string Name(string path) => Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(Path.GetDirectoryName(path)!) : Path.GetFileName(path);
        string ReadNow(string path) { try { return File.ReadAllText(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; } }
        foreach (var (path, now) in after.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!before.TryGetValue(path, out var old))
            {
                var text = now.Text ?? ReadNow(path);
                lines.Add($"- New: **{Name(path)}** (+{text.Split('\n').Length} lines)");
                continue;
            }
            if (old.Written == now.Written) continue;
            if (old.Text is { } was && now.Text is { } isNow)
            {
                if (was == isNow) continue;
                var (added, removed, diff) = LineDiff(was, isNow);
                lines.Add($"- Updated: **{Name(path)}** (+{added} −{removed})");
                diffs.Append($"--- {Name(path)}\n").Append(diff);
            }
            else lines.Add($"- Updated: **{Name(path)}**");
        }
        foreach (var gone in before.Keys.Where(k => !after.ContainsKey(k))) lines.Add($"- Removed: **{Name(gone)}**");
        if (lines.Count == 0) return null;
        return "Skill changes this turn:\n" + string.Join("\n", lines) + (diffs.Length > 0 ? "\n\n```diff\n" + diffs.ToString().TrimEnd() + "\n```" : "");
    }

    /// <summary>Changed lines only, "+ " and "- ", from a longest-common-subsequence match; big files fall back to counts.</summary>
    internal static (int Added, int Removed, string Diff) LineDiff(string before, string after)
    {
        var a = before.Replace("\r", "").Split('\n'); var b = after.Replace("\r", "").Split('\n');
        if ((long)a.Length * b.Length > 400_000)
        {
            var (only, other) = (a.Except(b).Count(), b.Except(a).Count());
            return (other, only, $"(large file: {other} lines added, {only} removed)\n");
        }
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var diff = new StringBuilder(); int added = 0, removed = 0, x = 0, y = 0, shown = 0;
        void Add(string mark, string line) { if (shown++ < 80) diff.Append(mark).Append(line).Append('\n'); }
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y]) { x++; y++; }
            else if (y < b.Length && (x == a.Length || lcs[x, y + 1] > lcs[x + 1, y])) { Add("+ ", b[y++]); added++; }
            else { Add("- ", a[x++]); removed++; }
        }
        if (shown > 80) diff.Append($"… {shown - 80} more changed lines\n");
        return (added, removed, diff.ToString());
    }

    /// <summary>File-type badge for an attachment: its extension on a color for its kind, like Grok Bot's file icons.</summary>
    internal static (string Label, string Color) FileBadge(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        var color = ext switch
        {
            "pdf" => "#E5484D",
            "doc" or "docx" or "rtf" or "odt" or "pages" => "#3E7BFA",
            "xls" or "xlsx" or "csv" or "tsv" or "ods" or "numbers" => "#2EA043",
            "ppt" or "pptx" or "key" or "odp" => "#F5793A",
            "zip" or "7z" or "rar" or "tar" or "gz" or "tgz" => "#C69026",
            "mp3" or "wav" or "m4a" or "flac" or "ogg" or "aac" => "#DB61A2",
            "cs" or "js" or "ts" or "tsx" or "jsx" or "py" or "json" or "html" or "css" or "sql" or "ps1" or "sh" or "yml" or "yaml" or "xml" or "go" or "rs" or "java" or "cpp" or "c" or "h" => "#A371F7",
            _ => "#6E7681",
        };
        return (ext.Length is > 0 and <= 4 ? ext.ToUpperInvariant() : "FILE", color);
    }
}
