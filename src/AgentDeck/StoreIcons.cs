using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace AgentDeck;

// Logos for Store cards. Order: the item's own icon, a brand logo (Simple Icons) when the name names a brand, the publisher's GitHub avatar for skills.
// WPF has no SVG decoder and many icons are SVG, so plain SVG shapes are drawn here.
internal static partial class StoreIcons
{
    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "AgentDeck" } } };
    private static readonly Dictionary<string, Task<ImageSource?>> cache = [];

    // First match wins, so specific words come before general ones. Slugs are Simple Icons names (cdn.simpleicons.org serves them in brand color).
    private static readonly (string Word, string Slug)[] Brands =
    [
        ("nvidia|nemotron|nemo.?claw", "nvidia"),
        ("nano.?banana", "googlegemini"), ("gemini", "googlegemini"), ("google.?maps", "googlemaps"), ("google.?calendar|gcal", "googlecalendar"), ("google.?drive|gdrive", "googledrive"),
        ("google.?sheets", "googlesheets"), ("google.?docs", "googledocs"), ("gmail", "gmail"), ("youtube", "youtube"), ("google", "google"),
        ("slack", "slack"), ("discord", "discord"), ("telegram", "telegram"), ("whatsapp", "whatsapp"), ("tiktok", "tiktok"), ("instagram", "instagram"), ("reddit", "reddit"),
        ("linkedin", "linkedin"), ("twitter|tweet", "x"), ("spotify", "spotify"), ("twitch", "twitch"), ("zoom", "zoom"),
        ("whisper|openai|chatgpt|gpt|sora|dall.?e", "openai"), ("claude|anthropic", "anthropic"), ("hugging", "huggingface"), ("replicate", "replicate"), ("perplexity", "perplexity"),
        ("elevenlabs|eleven labs", "elevenlabs"), ("notion", "notion"), ("obsidian", "obsidian"), ("github", "github"), ("outlook", "microsoftoutlook"), ("excel", "microsoftexcel"),
        ("brave", "brave"), ("trello", "trello"), ("wordpress", "wordpress"), ("figma", "figma"), ("canva", "canva"), ("photoshop", "adobephotoshop"), ("blender", "blender"),
        ("unreal", "unrealengine"), ("unity", "unity"), ("salesforce", "salesforce"), ("hubspot", "hubspot"), ("mailchimp", "mailchimp"), ("airtable", "airtable"),
        ("stripe", "stripe"), ("paypal", "paypal"), ("shopify", "shopify"), ("amazon|aws", "amazon"), ("apple|imessage|icloud", "apple"), ("jira", "jira"), ("confluence", "confluence"),
        ("docker", "docker"), ("kubernetes|k8s", "kubernetes"), ("postgres", "postgresql"), ("mongo", "mongodb"), ("redis", "redis"), ("supabase", "supabase"), ("firebase", "firebase"),
        ("cloudflare", "cloudflare"), ("netlify", "netlify"), ("python", "python"), ("typescript", "typescript"), ("javascript", "javascript"), ("node.?js", "nodedotjs"),
        ("arxiv", "arxiv"), ("wikipedia", "wikipedia"),
    ];

    internal static string? BrandSlug(string text)
    {
        foreach (var (word, slug) in Brands) if (Regex.IsMatch(text, $@"\b({word})", RegexOptions.IgnoreCase)) return slug;
        return null;
    }

    /// <summary>Where to fetch this item's logo, best source first.</summary>
    internal static IEnumerable<string> Sources(StoreItem item)
    {
        if (item.Icon is { } own) yield return own;
        if (BrandSlug(item.Name + " " + item.Id.Split('/', ':')[^1]) is { } slug)
        {
            yield return "https://cdn.simpleicons.org/" + slug;
            yield return $"https://cdn.jsdelivr.net/npm/simple-icons@9/icons/{slug}.svg"; // brands later releases dropped (Slack, OpenAI) are still here, in black
        }
        if (Uri.TryCreate(item.McpUrl, UriKind.Absolute, out var mcp)) yield return $"https://www.google.com/s2/favicons?domain={string.Join('.', mcp.Host.Split('.')[^2..])}&sz=64";
        if (item.Kind == "skill" && Regex.IsMatch(item.Publisher, "^[A-Za-z0-9-]{1,39}$")) yield return $"https://github.com/{item.Publisher}.png?size=80";
    }

    /// <summary>The first source that loads, or null. Results are cached for the session.</summary>
    internal static async Task<ImageSource?> LoadAsync(StoreItem item)
    {
        foreach (var url in Sources(item))
        {
            if (!cache.TryGetValue(url, out var task)) cache[url] = task = Fetch(url);
            if (await task is { } image) return image;
        }
        return null;
    }

    private static async Task<ImageSource?> Fetch(string url)
    {
        try
        {
            using var response = await http.GetAsync(url);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length is 0 or > 2_000_000) return null;
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            return type.Contains("svg") || bytes[0] == '<' || bytes.Take(200).Any(b => b == '<') && System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(400, bytes.Length)).Contains("<svg")
                ? Svg(System.Text.Encoding.UTF8.GetString(bytes)) : Raster(bytes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException or ArgumentException or InvalidOperationException) { return null; }
    }

    private static ImageSource? Raster(byte[] bytes)
    {
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 72; image.StreamSource = new MemoryStream(bytes); image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Draws the plain shapes of an SVG (paths, circles, rectangles, polygons) with their fill colors. Gradients use their first stop; transforms on groups are not applied.</summary>
    // ponytail: covers logo-style SVGs; nested transforms, masks and text are skipped and the card falls back to the next source if nothing draws.
    internal static ImageSource? Svg(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root!;
            XNamespace ns = root.Name.Namespace;
            var gradients = root.Descendants().Where(e => e.Name.LocalName is "linearGradient" or "radialGradient")
                .ToDictionary(e => (string?)e.Attribute("id") ?? "", e => e.Elements().FirstOrDefault(s => s.Name.LocalName == "stop") is { } stop ? Style(stop, "stop-color") : null);
            var group = new DrawingGroup();
            var box = ((string?)root.Attribute("viewBox"))?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(double.Parse).ToArray();
            if (box is { Length: 4 }) group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(box[0], box[1], box[2], box[3]))));
            foreach (var e in root.Descendants())
            {
                if (e.Ancestors().Any(a => a.Name.LocalName is "defs" or "mask" or "clipPath" or "linearGradient" or "radialGradient")) continue;
                Geometry? shape = e.Name.LocalName switch
                {
                    "path" when (string?)e.Attribute("d") is { } d => Geometry.Parse(d),
                    "circle" => new EllipseGeometry(new Point(N(e, "cx"), N(e, "cy")), N(e, "r"), N(e, "r")),
                    "ellipse" => new EllipseGeometry(new Point(N(e, "cx"), N(e, "cy")), N(e, "rx"), N(e, "ry")),
                    "rect" => new RectangleGeometry(new Rect(N(e, "x"), N(e, "y"), N(e, "width"), N(e, "height")), N(e, "rx"), N(e, "rx")),
                    "polygon" when (string?)e.Attribute("points") is { } p => Geometry.Parse("M" + p.Trim() + "Z"),
                    _ => null,
                };
                if (shape is null) continue;
                var fill = Inherited(e, "fill") ?? "#000";
                if (fill.StartsWith("url(#") && gradients.GetValueOrDefault(fill[5..].TrimEnd(')')) is { } stop) fill = stop;
                if (fill is "none" || fill.StartsWith("url(")) continue;
                if (fill == "currentColor") fill = "#202020";
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fill));
                if (double.TryParse(Inherited(e, "opacity") ?? Inherited(e, "fill-opacity"), System.Globalization.CultureInfo.InvariantCulture, out var o)) brush.Opacity = o;
                group.Children.Add(new GeometryDrawing(brush, null, shape));
            }
            if (group.Children.Count < (box is null ? 1 : 2)) return null;
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or InvalidOperationException or NullReferenceException or IndexOutOfRangeException) { return null; }

        static double N(XElement e, string name) => double.TryParse(((string?)e.Attribute(name))?.TrimEnd('p', 'x'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
        static string? Inherited(XElement e, string name) => e.AncestorsAndSelf().Select(a => Style(a, name)).FirstOrDefault(v => v is not null);
        static string? Style(XElement e, string name) =>
            (string?)e.Attribute(name) ?? ((string?)e.Attribute("style"))?.Split(';').Select(p => p.Split(':', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == name)?[1].Trim();
    }
}
