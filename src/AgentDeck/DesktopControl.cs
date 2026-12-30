using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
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
    /// <summary>
    /// Who a window is: its handle, the process that owns it and when that process started, its bounds and DPI. A window that moved, was resized,
    /// changed DPI, closed, or whose handle now belongs to another process is a different target, and input meant for the old one is refused.
    /// </summary>
    internal sealed record Target(long Handle, int Pid, DateTime Started, Int32Rect Bounds, uint Dpi);
    /// <summary>A control listed by computer_elements, by its UI Automation RuntimeId. Valid only in the window and frame that listed it.</summary>
    internal sealed record ElementRef(int Number, int[] RuntimeId, string Name, string Type, bool Password, int X = 0, int Y = 0, HostedControl? Host = null);

    // A hosted control can belong to a different process, but that process must own a native child of the approved window.
    internal sealed record HostedControl(long ChildWindow, int Pid, DateTime Started);
    /// <summary>
    /// Where the last screenshot came from: its screen origin and how much it was shrunk, so its pixels map back to the screen. Id is the frame's
    /// generation (each capture gets a new one), Width and Height its size in pixels, Target the window it showed (null for the whole screen).
    /// </summary>
    internal sealed record Frame(int Left, int Top, double Scale, long Window, int Width = 0, int Height = 0, long Id = 0, Target? Target = null, ElementRef[]? Elements = null, string? Title = null);
    private static long frames;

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
        try { using var p = Process.GetProcessById(pid); return p.MainModule?.FileVersionInfo.FileDescription is { } d && !string.IsNullOrWhiteSpace(d) ? d.Trim() : p.ProcessName; }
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
    internal static (string Path, Frame Frame, int Width, int Height) Capture(string folder, long window = 0, bool full = false)
    {
        int left, top, width, height;
        if (window != 0)
        {
            if (!GetWindowRect((nint)window, out var r)) throw new InvalidOperationException("That window is gone. Call computer_windows again.");
            (left, top, width, height) = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        else (left, top, width, height) = (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        if (width <= 0 || height <= 0) throw new InvalidOperationException("Nothing to capture: the window has no size (minimized?).");
        var source = Grab(window, left, top, width, height)!;
        var scale = full ? 1 : Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        if (scale < 1) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        using (var file = File.Create(path)) encoder.Save(file);
        return (path, new Frame(left, top, scale, window, source.PixelWidth, source.PixelHeight, Interlocked.Increment(ref frames), window == 0 ? null : Identify(window), Title: window == 0 ? null : Title(window)), source.PixelWidth, source.PixelHeight);
    }

    // ownOnly: the window's own drawing or nothing, never the screen behind or in front of it.
    private static BitmapSource? Grab(long window, int left, int top, int width, int height, bool ownOnly = false)
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var old = SelectObject(memory, bitmap);
        try
        {
            // PrintWindow draws a covered window as itself; the screen copy is what the person sees.
            if (window == 0 || !PrintWindow((nint)window, memory, 2 /* PW_RENDERFULLCONTENT */))
            {
                if (ownOnly) return null;
                BitBlt(memory, 0, 0, width, height, screen, left, top, 0x00CC0020 | 0x40000000 /* SRCCOPY | CAPTUREBLT */);
            }
            SelectObject(memory, old);
            return Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        finally { DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
    }

    // A hash of what the window draws below its title bar (which changes with activation). Taken in memory; the pixels go nowhere.
    private static string Picture(long window, int clientTop)
    {
        if (!GetWindowRect((nint)window, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return "";
        if (Grab(window, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, ownOnly: true) is not { } source) return "";
        var skip = Math.Clamp(clientTop - r.Top, 0, source.PixelHeight - 1);
        var stride = source.PixelWidth * 4;
        var pixels = new byte[stride * (source.PixelHeight - skip)];
        source.CopyPixels(new Int32Rect(0, skip, source.PixelWidth, source.PixelHeight - skip), pixels, stride, 0);
        return Convert.ToHexString(SHA256.HashData(pixels));
    }

    /// <summary>A screenshot pixel back to a real screen point.</summary>
    internal static (int X, int Y) ToScreen(Frame frame, double x, double y) => (frame.Left + (int)Math.Round(x / frame.Scale), frame.Top + (int)Math.Round(y / frame.Scale));
    internal static (int X, int Y) ToShot(Frame frame, int x, int y) => ((int)Math.Round((x - frame.Left) * frame.Scale), (int)Math.Round((y - frame.Top) * frame.Scale));
    /// <summary>True when a screenshot pixel is inside the frame. A point off the picture was never seen, so it is never clicked.</summary>
    internal static bool InFrame(Frame frame, double x, double y) => x >= 0 && y >= 0 && x < frame.Width && y < frame.Height;

    /// <summary>Who this window is now, or null when it is gone or belongs to AgentDeck itself.</summary>
    internal static Target? Identify(long handle)
    {
        var h = (nint)handle;
        if (h == 0 || !IsWindow(h)) return null;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == 0 || pid == Environment.ProcessId || !GetWindowRect(h, out var r)) return null;
        return new(handle, (int)pid, ProcessStarted((int)pid) ?? DateTime.MinValue, new Int32Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), GetDpiForWindow(h));
    }

    private static DateTime? ProcessStarted(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static HostedControl? FindHostedControl(long window, int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId || ProcessStarted(pid) is not { } started) return null;
        HostedControl? host = null;
        EnumChildWindows((nint)window, (child, _) =>
        {
            GetWindowThreadProcessId(child, out var owner);
            if (owner != pid) return true;
            host = new(child, pid, started);
            return false;
        }, 0);
        return host;
    }

    private static bool StillHosted(long window, HostedControl host) =>
        host.Pid != Environment.ProcessId &&
        IsChild((nint)window, (nint)host.ChildWindow) &&
        GetWindowThreadProcessId((nint)host.ChildWindow, out var owner) != 0 &&
        owner == host.Pid && ProcessStarted(host.Pid) == host.Started;

    /// <summary>The foreground window. Replaceable so tests can switch "the window in front" without taking the person's focus.</summary>
    internal static Func<nint> ForegroundWindow { get; set; } = GetForegroundWindow;
    private static long Root(nint h) => h == 0 ? 0 : GetAncestor(h, 2 /* GA_ROOT */);
    private static long RootAt((int X, int Y) p) => Root(WindowFromPoint(new POINT { X = p.X, Y = p.Y }));
    private static bool Own(long h) { if (h == 0) return false; GetWindowThreadProcessId((nint)h, out var pid); return pid == Environment.ProcessId; }

    /// <summary>Named controls a window exposes through UI Automation, with their centers in the frame's pixels. Read off the UI thread.</summary>
    internal static string Elements(long window, Frame frame, int max = 150) => ElementList(window, frame, max).Text;

    /// <summary>The same list with a number per control, so an action can name the control (its RuntimeId) instead of a pixel.</summary>
    internal static (string Text, ElementRef[] Refs) ElementList(long window, Frame frame, int max = 150, bool includeText = false, List<Int32Rect?>? boxes = null)
    {
        var refs = new List<ElementRef>();
        var root = AutomationElement.FromHandle((nint)window);
        var interesting = new OrCondition(
            new PropertyCondition(AutomationElement.IsInvokePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsValuePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsSelectionItemPatternAvailableProperty, true),
            new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true));
        var lines = new List<string>();
        var hosts = new Dictionary<int, HostedControl?>();
        var windowPid = root.Current.ProcessId;
        var stopwatch = Stopwatch.StartNew();
        foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, interesting))
        {
            if (lines.Count >= max || stopwatch.ElapsedMilliseconds > 4000) { lines.Add("… more not listed"); break; }
            try
            {
                var c = e.Current;
                if (c.IsOffscreen || c.BoundingRectangle.IsEmpty) continue;
                HostedControl? host = null;
                var provider = c.ProcessId;
                if (provider != windowPid)
                {
                    if (!hosts.TryGetValue(provider, out host))
                        hosts[provider] = host = FindHostedControl(window, provider);
                    if (host is null) continue;
                }
                var (x, y) = ToShot(frame, (int)(c.BoundingRectangle.Left + c.BoundingRectangle.Width / 2), (int)(c.BoundingRectangle.Top + c.BoundingRectangle.Height / 2));
                var name = (c.Name ?? "").Replace('\n', ' ').Trim();
                if (name.Length > 80) name = name[..80] + "…";
                var type = c.ControlType.ProgrammaticName.Replace("ControlType.", "");
                var number = refs.Count + 1;
                refs.Add(new(number, e.GetRuntimeId(), name, type, c.IsPassword, x, y, host));
                // A password box's value is never read.
                if (boxes is not null)
                {
                    var (left, top) = ToShot(frame, (int)c.BoundingRectangle.Left, (int)c.BoundingRectangle.Top);
                    boxes.Add(new(left, top, (int)Math.Round(c.BoundingRectangle.Width * frame.Scale), (int)Math.Round(c.BoundingRectangle.Height * frame.Scale)));
                }
                lines.Add($"[{number}] {type} \"{name}\" at ({x}, {y}){(c.IsPassword ? " [password field]" : "")}{(c.IsEnabled ? "" : " [disabled]")}");
            }
            catch (ElementNotAvailableException) { }
        }
        if (includeText)
        {
            var visible = new HashSet<string>(StringComparer.Ordinal);
            var labels = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement label in labels)
            {
                if (visible.Count >= 30 || stopwatch.ElapsedMilliseconds > 4000) break;
                try
                {
                    var current = label.Current;
                    if (!current.IsOffscreen && !current.IsPassword && !current.BoundingRectangle.IsEmpty && current.Name is { Length: > 0 } text)
                        visible.Add(TextSafety.Clean(text[..Math.Min(text.Length, 200)]).ReplaceLineEndings(" "));
                }
                catch (ElementNotAvailableException) { }
            }
            if (visible.Count > 0) { lines.Add("Visible text:"); lines.AddRange(visible); }
        }
        return (lines.Count == 0 ? "This window exposes no named controls; use the screenshot to find where to click." : string.Join("\n", lines), [.. refs]);
    }

    private const string OwnText = "Error: that point or the focused window is AgentDeck itself, which agents cannot control. Focus another app first.";
    private const string ChangedText = "Error: the window changed since the screenshot (it moved, was resized, closed or replaced). Nothing was sent. Take a new screenshot.";

    /// <summary>
    /// computer_action. The target is identified (handle, process and start time, bounds, DPI) when the action is prepared, before the app
    /// approval card, and checked again right before any input: the same window, the same frame, still in front for keys, not covered at a
    /// click point, never AgentDeck. A control named by its computer_elements number is driven through UI Automation (Invoke, Toggle,
    /// SelectionItem, Value) when it supports that, which needs no mouse, no keyboard and no focus; anything else falls back to real input.
    /// One task at a time holds the desktop (DesktopLease). approveApp returns null to go ahead or the refusal to report.
    /// </summary>
    /// <summary>Draws AgentDeck's own pointer at a screen point (pixels, with the target's DPI) just before input, so the person sees where it acts. Set by the app.</summary>
    internal static Action<int, int, uint>? Pointer { get; set; }

    /// <summary>Controls and keys that send, buy, delete, move or record. Like Opensky, these ask first even when the app needs no approval.</summary>
    internal static readonly Regex Risky = new(@"\b(send|post|publish|submit|reply|tweet|buy|purchase|pay|checkout|check out|place (your )?order|order now|subscribe|donate|transfer|withdraw|delete|remove|discard|erase|trash|empty|uninstall|move|record|sign(?! ?(in|up|out|on))|confirm)\b", RegexOptions.IgnoreCase);

    /// <summary>What this action would send, buy, delete, move or record, said for the approval card; null when it does none of those.</summary>
    internal static string? RiskOf(string action, JsonObject args, ElementRef? element, (int X, int Y) point, string? focused = null)
    {
        if (action == "drag") return "Drag (this can move files or items)";
        if (action is "click" or "double_click" or "right_click")
        {
            var name = element?.Name ?? NameAt(point);
            return action != "right_click" && name is { Length: > 0 } && Risky.IsMatch(name) ? $"Click \"{name}\"" : null;
        }
        if (action is not ("key" or "type")) return null;
        var keys = (args["keys"]?.GetValue<string>() ?? "").ToLowerInvariant().Replace(" ", "");
        var pressed = action == "key" ? ParseKeys(keys).ToHashSet() : []; // the keys really sent, so aliases and modifier order do not matter
        if (pressed.Contains(0x2E) || pressed.Contains(0x0D) && pressed.Contains(0x11) || pressed.SetEquals([0x12, 0x53])) return $"Press {keys}";
        var enter = action == "key" ? pressed.SetEquals([0x0D]) : (args["text"]?.GetValue<string>() ?? "").AsSpan().ContainsAny('\r', '\n');
        if (!enter && !pressed.SetEquals([0x20]) || (focused ?? FocusedName()) is not { } field) return null;
        if (enter && DesktopRisk.MessageField.IsMatch(field)) return $"Press Enter in \"{field}\" (this can send it)";
        return Risky.IsMatch(field) ? $"Press {(enter ? "Enter" : "Space")} on \"{field}\"" : null; // Enter and Space press a focused button
    }

    /// <summary>
    /// A second look, by the judge, at a click the rules let through. It can only add a card: a risk already found comes back unchanged and the
    /// judge is not asked, and only its sure "safe" leaves no card. No answer is not safe. A password box is left to the refusal that follows.
    /// </summary>
    internal static async Task<string?> JudgedRisk(string? risk, string action, string app, string? name, string? type, bool password,
        Func<string, string, Task<(bool Allow, string Note)>>? judge)
    {
        if (risk is not null || judge is null || password || action is not ("click" or "double_click")) return risk;
        var clean = DesktopNames.Clean(name);
        var (allow, _) = await judge(app, $"action: {action}\ncontrol type: {type ?? "unknown"}\ncontrol name: {(clean.Length > 0 ? clean : "(none)")}");
        return allow ? null : $"Use {action} on {(clean.Length > 0 ? $"\"{clean}\"" : "an unnamed control")} in {app}, which Jev did not clear as safe.";
    }

    // The finder names something even when the thing is not there (a trash can for "printer icon"), so a press it led to is the person's call unless the
    // control Windows reports there is clearly the thing that was looked for. A drag is judged at both ends.
    private static GuessedPress? GuessOf(WorkspaceSession scope, Target target, string action, ElementRef? element, Frame? frame, (int X, int Y) point, (int X, int Y) end)
    {
        if (action is not ("click" or "double_click" or "right_click" or "drag") || DesktopGuesses.Of(scope).Length == 0) return null;
        var at = element is not null && frame is not null ? ToScreen(frame, element.X, element.Y) : point;
        var press = DesktopGuesses.Check(scope, target, action, at, element is not null ? element.Name : ControlAt(at), listed: element is not null);
        if (press is null && action == "drag") (press, at) = (DesktopGuesses.Check(scope, Identify(RootAt(end)), action, end, ControlAt(end)), end);
        return press is null ? null : press with { Preview = Preview(target.Handle, at) };
    }

    // The screen around a point, for the approval card only; it stays in memory. Nothing when another window covers the place.
    private static BitmapSource? Preview(long window, (int X, int Y) p)
    {
        const int width = 320, height = 180;
        if (RootAt(p) != window) return null;
        try { var picture = Grab(0, p.X - width / 2, p.Y - height / 2, width, height); picture?.Freeze(); return picture; }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { return null; }
    }

    // The name of a real control at the point; a window, pane or drawing surface is not one.
    private static string? ControlAt((int X, int Y) p)
    {
        try
        {
            return AutomationElement.FromPoint(new Point(p.X, p.Y))?.Current is { } c && new[] { ControlType.Button, ControlType.SplitButton, ControlType.CheckBox, ControlType.RadioButton, ControlType.MenuItem,
                ControlType.TabItem, ControlType.ListItem, ControlType.TreeItem, ControlType.DataItem, ControlType.Hyperlink, ControlType.ComboBox, ControlType.Edit }.Contains(c.ControlType) ? c.Name : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return null; }
    }

    private static string? NameAt((int X, int Y) p)
    {
        try { return AutomationElement.FromPoint(new Point(p.X, p.Y))?.Current.Name; }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return null; }
    }

    private static string? FocusedName()
    {
        try { return AutomationElement.FocusedElement is { } f ? (f.Current.Name + " " + f.Current.HelpText + " " + f.Current.AutomationId).Trim() : null; }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return null; }
    }

    // ---- the one executor: what is always refused, and what the DesktopEngine setting adds ----

    /// <summary>Settings.DesktopEngine, set by the app. Off: the hard denials, the Windows-key refusal, the window argument and the scroll, focus and typing fixes still differ from before.</summary>
    internal static bool Engine { get; set; }

    private const int OwnInput = 0x41474454; // "AGDT": marks AgentDeck's own SendInput

    // Input in one of these could run anything, change the system or answer a consent prompt.
    private static readonly HashSet<string> DeniedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "agentdeck", "cmd", "powershell", "pwsh", "powershell_ise", "windowsterminal", "wt", "conhost", "openconsole", "wsl", "bash", "mintty", "alacritty", "wezterm-gui",
        "searchhost", "searchapp", "startmenuexperiencehost", "shellexperiencehost", "regedit", "taskmgr", "mmc", "consent", "credentialuibroker", "systemsettings",
        "claude", "codex",
    };
    /// <summary>Never acted on, whatever the approval mode. An app whose process cannot be named is refused too.</summary>
    internal static bool Denied(string? processName) =>
        processName is null || DeniedApps.Contains(processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName);

    /// <summary>A process's file name (never its title or description). Replaceable so tests can pose a fixture as a denied app.</summary>
    internal static Func<int, string?> ExeName { get; set; } = RealExeName;
    internal static string? RealExeName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static int PidOf(nint window) { GetWindowThreadProcessId(window, out var pid); return (int)pid; }
    private static string DeniedText(string? exe) => $"Error: AgentDeck does not let agents use {exe ?? "that app"}: input there could run anything or answer a consent prompt. Tell the person what to do there instead.";
    internal static string? DeniedWindow(long window)
    {
        var pid = PidOf((nint)window);
        var exe = ExeName(pid);
        if (Denied(exe)) return DeniedText(exe);
        if (!"ApplicationFrameHost".Equals(Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase)) return null;
        // A packaged app (Settings, for one) draws in a child window of this shared frame, from its own process.
        string? hosted = null;
        EnumChildWindows((nint)window, (child, _) =>
        {
            if (PidOf(child) is var owner && owner != pid && ExeName(owner) is var name && Denied(name)) hosted = DeniedText(name);
            return hosted is null;
        }, 0);
        return hosted;
    }
    private static string? DeniedPoint((int X, int Y) p) => ExeName(PidOf(WindowFromPoint(new POINT { X = p.X, Y = p.Y }))) is var exe && Denied(exe) ? DeniedText(exe) : null;

    private sealed class TaskState
    {
        public readonly DesktopProgress Progress = new();
        public readonly HashSet<DesktopMark> Refused = [];
        public volatile bool Halted;
        public bool Ultron;
        public readonly CancellationTokenSource Stop = new(); // cancelled by the stop key, for work that is not input: a look at the picture
    }
    private static readonly ConditionalWeakTable<WorkspaceSession, TaskState> Tasks = [];
    private static readonly Dictionary<WorkspaceSession, int> Acting = []; // how many actions, waits and looks each task has under way
    private static TaskState State(WorkspaceSession scope) => Tasks.GetValue(scope, _ => new TaskState());
    /// <summary>Ultron's own driver refused the always-ask apps outright, so for it they ask even with the setting off.</summary>
    internal static void MarkUltron(WorkspaceSession scope) => State(scope).Ultron = true;

    /// <summary>The stop key: every task that holds or waits for the desktop loses it for good, mid-input too. Returns them so their runs can be cancelled.</summary>
    internal static WorkspaceSession[] StopAll()
    {
        WorkspaceSession[] stopped;
        lock (Acting) stopped = [.. Acting.Keys];
        if (DesktopLease.Release() is { } holder && !stopped.Contains(holder)) stopped = [.. stopped, holder];
        foreach (var session in stopped)
        {
            var state = State(session);
            state.Halted = true;
            state.Stop.Cancel();
        }
        return stopped;
    }

    /// <summary>
    /// Counts a task as using the desktop until disposed, so the stop key reaches it. A look at the picture calls it too: it can come before the task's first action
    /// or lease. Stop is cancelled by the stop key and by the task's own Stop.
    /// </summary>
    internal sealed class Presence : IDisposable
    {
        private readonly WorkspaceSession scope;
        private readonly CancellationTokenSource linked;
        private bool left;
        public Presence(WorkspaceSession scope)
        {
            this.scope = scope;
            lock (Acting) Acting[scope] = Acting.GetValueOrDefault(scope) + 1;
            linked = CancellationTokenSource.CreateLinkedTokenSource(scope.Stop, State(scope).Stop.Token);
        }
        public CancellationToken Stop => linked.Token;
        /// <summary>The task ended or was stopped, so whatever a look still brings back is not used.</summary>
        public bool Over => linked.IsCancellationRequested || Stopped(scope);
        public void Dispose()
        {
            if (left) return;
            left = true;
            lock (Acting) if (--Acting[scope] <= 0) Acting.Remove(scope);
            linked.Dispose();
        }
    }

    /// <summary>Starts watching the person's mouse and keyboard; each call of the result is one look. Replaceable so tests can fake a person.</summary>
    internal static Func<Func<DesktopSample>> Watching { get; set; } = () =>
    {
        var counter = new DesktopInputCounter(key => GetAsyncKeyState(key));
        return () =>
        {
            GetCursorPos(out var p);
            var strokes = counter.Strokes();
            return new(p.X, p.Y, Environment.TickCount64, counter.Clicks(), strokes);
        };
    };

    private sealed class Watch
    {
        private readonly Func<DesktopSample> look = Watching();
        private DesktopTakeover takeover = new();
        private bool taken;
        public Watch() => Rebase();
        /// <summary>After AgentDeck's own cursor move or click, so it is not read as the person's.</summary>
        public void Rebase() { takeover = new(); takeover.Sample(look()); }
        public bool Taken => taken || (taken = takeover.Sample(look()) is not null);
    }
    private const string TakenText = "Error: the person took over (mouse or keyboard), so input stopped. Ask before continuing.";

    private static readonly Regex LooseChord = new(@"^(ctrl|control|alt|shift|win|windows|super|cmd|meta)( +[a-z0-9]+){1,3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // approveGuess: only the person can answer it, once; no saved rule and no reviewer model. Returns null to go ahead or the refusal to report.
    internal static async Task<string> ActAsync(WorkspaceSession scope, JsonObject args, Func<string, Task<string?>> approveApp, Func<string, string, Task<string?>>? approveRisk = null, bool askRisky = true,
        Func<string, GuessedPress, Task<string?>>? approveGuess = null, Func<string, string, Task<(bool Allow, string Note)>>? judgePress = null)
    {
        if (args["action"]?.ToString() == "key")
        {
            // Before any check reads the keys: a small model puts them in text, or writes "ctrl s".
            var keys = (args["keys"] ?? args["text"])?.ToString().Trim() ?? "";
            if (LooseChord.IsMatch(keys)) keys = string.Join('+', keys.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (ParseKeys(keys).Length == 0) return "Error: action key needs keys, for example ctrl+s.";
            args["keys"] = keys;
            args.Remove("text");
        }
        using var here = new Presence(scope);
        return await RunAsync(scope, args, approveApp, approveRisk, askRisky, approveGuess, judgePress);
    }

    private static async Task<string> RunAsync(WorkspaceSession scope, JsonObject args, Func<string, Task<string?>> approveApp, Func<string, string, Task<string?>>? approveRisk, bool askRisky,
        Func<string, GuessedPress, Task<string?>>? approveGuess, Func<string, string, Task<(bool Allow, string Note)>>? judgePress)
    {
        var action = args["action"]?.GetValue<string>() ?? "";
        double Num(string key) => Number(args, key) ?? throw new ArgumentException($"{key} is required for this action.");
        if (action is not ("focus" or "click" or "double_click" or "right_click" or "move" or "drag" or "scroll" or "type" or "key" or "set_value")) return $"Error: unknown action {action}.";
        if (Stopped(scope)) return StoppedText;
        if (DesktopLease.Enter(scope) is { } busy) return busy;
        var engine = Engine;
        var state = State(scope);
        if (state.Progress.Stalled >= 3) return EndedText;
        var keyboard = action is "type" or "key";
        var combo = args["keys"]?.GetValue<string>();
        if (action == "key" && DesktopRisk.Chord(combo).Split('+').Contains("meta")) return "Error: Windows-key shortcuts are not allowed.";
        var frame = scope.Frame;
        if (Whole(args, "frame") is { } asked && asked != frame?.Id) return "Error: that frame is not the latest one. Use the frame from your last computer_screenshot or computer_elements.";
        var before = ForegroundWindow();
        // type and key may name the window the keys are meant for; anything else in front means nothing (more) is sent.
        var meant = keyboard ? Whole(args, "window") ?? 0 : 0;
        string? Elsewhere()
        {
            if (meant == 0 || Root(ForegroundWindow()) is var front && front == meant) return null;
            string Who(long w) => w == 0 ? "no window" : $"{AppName(PidOf((nint)w))} (window {w})";
            return $"Error: these keys were meant for {Who(meant)}, but {Who(Root(ForegroundWindow()))} is in front. Nothing more was sent.";
        }
        if (Elsewhere() is { } wrong) return wrong;
        // With the engine on, a window that now calls itself something else (another document or page) has to be looked at again.
        string? Drifted() => engine && action != "focus" && frame is { Title: { } read, Target: { } looked } && (!keyboard || Root(ForegroundWindow()) == looked.Handle)
            && Steady(Title(looked.Handle)) != Steady(read) ? DriftedText : null;
        if (Drifted() is { } drift) return drift;
        Target? target;
        ElementRef? element = null;
        (int X, int Y) point = default, end = default;
        if (action == "focus")
        {
            target = Identify(Whole(args, "window") ?? 0);
            if (target is null || Windows().All(w => w.Handle != target.Handle)) return "Error: no such window, or it is AgentDeck itself. Call computer_windows again.";
        }
        else if (keyboard) target = Identify(Root(before));
        else
        {
            if (frame is null) return "Error: take a computer_screenshot first; x,y are in its pixels.";
            if (frame.Target is { } shown && Identify(shown.Handle) != shown) return ChangedText;
            if (Whole(args, "element") is { } n)
            {
                element = frame.Elements?.FirstOrDefault(e => e.Number == n);
                if (element is null) return $"Error: no control {n} in the latest computer_elements list. Call computer_elements again.";
                if (action is not ("click" or "set_value")) return "Error: a control number works with click and set_value; use x,y for other actions.";
                target = frame.Target;
            }
            else
            {
                if (action == "set_value") return "Error: set_value needs a control number from computer_elements.";
                var (x, y) = (Num("x"), Num("y"));
                if (!InFrame(frame, x, y)) return $"Error: ({x}, {y}) is outside the latest screenshot ({frame.Width}x{frame.Height}). Use pixels from that picture.";
                point = ToScreen(frame, x, y);
                target = Identify(RootAt(point));
                if (target is not null && frame.Target is { } window && window.Handle != target.Handle) return "Error: another window covers that point now, not the window in the screenshot. Nothing was sent. Take a new screenshot.";
                if (action == "drag")
                {
                    var (x2, y2) = (Num("x2"), Num("y2"));
                    if (!InFrame(frame, x2, y2)) return $"Error: ({x2}, {y2}) is outside the latest screenshot ({frame.Width}x{frame.Height}).";
                    end = ToScreen(frame, x2, y2);
                    if (Identify(RootAt(end)) is not { } drop) return "Error: cannot drag onto AgentDeck.";
                    if (DeniedPoint(end) is { } deniedDrop) return deniedDrop;
                    if (drop.Handle != target?.Handle && await approveApp(AppName(drop.Pid)) is { } no) return no;
                }
            }
        }
        if (target is null) return OwnText;
        var pid = element?.Host?.Pid ?? target.Pid;
        var exe = ExeName(pid);
        if (Denied(exe)) return DeniedText(exe);
        if (DeniedWindow(target.Handle) is { } deniedOwner) return deniedOwner;
        var app = AppName(pid);
        var text = args["text"]?.GetValue<string>();
        var mark = action is "focus" or "move" ? null : Mark(action, args, element, point, end);
        if (mark is not null && state.Progress.Blocked(mark) && state.Refused.Add(mark))
            return "Error: the last time, this changed nothing that could be seen, so it was not repeated. Look again with computer_screenshot or computer_elements and try another control or way.";
        if (await approveApp(app) is { } refused) return refused;

        string? risk = askRisky && approveRisk is not null ? await Task.Run(() => RiskOf(action, args, element, point)) : null;
        var guess = askRisky ? await Task.Run(() => GuessOf(scope, target, action, element, frame, point, end)) : null;
        if (engine)
        {
            var verdict = await Task.Run(() => DesktopRisk.Assess(Describe(action, args, element, point, exe!, target.Handle)));
            if (verdict.Refused) return "Error: " + verdict.Sentence;
            if (verdict.Kind is not null) risk = verdict.Sentence.Replace($" in {exe}", $" in {app}");
        }
        // Text read off the picture is only data, so a press at a point in such a window is always the person's call.
        if (engine && risk is null && element is null && action is "click" or "double_click" or "right_click" or "drag" && DesktopSight.ReadByOcr(scope, target.Handle))
            risk = $"Use {action} in {app} at a point, in a window whose text was read from its picture.";
        if (risk is null && (engine || state.Ultron) && action is not ("focus" or "move" or "scroll") && DesktopRisk.MustAsk(exe!))
            risk = $"Use {action} in {app}, an app that can run or change things.";
        if (judgePress is not null && askRisky && approveRisk is not null && guess is null && risk is null && action is "click" or "double_click")
        {
            var named = element?.Name ?? await Task.Run(() => NameAt(point));
            risk = await JudgedRisk(risk, action, app, named, element?.Type, element?.Password ?? false, judgePress);
            if (Stopped(scope)) return StoppedText; // the stop key may have been pressed while the judge was thinking
        }
        if (guess is not null)
        {
            if (approveGuess is null) return "Error: this place is a guess from the picture and only the person can approve it, and this task cannot ask them. Say what you wanted to press instead.";
            if (await approveGuess(app, guess with { Also = risk }) is { } declined) return declined;
        }
        else if (risk is not null)
        {
            if (approveRisk is null) return "Error: this step needs the person's approval and this task cannot ask for it.";
            if (await approveRisk(app, risk) is { } declined) return declined;
        }

        // Immediately before input: nothing about the target may have changed while the approval card waited.
        if (Stopped(scope)) return StoppedText;
        if (!ReferenceEquals(scope.Frame, frame) && action != "focus" && !keyboard) return "Error: a newer screenshot replaced the one this action was planned on. Nothing was sent.";
        if (Identify(target.Handle) != target) return ChangedText;
        if (Drifted() is { } renamed) return renamed;
        if (action != "focus" && element is null)
        {
            var now = ForegroundWindow();
            if (Own(Root(now)))
            {
                // The person clicked AgentDeck's approval card, so AgentDeck is in front. Put the approved app back; never act on AgentDeck.
                Focus(target.Handle);
                for (var i = 0; i < 20 && Root(now = ForegroundWindow()) != target.Handle; i++) await Task.Delay(50);
            }
            else if (meant == 0 && Root(now) != Root(before) && Root(now) != target.Handle) // a named window is judged just below, by name
                return "Error: the person switched to another window while this action waited, so nothing was sent. Ask before continuing.";
        }
        if (Elsewhere() is { } moved) return moved;

        var seen = mark is not null ? await Task.Run(() => Observe(target.Handle)) : null;
        var watch = engine ? new Watch() : null; // from here, not from the card: the person had to move the mouse to answer it
        // Why nothing more may be sent, checked before each piece of input.
        (long Window, string? Why) front = (-1, null); // the process is named once per window, not once per character
        string? Gate()
        {
            if (Stopped(scope)) return StoppedText;
            if (watch?.Taken == true) return TakenText;
            if (keyboard && (engine || meant != 0) && Root(ForegroundWindow()) != target.Handle)
                return Elsewhere() ?? $"Error: {app} is no longer in front, so keys would go to another window. Nothing more was sent.";
            if (!keyboard) return null;
            if (Root(ForegroundWindow()) is var now && now != front.Window) front = (now, DeniedWindow(now));
            return front.Why;
        }

        string? done = null; // set when a UI Automation pattern did the work
        if (element is not null)
        {
            if (frame is not null) { var (ex, ey) = ToScreen(frame, element.X, element.Y); Pointer?.Invoke(ex, ey, target.Dpi); } // UI Automation acts without the mouse; the pointer still shows where
            if (Gate() is { } stop) return stop;
            var (ok, how, center) = await Task.Run(() => UsePattern(target, element, action, text));
            if (!ok) return how;
            if (how.Length > 0) done = how;
            else
            {
                point = center; // no pattern for this control: click its current center with the mouse, under the same checks as any click
                var now = ForegroundWindow();
                if (Own(Root(now))) { Focus(target.Handle); for (var i = 0; i < 20 && Root(ForegroundWindow()) != target.Handle; i++) await Task.Delay(50); }
                else if (meant == 0 && Root(now) != Root(before) && Root(now) != target.Handle) // a named window is judged just below, by name
                    return "Error: the person switched to another window while this action waited, so nothing was sent. Ask before continuing.";
                watch?.Rebase();
            }
        }
        if (done is null)
        {
            if (action != "focus")
            {
                if (Identify(target.Handle) != target) return ChangedText;
                if (keyboard && Root(ForegroundWindow()) != target.Handle) return $"Error: {app} is no longer in front, so keys would go to another window. Nothing was sent.";
                if (!keyboard && RootAt(point) != target.Handle) return "Error: another window covers that point now. Nothing was clicked.";
                if (!keyboard && DeniedPoint(point) is { } deniedAt) return deniedAt;
                if (action == "drag" && Identify(RootAt(end)) is null) return "Error: cannot drag onto AgentDeck.";
                if (keyboard && await Task.Run(() => KeyboardRefusal(target, action, combo)) is { } field) return field;
            }
            if (action == "type" && text?.Length > 5000) return "Error: type at most 5000 characters at a time.";
            if (action == "key" && combo is null) throw new ArgumentException("keys is required.");
            if (action == "set_value") return "Error: set_value needs a control that takes text.";
            if (action is not ("focus" or "type" or "key")) Pointer?.Invoke(point.X, point.Y, target.Dpi);
            string? Send()
            {
                if (Gate() is { } stop) return stop;
                switch (action)
                {
                    case "focus": Focus(target.Handle); break;
                    case "click": Click(point.X, point.Y); break;
                    case "double_click": Click(point.X, point.Y, count: 2); break;
                    case "right_click": Click(point.X, point.Y, "right"); break;
                    case "move": Move(point.X, point.Y); break;
                    case "scroll": return Scroll(point.X, point.Y, (int)(Whole(args, "clicks") ?? 3));
                    case "drag": return Drag(point.X, point.Y, end.X, end.Y, Gate, watch is null ? null : watch.Rebase);
                    case "type": return Type(text ?? "", Gate);
                    case "key": Key(combo!); break;
                }
                return null;
            }
            // Off the UI thread when the stop key and the takeover watch must be able to act during long input.
            if ((engine ? await Task.Run(Send) : Send()) is { } failed) return failed;
            done = $"Done: {action} in {app}.";
        }
        if (action == "focus")
        {
            for (var i = 0; i < 10 && Root(ForegroundWindow()) != target.Handle; i++) await Task.Delay(50);
            return done + (Root(ForegroundWindow()) == target.Handle ? "\nChanged: this window is in front" : "\nChanged: nothing seen");
        }
        if (seen is null) return done;
        await Task.Delay(action is "type" or "key" ? 250 : 400); // let the app react
        var after = await Task.Run(() => Observe(target.Handle));
        var changed = Differences(seen, after, action is "click" or "double_click");
        if (changed.Length > 0) { state.Progress.Reset(); state.Refused.Clear(); }
        else state.Progress.Note(mark!, "same", "same");
        if (state.Progress.Stalled >= 3) return EndedText + "\nChanged: nothing seen";
        return done + "\nChanged: " + (changed.Length > 0 ? changed : "nothing seen");
    }

    private const string DriftedText = "Error: the window's title changed since it was read, so it may show something else now. Nothing was sent. Look again with computer_screenshot or computer_elements.";
    // Counters and unsaved marks change by themselves and do not count.
    internal static string Steady(string title) => string.Join(' ', Regex.Replace(Regex.Replace(title, @"[\d*•●]", ""), @"\(\s*\)|\[\s*\]", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private const string EndedText = "Error: three desktop actions in a row changed nothing that could be seen, so the desktop part of this task has ended. Tell the person what you see and ask how to go on.";

    /// <summary>A numeric argument, whether it arrived as parsed JSON or was built in code as an int, long or double.</summary>
    internal static double? Number(JsonObject args, string key) =>
        args[key] is not { } value ? null
        : double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number
        : throw new ArgumentException($"{key} must be a number.");
    internal static long? Whole(JsonObject args, string key) => Number(args, key) is { } number ? (long)Math.Round(number) : null;

    private static DesktopMark Mark(string action, JsonObject args, ElementRef? element, (int X, int Y) point, (int X, int Y) end)
    {
        if (element is not null) return new(action, string.Join('.', element.RuntimeId));
        if (action == "type") return new(action, args["text"]?.GetValue<string>() ?? "");
        if (action == "key") return new(action, DesktopRisk.Chord(args["keys"]?.GetValue<string>()));
        var direction = action == "scroll" ? Math.Sign(Whole(args, "clicks") ?? 3) : 0;
        return new(action, action == "drag" ? $"{end.X},{end.Y}" : "", point.X, point.Y, direction);
    }

    // The control the input would reach, as plain data for DesktopRisk. Nothing about its value is read.
    private static DesktopStep Describe(string action, JsonObject args, ElementRef? element, (int X, int Y) point, string exe, long window)
    {
        var (name, type, password) = (element?.Name, element?.Type, element?.Password ?? false);
        if (element is null && action != "focus")
        {
            try
            {
                var at = action is "type" or "key" ? AutomationElement.FocusedElement : AutomationElement.FromPoint(new Point(point.X, point.Y));
                if (at is not null && at.Current.ProcessId != Environment.ProcessId)
                {
                    var c = at.Current;
                    name = action is "type" or "key" ? (c.Name + " " + c.HelpText + " " + c.AutomationId).Trim() : c.Name;
                    (type, password) = (c.ControlType.ProgrammaticName.Replace("ControlType.", ""), c.IsPassword);
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        }
        return new(action, args["keys"]?.GetValue<string>(), args["text"]?.GetValue<string>(), name, type, password, exe, Title(window));
    }

    private static string Title(long window) { var title = new StringBuilder(512); GetWindowText((nint)window, title, title.Capacity); return title.ToString(); }

    internal sealed record Observed(long Front, string Title, string Focus, int Count, string Hash, string Picture = "");

    // Names, values and states of a window's controls, depth first. A password box's value is never read.
    private static void Walk(AutomationElement root, int max, Action<string, Rect> add)
    {
        var walker = TreeWalker.ControlViewWalker;
        var next = new Stack<AutomationElement>([root]);
        var clock = Stopwatch.StartNew();
        for (var seen = 0; seen < max && next.Count > 0 && clock.ElapsedMilliseconds < 1500; seen++)
        {
            var e = next.Pop();
            try
            {
                var c = e.Current;
                var line = new StringBuilder($"{c.ControlType.ProgrammaticName}\u001f{c.Name}\u001f{c.IsOffscreen}\u001f{c.BoundingRectangle}\u001f");
                if (!c.IsPassword && e.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) line.Append(((ValuePattern)v).Current.Value);
                if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) line.Append('\u001f').Append(((TogglePattern)t).Current.ToggleState);
                if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s)) line.Append('\u001f').Append(((SelectionItemPattern)s).Current.IsSelected);
                add(line.ToString(), c.BoundingRectangle);
                var children = new List<AutomationElement>();
                for (var child = walker.GetFirstChild(e); child is not null && children.Count < max; child = walker.GetNextSibling(child)) children.Add(child);
                for (var i = children.Count - 1; i >= 0; i--) next.Push(children[i]);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        }
    }

    internal static Observed Observe(long window)
    {
        var front = Root(ForegroundWindow());
        var (focus, count, named) = ("", 0, 0);
        var origin = new POINT();
        var clientTop = ClientToScreen((nint)window, ref origin) ? origin.Y : 0;
        var lines = new StringBuilder();
        try
        {
            // Focus in some other app (the person working elsewhere) says nothing about this action.
            if (!Own(window) && AutomationElement.FocusedElement is { } f && f.Current.ProcessId == PidOf((nint)window)) focus = $"{f.Current.ControlType.ProgrammaticName}|{f.Current.Name}|{string.Join('.', f.GetRuntimeId())}";
            if (!Own(window) && IsWindow((nint)window)) Walk(AutomationElement.FromHandle((nint)window), 200, (line, at) =>
            {
                if (count++ < 60) lines.Append(line).Append('\n');
                if (at.Top >= clientTop && line.Split('\u001f')[1].Length > 0) named++; // the title bar's own buttons do not count
            });
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        // A canvas, a game: with next to no controls, only its picture shows whether an action did anything.
        var picture = named < 3 && !Own(window) ? Picture(window, clientTop) : "";
        return new(front, Title(window), focus, count, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString()))), picture);
    }

    /// <summary>What differs between two looks. A click only moving the focus onto a button did nothing by itself.</summary>
    internal static string Differences(Observed a, Observed b, bool clicked = false) => string.Join(", ", new[]
    {
        a.Front != b.Front ? "window in front" : null, a.Title != b.Title ? "window title" : null,
        a.Focus != b.Focus && !(clicked && b.Focus.StartsWith("ControlType.Button|", StringComparison.Ordinal)) ? "focused control" : null,
        a.Count != b.Count || a.Hash != b.Hash ? "controls" : null,
        a.Picture.Length > 0 && b.Picture.Length > 0 && a.Picture != b.Picture ? "picture" : null,
    }.OfType<string>());

    /// <summary>computer_wait: looks every 300 ms until the window shows (or stops showing) something, or settles. Reads only.</summary>
    internal static async Task<string> WaitAsync(WorkspaceSession scope, long window, string until, string value, int seconds)
    {
        if (until is not ("text" or "control" or "gone" or "idle")) return "Error: for must be text, control, gone or idle.";
        if (until != "idle" && value.Length == 0) return "Error: value says what to wait for.";
        if (seconds is < 1 or > 30) return "Error: seconds must be 1 to 30.";
        if (Identify(window) is null) return "Error: no such window, or it is AgentDeck itself. Call computer_windows again.";
        using var here = new Presence(scope);
        var clock = Stopwatch.StartNew();
        var (last, same) = ((Observed?)null, 0);
        while (true)
        {
            if (Stopped(scope)) return "Error: this task was stopped.";
            if (until == "idle")
            {
                var now = await Task.Run(() => Observe(window));
                same = last is not null && now.Hash == last.Hash && now.Title == last.Title ? same + 1 : 0;
                last = now;
                if (same >= 3) return "Done: the window has settled.";
            }
            else
            {
                var found = await Task.Run(() => Shows(window, value, until == "control"));
                if (found != (until == "gone")) return until == "gone" ? "Done: it is gone." : "Done: it is there.";
            }
            if (clock.Elapsed.TotalSeconds >= seconds) return $"Error: waited {seconds} seconds and that did not happen.";
            try { await Task.Delay(300, scope.Stop); } catch (OperationCanceledException) { }
        }
    }

    private static bool Shows(long window, string value, bool controlsOnly)
    {
        var found = false;
        try
        {
            if (!IsWindow((nint)window)) return false;
            Walk(AutomationElement.FromHandle((nint)window), 600, (line, _) =>
            {
                var parts = line.Split('\u001f');
                if (parts[2] == "True" || (controlsOnly && parts[0] is "ControlType.Text" or "ControlType.Window" or "ControlType.Pane")) return;
                // the name, or for text also the value
                found |= parts[1].Contains(value, StringComparison.OrdinalIgnoreCase) || (!controlsOnly && parts[4].Contains(value, StringComparison.OrdinalIgnoreCase));
            });
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        return found;
    }

    private const string StoppedText = "Error: this task was stopped, so nothing was sent.";
    private static bool Stopped(WorkspaceSession scope) => !scope.Active || scope.Stop.IsCancellationRequested || Halted(scope);
    internal static bool Halted(WorkspaceSession scope) => Tasks.TryGetValue(scope, out var state) && state.Halted;

    /// <summary>Why keys must not go to the focused control, or null. Keyboard focus must be inside the target, and never in a password field.</summary>
    private static string? KeyboardRefusal(Target target, string action, string? keys)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null || focused.Current.ProcessId != target.Pid) return "Error: the keyboard focus is not inside the approved app, so nothing was typed.";
            if (focused.Current.IsPassword && (action == "type" || keys?.ToLowerInvariant() is not ("tab" or "shift+tab" or "esc" or "escape")))
                return "Error: the focused field is a password field. Agents never type passwords or codes; ask the person to type it (browser_ask_login for websites).";
            return null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { return "Error: could not tell which control has the keyboard focus, so nothing was typed."; }
    }

    /// <summary>
    /// Runs a numbered control's own UI Automation pattern. Done=false refuses with How; Done=true with a message means the pattern did it;
    /// an empty message means the control has no pattern for this action, and Center is where to click it instead.
    /// </summary>
    private static (bool Done, string How, (int X, int Y) Center) UsePattern(Target target, ElementRef element, string action, string? text)
    {
        try
        {
            var e = AutomationElement.FromHandle((nint)target.Handle).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty, element.RuntimeId));
            if (e is null) return (false, $"Error: control {element.Number} is gone from the window. Call computer_elements again.", default);
            var c = e.Current;
            if (Identify(target.Handle) != target) return (false, ChangedText, default);
            if (c.ProcessId != (element.Host?.Pid ?? target.Pid) ||
                (element.Host is { } host && !StillHosted(target.Handle, host)))
                return (false, "Error: the numbered control no longer belongs to the approved window. Show numbers again.", default);
            if (!c.IsEnabled) return (false, $"Error: control {element.Number} ({c.Name}) is disabled.", default);
            if (action == "set_value")
            {
                if (c.IsPassword) return (false, "Error: that is a password field. Agents never type passwords or codes; ask the person to type it.", default);
                if (text is null) return (false, "Error: set_value needs text.", default);
                if (!e.TryGetCurrentPattern(ValuePattern.Pattern, out var v) || ((ValuePattern)v).Current.IsReadOnly) return (false, $"Error: control {element.Number} does not take text.", default);
                ((ValuePattern)v).SetValue(text);
                return (true, $"Done: set the text of {element.Type} \"{element.Name}\" (UI Automation).", default);
            }
            string? Run(Action act, string verb) { if (!Task.Run(act).Wait(TimeSpan.FromSeconds(5))) return $"Done: {verb} {element.Type} \"{element.Name}\"; the app is still busy (a dialog may have opened). Take a screenshot."; return $"Done: {verb} {element.Type} \"{element.Name}\" (UI Automation)."; }
            if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) return (true, Run(((InvokePattern)invoke).Invoke, "pressed")!, default);
            if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) return (true, Run(((TogglePattern)toggle).Toggle, "toggled")!, default);
            if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) return (true, Run(((SelectionItemPattern)select).Select, "selected")!, default);
            if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
            {
                var ec = (ExpandCollapsePattern)expand;
                return (true, Run(ec.Current.ExpandCollapseState == ExpandCollapseState.Collapsed ? ec.Expand : ec.Collapse, "expanded or collapsed")!, default);
            }
            var r = c.BoundingRectangle;
            return (true, "", ((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2)));
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or ElementNotEnabledException)
        {
            return (false, $"Error: control {element.Number} could not be used ({ex.GetType().Name}). Call computer_elements again.", default);
        }
    }

    internal static void Focus(long window)
    {
        if (IsIconic((nint)window)) ShowWindow((nint)window, 9 /* SW_RESTORE */);
        if (GetForegroundWindow() == (nint)window) return;
        // Windows lets the foreground app hand focus on; a tapped Alt counts as input so the switch is allowed. A lone Alt would leave the
        // window in front in its menu, so an unassigned key (0xE8) is pressed while Alt is down.
        keybd_event(0x12, 0, 0, OwnInput); keybd_event(0xE8, 0, 0, OwnInput); keybd_event(0xE8, 0, 2, OwnInput); keybd_event(0x12, 0, 2, OwnInput);
        SetForegroundWindow((nint)window);
    }

    internal static void Click(int x, int y, string button = "left", int count = 1)
    {
        var (down, up) = button switch { "right" => (0x0008u, 0x0010u), "middle" => (0x0020u, 0x0040u), _ => (0x0002u, 0x0004u) };
        GiveBack(() => { SetCursorPos(x, y); for (var i = 0; i < count; i++) Send(Mouse(down), Mouse(up)); });
    }

    /// <summary>Puts the person's mouse back where it was once the input is sent, so AgentDeck borrows the cursor for a moment instead of taking it.</summary>
    private static void GiveBack(Action input)
    {
        GetCursorPos(out var was);
        input();
        Thread.Sleep(30); // the target reads the click at the clicked point before the cursor leaves
        SetCursorPos(was.X, was.Y);
    }

    internal static void Move(int x, int y) => SetCursorPos(x, y);

    /// <summary>gate says why to stop part way; moved tells the takeover watch the cursor moved by our own hand. The button never stays down.</summary>
    internal static string? Drag(int x1, int y1, int x2, int y2, Func<string?>? gate = null, Action? moved = null)
    {
        GetCursorPos(out var was);
        SetCursorPos(x1, y1); moved?.Invoke();
        Send(Mouse(0x0002));
        try
        {
            moved?.Invoke();
            for (var i = 1; i <= 10; i++)
            {
                if (gate?.Invoke() is { } why) return why; // the person has the mouse: leave it where they put it
                SetCursorPos(x1 + (x2 - x1) * i / 10, y1 + (y2 - y1) * i / 10); moved?.Invoke();
                Thread.Sleep(15);
            }
        }
        finally { Send(Mouse(0x0004)); }
        Thread.Sleep(30);
        SetCursorPos(was.X, was.Y);
        return null;
    }

    internal static string? Scroll(int x, int y, int clicks)
    {
        string? failed = null;
        GiveBack(() =>
        {
            SetCursorPos(x, y);
            // The wheel goes where the app last saw the pointer. Sent at once it overtakes the move and scrolls nothing.
            Thread.Sleep(50);
            if (!GetCursorPos(out var at) || at.X != x || at.Y != y) failed = "Error: the pointer was moved away before the wheel turned, so nothing was scrolled.";
            else Send(Mouse(0x0800, unchecked((uint)(-clicks * 120)))); // positive clicks scroll down
        });
        return failed;
    }

    /// <summary>gate is asked before every character; its answer stops the typing and is returned.</summary>
    internal static string? Type(string text, Func<string?>? gate = null)
    {
        var sent = 0;
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (gate?.Invoke() is { } why) return sent == 0 ? why : $"{why} Only the first {sent} characters were sent.";
            if (ch == '\n') Press([0x0D]);
            else Send(Unicode(ch, false), Unicode(ch, true));
            sent++;
        }
        return null;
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
        try { foreach (var k in keys) Send(KeyInput(k, false)); }
        finally { foreach (var k in keys.Reverse()) Send(KeyInput(k, true)); } // no key may stay down
    }

    private static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    private static INPUT Mouse(uint flags, uint data = 0) => new() { type = 0, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data, dwExtraInfo = OwnInput } } };
    private static INPUT KeyInput(ushort vk, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? 2u : 0u) | (Extended(vk) ? 1u : 0u), dwExtraInfo = OwnInput } } };
    // Arrows, Home, End, paging, Insert, Delete and Win are extended keys; without the flag Num Lock makes Shift+arrow drop Shift.
    internal static bool Extended(ushort vk) => vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5B;
    private static INPUT Unicode(char c, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = 4u | (up ? 2u : 0u), dwExtraInfo = OwnInput } } };

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    private delegate bool EnumProc(nint h, nint l);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumProc proc, nint l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint h, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out RECT r);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint h, ref POINT p);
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
    [DllImport("user32.dll")] private static extern bool IsWindow(nint h);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint h);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, int attribute, out int value, int size);
}

/// <summary>
/// One task at a time drives the live desktop: the mouse and keyboard reach whatever is in front, so two tasks would type into each other's
/// windows. The lease follows the task that last acted and frees itself when that task ends or is stopped. Others get a clear busy error.
/// </summary>
internal static class DesktopLease
{
    private static readonly object Gate = new();
    private static WorkspaceSession? holder;

    private static DateTime acted;
    /// <summary>Replaceable clock for the idle timeout.</summary>
    internal static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    internal static string? Enter(WorkspaceSession session)
    {
        lock (Gate)
        {
            if (holder is { } other && other != session && other.Active && !other.Stop.IsCancellationRequested
                && !(DesktopControl.Engine && Now() - acted >= TimeSpan.FromMinutes(10)))
                return "Error: another AgentDeck task is using the mouse and keyboard on this PC right now. Wait for it to finish, or tell the person.";
            holder = session;
            acted = Now();
            return null;
        }
    }

    internal static WorkspaceSession? Release() { lock (Gate) { var was = holder; holder = null; return was; } }

    internal static bool HeldBy(WorkspaceSession session) { lock (Gate) return holder == session; }
}
