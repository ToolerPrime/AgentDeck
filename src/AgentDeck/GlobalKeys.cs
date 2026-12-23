using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Win32 bits for system-wide dictation: the hotkey, and a Ctrl+V sent to whichever app has focus.
internal static class GlobalKeys
{
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("user32.dll")] private static extern uint SendInput(uint n, Input[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public KeyboardInput Ki; public ulong Pad; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }

    public static bool Register(nint window) => RegisterHotKey(window, 0x4447, 0x0001 | 0x0002 | 0x4000, 0x44); // Alt + Ctrl, no auto-repeat, D
    public static bool RegisterQuickChat(nint window) => RegisterHotKey(window, 0x4448, 0x0001 | 0x0002 | 0x4000, 0x20); // Alt + Ctrl + Space: quick chat
    public const int StopId = 0x4449;
    public static bool RegisterStop(nint window) => RegisterHotKey(window, StopId, 0x0001 | 0x0002 | 0x4000, 0x08); // Alt + Ctrl + Backspace: stop desktop control
    public static void UnregisterStop(nint window) => UnregisterHotKey(window, StopId);
    public static void Unregister(nint window) { UnregisterHotKey(window, 0x4447); UnregisterHotKey(window, 0x4448); }

    public static void Paste()
    {
        Input Key(ushort vk, bool up) => new() { Type = 1, Ki = new KeyboardInput { Vk = vk, Flags = up ? 2u : 0u } };
        // Release the hotkey's own Alt first so the target app sees a plain Ctrl+V.
        SendInput(5, [Key(0x12, true), Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true)], Marshal.SizeOf<Input>());
    }
}

// A small always-on-top pill that shows while the mic is open, without taking focus from the app you are typing in.
internal static class Listening
{
    private static Window? pill;

    public static void Show(Window owner, Action stop)
    {
        if (pill is not null) return;
        var stopButton = new Button { Content = "Stop", Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(12, 0, 0, 0), Cursor = System.Windows.Input.Cursors.Hand };
        stopButton.Click += (_, _) => stop();
        var dot = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x4D)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        dot.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot,
            new TextBlock { Text = "Listening   Ctrl+Alt+D to stop", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 }, stopButton } };
        pill = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ShowActivated = false, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, Focusable = false,
            Content = new Border { Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C)), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(20), Padding = new Thickness(16, 9, 10, 9), Child = row, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.5 }, Margin = new Thickness(10) },
        };
        pill.Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            pill.Left = area.Left + (area.Width - pill.ActualWidth) / 2;
            pill.Top = area.Bottom - pill.ActualHeight - 30;
            // WS_EX_NOACTIVATE so clicking Stop never steals focus from the app you are dictating into.
            var handle = new System.Windows.Interop.WindowInteropHelper(pill).Handle;
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x08000000 | 0x80);
        };
        pill.Show();
    }

    public static void Hide() { pill?.Close(); pill = null; }

    [DllImport("user32.dll")] private static extern int GetWindowLong(nint h, int i);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint h, int i, int v);
}
