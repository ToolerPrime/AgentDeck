using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Xml.Linq;

namespace AgentDeck;

/// <summary>
/// Full-screen viewer for files in a chat, like Grok Bot's document viewers: PDF (the WebView2 PDF viewer), spreadsheets (CSV, TSV, XLSX,
/// one tab per sheet), Word text and plain text or code. Opening a file shows it here instead of only revealing it in Explorer.
/// </summary>
internal static class FileViewer
{
    internal const int MaxRows = 5000, MaxColumns = 100;
    private static readonly string[] TextKinds = [".txt", ".md", ".json", ".log", ".xml", ".yaml", ".yml", ".cs", ".js", ".ts", ".py", ".sql", ".html", ".css", ".ps1", ".sh", ".ini", ".toml"];

    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".csv" or ".tsv" or ".xlsx" or ".docx" || TextKinds.Contains(Path.GetExtension(path).ToLowerInvariant());

    internal static void Show(Window owner, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var openApp = new Button { Content = "Open in app", Style = (Style)owner.FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0) };
        var reveal = new Button { Content = "Show in folder", Style = (Style)owner.FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0) };
        openApp.Click += (_, _) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        reveal.Click += (_, _) => Process.Start("explorer.exe", $"/select,\"{path}\"");
        var bar = new DockPanel { Margin = new Thickness(14, 10, 14, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { openApp, reveal } };
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        UIElement body;
        try
        {
            body = ext switch
            {
                ".pdf" => Pdf(path),
                ".csv" or ".tsv" => Grid(ParseDelimited(File.ReadAllText(path), ext == ".tsv" ? '\t' : '\0')),
                ".xlsx" => Sheets(ReadXlsx(path)),
                ".docx" => Text(ReadDocx(path), false),
                _ => Text(ReadText(path), true),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            body = new TextBlock { Text = "Could not show this file: " + ex.Message, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap };
        }
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(body);
        var window = new Window { Owner = owner, Title = Path.GetFileName(path), Content = root, Width = 1200, Height = 820, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)owner.FindResource("Canvas"), Foreground = (Brush)owner.FindResource("Text") };
        window.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) window.Close(); };
        window.Show();
    }

    private static UIElement Pdf(string path)
    {
        var web = new Microsoft.Web.WebView2.Wpf.WebView2();
        web.Loaded += async (_, _) =>
        {
            await web.EnsureCoreWebView2Async(await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, Path.Combine(Path.GetTempPath(), "AgentDeck-viewer")));
            web.CoreWebView2.Settings.AreHostObjectsAllowed = false; web.CoreWebView2.Settings.IsWebMessageEnabled = false;
            web.CoreWebView2.Navigate(new Uri(Path.GetFullPath(path)).AbsoluteUri);
        };
        return web;
    }

    private static UIElement Text(string text, bool mono) => new TextBox
    {
        Text = text, IsReadOnly = true, TextWrapping = mono ? TextWrapping.NoWrap : TextWrapping.Wrap, BorderThickness = new Thickness(0), Padding = new Thickness(20, 8, 20, 20),
        FontFamily = new FontFamily(mono ? "Cascadia Mono, Consolas" : "Segoe UI"), FontSize = mono ? 13 : 15, Background = Brushes.Transparent, Foreground = Application.Current?.TryFindResource("Text") as Brush ?? Brushes.Black,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private static UIElement Sheets(List<(string Name, List<string[]> Rows)> sheets)
    {
        if (sheets.Count == 1) return Grid(sheets[0].Rows);
        var tabs = new TabControl { Margin = new Thickness(10, 0, 10, 10) };
        foreach (var (name, rows) in sheets) tabs.Items.Add(new TabItem { Header = name, Content = Grid(rows) });
        return tabs;
    }

    /// <summary>The first row is the header; rows bind by index so any header text works.</summary>
    private static UIElement Grid(List<string[]> rows)
    {
        if (rows.Count == 0) return new TextBlock { Text = "This sheet is empty.", Margin = new Thickness(20) };
        var width = Math.Min(MaxColumns, rows.Max(r => r.Length));
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.All, Margin = new Thickness(10, 0, 10, 10),
            EnableRowVirtualization = true, EnableColumnVirtualization = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal };
        for (var i = 0; i < width; i++)
            grid.Columns.Add(new DataGridTextColumn { Header = i < rows[0].Length && rows[0][i].Length > 0 ? rows[0][i].Replace("_", "__") : ColumnName(i), Binding = new Binding($"[{i}]"), MaxWidth = 420 });
        grid.ItemsSource = rows.Skip(1).Select(r => r.Length >= width ? r : [.. r, .. Enumerable.Repeat("", width - r.Length)]).ToList();
        var note = rows.Count > MaxRows ? $"Showing the first {MaxRows:N0} rows." : $"{rows.Count - 1:N0} rows, {width} columns";
        var panel = new DockPanel();
        var footer = new TextBlock { Text = note, Opacity = 0.65, Margin = new Thickness(12, 0, 12, 8) };
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer); panel.Children.Add(grid);
        return panel;
    }

    internal static string ColumnName(int index) { var name = ""; for (index++; index > 0; index = (index - 1) / 26) name = (char)('A' + (index - 1) % 26) + name; return name; }

    /// <summary>RFC 4180 CSV: quoted fields with commas, quotes and line breaks. A zero delimiter picks comma or semicolon from the first line.</summary>
    internal static List<string[]> ParseDelimited(string text, char delimiter = '\0')
    {
        if (delimiter == '\0') { var first = text.Split('\n')[0]; delimiter = first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : ','; }
        var rows = new List<string[]>(); var row = new List<string>(); var field = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length && rows.Count <= MaxRows; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear(); rows.Add([.. row]); row.Clear();
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add([.. row]); }
        return rows;
    }

    /// <summary>Every sheet of an .xlsx as rows of cell text (shared strings, inline strings, numbers, booleans), read straight from its XML.</summary>
    internal static List<(string Name, List<string[]> Rows)> ReadXlsx(string path)
    {
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main", rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var zip = ZipFile.OpenRead(path);
        XDocument Part(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"The workbook has no {name}.");
            if (entry.Length > 200 * 1024 * 1024) throw new InvalidDataException("This workbook is too large to show.");
            using var stream = entry.Open();
            return XDocument.Load(stream);
        }
        var shared = zip.GetEntry("xl/sharedStrings.xml") is null ? [] : Part("xl/sharedStrings.xml").Root!.Elements(main + "si").Select(si => string.Concat(si.Descendants(main + "t").Select(t => t.Value))).ToArray();
        var targets = Part("xl/_rels/workbook.xml.rels").Root!.Elements(pkg + "Relationship").ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!);
        var sheets = new List<(string, List<string[]>)>();
        foreach (var sheet in Part("xl/workbook.xml").Root!.Descendants(main + "sheet").Take(20))
        {
            var target = targets.GetValueOrDefault((string?)sheet.Attribute(rel + "id") ?? "") ?? "";
            var part = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            if (zip.GetEntry(part) is null) continue;
            var rows = new List<string[]>();
            foreach (var row in Part(part).Root!.Descendants(main + "row").Take(MaxRows + 1))
            {
                var cells = new List<string>();
                foreach (var c in row.Elements(main + "c"))
                {
                    var at = Column((string?)c.Attribute("r"));
                    if (at >= MaxColumns) continue;
                    while (at > cells.Count) cells.Add("");
                    var v = (string?)c.Element(main + "v") ?? "";
                    cells.Add((string?)c.Attribute("t") switch
                    {
                        "s" => int.TryParse(v, out var i) && i < shared.Length ? shared[i] : "",
                        "inlineStr" => string.Concat(c.Descendants(main + "t").Select(t => t.Value)),
                        "b" => v == "1" ? "TRUE" : "FALSE",
                        _ => v,
                    });
                }
                var index = (int?)row.Attribute("r") is { } r ? r - 1 : rows.Count;
                while (rows.Count < index && rows.Count < MaxRows) rows.Add([]);
                rows.Add([.. cells]);
            }
            sheets.Add(((string?)sheet.Attribute("name") ?? "Sheet", rows));
        }
        return sheets;

        static int Column(string? reference)
        {
            var n = 0;
            foreach (var ch in reference ?? "") { if (!char.IsAsciiLetter(ch)) break; n = n * 26 + char.ToUpperInvariant(ch) - 'A' + 1; }
            return n - 1 < 0 ? int.MaxValue : n - 1;
        }
    }

    internal static string ReadDocx(string path)
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("This is not a Word document.");
        using var stream = entry.Open();
        return string.Join("\n\n", XDocument.Load(stream).Descendants(w + "p").Select(p => string.Concat(p.Descendants().Where(e => e.Name == w + "t" || e.Name == w + "tab").Select(e => e.Name == w + "tab" ? "\t" : e.Value))));
    }

    private static string ReadText(string path)
    {
        using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[2_000_000];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, read) + (reader.EndOfStream ? "" : "\n\n… (file continues; open it in an app to see the rest)");
    }
}
