using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

// The finder as a backup for a web page: what the page's own list does not have (a drawn button, an icon with no name) is looked for in its picture.
// It can be sure and wrong, so where it pointed is kept with the tab, and a press there needs the person unless the page's own name confirms it.
public partial class MainWindow
{
    /// <summary>One place the finder pointed at in a page. X and Y count from the top of the page, so scrolling does not lose it; Print is the control that was there.</summary>
    private sealed record PageGuess(string Phrase, double X, double Y, string Host, string? Print, DateTime At);

    /// <summary>What the page has at a point now. State changes when the page moved, was resized or shows something else there.</summary>
    private sealed record Place(string? Name, string? Print, int? Ref, double ScrollX, double ScrollY, string State);

    private const int NearGuess = 64, OnGuess = 24, GuessesPerTab = 40; // page pixels: about one toolbar button around the place, and right on top of it
    private static readonly TimeSpan GuessKept = TimeSpan.FromMinutes(60), CaptureLimit = TimeSpan.FromSeconds(10);

    private const string PlaceScript = "((x, y) => {" + DomHelpers + """
          let doc = document, hx = x, hy = y, hit = null;
          for (let i = 0; i < 5; i++) {
            let h = doc.elementFromPoint(hx, hy);
            while (h && h.shadowRoot) { const d = h.shadowRoot.elementFromPoint(hx, hy); if (!d || d === h) break; h = d; }
            hit = h;
            if (h && (h.tagName === 'IFRAME' || h.tagName === 'FRAME')) { try { const fr = h.getBoundingClientRect(), d = h.contentDocument; if (!d) break; hx -= fr.left; hy -= fr.top; doc = d; continue; } catch (e) { break; } }
            break;
          }
          let c = hit; const known = new Set(ad.controls());
          while (c && !known.has(c)) c = ad.up(c);
          const r = (c || hit) ? (c || hit).getBoundingClientRect() : { left: 0, top: 0 }, refs = ad.refs(), n = c ? refs.byEl.get(c) : undefined;
          return { name: c ? ad.label(c).slice(0, 200) : null, print: c ? ad.print(c) : null, ref: n !== undefined && refs.byRef.has(n) ? n : null, sx: scrollX, sy: scrollY,
            state: [location.href, scrollX, scrollY, innerWidth, innerHeight, hit ? hit.tagName : '', Math.round(r.left), Math.round(r.top), c ? ad.print(c) : ''].join('|') };
        })
        """;

    private static async Task<Place?> PlaceAtAsync(CoreWebView2 core, double x, double y)
    {
        using var doc = JsonDocument.Parse(await core.ExecuteScriptAsync(PlaceScript + FormattableString.Invariant($"({x},{y})")));
        var p = doc.RootElement;
        return p.ValueKind != JsonValueKind.Object ? null : new(p.Str("name"), p.Str("print"), p.Int("ref"), p.GetProperty("sx").GetDouble(), p.GetProperty("sy").GetDouble(), p.Str("state") ?? "");
    }

    /// <summary>The visible part of the page as a PNG, with how many picture pixels one page pixel takes.</summary>
    private static async Task<(byte[] Png, BitmapSource Picture, double Scale)> PagePictureAsync(CoreWebView2 core, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream).WaitAsync(CaptureLimit, ct);
        var png = stream.ToArray();
        var picture = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var width = JsonSerializer.Deserialize<double>(await core.ExecuteScriptAsync("innerWidth"));
        return (png, picture, width > 0 ? picture.PixelWidth / width : 1);
    }

    /// <summary>Looks for a described thing in the page's picture, after the page's own list. Never throws for a finder problem, so the list itself still arrives.</summary>
    private async Task<string> FindInPageAsync(BrowserTab tab, string what, CancellationToken ct)
    {
        var core = tab.Web.CoreWebView2;
        var all = await ListControlsAsync(core, null, 0, TimeSpan.Zero, 60_000, ct); // also gives every control its ref
        var named = all.Split('\n').Where(l => Regex.Match(l, "^\\[\\d+\\] [^\"]*\"(.*?)\"(?: in \"| -> | = \"| \\(|$)") is { Success: true } m && DesktopGuesses.Matches(what, m.Groups[1].Value)).Take(5).ToArray();
        // A name from the page is worth more than a guess. Asking for the same thing again means none of these was it.
        var again = tab.NotNamed == (core.Source, what);
        tab.NotNamed = (core.Source, what);
        if (named.Length > 0 && !again) return $"Did not look for \"{what}\" in the picture, because the page itself has:\n{string.Join('\n', named)}\nUse its ref. If none of these is it, call again with the same find.";

        var file = Path.Combine(data, "browser-shots", "find-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var before = await PlaceAtAsync(core, 0, 0);
            var (png, picture, scale) = await PagePictureAsync(core, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, png, ct);
            var look = await ScreenFinder.FindAsync(file, what, picture.PixelWidth, picture.PixelHeight, ct, "browser_click");
            if (look.Status != FinderStatus.Found) return look.Text.Trim();
            if (before is null || (await PlaceAtAsync(core, 0, 0))?.State != before.State) return $"Looked for \"{what}\", but the page moved or changed meanwhile, so the place was not used. Call again.";
            var text = look.Text.Trim();
            foreach (var (x, y) in look.Points)
            {
                var (px, py) = (x / scale, y / scale);
                if (await PlaceAtAsync(core, px, py) is not { } place) continue;
                tab.Guesses.Add(new(what, px + place.ScrollX, py + place.ScrollY, HostOf(core), place.Print, DateTime.UtcNow));
                if (place.Print is not null) text += $"\nAt ({x}, {y}) the page has {(place.Ref is { } n ? $"[{n}] " : "")}a control {(string.IsNullOrWhiteSpace(place.Name) ? "with no name" : $"named \"{place.Name}\"")}.";
            }
            if (tab.Guesses.Count > GuessesPerTab) tab.Guesses.RemoveRange(0, tab.Guesses.Count - GuessesPerTab);
            return text + "\nThe person may be asked before it is pressed.";
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return $"(Could not look for \"{what}\" in the picture: the page's picture could not be taken.)";
        }
        finally { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } } // it can show anything the person has open
    }

    private static string HostOf(CoreWebView2 core) => Uri.TryCreate(core.Source, UriKind.Absolute, out var at) ? at.Authority : core.Source;

    /// <summary>Asks the person when a press comes from a guess the page does not confirm. Null means go on; otherwise what to tell the agent.</summary>
    /// <param name="listed">The control was picked by ref or name, so only a guess right on it counts.</param>
    private async Task<string?> GuessRefusalAsync(BrowserTab tab, double x, double y, string? print, string? name, bool listed)
    {
        var core = tab.Web.CoreWebView2;
        var host = HostOf(core);
        var guesses = tab.Guesses.Where(g => g.Host == host && DateTime.UtcNow - g.At < GuessKept).ToArray();
        if (guesses.Length == 0 || await PlaceAtAsync(core, x, y) is not { } place) return null;
        if (!listed) (print, name) = (place.Print, place.Name);
        var reach = listed ? OnGuess : NearGuess;
        var near = guesses.LastOrDefault(g => print is not null && g.Print == print || Math.Abs(g.X - x - place.ScrollX) <= reach && Math.Abs(g.Y - y - place.ScrollY) <= reach);
        // Elsewhere on something without a name it cannot be told whether the spot comes from the guess, so the person decides there too.
        var why = near is not null ? DesktopGuesses.Doubt(near.Phrase, name) : listed || !string.IsNullOrWhiteSpace(name) ? null : "The last look here was a guess from the picture, and this place has no name either.";
        if (why is null) return null;
        var press = new GuessedPress((near ?? guesses[^1]).Phrase, "click", (int)x, (int)y, name, why, await RingedAsync(core, x, y));
        if (await ApproveAsync(press.Title(host), press.PageDetail(host), true, personOnly: true, picture: press.Preview) is { Ok: false } no) return no.Why;
        return (await PlaceAtAsync(core, x, y))?.State == place.State ? null : "Error: the page changed while the person was asked, so nothing was clicked. Look at it again with browser_elements.";
    }

    // The page around the point, with the point in the middle, for the approval card only; it stays in memory.
    private static async Task<BitmapSource?> RingedAsync(CoreWebView2 core, double x, double y)
    {
        const int width = 320, height = 180;
        try
        {
            var (_, picture, scale) = await PagePictureAsync(core, default);
            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
                dc.DrawImage(picture, new Rect(width / 2 - x * scale, height / 2 - y * scale, picture.PixelWidth, picture.PixelHeight));
            }
            var cut = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            cut.Render(drawing);
            cut.Freeze();
            return cut;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException) { return null; } // the words on the card still say what and where
    }
}
