
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AgentDeck;

// A logo tile for any connector, model, agent or MCP server by name: the real mark when we have one, otherwise a colored initials tile.
internal static partial class Brand
{
    // First keyword found in the lowercase name wins, so put specific words before general ones.
    private static readonly (string Word, string Slug)[] Aliases =
    [
        ("nemoclaw", "nvidia"), ("nemo-claw", "nvidia"), ("nemotron", "nvidia"), ("nvidia", "nvidia"),
        ("claude", "claude"), ("anthropic", "anthropic"), ("opus", "claude"), ("sonnet", "claude"), ("haiku", "claude"), ("fable", "claude"),
        ("gemini", "googlegemini"), ("gemma", "googlegemini"), ("qwen", "qwen"), ("llama", "meta"), ("meta", "meta"), ("mistral", "mistralai"), ("deepseek", "deepseek"),
        ("ollama", "ollama"), ("hugging", "huggingface"), ("copilot", "githubcopilot"), ("cursor", "cursor"), ("github", "github"),
        ("playwright", "googlechrome"), ("chrome", "googlechrome"), ("browser", "googlechrome"), ("obsidian", "obsidian"), ("gmail", "gmail"), ("drive", "googledrive"),
        ("calendar", "googlecalendar"), ("sheets", "googlesheets"), ("docs", "googledocs"), ("notion", "notion"), ("linear", "linear"), ("figma", "figma"), ("supabase", "supabase"),
        ("cloudflare", "cloudflare"), ("stripe", "stripe"), ("discord", "discord"), ("zapier", "zapier"), ("airtable", "airtable"), ("hubspot", "hubspot"), ("trello", "trello"),
        ("asana", "asana"), ("jira", "jira"), ("atlassian", "atlassian"), ("dropbox", "dropbox"), ("shopify", "shopify"), ("sentry", "sentry"), ("docker", "docker"),
        ("postgres", "postgresql"), ("sqlite", "sqlite"), ("firebase", "firebase"), ("vercel", "vercel"), ("openrouter", "openrouter"), ("perplexity", "perplexity"), ("apple", "apple"),
        ("twitter", "x"),
    ];

    // Names with no public logo get a fixed color so the same service always looks the same.
    private static readonly Dictionary<string, string> Fixed = new()
    {
        ["codex"] = "#10A37F", ["gpt"] = "#10A37F", ["openai"] = "#10A37F", ["hermes"] = "#7B61FF", ["droid"] = "#F2A33A", ["factory"] = "#F2A33A", ["composio"] = "#2F6FEB",
        ["agentmail"] = "#E8590C", ["agentphone"] = "#12B886", ["firecrawl"] = "#FF6B35", ["supermemory"] = "#5B8DEF", ["scrapling"] = "#74B816", ["router"] = "#868E96", ["smart"] = "#868E96",
    };

    public static string? Slug(string name)
    {
        var n = name.ToLowerInvariant();
        foreach (var (word, slug) in Aliases) if (n.Contains(word) && Marks.ContainsKey(slug)) return slug;
        return null;
    }

    // Reuse the bundled vector in image-only model selectors, even for names like Llama-Nemotron.
    internal static readonly Lazy<ImageSource> NvidiaBadge = new(() =>
    {
        var (path, color) = Marks!["nvidia"];
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(28, 30, 32)), null, new Rect(0, 0, 32, 32), 8, 8);
            dc.PushTransform(new TranslateTransform(4, 4));
            dc.DrawGeometry(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), null, Geometry.Parse(path));
            dc.Pop();
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    });

    public static FrameworkElement Badge(string name, double size = 22)
    {
        var tile = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), VerticalAlignment = VerticalAlignment.Center, SnapsToDevicePixels = true };
        System.Windows.Automation.AutomationProperties.SetName(tile, name + " logo");
        var lower = name.ToLowerInvariant();
        // Per-model art (Opus, Sonnet, Haiku, Astra, Sol, Hermes, Droid, Cline...) when the name matches one.
        if (ModelBadges.Find(name) is { } art)
        {
            tile.Child = new Image { Source = art, Stretch = Stretch.Uniform };
            tile.ClipToBounds = true;
            return tile;
        }
        if (lower.Contains("codex") || lower.Contains("gpt") || lower.Contains("openai"))
        {
            // Codex's own mark (white on transparent, from the installed app) on a dark tile.
            tile.Background = new SolidColorBrush(Color.FromRgb(0x20, 0x21, 0x23));
            try
            {
                tile.Child = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/artwork/codex.png")), Margin = new Thickness(size * 0.12), Stretch = Stretch.Uniform };
                return tile;
            }
            catch (System.IO.IOException) { }   // no application resources (test host): fall through to the initials tile
        }
        if (Slug(name) is { } slug)
        {
            var (path, color) = Marks[slug];
            tile.Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF1));
            var brand = (Color)ColorConverter.ConvertFromString(color);
            // Marks that are almost black on the light tile stay black; near-white ones would vanish, so they go dark.
            if (brand.R + brand.G + brand.B > 700) brand = Color.FromRgb(0x20, 0x20, 0x20);
            tile.Child = new Viewbox { Margin = new Thickness(size * 0.2), Child = new Path { Data = Geometry.Parse(path), Fill = new SolidColorBrush(brand), Width = 24, Height = 24, Stretch = Stretch.Uniform } };
            return tile;
        }
        var n = name.ToLowerInvariant();
        var hex = Fixed.FirstOrDefault(f => n.Contains(f.Key)).Value ?? Hue(name);
        tile.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        tile.Child = new TextBlock { Text = Initials(name), Foreground = Appearance.ReadableOn(((SolidColorBrush)tile.Background).Color), FontWeight = FontWeights.SemiBold, FontSize = size * 0.42, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        return tile;
    }

    private static string Initials(string name)
    {
        var words = name.Split([' ', '-', '_', '·', '/', ':'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? "?" : words.Length == 1 ? words[0][..Math.Min(2, words[0].Length)] : $"{words[0][0]}{words[1][0]}".ToUpperInvariant();
    }

    private static string Hue(string name)
    {
        var h = name.Aggregate(17, (a, c) => a * 31 + c) & 0x7fffffff;
        string[] palette = ["#5B8DEF", "#E8590C", "#12B886", "#BE4BDB", "#F59F00", "#228BE6", "#FA5252", "#40C057"];
        return palette[h % palette.Length];
    }
}
