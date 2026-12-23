using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

// Watts's dashboard: Jarvis\hud.html with system readings, weather, markets, news, the globe and the command ring, and Watts in the middle.
// Opened from the floating character (WattsCompanion), which feeds it and steps aside while it is open. Full screen first; F11 or Esc makes it a small panel.
internal sealed class JarvisPanel : Window
{
    private static readonly Color Night = Color.FromRgb(0x02, 0x07, 0x0A);
    private readonly WebView2 web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, Night.R, Night.G, Night.B) };
    private readonly Dictionary<string, object> pending = [];
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromSeconds(1) }; // dashboard readings, full screen only
    private readonly SystemPulse readings = new();
    private readonly DispatcherTimer feeds = new() { Interval = TimeSpan.FromMinutes(2) }; // weather, stocks, news
    private bool ready, full;
    internal Action? Menu, Interrupt; internal Action<string[]>? Dropped; internal Action<string>? Failed;
    internal Func<WattsPlaces>? LoadPlaces; internal Action<WattsPlaces>? SavePlaces;
    private Rect panel;
    internal bool FullScreen => full;

    public JarvisPanel(Task<CoreWebView2Environment> environment, Action talk, Action mute, Action<string> run, Action settings, Action closed, Func<string> transcript, Action<string> keep)
    {
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        Width = 380; Height = 470; Title = Watts.Name; Background = new SolidColorBrush(Night);
        Content = web;
        pulse.Tick += async (_, _) => { pulse.Stop(); var sample = await Task.Run(readings.Sample); if (full) { Send("pulse", sample); pulse.Start(); } };
        feeds.Tick += async (_, _) => await RefreshFeedsAsync();
        EventHandler moved = (_, _) => Dispatcher.BeginInvoke(Position); // a monitor went away or changed
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += moved;
        // A hidden HUD draws nothing: the page is told, on top of the browser's own visibility.
        IsVisibleChanged += (_, _) => Send("hidden", !IsVisible);
        StateChanged += (_, _) => Send("hidden", WindowState == WindowState.Minimized);
        Closed += (_, _) => { gone = true; pulse.Stop(); feeds.Stop(); Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= moved; web.Dispose(); closed(); };
        SourceInitialized += (_, _) =>
        {
            var round = 2; // Windows 11 rounded corners; older Windows ignores it
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
        };
        Loaded += async (_, _) =>
        {
            Position();
            try
            {
                await web.EnsureCoreWebView2Async(await environment);
                var core = web.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.IsZoomControlEnabled = false; core.Settings.IsStatusBarEnabled = false;
                core.SetVirtualHostNameToFolderMapping("agentdeck.jarvis", Path.Combine(AppContext.BaseDirectory, "Jarvis"), CoreWebView2HostResourceAccessKind.Allow);
                // The HUD embeds outside pages (map, World Monitor). Only the HUD itself may send commands, and the window never leaves it.
                core.NavigationStarting += (_, e) => { if (!FromHud(e.Uri)) e.Cancel = true; };
                core.NewWindowRequested += (_, e) => e.Handled = true;
                // A crashed browser makes every later call throw: stop sending at once, then close, which brings the floating character back.
                core.ProcessFailed += (_, e) =>
                {
                    if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
                    gone = true;
                    Dispatcher.BeginInvoke(() => Close());
                };
                core.WebMessageReceived += (_, e) =>
                {
                    if (!FromHud(e.Source)) return;
                    var message = e.TryGetWebMessageAsString();
                    if (message.StartsWith("run:", StringComparison.Ordinal)) { run(message[4..]); return; }
                    switch (message)
                    {
                        case "settings": settings(); break;
                        case "lock": LockWorkStation(); break;
                        case "talk": talk(); break;
                        case "copy" when transcript() is { Length: > 0 } text: Clipboard.SetText(text); break;
                        case "keep" when transcript() is { Length: > 0 } text: keep(text); break;
                        case "close": Close(); break;
                        case "full": ToggleFullScreen(); break;
                        case "mute": mute(); break;
                        case "calendar": _ = SendCalendarAsync(); break;
                        case "drag" when !full: Drag(); break;
                        case "menu": Menu?.Invoke(); break;
                        case "interrupt": Interrupt?.Invoke(); break;
                        case "drop": Dropped?.Invoke(e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).ToArray()); break;
                    }
                };
                core.NavigationCompleted += (_, _) => { ready = true; Flush(); };
                core.Navigate("https://agentdeck.jarvis/hud.html");
            }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or ObjectDisposedException)
            {
                if (gone) return;
                Close();
                Failed?.Invoke("The dashboard needs the WebView2 runtime: " + ex.Message);
            }
        };
    }

    internal void ToggleFullScreen()
    {
        full = !full;
        if (full)
        {
            panel = new Rect(Left, Top, Width, Height);
            WindowState = WindowState.Maximized; // borderless and not resizable, so this covers the whole monitor, taskbar included
            Activate(); web.Focus();             // Esc and F11 reach the page
        }
        else
        {
            WindowState = WindowState.Normal;
            (Left, Top, Width, Height) = (panel.Left, panel.Top, panel.Width, panel.Height);
        }
        Send("full", full);
        if (full) { _ = Task.Run(readings.Sample); pulse.Start(); _ = RefreshFeedsAsync(); feeds.Start(); } // first sample primes the CPU and network deltas
        else { pulse.Stop(); feeds.Stop(); }
    }

    internal static bool FromHud(string? uri) => uri?.StartsWith("https://agentdeck.jarvis/", StringComparison.OrdinalIgnoreCase) == true;

    // States: Listening, Thinking, Speaking, Standing by.
    public void State(string name, string? detail = null)
    {
        Send("state", name);
        if (name == "Listening") { Send("heard", ""); Send("said", ""); }
        if (detail is not null) Send("said", detail);
    }

    public void Heard(string text) => Send("heard", text);

    /// <summary>How many turns the call has; Copy and Add to chat show once there is one.</summary>
    internal void Turns(int count) => Send("turns", count);

    private async Task RefreshFeedsAsync()
    {
        var sample = await JarvisFeeds.SampleAsync();
        if (full) Send("feeds", sample);
    }

    // The HUD calendar panel asks for events when it opens; its Google Calendar sync runs on the person's Composio.
    private async Task SendCalendarAsync() => Send("calendar", await JarvisCalendar.SampleAsync(CancellationToken.None));

    public void Asleep(bool asleep) => Send("asleep", asleep);

    /// <summary>A line under the face that is not a spoken turn, such as what happened to dropped files.</summary>
    internal void Note(string text) => Send("said", text);

    internal void Animate(string clip, string? shot, int n) => Send("watts", new { clip, shot, n });

    private bool gone; // a late voice or run update must not Show() a closed window
    internal bool Gone => gone; // closed, or its browser process died
    private void Drag()
    {
        var handle = new WindowInteropHelper(this).Handle;
        ReleaseCapture(); _ = SendMessage(handle, 0xA1, 2, 0); // drag by the caption; returns when the button is let go
        var screen = System.Windows.Forms.Screen.FromHandle(handle);
        if (GetWindowRect(handle, out var at))
        {
            var monitor = Monitor(screen);
            var (x, y) = Watts.Snap(at.Left, at.Top, at.Right - at.Left, at.Bottom - at.Top, monitor);
            Move(handle, x, y);
            var places = LoadPlaces?.Invoke() ?? new();
            var saved = new Dictionary<string, int[]>(places.At ?? []) { [monitor.Name] = [x - monitor.X, y - monitor.Y] };
            SavePlaces?.Invoke(new(monitor.Name, saved));
        }
    }

    // In physical pixels, so monitors with different scaling need no conversion.
    private void Position()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (gone || full || handle == IntPtr.Zero) return;
        var monitors = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => s.Primary).Select(Monitor).ToArray();
        for (var pass = 0; pass < 2 && monitors.Length > 0 && GetWindowRect(handle, out var at); pass++) // the size changes when the scaling does
        {
            var (_, x, y) = Watts.Place(LoadPlaces?.Invoke(), monitors, at.Right - at.Left, at.Bottom - at.Top);
            Move(handle, x, y);
        }
    }

    private static WattsMonitor Monitor(System.Windows.Forms.Screen s) => new(s.DeviceName, s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height);
    private static void Move(IntPtr handle, int x, int y) => _ = SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // no size, z-order or focus change

    // Latest value per key; sent as one message once the page is up.
    private void Send(string key, object value)
    {
        pending[key] = value;
        if (ready) Flush();
    }

    private void Flush()
    {
        try
        {
            if (gone || pending.Count == 0 || web.CoreWebView2 is null) return; // a feed that lands after the HUD closed has nowhere to go
            web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(pending));
        }
        catch (ObjectDisposedException) { gone = true; } // Windows takes the browser down first when the app exits with the HUD open
        pending.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Box rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int message, int wParam, int lParam);
}
