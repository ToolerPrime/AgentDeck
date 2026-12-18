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
                return JsonSerializer.Serialize(new { path, width, height, frame = frame.Id });
            }
            case "computer_elements":
            {
                var window = Window();
                if (window == 0) return "Error: pass a window handle from computer_windows.";
                var (path, frame, width, height) = DesktopControl.Capture(shots, window);
                var (list, refs) = await Task.Run(() => DesktopControl.ElementList(window, frame));
                scope.Frame = frame with { Elements = refs };
                return $"Window screenshot {width}x{height} saved at {path} (frame {frame.Id}). Controls ([number], then x, y in that screenshot's pixels; pass element: number to click or set_value):\n{list}";
            }
            case "computer_action":
            {
                // Identity, frame, foreground and occlusion checks, the one-task desktop lease and UI Automation patterns live in DesktopControl.ActAsync.
                var action = args["action"]?.GetValue<string>() ?? "";
                var result = await DesktopControl.ActAsync(scope, args, app => ApproveApp(scope, app));
                if (!result.StartsWith("Done", StringComparison.Ordinal)) return result;
                AgentActivity.Report(ActivityKind.Browser, result.TrimEnd('.'));
                await Task.Delay(action is "type" or "key" or "focus" ? 250 : 400); // let the app react before the next screenshot
                return result + " Take a screenshot to check the result.";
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
