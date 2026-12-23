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

// Jarvis's HUD: Jarvis\hud.html, a live WebGL energy core in three gyroscope rings, drawn at the screen's native resolution.
// Watts (Jarvis\Watts, played by the same page) is the face of Jarvis; the core stays for Ultron and when the art is missing.
// A small always-on-top panel by default; F11, the full screen button or a double-click fills the monitor. Never steals focus until clicked.
internal sealed class JarvisPanel : Window
{
    private static readonly Color Night = Color.FromRgb(0x02, 0x07, 0x0A);
    private readonly WebView2 web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, Night.R, Night.G, Night.B) };
    private readonly Dictionary<string, object> pending = [];
    private readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromSeconds(1) }; // dashboard readings, full screen only
    private readonly SystemPulse readings = new();
    private readonly DispatcherTimer feeds = new() { Interval = TimeSpan.FromMinutes(2) }; // weather, stocks, news
    private readonly DispatcherTimer cover = new() { Interval = TimeSpan.FromSeconds(2) }; // a game or full screen app
    private bool ready, full, covered, compact;
    private int animations;
    internal Action<string>? Stated; internal Action? Menu, Interrupt; internal Action<string[]>? Dropped;
    internal Func<WattsPlaces>? LoadPlaces; internal Action<WattsPlaces>? SavePlaces;
    internal bool Stay; // stays on screen between turns instead of closing
    private readonly List<(string Who, string Text)> turns = []; // the call as turns, for Copy and Add to chat
    private Rect panel;
    internal string Current { get; private set; } = "";
    internal bool FullScreen => full;

    public JarvisPanel(Task<CoreWebView2Environment> environment, Action talk, Action mute, Action<string> run, Action settings, Action closed, Action<string>? keep = null)
    {
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        Width = 380; Height = 470; Title = Watts.Name; Background = new SolidColorBrush(Night);
        Content = web;
        hide.Tick += (_, _) => { hide.Stop(); Close(); };
        pulse.Tick += async (_, _) => { pulse.Stop(); var sample = await Task.Run(readings.Sample); if (full) { Send("pulse", sample); pulse.Start(); } };
        feeds.Tick += async (_, _) => await RefreshFeedsAsync();
        cover.Tick += (_, _) => CheckCovered();
        EventHandler moved = (_, _) => Dispatcher.BeginInvoke(Position); // a monitor went away or changed
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += moved;
        // A hidden HUD draws nothing: the page is told, on top of the browser's own visibility.
        IsVisibleChanged += (_, _) => { Send("hidden", !IsVisible); if (IsVisible) cover.Start(); else if (!covered) cover.Stop(); };
        StateChanged += (_, _) => Send("hidden", WindowState == WindowState.Minimized);
        Closed += (_, _) => { gone = true; hide.Stop(); pulse.Stop(); feeds.Stop(); cover.Stop(); Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= moved; web.Dispose(); closed(); };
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
                // A crashed browser makes every later call throw: stop sending at once, then close so the next wake builds a fresh HUD.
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
                        case "copy" when turns.Count > 0: Clipboard.SetText(TranscriptText()); break;
                        case "keep" when turns.Count > 0 && keep is not null: keep(TranscriptText()); break;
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
                Content = new TextBlock { Text = "Watts's display needs the WebView2 runtime: " + ex.Message, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20) };
            }
        };
        State("Standing by");
    }

    internal void ToggleFullScreen()
    {
        full = !full;
        hide.Stop();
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

    private string persona = "Jarvis";
    /// <summary>Who is talking: the name on the HUD and in the transcript, and its color (Ultron's is red).</summary>
    public void Persona(string name) { persona = name; Title = Watts.Shown(name); Send("persona", name); }

    // States: Listening, Thinking, Speaking, Standing by.
    public void State(string name, string? detail = null)
    {
        hide.Stop();
        Current = name;
        Send("state", name);
        if (name == "Listening") { Send("heard", ""); Send("said", ""); }
        if (detail is not null) Send("said", detail);
        if (name == "Speaking" && !string.IsNullOrWhiteSpace(detail)) Turn(Watts.Shown(persona), detail);
        if (name is "Standing by" or "Thinking") Level(0);
        if (name != "Speaking") Stated?.Invoke(name); // speech is counted where the audio plays
        Reveal();
    }

    public void Heard(string text)
    {
        Send("heard", text);
        if (!string.IsNullOrWhiteSpace(text)) Turn("You", text);
    }

    private void Turn(string who, string text)
    {
        turns.Add((who, text.Trim()));
        if (turns.Count > 40) turns.RemoveAt(0);
        Send("turns", turns.Count);
        hide.Interval = TimeSpan.FromSeconds(20); // time to copy or keep the call
    }

    internal string TranscriptText() => string.Join("\n", turns.Select(t => t.Who + ": " + t.Text));

    private async Task RefreshFeedsAsync()
    {
        var sample = await JarvisFeeds.SampleAsync();
        if (full) Send("feeds", sample);
    }

    // The HUD calendar panel asks for events when it opens; its Google Calendar sync runs on the person's Composio.
    private async Task SendCalendarAsync() => Send("calendar", await JarvisCalendar.SampleAsync(CancellationToken.None));

    public void Asleep(bool asleep) => Send("asleep", asleep);

    public void Level(double level) => Send("level", level);

    public void HideSoon() { hide.Stop(); if (!full && !(Stay && persona == "Jarvis")) hide.Start(); }

    private bool held;
    internal void Hold() { held = hide.IsEnabled; hide.Stop(); }
    internal void Release() { if (held && !gone) HideSoon(); held = false; }

    /// <summary>A line under the face that is not a spoken turn, such as what happened to dropped files.</summary>
    internal void Note(string text) { Send("said", text); if (hide.IsEnabled) HideSoon(); }

    internal void Animate(string clip, string? shot) => Send("watts", new { clip, shot, n = ++animations });

    internal void Compact(bool on)
    {
        if (on != compact)
        {
            compact = on;
            var (width, height) = on ? (240.0, 290.0) : (380.0, 470.0);
            if (full) panel = new Rect(panel.Right - width, panel.Bottom - height, width, height);
            else { Left += Width - width; Top += Height - height; Width = width; Height = height; if (IsLoaded) Position(); }
        }
        Send("compact", on);
    }

    private bool gone; // a late voice or run update must not Show() a closed window
    internal bool Gone => gone; // closed, or its browser process died
    public void Reveal() { if (!gone && !covered && !IsVisible) Show(); }

    // Out of the way while a game, a full screen app or a presentation is up, and back afterwards. Its own full screen view does not count.
    internal void CheckCovered()
    {
        if (gone) return;
        var busy = !full && SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
        if (busy == covered) return;
        covered = busy;
        if (busy) { cover.Start(); Hide(); } else Show();
    }

    private void Drag()
    {
        var handle = new WindowInteropHelper(this).Handle;
        Hold();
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
        Release();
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
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int message, int wParam, int lParam);
}
