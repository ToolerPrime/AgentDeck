using System.IO;
using System.IO.Compression;
using AgentDeck;

/// <summary>document_create's files, and the everyday wording that should reach it, image generation, the browser and screen control.</summary>
internal static class DocumentChecks
{
    public static Task RunAsync()
    {
        const string md = "# Q4\n\nSales **up** 12%.\n\n| Region | Sales | Code |\n|---|---:|---|\n| North | 1,200 | 007 |\n\n- one\n1. first\n\n```\nx < 2\n```\n";
        static string Part(byte[] zip, string name)
        {
            using var archive = new ZipArchive(new MemoryStream(zip));
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
        var docx = DocumentMaker.Docx(md, "Q4");
        var body = Part(docx, "word/document.xml");
        Require(body.Contains("Heading1") && body.Contains("<w:tbl>") && body.Contains("x &lt; 2") && body.Contains("<w:b/>"), "Word file carries headings, a table, code and bold text");
        var xlsx = DocumentMaker.Xlsx(md, "Q4 [Sales]");
        var sheet = Part(xlsx, "xl/worksheets/sheet1.xml");
        Require(sheet.Contains("<v>1200</v>") && sheet.Contains(">007<") && Part(xlsx, "xl/workbook.xml").Contains("name=\"Q4 Sales\""), "Excel keeps numbers as numbers, ids as text, and a legal sheet name");
        Require(DocumentMaker.Rows("a,\"b, c\"\n1,\"say \"\"hi\"\"\"").Last()[1] == "say \"hi\"", "CSV quotes and commas are read correctly");
        Require(DocumentMaker.Html("<script>x</script> [a](javascript:alert(1))", "T") is var html && !html.Contains("<script>x") && !html.Contains("href=\"javascript"), "HTML escapes text and drops script links");
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-docs-" + Guid.NewGuid().ToString("N"));
        var first = DocumentMaker.PathFor("my: report?.pdf", "x", "pdf", folder);
        File.WriteAllText(first, "");
        Require(Path.GetFileName(first) == "my report.pdf" && Path.GetFileName(DocumentMaker.PathFor("my: report?.pdf", "x", "pdf", folder)) == "my report (2).pdf", "File names are cleaned and never overwrite an earlier document");
        Directory.Delete(folder, true);

        TaskNeeds Needs(string prompt) => TaskNeeds.Analyze(prompt, null, false);
        foreach (var ask in new[] { "give me a PDF of my meeting notes", "put this in a spreadsheet", "create a Word document file with the agenda", "save this as a pdf" })
            Require(Needs(ask) is { CodeRun: true, Edits: false } n && WorkspaceSession.Names(n, null).Contains("document_create"), "Document request gets document_create: " + ask);
        Require(!Needs("write a report on the history of Rome").CodeRun, "A plain written answer is not a document job");
        foreach (var ask in new[] { "make me a photo of a red car", "draw a cat on a skateboard", "make a poster for my garage sale" })
            Require(Needs(ask).ImageGeneration, "Image request is detected: " + ask);
        Require(!Needs("draw a conclusion from these numbers").ImageGeneration, "\"draw a conclusion\" is not an image");
        foreach (var ask in new[] { "go to amazon and find a usb-c hub", "search on ebay for a ps5", "go to zillow.com and check prices" })
            Require(Needs(ask).Browser, "Site request opens the browser: " + ask);
        foreach (var ask in new[] { "take over my screen and open spotify", "control my pc", "click around in Photoshop" })
            Require(Needs(ask).Desktop, "Screen request is detected: " + ask);
        return Task.CompletedTask;
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
