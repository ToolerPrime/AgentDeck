using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentDeck;

// Colors, themes (AgentDeck, Codex, Claude), chat bubble colors and the project background picture. Theme brushes are DynamicResources,
// so replacing them here repaints the whole window.
internal static class Appearance
{
    public static string[] Themes => [.. Palettes.Keys];

    private static readonly Dictionary<string, string[]> Palettes = new()
    {
        //                         Canvas     Panel      Control    Line       Text       Muted      Accent
        ["AgentDeck"] = ["#141719", "#1B2022", "#272E31", "#384145", "#E7EFEC", "#A6B5B1", "#91E6BC"],
        ["Space"] = ["#070B1A", "#0E1428", "#18203D", "#2A3358", "#E8ECFF", "#9AA3C7", "#8FD3FF"],
        ["Codex"] = ["#121212", "#1B1B1B", "#2A2A2A", "#3A3A3A", "#F2F2F2", "#A3A3A3", "#8AB4FF"],
        ["Claude"] = ["#262624", "#30302E", "#3B3B38", "#4A4944", "#F5F4EE", "#B0AEA5", "#D97757"],
        // Grok Bot: the colors its own desktop app uses. Its flat cards, message bubbles and font follow in Apply.
        ["Grok Bot Light"] = ["#FFFFFF", "#F5F5F5", "#F1F1F1", "#E4E4E4", "#1C1C1C", "#656565", "#1C1C1C"],
        ["Grok Bot Dark"] = ["#161616", "#0E0E0E", "#1F1F1F", "#2C2C2C", "#F5F5F5", "#A9A9A9", "#F5F5F5"],
        // Editor classics
        ["Dracula"] = ["#1E1F29", "#282A36", "#343746", "#44475A", "#F8F8F2", "#A3A8C3", "#BD93F9"],
        ["Nord"] = ["#2E3440", "#3B4252", "#434C5E", "#4C566A", "#ECEFF4", "#A7B0C3", "#88C0D0"],
        ["Monokai"] = ["#1E1F1C", "#272822", "#3E3D32", "#49483E", "#F8F8F2", "#A6A68F", "#A6E22E"],
        ["One Dark"] = ["#21252B", "#282C34", "#323842", "#3E4451", "#ABB2BF", "#8A93A5", "#61AFEF"],
        ["Tokyo Night"] = ["#16161E", "#1A1B26", "#24283B", "#32344A", "#C0CAF5", "#8089B3", "#7AA2F7"],
        ["Gruvbox"] = ["#1D2021", "#282828", "#3C3836", "#504945", "#EBDBB2", "#A89984", "#FABD2F"],
        ["GitHub Dark"] = ["#0D1117", "#161B22", "#21262D", "#30363D", "#E6EDF3", "#8B949E", "#58A6FF"],
        ["Catppuccin"] = ["#11111B", "#1E1E2E", "#313244", "#45475A", "#CDD6F4", "#A6ADC8", "#CBA6F7"],
        ["Rose Pine"] = ["#191724", "#1F1D2E", "#26233A", "#403D52", "#E0DEF4", "#908CAA", "#EBBCBA"],
        ["Solarized Dark"] = ["#00212B", "#002B36", "#073642", "#12505F", "#EEE8D5", "#93A1A1", "#2AA198"],
        ["Material Ocean"] = ["#0F111A", "#151823", "#1F2233", "#2B2F45", "#C9D1F0", "#7F8AB0", "#84FFFF"],
        ["Midnight"] = ["#0B0D12", "#11141B", "#1A1F29", "#262C3A", "#EAF0FF", "#98A3BD", "#6AA3FF"],
        // Light
        ["Light"] = ["#F6F7F9", "#FFFFFF", "#EEF0F4", "#D5D9E0", "#1B1F27", "#5B6472", "#2563EB"],
        ["Snow"] = ["#F4F8FC", "#FFFFFF", "#E8F0F8", "#CFDCEA", "#16233A", "#5A6F88", "#4A9BE8"],
        ["Solarized Light"] = ["#FDF6E3", "#EEE8D5", "#E4DDC4", "#CFC8AE", "#073642", "#586E75", "#268BD2"],
        ["GitHub Light"] = ["#F6F8FA", "#FFFFFF", "#EAEEF2", "#D0D7DE", "#1F2328", "#59636E", "#0969DA"],
        // Flowers
        ["Cherry Blossom"] = ["#FFF5F8", "#FFFFFF", "#FDE6EE", "#F3C6D6", "#4A2335", "#8A5A70", "#E0527E"],
        ["Lavender Fields"] = ["#F6F2FC", "#FFFFFF", "#EBE3F8", "#D3C5EE", "#2E2347", "#6E5F90", "#8B5CF6"],
        ["Sunflower"] = ["#FFFBEA", "#FFFFFF", "#FDF1BF", "#EBD98A", "#3A2E05", "#7C6A22", "#D99A00"],
        ["Mint Garden"] = ["#F1FAF4", "#FFFFFF", "#DFF2E6", "#BCE0CB", "#14301F", "#4E7A60", "#1FA463"],
        // Retro, arcade, sci-fi
        ["Fallout Terminal"] = ["#0A0F08", "#0F160C", "#162312", "#24401D", "#6BFF7C", "#4FB04A", "#B5FF6B"],
        ["Retro Amber"] = ["#140C00", "#1C1100", "#2A1A00", "#4A3000", "#FFB000", "#B37B00", "#FFD04D"],
        ["Arcade"] = ["#0B0426", "#130838", "#1F0F52", "#3A1E85", "#F4EBFF", "#B7A4E8", "#FF3DCB"],
        ["Synthwave"] = ["#241B2F", "#2B213A", "#34294F", "#4C3A78", "#F4E9FF", "#B8A5D9", "#FF7EDB"],
        ["Futuristic"] = ["#05080F", "#0A1220", "#10203A", "#1C3A66", "#E4F4FF", "#8FB4D6", "#00E5FF"],
        ["Cyberpunk"] = ["#0D0221", "#150634", "#240B4F", "#3F1A7A", "#FDF500", "#C9C24A", "#FF2A6D"],
        // Glow in the dark: near-black with a lit edge
        ["Glow Green"] = ["#040A06", "#07120B", "#0D2016", "#14442A", "#D7FFE6", "#7FBF98", "#39FF88"],
        ["Glow Cyan"] = ["#02090C", "#051218", "#0A2530", "#0F4A5C", "#D9FBFF", "#7FB8C4", "#22F3FF"],
        ["Glow Pink"] = ["#0C0309", "#16050F", "#2A0A1D", "#5C1440", "#FFE0F1", "#C98AAE", "#FF3EA5"],
        ["Glow Purple"] = ["#07030F", "#0E0620", "#1B0C3F", "#3C1A82", "#EDE1FF", "#A58BD6", "#B05CFF"],
    };
    private static readonly string[] Keys = ["Canvas", "Panel", "Control", "Line", "Text", "Muted", "Mint"];

    /// <summary>The seven theme colors: canvas, panel, control, line, text, muted, accent.
    /// Text, muted text and the accent are moved just far enough to be readable on every surface of their own theme.</summary>
    public static string[] Palette(string theme) => Readable.Value.GetValueOrDefault(theme) ?? Readable.Value["AgentDeck"];

    private static readonly Lazy<Dictionary<string, string[]>> Readable = new(() => Palettes.ToDictionary(p => p.Key, p =>
    {
        var surfaces = p.Value[..3].Select(h => Parse(h)!.Value).ToArray();
        return p.Value.Select((hex, i) => i < 4 ? hex : Legible(Parse(hex)!.Value, 4.5, surfaces).ToString().Remove(1, 2)).ToArray();
    }));

    // Status colors, readable on the theme's surfaces (with room for the faint tint behind a status label). Never color text with a fixed color.
    private static readonly (string Key, Color Color)[] Signals =
        [("Good", Color.FromRgb(0x41, 0xCB, 0x7E)), ("Warn", Color.FromRgb(0xFF, 0xB3, 0x47)), ("Bad", Color.FromRgb(0xFF, 0x61, 0x61)), ("Blue", Color.FromRgb(0x4F, 0x8D, 0xFF))];

    internal static Color Signal(string theme, string key) =>
        Legible(Signals.First(s => s.Key == key).Color, 5.5, [.. Palette(theme)[..3].Select(h => Parse(h)!.Value)]);

    /// <summary>This color, moved toward black or white only as far as it takes to read on all of these backgrounds.</summary>
    internal static Color Legible(Color ink, double least, params Color[] backs)
    {
        var end = ReadableOn(backs[0]) == Brushes.Black ? Colors.Black : Colors.White;
        for (var step = 0; step <= 50; step++)
        {
            byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * step / 50d);
            var color = Color.FromRgb(Mix(ink.R, end.R), Mix(ink.G, end.G), Mix(ink.B, end.B));
            if (backs.All(b => Contrast(color, b) >= least)) return color;
        }
        return end;
    }

    /// <summary>WCAG contrast ratio, 1 (invisible) to 21.</summary>
    internal static double Contrast(Color a, Color b)
    {
        static double Light(Color c)
        {
            static double L(byte v) { var x = v / 255d; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
            return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
        }
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    public static bool IsGrok(string theme) => theme.StartsWith("Grok Bot");
    // Grok Bot's own font is X's property, so this is Inter, the closest free one.
    private static readonly Lazy<FontFamily> Inter = new(() => new(new Uri("pack://application:,,,/AgentDeck;component/Fonts/"), "./#Inter, Segoe UI"));

    /// <summary>Text on an accent button.</summary>
    public static Color OnAccent(string theme) => Parse(Palette(theme)[0])!.Value;

    /// <summary>Your message bubble without a custom color: its fill, text and links.</summary>
    public static (Color Fill, Color Text, Color Link) Bubble(string theme)
    {
        Color C(int i) => Parse(Palette(theme)[i])!.Value;
        return theme switch { "Grok Bot Light" => (C(6), C(0), C(0)), "Grok Bot Dark" => (Color.FromRgb(0x3E, 0x3E, 0x3E), C(4), C(4)), _ => (C(2), C(4), C(6)) };
    }

    /// <summary>A theme brush that never fails: the app dictionary, else the AgentDeck palette. A miss is logged.</summary>
    public static Brush Brush(string key)
    {
        if (Application.Current?.Resources[key] is Brush found) { App.LogError(new InvalidOperationException($"Theme lookup for '{key}' missed but the app dictionary has it.")); return found; }
        App.LogError(new InvalidOperationException($"Theme brush '{key}' is missing from the app dictionary."));
        var i = Array.IndexOf(Keys, key);
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString(Palettes["AgentDeck"][i < 0 ? 4 : i]));
    }

    public static Color? Parse(string? hex)
    {
        try { return string.IsNullOrWhiteSpace(hex) ? null : (Color)ColorConverter.ConvertFromString(hex.Trim()); }
        catch (FormatException) { return null; }
    }

    /// <param name="detached">Views built earlier that are in no window now (a running chat's row and cards while another chat is open).</param>
    public static void Apply(Window window, string theme, string? backgroundImage, params DependencyObject[] detached)
    {
        var colors = Palette(theme).Select(h => (Color)ColorConverter.ConvertFromString(h)).ToArray();
        var picture = Picture(backgroundImage);
        string[] swapped = [.. Keys, "GlassCanvas", "GlassPanel", "GlassCard", "GlassRim", "Bubble", "BubbleText", "BubbleLink", .. Signals.Select(s => s.Key)];
        var old = swapped.Select(k => Application.Current.Resources[k] as Brush).ToArray();
        for (var i = 0; i < Keys.Length; i++)
        {
            var color = colors[i];
            // With a background picture the side panels turn slightly see-through so the picture shows around the chat.
            if (picture is not null && Keys[i] == "Panel") color.A = 0xD0;
            Application.Current.Resources[Keys[i]] = new SolidColorBrush(color);
        }
        Glass.Brushes(colors[0], colors[1], colors[2], colors[6], theme.StartsWith("Glow"), IsGrok(theme) ? colors[3] : null);
        Application.Current.Resources["TextMode"] = IsGrok(theme) ? TextFormattingMode.Ideal : TextFormattingMode.Display; // Inter has no pixel hints, so Display mode bends its round letters
        Application.Current.Resources["UiFont"] = IsGrok(theme) ? Inter.Value : new FontFamily("Segoe UI Variable Text, Segoe UI");
        foreach (var (key, _) in Signals) Application.Current.Resources[key] = new SolidColorBrush(Signal(theme, key));
        var mine = Bubble(theme);
        Application.Current.Resources["Bubble"] = new SolidColorBrush(mine.Fill);
        Application.Current.Resources["BubbleText"] = new SolidColorBrush(mine.Text);
        Application.Current.Resources["BubbleLink"] = new SolidColorBrush(mine.Link);
        var swap = new Dictionary<Brush, Brush>();
        for (var i = 0; i < swapped.Length; i++)
            if (old[i] is { } was) swap[was] = (Brush)Application.Current.Resources[swapped[i]];
        var seen = new HashSet<DependencyObject>();
        Repaint(window, swap, seen);
        foreach (var view in detached) Repaint(view, swap, seen);
        if (Application.Current.Dispatcher.CheckAccess())
            foreach (Window open in Application.Current.Windows) Repaint(open, swap, seen);
        if (picture is null) { window.SetResourceReference(Window.BackgroundProperty, "GlassCanvas"); return; }
        var size = new Rect(0, 0, picture.PixelWidth, picture.PixelHeight);
        var shaded = new DrawingGroup();
        shaded.Children.Add(new GeometryDrawing(new SolidColorBrush(colors[0]), null, new RectangleGeometry(size)));
        var image = new DrawingGroup { Opacity = 0.32 };
        image.Children.Add(new ImageDrawing(picture, size));
        shaded.Children.Add(image);
        var brush = new DrawingBrush(shaded) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        window.Background = brush;
    }

    // Code-built views keep the brush they looked up, and app brushes are frozen, so put the new one wherever an old one is still set.
    private static void Repaint(DependencyObject node, Dictionary<Brush, Brush> swap, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(node)) return;
        var stale = new List<(DependencyProperty Property, Brush Next)>();
        for (var values = node.GetLocalValueEnumerator(); values.MoveNext();)
            if (values.Current.Value is Brush held && !values.Current.Property.ReadOnly && swap.TryGetValue(held, out var next))
                stale.Add((values.Current.Property, next));
        foreach (var (property, next) in stale) node.SetValue(property, next);
        if (node is FrameworkElement element)
            foreach (var key in element.Resources.Keys.Cast<object>().ToArray())
                if (element.Resources[key] is Brush held && swap.TryGetValue(held, out var next)) element.Resources[key] = next;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) Repaint(child, swap, seen);
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Repaint(VisualTreeHelper.GetChild(node, i), swap, seen);
    }

    private static BitmapImage? Picture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 1920;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException) { return null; }
    }

    public static Color UserBubble(Settings settings) => Parse(settings.UserBubble) ?? Parse(Palette(settings.Theme)[6])!.Value; // no custom color: the theme accent

    // Stable between devices and launches. All stops and interpolated shades support white text.
    private static readonly Color[] ParticipantPalette =
    [
        Color.FromRgb(143, 54, 81), Color.FromRgb(146, 73, 28), Color.FromRgb(94, 101, 35),
        Color.FromRgb(24, 104, 73), Color.FromRgb(18, 97, 119), Color.FromRgb(47, 79, 149),
        Color.FromRgb(93, 63, 146), Color.FromRgb(130, 53, 126)
    ];

    internal static Color ParticipantBubble(string identity)
    {
        uint hash = 2166136261;
        foreach (var c in identity.Trim()) hash = unchecked((hash ^ char.ToUpperInvariant(c)) * 16777619);
        var index = (int)(hash % ParticipantPalette.Length);
        var first = ParticipantPalette[index];
        var second = ParticipantPalette[(index + 1) % ParticipantPalette.Length];
        var fraction = (hash >> 8 & 255) / 255d;
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * fraction);
        return Color.FromRgb(Mix(first.R, second.R), Mix(first.G, second.G), Mix(first.B, second.B));
    }

    /// <summary>Black or white, whichever reads better on this background.</summary>
    public static Brush ReadableOn(Color background) =>
        Contrast(Colors.Black, background) > Contrast(Colors.White, background) ? Brushes.Black : Brushes.White;
}
