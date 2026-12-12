using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentDeck;

/// <summary>
/// Computer use on this PC, AgentDeck's own take on Grok Bot's: a window catalog, screenshots of the screen or one window,
/// UI Automation elements with their centers (so an agent clicks a named button, not a guessed pixel), and mouse and keyboard input.
/// Coordinates are always in the pixels of the last screenshot; AgentDeck maps them back to the real screen.
/// </summary>
internal static class DesktopControl
{
    internal sealed record WindowInfo(long Handle, string Title, string App, int Pid, Int32Rect Bounds);
    /// <summary>Where the last screenshot came from: its screen origin and how much it was shrunk, so its pixels map back to the screen.</summary>
    internal sealed record Frame(int Left, int Top, double Scale, long Window);

    internal const int MaxSide = 1568; // vision models read up to about this many pixels on the long side

    internal static WindowInfo[] Windows()
    {
        var own = Environment.ProcessId;
        var list = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) return true;
            var length = GetWindowTextLength(h);
            if (length == 0) return true;
            var title = new StringBuilder(length + 1); GetWindowText(h, title, title.Capacity);
            GetWindowThreadProcessId(h, out var pid);
            if (pid == own || !GetWindowRect(h, out var r) || r.Right - r.Left < 40 || r.Bottom - r.Top < 40) return true;
            list.Add(new(h, title.ToString(), AppName((int)pid), (int)pid, new Int32Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)));
            return true;
        }, 0);
        return list.Take(60).ToArray();
    }

    internal static string AppName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } d ? d : p.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "app " + pid; }
    }

    /// <summary>The app that owns the window at a screen point (its top-level window), or null for AgentDeck itself and the desktop.</summary>
    internal static WindowInfo? WindowAt(int x, int y)
    {
        var top = GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2 /* GA_ROOT */);
        return Describe(top);
    }

    internal static WindowInfo? Foreground() => Describe(GetForegroundWindow());

    private static WindowInfo? Describe(nint h)
    {
        if (h == 0) return null;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == Environment.ProcessId) return null;
        var title = new StringBuilder(512); GetWindowText(h, title, title.Capacity);
        GetWindowRect(h, out var r);
        return new(h, title.ToString(), AppName((int)pid), (int)pid, new Int32Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
    }

    /// <summary>Captures the whole virtual screen, or one window even when it is covered, shrunk so the long side is at most MaxSide.</summary>
    internal static (string Path, Frame Frame, int Width, int Height) Capture(string folder, long window = 0)
    {
        int left, top, width, height;
        if (window != 0)
        {
            if (!GetWindowRect((nint)window, out var r)) throw new InvalidOperationException("That window is gone. Call computer_windows again.");
            (left, top, width, height) = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        else (left, top, width, height) = (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        if (width <= 0 || height <= 0) throw new InvalidOperationException("Nothing to capture: the window has no size (minimized?).");
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var old = SelectObject(memory, bitmap);
        try
        {
            // PrintWindow draws a covered window as itself; the screen copy is what the person sees.
            if (window == 0 || !PrintWindow((nint)window, memory, 2 /* PW_RENDERFULLCONTENT */))
                BitBlt(memory, 0, 0, width, height, screen, left, top, 0x00CC0020 | 0x40000000 /* SRCCOPY | CAPTUREBLT */);
            SelectObject(memory, old);
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
            if (scale < 1) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            Directory.CreateDirectory(folder);
            var path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
            using (var file = File.Create(path)) encoder.Save(file);
            return (path, new Frame(left, top, scale, window), source.PixelWidth, source.PixelHeight);
        }
        finally { DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
    }

    /// <summary>A screenshot pixel back to a real screen point.</summary>
    internal static (int X, int Y) ToScreen(Frame frame, double x, double y) => (frame.Left + (int)Math.Round(x / frame.Scale), frame.Top + (int)Math.Round(y / frame.Scale));
    internal static (int X, int Y) ToShot(Frame frame, int x, int y) => ((int)Math.Round((x - frame.Left) * frame.Scale), (int)Math.Round((y - frame.Top) * frame.Scale));

    /// <summary>Named controls a window exposes through UI Automation, with their centers in the frame's pixels. Read off the UI thread.</summary>
    internal static string Elements(long window, Frame frame, int max = 150)
    {
        var root = AutomationElement.FromHandle((nint)window);
        var interesting = new OrCondition(
            new PropertyCondition(AutomationElement.IsInvokePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsValuePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsSelectionItemPatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true));
        var lines = new List<string>();
        var stopwatch = Stopwatch.StartNew();
        foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, interesting))
        {
            if (lines.Count >= max || stopwatch.ElapsedMilliseconds > 4000) { lines.Add("… more not listed"); break; }
            try
            {
                var c = e.Current;
                if (c.IsOffscreen || c.BoundingRectangle.IsEmpty) continue;
                var (x, y) = ToShot(frame, (int)(c.BoundingRectangle.Left + c.BoundingRectangle.Width / 2), (int)(c.BoundingRectangle.Top + c.BoundingRectangle.Height / 2));
                var name = (c.Name ?? "").Replace('\n', ' ').Trim();
                if (name.Length > 80) name = name[..80] + "…";
                var type = c.ControlType.ProgrammaticName.Replace("ControlType.", "");
                // A password box's value is never read.
                lines.Add($"{type} \"{name}\" at ({x}, {y}){(c.IsPassword ? " [password field]" : "")}{(c.IsEnabled ? "" : " [disabled]")}");
            }
            catch (ElementNotAvailableException) { }
        }
        return lines.Count == 0 ? "This window exposes no named controls; use the screenshot to find where to click." : string.Join("\n", lines);
    }

    internal static void Focus(long window)
    {
        if (IsIconic((nint)window)) ShowWindow((nint)window, 9 /* SW_RESTORE */);
        // Windows lets the foreground app hand focus on; a tapped Alt counts as input so the switch is allowed.
        keybd_event(0x12, 0, 0, 0); keybd_event(0x12, 0, 2, 0);
        SetForegroundWindow((nint)window);
    }

    internal static void Click(int x, int y, string button = "left", int count = 1)
    {
        SetCursorPos(x, y);
        var (down, up) = button switch { "right" => (0x0008u, 0x0010u), "middle" => (0x0020u, 0x0040u), _ => (0x0002u, 0x0004u) };
        for (var i = 0; i < count; i++) Send(Mouse(down), Mouse(up));
    }

    internal static void Move(int x, int y) => SetCursorPos(x, y);

    internal static void Drag(int x1, int y1, int x2, int y2)
    {
        SetCursorPos(x1, y1); Send(Mouse(0x0002));
        for (var i = 1; i <= 10; i++) { SetCursorPos(x1 + (x2 - x1) * i / 10, y1 + (y2 - y1) * i / 10); Thread.Sleep(15); }
        Send(Mouse(0x0004));
    }

    internal static void Scroll(int x, int y, int clicks)
    {
        SetCursorPos(x, y);
        Send(Mouse(0x0800, unchecked((uint)(-clicks * 120)))); // positive clicks scroll down
    }

    internal static void Type(string text)
    {
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n') { Press([0x0D]); continue; }
            Send(Unicode(ch, false), Unicode(ch, true));
        }
    }

    /// <summary>A key or combination like "enter", "ctrl+s", "alt+tab", "ctrl+shift+esc".</summary>
    internal static void Key(string combo) => Press(ParseKeys(combo));

    internal static ushort[] ParseKeys(string combo) => combo.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(k => (ushort)(k switch
    {
        "ctrl" or "control" => 0x11, "shift" => 0x10, "alt" => 0x12, "win" or "windows" or "super" or "cmd" or "meta" => 0x5B,
        "enter" or "return" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "space" => 0x20, "backspace" => 0x08, "delete" or "del" => 0x2E,
        "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27, "home" => 0x24, "end" => 0x23, "pageup" => 0x21, "pagedown" => 0x22, "insert" => 0x2D,
        ['f', var d, ..] when char.IsDigit(d) && int.TryParse(k[1..], out var f) && f is >= 1 and <= 24 => 0x6F + f,
        [var c] when char.IsAsciiLetterOrDigit(c) => char.ToUpperInvariant(c),
        _ => throw new ArgumentException($"Unknown key \"{k}\". Use names like enter, tab, esc, ctrl+s, alt+f4, f5."),
    })).ToArray();

    private static void Press(ushort[] keys)
    {
        foreach (var k in keys) Send(KeyInput(k, false));
        foreach (var k in keys.Reverse()) Send(KeyInput(k, true));
    }

    private static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    private static INPUT Mouse(uint flags, uint data = 0) => new() { type = 0, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };
    private static INPUT KeyInput(ushort vk, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? 2u : 0u } } };
    private static INPUT Unicode(char c, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = 4u | (up ? 2u : 0u) } } };

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    private delegate bool EnumProc(nint h, nint l);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint h, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint h, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, nint extra);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint h, nint dc, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint h, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, uint op);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, int attribute, out int value, int size);
}
