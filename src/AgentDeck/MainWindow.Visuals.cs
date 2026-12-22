using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

/// <summary>
/// Diagrams, math and live HTML in replies, like Grok Bot's rich message rendering. AgentDeck's take: each preview runs in its own
/// sandboxed WebView2 profile (no debugging port, no host objects, no web messages, links open in the real browser), sizes itself to
/// its content, and has "Open full size" and "Copy source".
/// </summary>
public partial class MainWindow
{
    internal sealed record Visual(string Kind, string Source);

    internal const string VisualInstructions = "To draw a diagram or chart, add a ```mermaid block. For equations, a ```math block of LaTeX. " +
        "For a page, widget or interactive demo, a ```html block holding one self-contained page. They render live in the chat.";

    [GeneratedRegex(@"```(mermaid|math|latex|html|svg)[ \t]*\r?\n([\s\S]*?)```|\$\$(?=[^$`]*[\\^_={}])([^$`]{1,2000}?)\$\$")] // display math has a backslash, ^, _, = or brace; "$$ and $$" in shell text does not
    private static partial Regex VisualBlocks();

    /// <summary>Takes visual blocks out of a reply (at most 4, each at most 200 KB) and returns what is left.</summary>
    internal static string ReadVisuals(string answer, List<Visual> found) => VisualBlocks().Replace(answer, m =>
    {
        var kind = m.Groups[3].Success ? "math" : m.Groups[1].Value == "latex" ? "math" : m.Groups[1].Value;
        var source = (m.Groups[3].Success ? m.Groups[3].Value : m.Groups[2].Value).Trim();
        if (found.Count >= 4 || source.Length == 0 || source.Length > 200_000) return m.Value;
        found.Add(new(kind, source));
        return "";
    });

    /// <summary>The page a visual renders as. Mermaid and KaTeX load from jsDelivr; an HTML block is shown as written.</summary>
    // shortcut: mermaid and KaTeX come from the CDN, so diagrams and math need internet; bundle them if offline use matters.
    internal static string VisualPage(Visual v)
    {
        const string style = "<style>html,body{margin:0;padding:12px;background:#14181a;color:#e7efec;fill:currentColor;font:14px 'Segoe UI',sans-serif;overflow-x:auto}</style>";
        var text = WebUtility.HtmlEncode(v.Source);
        return v.Kind switch
        {
            "mermaid" => "<!doctype html><meta charset=utf-8>" + style + "<pre class=mermaid>" + text + "</pre>" +
                "<script src=\"https://cdn.jsdelivr.net/npm/mermaid@11.17.2/dist/mermaid.min.js\" integrity=\"sha256-WB7X10vZBI0OOpE2OSfXLvIpQtdyJUayf3zCnjU5Drg=\" crossorigin=\"anonymous\"></script><script>mermaid.initialize({startOnLoad:true,theme:'dark',securityLevel:'strict'})</script>",
            "math" => "<!doctype html><meta charset=utf-8>" + style + "<link rel=stylesheet href=\"https://cdn.jsdelivr.net/npm/katex@0.16.47/dist/katex.min.css\" integrity=\"sha256-AomgLPRRpE3XOt1oOglkQlI2OHGsEXE6ZHtzLO6LHuM=\" crossorigin=\"anonymous\"><div id=m style=\"font-size:18px\"></div>" +
                "<script src=\"https://cdn.jsdelivr.net/npm/katex@0.16.47/dist/katex.min.js\" integrity=\"sha256-op0pYdMUbeWUnXisfBqdk65UlVutIqbbT76Dbojov0g=\" crossorigin=\"anonymous\"></script><script>try{katex.render(" + System.Text.Json.JsonSerializer.Serialize(v.Source) +
                ",document.getElementById('m'),{displayMode:true,throwOnError:false})}catch(e){document.getElementById('m').textContent=" + System.Text.Json.JsonSerializer.Serialize(v.Source) + "}</script>",
            "svg" => "<!doctype html><meta charset=utf-8>" + style + v.Source,
            _ => v.Source,
        };
    }

    private Task<CoreWebView2Environment>? previewEnvironment;

    private FrameworkElement VisualPanel(Visual v)
    {
        var label = v.Kind switch { "mermaid" => "Diagram", "math" => "Math", "svg" => "Drawing", _ => "Live page" };
        var web = new WebView2 { Height = v.Kind == "html" ? 360 : 120, // A page is authored for white; the other kinds bring the dark style.
            DefaultBackgroundColor = v.Kind == "html" ? System.Drawing.Color.White : System.Drawing.Color.FromArgb(0x14, 0x18, 0x1a) };
        var full = new Button { Content = "Open full size", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0) };
        var copy = new Button { Content = "Copy source", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += (_, _) => Clipboard.SetText(v.Source);
        full.Click += (_, _) =>
        {
            var big = new WebView2();
            var window = new Window { Owner = LiveOwner(this), Title = label, Width = 1100, Height = 760, Content = big, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            window.Show();
            _ = ShowVisualAsync(big, v, false);
        };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { copy, full } };
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(new TextBlock { Text = label, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Text") });
        _ = ShowVisualAsync(web, v, true);
        return new Border
        {
            Tag = "visuals", Margin = new Thickness(0, 8, 0, 4), Padding = new Thickness(10), CornerRadius = new CornerRadius(10),
            BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), Child = new StackPanel { Children = { header, web } },
        };
    }

    private async Task ShowVisualAsync(WebView2 web, Visual v, bool fit)
    {
        try
        {
            // Its own profile: the main one may carry agents' debugging port and the person's sign-ins.
            await web.EnsureCoreWebView2Async(await (previewEnvironment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "preview"))));
            var core = web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false; core.Settings.IsWebMessageEnabled = false; core.Settings.AreDevToolsEnabled = false; core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
            core.NavigationStarting += (_, e) => { if (e.IsUserInitiated && e.Uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; OpenExternal(e.Uri); } };
            if (fit)
                core.NavigationCompleted += async (_, _) =>
                {
                    await Task.Delay(v.Kind == "mermaid" ? 600 : 200); // mermaid draws after load
                    var height = await core.ExecuteScriptAsync("document.documentElement.scrollHeight");
                    if (double.TryParse(height, out var h)) web.Height = Math.Clamp(h + 4, 60, v.Kind == "html" ? 640 : 520);
                };
            core.NavigateToString(VisualPage(v));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or WebView2RuntimeNotFoundException or ArgumentException)
        {
            web.Visibility = Visibility.Collapsed;
        }
    }

    private static void OpenExternal(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
    }
}
