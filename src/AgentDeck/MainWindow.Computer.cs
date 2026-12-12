using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>Computer use tools: Grok Bot's local tool permission (ask per app by default, always, never) over AgentDeck's own Win32 and UI Automation driver.</summary>
public partial class MainWindow
{
    private async Task<string> ComputerToolAsync(string name, JsonObject args)
    {
        if (settings.ComputerUse == "never") return "Error: computer use is off in Settings. Ask the person to turn it on.";
        if (WorkspaceSession.Current.Value is not { } scope) return "Error: no active task.";
        long Window() => args["window"]?.GetValue<long>() ?? 0;
        double Num(string key) => args[key]?.GetValue<double>() ?? throw new ArgumentException($"{key} is required for this action.");
        var shots = Path.Combine(data, "browser-shots");
        switch (name)
        {
            case "computer_windows":
                return JsonSerializer.Serialize(DesktopControl.Windows().Select(w => new { handle = w.Handle, app = w.App, title = w.Title, x = w.Bounds.X, y = w.Bounds.Y, width = w.Bounds.Width, height = w.Bounds.Height }));
            case "computer_screenshot":
            {
                var (path, frame, width, height) = DesktopControl.Capture(shots, Window());
                scope.Frame = frame;
                scope.CapturedImage = path;
                AgentActivity.Report(ActivityKind.Browser, Window() == 0 ? "Looked at the screen" : "Looked at a window");
                return JsonSerializer.Serialize(new { path, width, height });
            }
            case "computer_elements":
            {
                var window = Window();
                if (window == 0) return "Error: pass a window handle from computer_windows.";
                var (path, frame, width, height) = DesktopControl.Capture(shots, window);
                scope.Frame = frame;
                var list = await Task.Run(() => DesktopControl.Elements(window, frame));
                return $"Window screenshot {width}x{height} saved at {path}. Controls (x, y are in that screenshot's pixels):\n{list}";
            }
            case "computer_action":
            {
                var action = args["action"]?.GetValue<string>() ?? "";
                DesktopControl.WindowInfo? target;
                (int X, int Y) point = default;
                if (action == "focus")
                {
                    var window = Window();
                    target = DesktopControl.Windows().FirstOrDefault(w => w.Handle == window);
                    if (target is null) return "Error: no such window. Call computer_windows again.";
                }
                else if (action is "type" or "key") target = DesktopControl.Foreground();
                else
                {
                    if (scope.Frame is not { } frame) return "Error: take a computer_screenshot first; x,y are in its pixels.";
                    point = DesktopControl.ToScreen(frame, Num("x"), Num("y"));
                    target = DesktopControl.WindowAt(point.X, point.Y);
                }
                // AgentDeck's own window is off limits: an agent must never click its own approval cards or type into the composer.
                if (target is null) return "Error: that point or the focused window is AgentDeck itself, which agents cannot control. Focus another app first.";
                if (await ApproveApp(scope, target.App) is { } refused) return refused;
                switch (action)
                {
                    case "focus": DesktopControl.Focus(target.Handle); break;
                    case "click": DesktopControl.Click(point.X, point.Y); break;
                    case "double_click": DesktopControl.Click(point.X, point.Y, count: 2); break;
                    case "right_click": DesktopControl.Click(point.X, point.Y, "right"); break;
                    case "move": DesktopControl.Move(point.X, point.Y); break;
                    case "scroll": DesktopControl.Scroll(point.X, point.Y, args["clicks"]?.GetValue<int>() ?? 3); break;
                    case "drag":
                    {
                        var end = DesktopControl.ToScreen(scope.Frame!, Num("x2"), Num("y2"));
                        if (DesktopControl.WindowAt(end.X, end.Y) is not { } drop) return "Error: cannot drag onto AgentDeck.";
                        if (await ApproveApp(scope, drop.App) is { } no) return no;
                        DesktopControl.Drag(point.X, point.Y, end.X, end.Y);
                        break;
                    }
                    case "type":
                        var text = args["text"]?.GetValue<string>() ?? "";
                        if (text.Length > 5000) return "Error: type at most 5000 characters at a time.";
                        DesktopControl.Type(text);
                        break;
                    case "key": DesktopControl.Key(args["keys"]?.GetValue<string>() ?? throw new ArgumentException("keys is required.")); break;
                    default: return $"Error: unknown action {action}.";
                }
                AgentActivity.Report(ActivityKind.Browser, $"{action} in {target.App}");
                await Task.Delay(action is "type" or "key" or "focus" ? 250 : 400); // let the app react before the next screenshot
                return $"Done: {action} in {target.App} ({target.Title}). Take a screenshot to check the result.";
            }
            default: return $"Error: unknown tool {name}.";
        }
    }

    /// <summary>Asks once per app per task, like Grok Bot's per-site page consent; "Always allow" on the card saves it to the agent's rules.</summary>
    private async Task<string?> ApproveApp(WorkspaceSession scope, string app)
    {
        if (scope.ApprovedApps.Contains(app)) return null;
        if (await ApproveAsync($"Use the app {app} on this PC?", scope.Goal, settings.ComputerUse != "always") is { Ok: false } no) return no.Why;
        scope.ApprovedApps.Add(app);
        return null;
    }
}
