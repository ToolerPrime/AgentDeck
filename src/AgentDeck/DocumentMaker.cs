using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Turns markdown an agent wrote into a real file: HTML (and from it PDF, through WebView2), Word .docx and Excel .xlsx.
/// Codex and Claude run read-only and local models have no Office libraries, so without this a "give me a PDF" request could only be
/// faked. The Office files are plain OpenXML written with ZipArchive: no new package, opens in Word, Excel, LibreOffice and Google Docs.</summary>
internal static partial class DocumentMaker
{
    public static readonly string[] Formats = ["pdf", "docx", "xlsx", "html", "md", "csv", "txt"];

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AgentDeck");

    /// <summary>A file name that Windows accepts and that never overwrites an earlier document.</summary>
    public static string PathFor(string? name, string title, string format, string? folder = null)
    {
        folder ??= Folder;
        Directory.CreateDirectory(folder);
        var stem = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(name) ? title : name);
        // Windows' own reserved set, spelled out: Path.GetInvalidFileNameChars differs by OS. # % & break file links in chat.
        stem = string.Concat(stem.Select(c => c < ' ' || "<>:\"/\\|?*#%&".Contains(c) ? ' ' : c)).Trim().TrimEnd('.');
        stem = Regex.Replace(stem, @"\s+", " ");
        if (stem.Length == 0) stem = "Document";
        if (stem.Length > 80) stem = stem[..80].Trim();
        var path = Path.Combine(folder, $"{stem}.{format}");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{stem} ({n}).{format}");
        return path;
    }

    // ---- markdown blocks: the one parser behind HTML, PDF and Word ----

    internal abstract record Block;
    internal sealed record Heading(int Level, string Text) : Block;
    internal sealed record Paragraph(string Text) : Block;
    internal sealed record ListItem(string Text, bool Ordered, int Number) : Block;
    internal sealed record Code(string Text) : Block;
    internal sealed record Table(List<string[]> Rows) : Block;

    internal static List<Block> Parse(string markdown)
    {
        var blocks = new List<Block>();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();
        void Flush() { if (paragraph.Count > 0) { blocks.Add(new Paragraph(string.Join(" ", paragraph).Trim())); paragraph.Clear(); } }
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var t = line.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal); i++) code.Add(lines[i]);
                blocks.Add(new Code(string.Join("\n", code)));
                continue;
            }
            if (t.Length == 0) { Flush(); continue; }
            if (HeadingLine().Match(t) is { Success: true } h) { Flush(); blocks.Add(new Heading(h.Groups[1].Length, h.Groups[2].Value.Trim())); continue; }
            if (t.StartsWith('|'))
            {
                Flush();
                var rows = new List<string[]>();
                for (; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                {
                    var cells = SplitRow(lines[i]);
                    if (cells.All(c => SeparatorCell().IsMatch(c))) continue;
                    rows.Add(cells);
                }
                i--;
                if (rows.Count > 0) blocks.Add(new Table(rows));
                continue;
            }
            if (BulletLine().Match(t) is { Success: true } b) { Flush(); blocks.Add(new ListItem(b.Groups[1].Value, false, 0)); continue; }
            if (NumberedLine().Match(t) is { Success: true } o) { Flush(); blocks.Add(new ListItem(o.Groups[2].Value, true, int.Parse(o.Groups[1].Value, CultureInfo.InvariantCulture))); continue; }
            paragraph.Add(t);
        }
        Flush();
        return blocks;
    }

    static string[] SplitRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToArray();
    }

    /// <summary>Rows for a spreadsheet: a markdown table if there is one, else CSV or tab-separated lines.</summary>
    internal static List<string[]> Rows(string content)
    {
        if (Parse(content).OfType<Table>().FirstOrDefault() is { } table) return table.Rows;
        var rows = new List<string[]>();
        foreach (var raw in content.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Trim().Length == 0) continue;
            rows.Add(raw.Contains('\t') ? raw.Split('\t') : SplitCsv(raw));
        }
        return rows;
    }

    // Keep native CSV intact, including quoted newlines. Convert Markdown tables accepted by document_create.
    internal static string Csv(string content)
    {
        if (Parse(content).OfType<Table>().FirstOrDefault() is not { } table) return content;
        static string Cell(string value) => value.IndexOfAny([',', '"', '\r', '\n']) < 0
            ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
        return string.Join("\r\n", table.Rows.Select(row => string.Join(",", row.Select(Cell))));
    }

    static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(c);
        }
        cells.Add(cell.ToString().Trim());
        return cells.ToArray();
    }

    // Inline marks: **bold**, *italic* or _italic_, `code`, [text](url).
    internal sealed record Run(string Text, bool Bold = false, bool Italic = false, bool Mono = false, string? Link = null);
    internal static List<Run> Inline(string text)
    {
        var runs = new List<Run>();
        var at = 0;
        foreach (Match m in InlineMark().Matches(text))
        {
            if (m.Index > at) runs.Add(new Run(text[at..m.Index]));
            if (m.Groups["b"].Success) runs.Add(new Run(m.Groups["b"].Value, Bold: true));
            else if (m.Groups["i"].Success) runs.Add(new Run(m.Groups["i"].Value, Italic: true));
            else if (m.Groups["u"].Success) runs.Add(new Run(m.Groups["u"].Value, Italic: true));
            else if (m.Groups["c"].Success) runs.Add(new Run(m.Groups["c"].Value, Mono: true));
            else runs.Add(new Run(m.Groups["lt"].Value, Link: m.Groups["lu"].Value));
            at = m.Index + m.Length;
        }
        if (at < text.Length) runs.Add(new Run(text[at..]));
        return runs;
    }

    // ---- HTML (also the source of the PDF) ----

    public static string Html(string markdown, string title)
    {
        var body = new StringBuilder();
        var blocks = Parse(markdown);
        if (title.Length > 0 && blocks.FirstOrDefault() is not Heading { Level: 1 }) body.Append("<h1>").Append(Enc(title)).Append("</h1>\n");
        for (var i = 0; i < blocks.Count; i++)
        {
            switch (blocks[i])
            {
                case Heading h: body.Append($"<h{h.Level}>").Append(InlineHtml(h.Text)).Append($"</h{h.Level}>\n"); break;
                case Paragraph p: body.Append("<p>").Append(InlineHtml(p.Text)).Append("</p>\n"); break;
                case Code c: body.Append("<pre><code>").Append(Enc(c.Text)).Append("</code></pre>\n"); break;
                case Table t:
                    body.Append("<table>\n<thead><tr>").Append(string.Concat(t.Rows[0].Select(c => "<th>" + InlineHtml(c) + "</th>"))).Append("</tr></thead>\n<tbody>\n");
                    foreach (var row in t.Rows.Skip(1)) body.Append("<tr>").Append(string.Concat(row.Select(c => "<td>" + InlineHtml(c) + "</td>"))).Append("</tr>\n");
                    body.Append("</tbody></table>\n");
                    break;
                case ListItem first:
                    var tag = first.Ordered ? "ol" : "ul";
                    body.Append(first.Ordered && first.Number != 1 ? $"<ol start=\"{first.Number}\">" : $"<{tag}>").Append('\n');
                    for (; i < blocks.Count && blocks[i] is ListItem li && li.Ordered == first.Ordered; i++) body.Append("<li>").Append(InlineHtml(li.Text)).Append("</li>\n");
                    i--;
                    body.Append($"</{tag}>\n");
                    break;
            }
        }
        return $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>{{Enc(title)}}</title>
            <style>
            @page { margin: 18mm 16mm; }
            body { font-family: "Segoe UI", Arial, sans-serif; font-size: 11pt; line-height: 1.5; color: #1a1a1a; max-width: 760px; margin: 24px auto; padding: 0 16px; }
            h1 { font-size: 22pt; margin: 0 0 12pt; } h2 { font-size: 16pt; margin: 18pt 0 6pt; } h3 { font-size: 13pt; margin: 14pt 0 4pt; }
            p, li { margin: 0 0 6pt; } ul, ol { padding-left: 22pt; }
            pre { background: #f4f4f4; padding: 8pt; border-radius: 4px; white-space: pre-wrap; font-size: 9.5pt; }
            code { font-family: Consolas, monospace; } a { color: #0b57d0; }
            table { border-collapse: collapse; width: 100%; margin: 8pt 0; font-size: 10pt; page-break-inside: auto; }
            th, td { border: 1px solid #c8c8c8; padding: 4pt 6pt; text-align: left; vertical-align: top; } th { background: #efefef; }
            tr { page-break-inside: avoid; }
            </style></head><body>
            {{body}}</body></html>
            """;
    }

    static string Enc(string s) => WebUtility.HtmlEncode(s);
    static string InlineHtml(string text) => string.Concat(Inline(text).Select(r =>
    {
        var s = Enc(r.Text);
        if (r.Mono) s = "<code>" + s + "</code>";
        if (r.Bold) s = "<strong>" + s + "</strong>";
        if (r.Italic) s = "<em>" + s + "</em>";
        if (r.Link is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto") s = $"<a href=\"{Enc(url)}\">{s}</a>";
        return s;
    }));

    // ---- Word ----

    public static byte[] Docx(string markdown, string title)
    {
        var body = new StringBuilder();
        var blocks = Parse(markdown);
        if (title.Length > 0 && blocks.FirstOrDefault() is not Heading { Level: 1 }) body.Append(Para("Title", title));
        foreach (var block in blocks)
            body.Append(block switch
            {
                Heading h => Para(h.Level == 1 ? "Heading1" : h.Level == 2 ? "Heading2" : "Heading3", h.Text),
                Paragraph p => Para(null, p.Text),
                ListItem li => Para("ListParagraph", (li.Ordered ? li.Number.ToString(CultureInfo.InvariantCulture) + ". " : "\u2022 ") + li.Text),
                Code c => string.Concat(c.Text.Split('\n').Select(l => $"<w:p><w:pPr><w:pStyle w:val=\"CodeBlock\"/></w:pPr>{RunXml(new Run(l, Mono: true))}</w:p>")),
                Table t => TableXml(t),
                _ => "",
            });
        var document = $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><w:body>{body}<w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:top="1134" w:right="1134" w:bottom="1134" w:left="1134" w:header="708" w:footer="708" w:gutter="0"/></w:sectPr></w:body></w:document>""";
        const string styles = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:cs="Calibri"/><w:sz w:val="22"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after="120" w:line="276" w:lineRule="auto"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style><w:style w:type="paragraph" w:styleId="Title"><w:name w:val="Title"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:after="240"/></w:pPr><w:rPr><w:b/><w:sz w:val="44"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/><w:basedOn w:val="Normal"/><w:pPr><w:keepNext/><w:spacing w:before="240" w:after="120"/><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:b/><w:sz w:val="36"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/><w:basedOn w:val="Normal"/><w:pPr><w:keepNext/><w:spacing w:before="200" w:after="80"/><w:outlineLvl w:val="1"/></w:pPr><w:rPr><w:b/><w:sz w:val="30"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="Heading3"><w:name w:val="heading 3"/><w:basedOn w:val="Normal"/><w:pPr><w:keepNext/><w:spacing w:before="160" w:after="60"/><w:outlineLvl w:val="2"/></w:pPr><w:rPr><w:b/><w:sz w:val="26"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="ListParagraph"><w:name w:val="List Paragraph"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:after="60"/><w:ind w:left="567" w:hanging="283"/></w:pPr></w:style><w:style w:type="paragraph" w:styleId="CodeBlock"><w:name w:val="Code Block"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:after="0" w:line="240" w:lineRule="auto"/><w:shd w:val="clear" w:color="auto" w:fill="F4F4F4"/></w:pPr><w:rPr><w:sz w:val="19"/></w:rPr></w:style></w:styles>""";
        return Zip(
            ("[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/></Types>"""),
            ("_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>"""),
            ("word/_rels/document.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>"""),
            ("word/document.xml", document),
            ("word/styles.xml", styles));
    }

    static string Para(string? style, string text) =>
        "<w:p>" + (style is null ? "" : $"<w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>") + string.Concat(Inline(text).Select(RunXml)) + "</w:p>";

    // Links keep their text and show the address after it: a real hyperlink needs a relationship per link, which buys little here.
    static string RunXml(Run r)
    {
        var props = (r.Bold ? "<w:b/>" : "") + (r.Italic ? "<w:i/>" : "") + (r.Mono ? "<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\" w:cs=\"Consolas\"/>" : "");
        var text = r.Link is { } url && url != r.Text ? $"{r.Text} ({url})" : r.Text;
        return "<w:r>" + (props.Length > 0 ? "<w:rPr>" + props + "</w:rPr>" : "") + $"<w:t xml:space=\"preserve\">{Xml(text)}</w:t></w:r>";
    }

    static string TableXml(Table t)
    {
        var columns = t.Rows.Max(r => r.Length);
        var sb = new StringBuilder("<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/><w:tblBorders>");
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" }) sb.Append($"<w:{side} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"BFBFBF\"/>");
        sb.Append("</w:tblBorders><w:tblCellMar><w:left w:w=\"80\" w:type=\"dxa\"/><w:right w:w=\"80\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
        for (var c = 0; c < columns; c++) sb.Append("<w:gridCol/>");
        sb.Append("</w:tblGrid>");
        for (var r = 0; r < t.Rows.Count; r++)
        {
            sb.Append("<w:tr>");
            for (var c = 0; c < columns; c++)
            {
                var cell = c < t.Rows[r].Length ? t.Rows[r][c] : "";
                var runs = Inline(cell).Select(run => r == 0 ? run with { Bold = true } : run);
                sb.Append("<w:tc><w:tcPr>").Append(r == 0 ? "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"EFEFEF\"/>" : "").Append("</w:tcPr><w:p><w:pPr><w:spacing w:after=\"0\"/></w:pPr>")
                  .Append(string.Concat(runs.Select(RunXml))).Append("</w:p></w:tc>");
            }
            sb.Append("</w:tr>");
        }
        return sb.Append("</w:tbl><w:p/>").ToString();
    }

    // ---- Excel ----

    public static byte[] Xlsx(string content, string sheetName)
    {
        var rows = Rows(content);
        var sheet = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><sheetData>""");
        for (var r = 0; r < rows.Count; r++)
        {
            sheet.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Length; c++)
            {
                var value = rows[r][c].Trim();
                var cell = Column(c) + (r + 1).ToString(CultureInfo.InvariantCulture);
                var style = r == 0 ? " s=\"1\"" : "";
                if (value.Length == 0) continue;
                // Numbers stay numbers (sums and charts work); ids with leading zeros and long digit strings stay text.
                if (r > 0 && Number(value) is { } n) sheet.Append($"<c r=\"{cell}\"{style}><v>{n.ToString("R", CultureInfo.InvariantCulture)}</v></c>");
                else sheet.Append($"<c r=\"{cell}\" t=\"inlineStr\"{style}><is><t xml:space=\"preserve\">{Xml(Plain(value))}</t></is></c>");
            }
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        var name = Xml(SheetName(sheetName));
        return Zip(
            ("[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>"""),
            ("_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>"""),
            ("xl/workbook.xml", $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{name}" sheetId="1" r:id="rId1"/></sheets></workbook>"""),
            ("xl/_rels/workbook.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>"""),
            ("xl/worksheets/sheet1.xml", sheet.ToString()),
            ("xl/styles.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>"""));
    }

    internal static double? Number(string value)
    {
        var v = value.Replace(",", "").Replace("$", "").Trim();
        if (v.Length == 0 || v.Length > 15 || (v.Length > 1 && v[0] == '0' && v[1] != '.')) return null;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
    }

    static string Plain(string text) => string.Concat(Inline(text).Select(r => r.Text));
    static string Column(int index) { var s = ""; for (index++; index > 0; index = (index - 1) / 26) s = (char)('A' + (index - 1) % 26) + s; return s; }
    static string SheetName(string name)
    {
        var s = string.Concat(name.Where(c => c is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\'))).Trim('\'').Trim();
        return s.Length == 0 ? "Sheet1" : s.Length > 31 ? s[..31] : s;
    }

    // XML 1.0 forbids most control characters; a model's text can carry them and Word refuses the whole file if one slips in.
    static string Xml(string s) => SecurityElementEscape(new string(s.Where(c => c is '\t' or '\n' or '\r' || c >= ' ' && c != '\uFFFE' && c != '\uFFFF').ToArray()));
    static string SecurityElementEscape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static byte[] Zip(params (string Name, string Content)[] parts)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in parts)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                var bytes = new UTF8Encoding(false).GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        return buffer.ToArray();
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")] private static partial Regex HeadingLine();
    [GeneratedRegex(@"^[-*+]\s+(.+)$")] private static partial Regex BulletLine();
    [GeneratedRegex(@"^(\d{1,4})[.)]\s+(.+)$")] private static partial Regex NumberedLine();
    [GeneratedRegex(@"^:?-{2,}:?$")] private static partial Regex SeparatorCell();
    [GeneratedRegex(@"\*\*(?<b>.+?)\*\*|(?<![\w*])\*(?<i>[^*\s][^*]*?)\*(?![\w*])|(?<!\w)_(?<u>[^_\s][^_]*?)_(?!\w)|`(?<c>[^`]+)`|\[(?<lt>[^\]]+)\]\((?<lu>[^)\s]+)\)")] private static partial Regex InlineMark();
}
