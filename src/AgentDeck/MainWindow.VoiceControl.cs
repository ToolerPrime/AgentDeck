using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>
/// Spoken desktop control: "show numbers" labels the controls of the window that was in front when Jarvis was called, "click control 4"
/// acts on one, "repeat this workflow" replays this session's clicks by control name, and "stop" ends it. Every action goes through the
/// computer_action path (app approval, identity checks, desktop lease). Only the chosen window is captured; steps stay in memory.
/// </summary>
public partial class MainWindow
{
    private long voiceTarget;
    private WorkspaceSession? voiceScope;
    private CancellationTokenSource? voiceStop;
    private readonly List<VoiceStep> voiceSteps = [];
    private long voiceFront; // the window in front at this wake, or 0: a local command never guesses
    private string voiceApp = "";
    private Window? numbersOverlay;

    /// <summary>The window to control: whatever was in front when Jarvis was called, unless that is AgentDeck itself.</summary>
    private void RememberVoiceTarget()
    {
        var front = DesktopControl.Identify(DesktopControl.ForegroundWindow().ToInt64());
        voiceFront = front?.Handle ?? 0;
        if (front is { } target && target.Handle != voiceTarget)
        {
            voiceTarget = target.Handle;
            EndVoiceScope(); // a new window is a new workflow and asks for its own app approval
        }
    }

    private void EndVoiceScope()
    {
        voiceStop?.Cancel();
        voiceScope?.Dispose();
        voiceScope = null;
        voiceSteps.Clear();
        HideNumbers();
    }

    /// <summary>"stop" while a voice workflow runs: nothing more is sent.</summary>
    private bool StopVoiceControl()
    {
        var running = personStop is { IsCancellationRequested: false };
        if (running) personStop!.Cancel();
        if (voiceScope is null) return running;
        EndVoiceScope();
        return true;
    }

    private WorkspaceSession VoiceScope()
    {
        if (voiceScope is { Active: true } scope && !scope.Stop.IsCancellationRequested) return scope;
        voiceStop = new CancellationTokenSource();
        WorkspaceSession? made = null;
        return voiceScope = made = new WorkspaceSession
        {
            Goal = "Voice control of " + (DesktopControl.Windows().FirstOrDefault(w => w.Handle == voiceTarget)?.App ?? "a window"),
            Needs = TaskNeeds.Analyze("use the app on screen", null, false) with { Desktop = true },
            RestrictTools = ["computer_elements", "computer_action"],
            // Through CallAsync like every tool: counted, audited, scoped to these two tools, ended by stop.
            Invoke = async (name, args, _) =>
            {
                var previous = WorkspaceSession.Current.Value;
                WorkspaceSession.Current.Value = made;
                try { return await ComputerToolAsync(name, args); }
                finally { WorkspaceSession.Current.Value = previous; }
            },
            Stop = voiceStop.Token,
        };
    }

    private async Task VoiceControlAsync(VoiceCommand command, WattsCompanion ui)
    {
        if (await VoiceReplyAsync(command, ui) is { Length: > 0 } reply) await SayAsync(reply);
    }

    /// <summary>Runs one spoken command and returns what to say back.</summary>
    private async Task<string> VoiceReplyAsync(VoiceCommand command, WattsCompanion? ring)
    {
        if (settings.ComputerUse == "never") return "Computer use is off in Settings.";
        if (voiceTarget == 0 || DesktopControl.Identify(voiceTarget) is null) return "Click the window you want to control, then call me again.";
        switch (command.Kind)
        {
            case VoiceKind.HideNumbers:
                HideNumbers();
                return "Numbers hidden.";
            case VoiceKind.ShowNumbers:
            {
                var scope = VoiceScope();
                var refs = await ListControlsAsync(scope);
                if (scope != voiceScope || scope.Stop.IsCancellationRequested) return "";
                if (refs.Length == 0) return "That window has no controls I can number. An agent can still work from a screenshot.";
                ShowNumbers(scope.Frame!, refs);
                return $"I've numbered {refs.Length} controls. Say click and a number.";
            }
            case VoiceKind.Click:
            {
                var scope = VoiceScope();
                if (scope.Frame?.Elements?.FirstOrDefault(e => e.Number == command.Number) is not { } element) return $"There's no control {command.Number}. Say show numbers first.";
                var result = await ClickAsync(scope, element, ring);
                if (scope != voiceScope || scope.Stop.IsCancellationRequested) return "";
                if (!result.StartsWith("Done", StringComparison.Ordinal)) return Spoken(result.Replace("Error: ", ""));
                // Only a control that its name and type pick out alone can be found again; otherwise a repeat could press its twin.
                if (element.Name.Length > 0 && scope.Frame!.Elements!.Count(e => e.Name == element.Name && e.Type == element.Type) == 1) { voiceSteps.Add(new(element.Name, element.Type)); return "Done."; }
                return "Done. That control has no unique name, so it will not be part of a repeat.";
            }
            case VoiceKind.Repeat:
            {
                if (voiceSteps.Count == 0) return "There's nothing to repeat yet. Click some controls by number first.";
                var workflow = new VoiceWorkflow(VoiceWorkflow.Format, voiceApp, [.. voiceSteps]);
                var scope = VoiceScope();
                for (var i = 0; i < workflow.Steps.Length; i++)
                {
                    if (scope.Stop.IsCancellationRequested) return ""; // "stop" already answered
                    var (match, why) = VoiceControl.Find(workflow.Steps[i], await ListControlsAsync(scope));
                    if (scope != voiceScope || scope.Stop.IsCancellationRequested) return "";
                    if (match is null) return $"I stopped at step {i + 1}: {why}";
                    var result = await ClickAsync(scope, match, ring);
                    if (!result.StartsWith("Done", StringComparison.Ordinal)) return $"I stopped at step {i + 1}. " + Spoken(result.Replace("Error: ", ""));
                }
                return workflow.Steps.Length == 1 ? "Repeated the step." : $"Repeated all {workflow.Steps.Length} steps.";
            }
            default: return "";
        }
    }

    private async Task<DesktopControl.ElementRef[]> ListControlsAsync(WorkspaceSession scope)
    {
        HideNumbers(); // never in the picture, never under a click
        await scope.CallAsync("computer_elements", new JsonObject { ["window"] = voiceTarget }, scope.Stop);
        voiceApp = DesktopControl.Windows().FirstOrDefault(w => w.Handle == voiceTarget)?.App ?? voiceApp;
        return scope.Frame?.Elements ?? [];
    }

    private async Task<string> ClickAsync(WorkspaceSession scope, DesktopControl.ElementRef element, WattsCompanion? ring)
    {
        HideNumbers();
        ring?.StepAside(); // he must not cover the control: ActAsync refuses a point that another window covers
        try { return await scope.CallAsync("computer_action", new JsonObject { ["action"] = "click", ["element"] = element.Number, ["frame"] = scope.Frame!.Id }, scope.Stop); }
        catch (InvalidOperationException) when (scope.Stop.IsCancellationRequested) { return "Error: voice control was stopped, so nothing was clicked."; }
        finally { ring?.Reveal(); }
    }

    /// <summary>A click-through, never-focused layer with a number at each control's center.</summary>
    private void ShowNumbers(DesktopControl.Frame frame, DesktopControl.ElementRef[] refs)
    {
        HideNumbers();
        var toDip = 96.0 / (frame.Target?.Dpi is > 0 and var dpi ? dpi : 96); // the target window's monitor scale; ponytail: an overlay spanning monitors of different scale may be off on the others
        var canvas = new Canvas { IsHitTestVisible = false };
        foreach (var e in refs)
        {
            var (x, y) = DesktopControl.ToScreen(frame, e.X, e.Y);
            var at = new Point(x * toDip, y * toDip);
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F)), BorderBrush = Brushes.Black, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(3, 0, 3, 0), Child = new TextBlock { Text = e.Number.ToString(), Foreground = Brushes.Black, FontWeight = FontWeights.Bold, FontSize = 12 }
            };
            Canvas.SetLeft(badge, at.X - 8);
            Canvas.SetTop(badge, at.Y - 9);
            canvas.Children.Add(badge);
        }
        numbersOverlay = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
            Left = SystemParameters.VirtualScreenLeft, Top = SystemParameters.VirtualScreenTop, Width = SystemParameters.VirtualScreenWidth, Height = SystemParameters.VirtualScreenHeight,
            Content = new Canvas { Children = { canvas }, RenderTransform = new TranslateTransform(-SystemParameters.VirtualScreenLeft, -SystemParameters.VirtualScreenTop) }, // badges are in screen DIPs
            Title = "AgentDeck control numbers"
        };
        numbersOverlay.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(numbersOverlay).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x20 | 0x80 | 0x08000000); // WS_EX_TRANSPARENT | TOOLWINDOW | NOACTIVATE: clicks pass through
        };
        numbersOverlay.Show();
    }

    private void HideNumbers()
    {
        numbersOverlay?.Close();
        numbersOverlay = null;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hWnd, int index, int value);
}
