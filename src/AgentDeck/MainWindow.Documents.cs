using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

public partial class MainWindow
{
    /// <summary>document_create: the agent writes markdown (or rows for a sheet) and AgentDeck saves a real file in Documents\AgentDeck,
    /// so "give me a PDF" works with every agent, including read-only Codex and Claude and small local models.</summary>
    private async Task<string> CreateDocumentAsync(JsonObject args, CancellationToken ct)
    {
        var format = (args["format"]?.GetValue<string>() ?? "pdf").Trim().TrimStart('.').ToLowerInvariant();
        if (format is "word") format = "docx";
        if (format is "excel" or "spreadsheet") format = "xlsx";
        if (!DocumentMaker.Formats.Contains(format)) return $"Error: format must be one of {string.Join(", ", DocumentMaker.Formats)}.";
        var title = TextSafety.Clean(args["title"]?.GetValue<string>() ?? "").Trim();
        var content = args["content"]?.GetValue<string>() ?? "";
        if (content.Trim().Length == 0) return "Error: content is empty. Write the whole document as markdown (for xlsx or csv, a markdown table or CSV rows).";
        if (content.Length > 2_000_000) return "Error: content is over 2 MB; split it into several documents.";
        var path = DocumentMaker.PathFor(args["file_name"]?.GetValue<string>(), title.Length > 0 ? title : "Document", format);
        AgentActivity.Report(ActivityKind.File, "Creating " + Path.GetFileName(path));
        switch (format)
        {
            case "pdf": await PrintPdfAsync(DocumentMaker.Html(content, title), path, ct); break;
            case "docx": await File.WriteAllBytesAsync(path, await Task.Run(() => DocumentMaker.Docx(content, title), ct), ct); break;
            case "xlsx": await File.WriteAllBytesAsync(path, await Task.Run(() => DocumentMaker.Xlsx(content, title.Length > 0 ? title : "Sheet1"), ct), ct); break;
            case "csv": await File.WriteAllTextAsync(path, DocumentMaker.Csv(content), ct); break;
            case "html": await File.WriteAllTextAsync(path, DocumentMaker.Html(content, title), ct); break;
            default: await File.WriteAllTextAsync(path, content, ct); break;
        }
        // The full path on its own line is what turns into the Open / Show in folder card in chat.
        return JsonSerializer.Serialize(new { path, bytes = new FileInfo(path).Length }) + "\nSaved: " + path;
    }

    /// <summary>Renders HTML in a hidden WebView2 (the runtime the app already ships with) and prints it to PDF. The page loads from a
    /// temp file, not NavigateToString, which caps at 2 MB, and runs with scripts off so model-written HTML cannot do anything.</summary>
    private async Task PrintPdfAsync(string html, string path, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "agentdeck-doc-" + Guid.NewGuid().ToString("N") + ".html");
        await File.WriteAllTextAsync(temp, html, ct);
        CoreWebView2Controller? controller = null;
        try
        {
            var env = await WebEnvironment();
            controller = await env.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(this).Handle);
            controller.IsVisible = false;
            var core = controller.CoreWebView2;
            core.Settings.IsScriptEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
            core.Navigate(new Uri(temp).AbsoluteUri);
            if (!await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), ct)) throw new InvalidOperationException("The document page did not load for printing.");
            var settings = env.CreatePrintSettings();
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            settings.MarginTop = settings.MarginBottom = 0.6;
            settings.MarginLeft = settings.MarginRight = 0.6;
            if (!await core.PrintToPdfAsync(path, settings).WaitAsync(TimeSpan.FromSeconds(60), ct))
                throw new InvalidOperationException("WebView2 could not print the PDF.");
        }
        finally
        {
            controller?.Close();
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
