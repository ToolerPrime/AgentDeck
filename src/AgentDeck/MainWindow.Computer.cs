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
        SyncDesktopEngine();
        if (DesktopControl.Halted(scope)) return "Error: the person stopped desktop control for this task. Do not try again; say what was done.";
        long Window() => DesktopControl.Whole(args, "window") ?? 0;
        var shots = Path.Combine(data, "browser-shots");
        switch (name)
        {
            case "computer_windows":
                return JsonSerializer.Serialize(DesktopControl.Windows().Select(w => new { handle = w.Handle, app = w.App, title = w.Title, x = w.Bounds.X, y = w.Bounds.Y, width = w.Bounds.Width, height = w.Bounds.Height }));
            case "computer_screenshot":
            {
                string path, reply;
                // A close-up leaves scope.Frame alone: actions stay in the base frame's pixels.
                if (settings.DesktopEngine && args["region"] is { } region)
                {
                    (path, reply) = await DesktopSight.CloseUpAsync(scope, region, Window(), shots);
                    if (path.Length == 0) return reply;
                }
                else if (settings.DesktopEngine && args["marks"]?.ToString() == "true")
                    (path, reply, scope.Frame) = await DesktopSight.MarkedAsync(scope, Window(), shots);
                else
                {
                    (path, var frame, var width, var height) = DesktopControl.Capture(shots, Window());
                    scope.Frame = frame;
                    reply = JsonSerializer.Serialize(new { path, width, height, frame = frame.Id });
                }
                scope.CapturedImage = path;
                if (project?.Team is not { Length: > 0 } && project?.Id == scope.ProjectId)
                    AddCapturedImage(path, scope, "Computer screenshot");
                AgentActivity.Report(ActivityKind.Browser, Window() == 0 ? "Looked at the screen" : "Looked at a window");
                return reply;
            }
            case "computer_elements":
            {
                var window = Window();
                if (window == 0) return "Error: pass a window handle from computer_windows.";
                using var here = new DesktopControl.Presence(scope); // before the first action or lease, so the stop key reaches a look at the picture too
                var (path, frame, width, height) = DesktopControl.Capture(shots, window);
                var (list, refs) = await Task.Run(() => DesktopControl.ElementList(window, frame, includeText: scope.ScreenControl));
                scope.Frame = frame with { Elements = refs };
                if (settings.DesktopEngine) list += await DesktopSight.TextAsync(scope, window, path, frame, refs);
                if (ScreenFinder.Installed && ScreenFinder.Phrase(args["find"]?.ToString() ?? "") is { Length: > 0 } what)
                {
                    var look = await ScreenFinder.FindAsync(path, what, width, height, here.Stop);
                    if (here.Over) return "Error: this task was stopped, so what the look found was not used.";
                    if (look.Status == FinderStatus.Found) DesktopGuesses.Add(scope, what, frame, look.Points);
                    list += look.Text;
                }
                return $"Window screenshot {width}x{height} saved at {path} (frame {frame.Id}). Controls ([number], then x, y in that screenshot's pixels; pass element: number to click or set_value):\n{list}";
            }
            case "computer_wait" when settings.DesktopEngine:
                return await DesktopControl.WaitAsync(scope, Window(), args["for"]?.GetValue<string>() ?? "", args["value"]?.GetValue<string>() ?? "", (int)(DesktopControl.Whole(args, "seconds") ?? 0));
            case "computer_workflow" when settings.DesktopEngine:
                return await WorkflowToolAsync(scope, args);
            case "computer_action":
            {
                // Identity, frame, foreground and occlusion checks, the one-task desktop lease and UI Automation patterns live in DesktopControl.ActAsync.
                var action = args["action"]?.GetValue<string>() ?? "";
                DesktopControl.Pointer ??= (x, y, dpi) => Dispatcher.BeginInvoke(() => ShowPointer(x, y, dpi));
                // The person's own "click 3" needs no second opinion, and voice control's goal names no task to judge it against.
                var judge = scope != voiceScope && Jev.ChecksPresses(settings.JevPressCheck, Jev.Ready, scope.LocalOnly || DelegationChain.LocalOnlyRun.Value || IsLocalOnly(scope.ProjectId))
                    ? PressJudge(scope) : null;
                var result = await DesktopControl.ActAsync(scope, args, app => { if (settings.DesktopEngine) ShowDesktopActive(app); return ApproveApp(scope, app); },
                    (app, what) => ApproveRisk(scope, app, what), askRisky: settings.ComputerUse != "always",
                    approveGuess: async (app, guess) => await ApproveAsync(guess.Title(app), guess.Detail(app), true, personOnly: true, picture: guess.Preview) is { Ok: false } no ? no.Why : null, judgePress: judge);
                if (!result.StartsWith("Done", StringComparison.Ordinal)) return result;
                var lines = result.Split('\n', 2); // the second line is the change receipt, which already waited for the app
                AgentActivity.Report(ActivityKind.Browser, lines[0].TrimEnd('.'));
                if (lines.Length == 1) await Task.Delay(action is "type" or "key" or "focus" ? 250 : 400); // let the app react before the next screenshot
                return lines[0] + " Take a screenshot to check the result." + (lines.Length > 1 ? "\n" + lines[1] + (lines[1] == "Changed: nothing seen" ? ". Do not report this as done unless a new look shows it." : "") : "");
            }
            default: return $"Error: unknown tool {name}.";
        }
    }

    /// <summary>Jev's approval question about one click. Secrets are scrubbed first; a slow or silent answer counts as not safe.</summary>
    private Func<string, string, Task<(bool Allow, string Note)>> PressJudge(WorkspaceSession scope) => async (app, control) =>
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(scope.Over);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        string[] secrets = [.. Vault.Secrets(store), .. scope.Codes];
        return await Jev.ReviewActionAsync(Vault.Scrub(scope.Goal, secrets), "Click a control in " + app, Vault.Scrub(control, secrets), limit.Token);
    };

    private Surfaces.Scene OpenSurfaces()
    {
        var windows = DesktopControl.Windows();
        return new([.. windows.Select(w => w.App).Distinct()], windows.FirstOrDefault()?.App,
            BrowserWeb is { IsVisible: true, Source: { } page } && page.Scheme is "http" or "https");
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
        // The stricter engine writes whole sentences; the older short forms get the app added.
        // A card Jev added because it was unsure goes to the person, not back to a reviewer or a saved rule.
        await ApproveAsync(what.EndsWith('.') ? what : $"{what} in {app}?", scope.Goal, true, once: settings.DesktopEngine,
            personOnly: what.EndsWith("which Jev did not clear as safe.", StringComparison.Ordinal)) is { Ok: false } no ? no.Why : null;

    private const string StopKeyName = "Ctrl+Alt+Backspace";
    private bool stopKeyWanted, stopKeyHooked;
    private string stopKeyNote = "";

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SyncDesktopEngine();
    }

    /// <summary>Applies the DesktopEngine setting: the stop key is registered only while it is on.</summary>
    private void SyncDesktopEngine()
    {
        DesktopControl.Engine = settings.DesktopEngine;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || stopKeyWanted == settings.DesktopEngine) return;
        stopKeyWanted = settings.DesktopEngine;
        stopKeyNote = "";
        if (!stopKeyWanted) { GlobalKeys.UnregisterStop(handle); return; }
        if (!stopKeyHooked)
        {
            HwndSource.FromHwnd(handle).AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
            {
                if (msg == 0x0312 && w == GlobalKeys.StopId) { handled = true; StopDesktop(); }
                return nint.Zero;
            });
            stopKeyHooked = true;
        }
        if (!GlobalKeys.RegisterStop(handle)) ComposerStatus.Text = stopKeyNote = $"{StopKeyName} is taken by another app, so the desktop stop key is off. Use Stop in AgentDeck.";
    }

    /// <summary>Ends every task that holds or waits for the desktop, also while its approval card is open.</summary>
    private void StopDesktop()
    {
        var stopped = DesktopControl.StopAll();
        foreach (var chat in live.Values.Where(c => c.Session is { } s && stopped.Contains(s)).ToArray()) chat.Stop.Cancel();
        screenControlStop?.Cancel();
        StopVoiceControl();
        StopVoice();
        WattsEvent("cancel");
        ComposerStatus.Text = "Desktop control stopped.";
    }

    private void ShowDesktopActive(string app)
    {
        var text = $"Active: {DesktopNames.Clean(app)}." + (stopKeyNote.Length == 0 ? $" {StopKeyName} stops." : "");
        ComposerStatus.Text = text;
        if (screenControlStop is not null) jarvisUi?.State("Working", text);
    }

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
