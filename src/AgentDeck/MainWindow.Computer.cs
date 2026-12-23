using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentDeck;

/// <summary>Computer use tools: Grok Bot's local tool permission (risky: ask only before sending, buying, deleting, moving or recording, the default; ask per app; always; never) over AgentDeck's own Win32 and UI Automation driver.</summary>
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
                if (project?.Team is not { Length: > 0 } && project?.Id == scope.ProjectId)
                    AddCapturedImage(path, scope, "Computer screenshot");
                AgentActivity.Report(ActivityKind.Browser, Window() == 0 ? "Looked at the screen" : "Looked at a window");
                return JsonSerializer.Serialize(new { path, width, height, frame = frame.Id });
            }
            case "computer_elements":
            {
                var window = Window();
                if (window == 0) return "Error: pass a window handle from computer_windows.";
                var (path, frame, width, height) = DesktopControl.Capture(shots, window);
                var (list, refs) = await Task.Run(() => DesktopControl.ElementList(window, frame, includeText: scope.ScreenControl));
                scope.Frame = frame with { Elements = refs };
                return $"Window screenshot {width}x{height} saved at {path} (frame {frame.Id}). Controls ([number], then x, y in that screenshot's pixels; pass element: number to click or set_value):\n{list}";
            }
            case "computer_action":
            {
                // Identity, frame, foreground and occlusion checks, the one-task desktop lease and UI Automation patterns live in DesktopControl.ActAsync.
                var action = args["action"]?.GetValue<string>() ?? "";
                DesktopControl.Pointer ??= (x, y, dpi) => Dispatcher.BeginInvoke(() => ShowPointer(x, y, dpi));
                var result = await DesktopControl.ActAsync(scope, args, app => ApproveApp(scope, app), settings.ComputerUse == "always" ? null : (app, what) => ApproveRisk(scope, app, what));
                if (!result.StartsWith("Done", StringComparison.Ordinal)) return result;
                AgentActivity.Report(ActivityKind.Browser, result.TrimEnd('.'));
                await Task.Delay(action is "type" or "key" or "focus" ? 250 : 400); // let the app react before the next screenshot
                return result + " Take a screenshot to check the result.";
            }
            default: return $"Error: unknown tool {name}.";
        }
    }

    /// <summary>In "ask" mode, asks once per app per task, like Grok Bot's per-site page consent; "Always allow" on the card saves it to the agent's rules.</summary>
    private async Task<string?> ApproveApp(WorkspaceSession scope, string app)
    {
        if (scope.ApprovedApps.Contains(app)) return null;
        if (await ApproveAsync($"Use the app {app} on this PC?", scope.Goal, settings.ComputerUse == "ask") is { Ok: false } no) return no.Why;
        scope.ApprovedApps.Add(app);
        return null;
    }

    /// <summary>Asks before each action that sends, buys, deletes, moves or records, like Opensky; never remembered for the task.</summary>
    private async Task<string?> ApproveRisk(WorkspaceSession scope, string app, string what) =>
        await ApproveAsync($"{what} in {app}?", scope.Goal, true) is { Ok: false } no ? no.Why : null;

    private Window? pointer;
    private int pointerShows;

    /// <summary>AgentDeck's own blue pointer at the point it acts on, fading out after a moment. Click-through and never focused.</summary>
    private void ShowPointer(int x, int y, uint dpi)
    {
        var toDip = 96.0 / (dpi > 0 ? dpi : 96);
        if (pointer is null)
        {
            var arrow = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L0,20 L5,15 L9,24 L12.5,22.5 L8.5,14 L15,14 Z"), Fill = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)), Stroke = Brushes.White, StrokeThickness = 1.5,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 }
            };
            pointer = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
                Width = 26, Height = 30, Content = new System.Windows.Controls.Canvas { IsHitTestVisible = false, Children = { arrow } }, Title = "AgentDeck pointer"
            };
            pointer.SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(pointer).Handle;
                SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x20 | 0x80 | 0x08000000); // WS_EX_TRANSPARENT | TOOLWINDOW | NOACTIVATE: clicks pass through
            };
        }
        // The window starts a pixel past the point, so the point itself is never under AgentDeck's window.
        pointer.Left = (x + 1) * toDip;
        pointer.Top = (y + 1) * toDip;
        pointer.BeginAnimation(OpacityProperty, null);
        pointer.Opacity = 1;
        pointer.Show();
        var show = ++pointerShows;
        _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (show == pointerShows) pointer?.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(400)));
        }));
    }
}
