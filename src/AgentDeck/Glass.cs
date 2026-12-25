using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AgentDeck;

// Windows 11 acrylic behind the window plus translucent, rim-lit surfaces on top: the frosted-glass look.
// Windows 10 and older ignore the backdrop and simply show the dark tint.
internal static class Glass
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins m);
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int L, R, T, B; }

    private static bool darkTheme = true;

    /// <summary>Matches a system title bar to the theme. Does nothing before the window has a handle.</summary>
    public static void DarkFrame(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var dark = darkTheme ? 1 : 0;
        if (handle != 0) DwmSetWindowAttribute(handle, 20, ref dark, 4);
    }

    public static void Attach(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var source = HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
        var dark = 1; DwmSetWindowAttribute(handle, 20, ref dark, 4);          // dark title/frame
        var round = 2; DwmSetWindowAttribute(handle, 33, ref round, 4);        // rounded corners
        var margins = new Margins { L = -1, R = -1, T = -1, B = -1 };
        DwmExtendFrameIntoClientArea(handle, ref margins);
        var acrylic = 3; DwmSetWindowAttribute(handle, 38, ref acrylic, 4);    // system backdrop: acrylic
    }

    /// <summary>The theme colors as see-through brushes, plus the light rim that makes an edge look like glass.</summary>
    public static void Brushes(Color canvas, Color panel, Color control, Color accent, bool glow, Color? flat = null)
    {
        Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        var light = (canvas.R * 299 + canvas.G * 587 + canvas.B * 114) / 1000 > 140;
        byte shade = light ? (byte)0xF0 : (byte)0xB4;
        darkTheme = !light;
        if (Application.Current.Dispatcher.CheckAccess())
            foreach (Window open in Application.Current.Windows) if (open is not MainWindow) DarkFrame(open);
        var r = Application.Current.Resources;
        r["GlassCanvas"] = new SolidColorBrush(Alpha(canvas, shade));
        r["GlassPanel"] = new SolidColorBrush(Alpha(panel, light ? (byte)0xE6 : (byte)0x9C));
        r["GlassCard"] = new SolidColorBrush(Alpha(control, light ? (byte)0xCC : (byte)0x8C));
        Color rim = glow ? accent : light ? Color.FromRgb(0, 0, 0) : Color.FromRgb(255, 255, 255);
        if (flat is { } edge)
        {
            // No glass: solid panes, cards on the page color (a step lighter in the dark), and one hairline edge.
            r["GlassCanvas"] = new SolidColorBrush(canvas);
            r["GlassPanel"] = new SolidColorBrush(panel);
            r["GlassCard"] = new SolidColorBrush(light ? canvas : control);
            r["GlassRim"] = new SolidColorBrush(edge);
            return;
        }
        r["GlassRim"] = new LinearGradientBrush(
            new GradientStopCollection { new(Alpha(rim, glow ? (byte)0xA0 : light ? (byte)0x30 : (byte)0x55), 0), new(Alpha(rim, glow ? (byte)0x40 : light ? (byte)0x10 : (byte)0x14), 0.5), new(Alpha(rim, glow ? (byte)0x80 : light ? (byte)0x22 : (byte)0x30), 1) },
            new Point(0, 0), new Point(1, 1));
    }
}
