using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
    internal sealed record Frame(int Left, int Top, double Scale, long Window, int Width = 0, int Height = 0, long Id = 0, Target? Target = null, ElementRef[]? Elements = null);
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
            return (path, new Frame(left, top, scale, window, source.PixelWidth, source.PixelHeight, Interlocked.Increment(ref frames), window == 0 ? null : Identify(window)), source.PixelWidth, source.PixelHeight);
        }
        finally { DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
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
    internal static (string Text, ElementRef[] Refs) ElementList(long window, Frame frame, int max = 150, bool includeText = false)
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
    private static readonly Regex MessageField = new(@"\b(message|reply|chat|comment|compose|post|tweet|email|mail|body|write)\b", RegexOptions.IgnoreCase);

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
        if (enter && MessageField.IsMatch(field)) return $"Press Enter in \"{field}\" (this can send it)";
        return Risky.IsMatch(field) ? $"Press {(enter ? "Enter" : "Space")} on \"{field}\"" : null; // Enter and Space press a focused button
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

    internal static async Task<string> ActAsync(WorkspaceSession scope, JsonObject args, Func<string, Task<string?>> approveApp, Func<string, string, Task<string?>>? approveRisk = null)
    {
        var action = args["action"]?.GetValue<string>() ?? "";
        double Num(string key) => args[key]?.GetValue<double>() ?? throw new ArgumentException($"{key} is required for this action.");
        if (action is not ("focus" or "click" or "double_click" or "right_click" or "move" or "drag" or "scroll" or "type" or "key" or "set_value")) return $"Error: unknown action {action}.";
        if (Stopped(scope)) return StoppedText;
        if (DesktopLease.Enter(scope) is { } busy) return busy;
        var keyboard = action is "type" or "key";
        var frame = scope.Frame;
        if (args["frame"] is JsonValue asked && asked.GetValue<long>() != frame?.Id) return "Error: that frame is not the latest one. Use the frame from your last computer_screenshot or computer_elements.";
        var before = ForegroundWindow();
        Target? target;
        ElementRef? element = null;
        (int X, int Y) point = default, end = default;
        if (action == "focus")
        {
            target = Identify(args["window"]?.GetValue<long>() ?? 0);
            if (target is null || Windows().All(w => w.Handle != target.Handle)) return "Error: no such window, or it is AgentDeck itself. Call computer_windows again.";
        }
        else if (keyboard) target = Identify(Root(before));
        else
        {
            if (frame is null) return "Error: take a computer_screenshot first; x,y are in its pixels.";
            if (frame.Target is { } shown && Identify(shown.Handle) != shown) return ChangedText;
            if (args["element"] is JsonValue number)
            {
                var n = number.GetValue<int>();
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
                    if (drop.Handle != target?.Handle && await approveApp(AppName(drop.Pid)) is { } no) return no;
                }
            }
        }
        if (target is null) return OwnText;
        var app = AppName(element?.Host?.Pid ?? target.Pid);
        if (await approveApp(app) is { } refused) return refused;
        if (approveRisk is not null && await Task.Run(() => RiskOf(action, args, element, point)) is { } risk && await approveRisk(app, risk) is { } declined) return declined;

        // Immediately before input: nothing about the target may have changed while the approval card waited.
        if (Stopped(scope)) return StoppedText;
        if (!ReferenceEquals(scope.Frame, frame) && action != "focus" && !keyboard) return "Error: a newer screenshot replaced the one this action was planned on. Nothing was sent.";
        if (Identify(target.Handle) != target) return ChangedText;
        if (element is not null)
        {
            if (frame is not null) { var (ex, ey) = ToScreen(frame, element.X, element.Y); Pointer?.Invoke(ex, ey, target.Dpi); } // UI Automation acts without the mouse; the pointer still shows where
            var (done, how, center) = await Task.Run(() => UsePattern(target, element, action, args["text"]?.GetValue<string>()));
            if (!done) return how;
            if (how.Length > 0) return how;
            point = center; // no pattern for this control: click its current center with the mouse, under the same checks as any click
        }
        if (action != "focus")
        {
            var now = ForegroundWindow();
            if (Own(Root(now)))
            {
                // The person clicked AgentDeck's approval card, so AgentDeck is in front. Put the approved app back; never act on AgentDeck.
                Focus(target.Handle);
                for (var i = 0; i < 20 && Root(now = ForegroundWindow()) != target.Handle; i++) await Task.Delay(50);
            }
            else if (Root(now) != Root(before) && Root(now) != target.Handle)
                return "Error: the person switched to another window while this action waited, so nothing was sent. Ask before continuing.";
            if (Identify(target.Handle) != target) return ChangedText;
            if (keyboard && Root(ForegroundWindow()) != target.Handle) return $"Error: {app} is no longer in front, so keys would go to another window. Nothing was sent.";
            if (!keyboard && RootAt(point) != target.Handle) return "Error: another window covers that point now. Nothing was clicked.";
            if (action == "drag" && Identify(RootAt(end)) is null) return "Error: cannot drag onto AgentDeck.";
            if (keyboard && await Task.Run(() => KeyboardRefusal(target, action, args["keys"]?.GetValue<string>())) is { } field) return field;
        }
        if (action is not ("focus" or "type" or "key")) Pointer?.Invoke(point.X, point.Y, target.Dpi);
        switch (action)
        {
            case "focus": Focus(target.Handle); break;
            case "click": Click(point.X, point.Y); break;
            case "double_click": Click(point.X, point.Y, count: 2); break;
            case "right_click": Click(point.X, point.Y, "right"); break;
            case "move": Move(point.X, point.Y); break;
            case "scroll": Scroll(point.X, point.Y, args["clicks"]?.GetValue<int>() ?? 3); break;
            case "drag": Drag(point.X, point.Y, end.X, end.Y); break;
            case "type":
                var text = args["text"]?.GetValue<string>() ?? "";
                if (text.Length > 5000) return "Error: type at most 5000 characters at a time.";
                Type(text);
                break;
            case "key": Key(args["keys"]?.GetValue<string>() ?? throw new ArgumentException("keys is required.")); break;
            default: return "Error: set_value needs a control that takes text.";
        }
        return $"Done: {action} in {app}.";
    }

    private const string StoppedText = "Error: this task was stopped, so nothing was sent.";
    private static bool Stopped(WorkspaceSession scope) => !scope.Active || scope.Stop.IsCancellationRequested;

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
        // Windows lets the foreground app hand focus on; a tapped Alt counts as input so the switch is allowed.
        keybd_event(0x12, 0, 0, 0); keybd_event(0x12, 0, 2, 0);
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

    internal static void Drag(int x1, int y1, int x2, int y2)
    {
        GiveBack(() =>
        {
            SetCursorPos(x1, y1); Send(Mouse(0x0002));
            for (var i = 1; i <= 10; i++) { SetCursorPos(x1 + (x2 - x1) * i / 10, y1 + (y2 - y1) * i / 10); Thread.Sleep(15); }
            Send(Mouse(0x0004));
        });
    }

    internal static void Scroll(int x, int y, int clicks)
    {
        GiveBack(() => { SetCursorPos(x, y); Send(Mouse(0x0800, unchecked((uint)(-clicks * 120)))); }); // positive clicks scroll down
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
    private static INPUT KeyInput(ushort vk, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? 2u : 0u) | (Extended(vk) ? 1u : 0u) } } };
    // Arrows, Home, End, paging, Insert, Delete and Win are extended keys; without the flag Num Lock makes Shift+arrow drop Shift.
    internal static bool Extended(ushort vk) => vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5B;
    private static INPUT Unicode(char c, bool up) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = 4u | (up ? 2u : 0u) } } };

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

    // ponytail: held until the holding task ends or is stopped; add an idle timeout if a long-running task blocks others for too long.
    internal static string? Enter(WorkspaceSession session)
    {
        lock (Gate)
        {
            if (holder is { } other && other != session && other.Active && !other.Stop.IsCancellationRequested)
                return "Error: another AgentDeck task is using the mouse and keyboard on this PC right now. Wait for it to finish, or tell the person.";
            holder = session;
            return null;
        }
    }

    internal static bool HeldBy(WorkspaceSession session) { lock (Gate) return holder == session; }
}
