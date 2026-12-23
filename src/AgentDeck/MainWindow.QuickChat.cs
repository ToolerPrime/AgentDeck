using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>
/// Quick chat, like Grok Bot's: Ctrl+Alt+Space from any app opens a floating ask bar. AgentDeck's take answers in the bar itself
/// (no window switch), can include the app you were looking at as a screenshot, and "Open in AgentDeck" continues the chat.
/// It runs through the normal composer, so routing, skills and approvals are the same as any other message.
/// </summary>
public partial class MainWindow
{
    private Window? quickChat;
    private long quickChatTarget;
    private QuickVoice? quickVoice;

    internal static bool QuickChatKey(int msg, nint w) => msg == 0x0312 && w == 0x4448;

    private void ToggleQuickChat() => OpenQuickChat(false);

    private void OpenQuickChat(bool useComputer)
    {
        if (quickChat is { IsVisible: true } && !useComputer) { quickChat.Hide(); return; }
        quickChatTarget = DesktopControl.Foreground()?.Handle ?? 0; // the app in front before the bar opens
        quickChat ??= BuildQuickChat();
        quickComputer = useComputer;
        if (useComputer) quickScreen!.IsChecked = true;
        quickChat.Show();
        PlaceQuickChat();
        quickChat.Activate();
        DesktopControl.Focus(new System.Windows.Interop.WindowInteropHelper(quickChat).Handle);
    }

    // Use my computer: AgentDeck steps aside so the bar opens over the app the person wants worked on, like Opensky.
    private async void StartComputerUse(object sender, RoutedEventArgs e)
    {
        if (settings.ComputerUse == "never") { ComposerStatus.Text = "Computer use is off. Turn it on in Settings, Computer and browser."; return; }
        WindowState = WindowState.Minimized;
        await Task.Delay(350); // let Windows bring the app underneath to the front
        OpenQuickChat(true);
    }

    private bool quickComputer;
    private CheckBox? quickScreen;
    private StackPanel? quickApproval;

    // From the button the bar sits low on the screen so it covers less of the app being used; the hotkey keeps it high, like a search bar.
    private void PlaceQuickChat()
    {
        if (quickChat is not { } w) return;
        var area = SystemParameters.WorkArea;
        w.Left = area.Left + (area.Width - w.ActualWidth) / 2;
        w.Top = quickComputer ? area.Bottom - w.ActualHeight - 8 : area.Top + area.Height * 0.22;
    }

    /// <summary>Shows Allow and Deny in the bar for an approval the chat is also showing; whichever the person answers settles both.</summary>
    private void QuickApprove(string title, Action<bool> answer, Task settled)
    {
        if (quickApproval is null) return;
        quickApproval.Children.Clear();
        var allow = new Button { Content = "Allow", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Padding = new Thickness(16, 5, 16, 5), Margin = new Thickness(0, 0, 8, 0) };
        var deny = new Button { Content = "Deny", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(16, 5, 16, 5) };
        allow.Click += (_, _) => answer(true);
        deny.Click += (_, _) => answer(false);
        quickApproval.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Text"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        quickApproval.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { allow, deny } });
        quickApproval.Visibility = Visibility.Visible;
        quickChat?.Activate();
        settled.ContinueWith(_ => Dispatcher.BeginInvoke(() => { quickApproval.Children.Clear(); quickApproval.Visibility = Visibility.Collapsed; PlaceQuickChat(); }));
        Dispatcher.BeginInvoke(PlaceQuickChat, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private Window BuildQuickChat()
    {
        var ink = (Brush)FindResource("Text");
        var input = new TextBox { FontSize = 16, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = ink, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
            ToolTip = "Ask anything. Enter sends, Esc closes." };
        var screen = quickScreen = new CheckBox { Content = "Include the app I was looking at", Foreground = ink, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
        quickApproval = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(quickApproval, System.Windows.Automation.AutomationLiveSetting.Assertive); // screen readers announce an approval as it appears
        System.Windows.Automation.AutomationProperties.SetName(input, "Ask AgentDeck");
        var answer = new TextBox { IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = ink, TextWrapping = TextWrapping.Wrap, FontSize = 14,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var open = new Button { Content = "Open in AgentDeck", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        var heading = new TextBlock { Text = "Ask AgentDeck", FontSize = 11, Opacity = 0.6, Foreground = ink, Margin = new Thickness(0, 0, 0, 4) };
        Button Icon(string label, string glyph)
        {
            var button = new Button { Content = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16, Style = (Style)FindResource("RoundIcon"), ToolTip = label, VerticalAlignment = VerticalAlignment.Bottom };
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            return button;
        }
        var talk = Icon("Start voice typing", "\uE720");
        var send = Icon("Send (Enter)", "\uE74A");
        send.Foreground = (Brush)FindResource("Mint");
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Children = { talk, send } };
        DockPanel.SetDock(controls, Dock.Right);
        var row = new DockPanel { Children = { controls, input } };
        input.TabIndex = 0;
        var status = new TextBlock { Foreground = ink, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        var voice = quickVoice = new QuickVoice(input, talk, send, status, () => StartMic(inline: true), StopMic, audio => TranscribeAsync(audio, inline: true));
        var panel = new StackPanel { Children = { heading, row, status, screen, quickApproval, answer, open } };
        var window = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, Width = 620, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Title = "AgentDeck quick chat",
            Content = new Border { Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(16), Child = panel, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.35 } },
        };
        window.Loaded += (_, _) => PlaceQuickChat();
        window.SizeChanged += (_, _) => PlaceQuickChat();
        window.IsVisibleChanged += (_, _) => System.Windows.Automation.AutomationProperties.SetName(input, heading.Text = quickComputer ? "Tell AgentDeck what to do on your screen" : "Ask AgentDeck");
        window.Activated += (_, _) => { if (quickApproval!.Visibility != Visibility.Visible) Keyboard.Focus(input); };
        window.Deactivated += (_, _) => { if (!busyQuick) window.Hide(); };
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) voice.Cancel(); };
        window.Closed += (_, _) => voice.Cancel();
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { window.Hide(); e.Handled = true; return; }
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || !input.IsKeyboardFocused) return;
            e.Handled = true;
            if (voice.Recording) _ = voice.ToggleAsync();
            else if (send.IsEnabled) send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        send.Click += async (_, _) =>
        {
            if (!send.IsEnabled || busyQuick) return;
            voice.Sending = true;
            answer.Visibility = Visibility.Visible; open.Visibility = Visibility.Collapsed;
            answer.Text = "Thinking…";
            (answer.Text, var sent) = await QuickAskAsync(input.Text.Trim(), screen.IsChecked == true);
            open.Visibility = Visibility.Visible;
            if (sent) input.Clear(); // a refused question stays, ready to send again
            voice.Sending = false;
            if (window.IsActive) input.Focus();
        };
        open.Click += (_, _) => { window.Hide(); Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); };
        return window;
    }

    private bool busyQuick;

    /// <summary>Sends one message through the composer in the open project and returns the reply and whether it was sent, leaving the person's draft as it was.</summary>
    private async Task<(string Reply, bool Sent)> QuickAskAsync(string text, bool includeScreen)
    {
        if (settings.DesktopEngine && await DesktopCommandAsync(text, false, quickChatTarget) is { } done) return (done, true);
        if (preparing || activeRun is not null || routineRunning) return ("AgentDeck is busy with another task. Try again when it finishes.", false);
        if (project is null) return ("Open a project in AgentDeck first.", false);
        busyQuick = true;
        var chat = project.Id; var log = entries; var before = log.Count;
        var prompt = Prompt.Text; var attachments = draft.ToArray(); Attachment[] own = [];
        bool restored = false, sent = false;
        // Runs once: when the message is committed to the chat, or when the send ends without a run.
        void Restore()
        {
            if (restored) return;
            restored = true;
            log = entries; // from here the person may open another chat
            if (activeRun is not null) before = log.Count;
            // The composer gives back a message it did not take.
            sent = activeRun is not null || !Prompt.Text.StartsWith(text, StringComparison.Ordinal);
            if (project?.Id != chat) // the send moved to another project: the draft waits in its own chat
            {
                if (prompt.Length > 0 || attachments.Length > 0) chatDrafts[chat] = (prompt, attachments, []);
                else chatDrafts.Remove(chat);
                prompt = ""; attachments = [];
            }
            var typed = sent ? Prompt.Text : Prompt.Text[text.Length..].TrimStart('\r', '\n');
            Prompt.Text = prompt.Length == 0 || typed.Length == 0 ? prompt + typed : prompt + Environment.NewLine + typed;
            Prompt.CaretIndex = Prompt.Text.Length;
            draft.RemoveAll(own.Contains); draft.InsertRange(0, attachments); RefreshDraft();
        }
        try
        {
            draft.Clear();
            if (includeScreen && quickChatTarget != 0)
            {
                var (path, _, _, _) = DesktopControl.Capture(Path.Combine(data, "browser-shots"), quickChatTarget);
                ImportFiles([path]);
                own = draft.ToArray();
            }
            Prompt.Text = text;
            await SubmitWithModeAsync(default, Restore);
            var reply = log.Skip(before).LastOrDefault(e => e.Author != "You");
            return (reply is null ? (ComposerStatus.Text is { Length: > 0 } status ? status : "No reply.") : TextSafety.Answer(reply.Text), sent);
        }
        catch (Exception ex) { return ("Could not ask: " + ShortError(ex), sent); }
        finally
        {
            Restore();
            busyQuick = false;
        }
    }

    // ---- the person's own desktop commands and saved workflows (DesktopEngine only) ----

    private CancellationTokenSource? personStop;
    /// <summary>Asks the person themselves. Never ApproveAsync: no bypass mode, reviewer or saved rule may approve a workflow. Replaceable in tests.</summary>
    internal Func<string, string, Task<bool>>? askPerson;
    internal Func<string, JsonObject, Task<string>>? personTool; // tests replace the desktop with a fake
    private Action<ProcessStartInfo> launchApp = start => Process.Start(start)?.Dispose();

    private Task<bool> AskPerson(string title, string detail) => askPerson?.Invoke(title, detail) ?? AskInChatAsync(title, detail);

    private const string Declined = "Error: the user declined. Do not retry the same action.";

    /// <summary>
    /// A typed or spoken sentence handled without a model: a saved workflow or one local command, through the same computer_ tools and approvals
    /// as an agent. window is the one that was in front before AgentDeck's bar took focus, or 0. Null means it is for a model.
    /// </summary>
    internal async Task<string?> DesktopCommandAsync(string text, bool voice, long window)
    {
        if (!settings.DesktopEngine) return null;
        var workflow = DesktopWorkflows.IsWorkflow(text);
        var command = workflow ? null : DesktopCommands.Parse(text);
        if (command is StopCommand) { StopDesktop(); activeRun?.Cancel(); return "Stopped."; }
        if (!workflow && command is null || preparing || activeRun is not null || routineRunning) return null;
        if (project is null) return "Open a project in AgentDeck first.";
        if (settings.ComputerUse == "never") return "Computer use is off in Settings.";
        if (personStop is not null) return "A desktop command is still running. Say stop to end it.";
        SyncDesktopEngine();
        using var stop = personStop = new CancellationTokenSource();
        using var scope = PersonSession(text, stop.Token);
        var previous = WorkspaceSession.Current.Value;
        WorkspaceSession.Current.Value = scope;
        var wasBusy = busyQuick;
        busyQuick = true; // keeps the quick bar open and lets it show approvals
        var hidden = false;
        try
        {
            if (workflow)
            {
                if (DesktopWorkflows.LearningCommand(text) is not null) return "Watching you work is not available. Ask AgentDeck to do the task, then to save it as a workflow.";
                var reply = DesktopWorkflows.Handle(store, project.Id, text, voice);
                return reply.Run is null ? reply.Message : Spoken(await RunWorkflowAsync(scope, project.Id, reply.Run, reply.Inputs));
            }
            if (command is OpenCommand open) return open.Path is null ? $"{open.Name} is not installed in a standard location." : Spoken(await OpenAppAsync(scope, open));
            if (command is WaitCommand wait) { await Task.Delay(wait.Milliseconds, stop.Token); return "Done."; }
            var listed = await scope.CallAsync("computer_windows", [], stop.Token);
            if (listed.StartsWith("Error", StringComparison.Ordinal)) return Spoken(listed);
            var windows = JsonDocument.Parse(listed).RootElement.EnumerateArray()
                .Select(e => (Handle: e.GetProperty("handle").GetInt64(), App: e.Str("app") ?? "", Title: e.Str("title") ?? "")).ToArray();
            if (command is SwitchWindowCommand to)
            {
                var found = windows.Where(w => w.Title.Contains(to.Title, StringComparison.OrdinalIgnoreCase) || w.App.Contains(to.Title, StringComparison.OrdinalIgnoreCase)).ToArray();
                return found.Length != 1 ? $"{found.Length} windows match \"{to.Title}\", so I did not switch." : Spoken(await scope.CallAsync("computer_action", new() { ["action"] = "focus", ["window"] = found[0].Handle }, stop.Token));
            }
            var target = windows.FirstOrDefault(w => w.Handle == window);
            if (window == 0 || target.Handle == 0) return "I don't know which window you mean. Click it first, then ask again.";
            if (command is ScreenshotCommand) return Spoken(await scope.CallAsync("computer_screenshot", new() { ["window"] = window }, stop.Token));
            var at = new WorkflowTarget(target.App, "", window);
            DesktopWorkflowStep? step = command switch
            {
                PressCommand p => new("press", at, p.Keys),
                TypeCommand t => new("type", at, t.Text),
                ScrollCommand s => new("scroll", at, Dy: s.Dy),
                ClickCommand { Name: { } name, Button: var button } => new(button, at, name),
                _ => null,
            };
            if (step is null) return "Say which control to click, for example \"click Save\".";
            // The bar is topmost, and a click or scroll at a point it covers would be refused.
            if (step.Action is "click" or "scroll" && quickChat is { IsVisible: true }) { quickChat.Hide(); hidden = true; }
            var result = await DesktopWorkflows.RunAsync(new("command", [step]), null, scope.CallAsync, stop.Token);
            return result.Completed ? "Done." : Spoken(result.Message.Replace("Stopped at step 1: ", ""));
        }
        catch (OperationCanceledException) { return "Stopped."; }
        catch (InvalidOperationException ex) { return ex.Message; }
        catch (Exception ex) { return "Could not do that: " + ShortError(ex); } // nothing may escape into the bar or voice handlers
        finally
        {
            personStop = null;
            busyQuick = wasBusy;
            WorkspaceSession.Current.Value = previous;
            if (hidden) quickChat?.Show();
        }

        static string Spoken(string result) => result.Replace("Error: ", "");
    }

    private WorkspaceSession PersonSession(string goal, CancellationToken stop)
    {
        WorkspaceSession? made = null;
        return made = new WorkspaceSession
        {
            ProjectId = project!.Id, Goal = goal,
            Needs = TaskNeeds.Analyze("use the app on screen", null, false) with { Desktop = true },
            RestrictTools = ["computer_windows", "computer_screenshot", "computer_elements", "computer_action"],
            Invoke = async (name, args, _) =>
            {
                var previous = WorkspaceSession.Current.Value;
                WorkspaceSession.Current.Value = made;
                try { return await (personTool?.Invoke(name, args) ?? ComputerToolAsync(name, args)); }
                finally { WorkspaceSession.Current.Value = previous; }
            },
            Stop = stop,
        };
    }

    /// <summary>computer_workflow. There is no way to approve here: only the person's answer on the card does.</summary>
    private async Task<string> WorkflowToolAsync(WorkspaceSession scope, JsonObject args)
    {
        var what = args["do"]?.ToString() ?? "";
        var project = scope.ProjectId;
        var all = DesktopWorkflows.All(store, project);
        if (what == "list")
            return JsonSerializer.Serialize(all.Select(w => new { name = w.Name, fields = w.Fields, approved = w.Approved, steps = DesktopWorkflows.Describe(w) }));
        if (DesktopWorkflows.Slug(args["name"]?.ToString()) is not { } name) return "Error: give a short workflow name with letters, numbers or hyphens.";
        var saved = all.FirstOrDefault(w => w.Name == name);
        try
        {
            switch (what)
            {
                case "run":
                    if (saved is null) return "Error: there is no workflow with that name. Use do: list.";
                    var inputs = (args["fields"] as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.ToString() ?? "");
                    return await RunWorkflowAsync(scope, project, saved, inputs);
                case "delete":
                    if (saved is null) return "Error: there is no workflow with that name.";
                    if (!await AskPerson($"Delete the workflow {name}?", DesktopWorkflows.Describe(saved))) return Declined;
                    return "Done: " + DesktopWorkflows.Handle(store, project, "delete workflow " + name).Message;
                case "save_last":
                    if (saved is not null) return "Error: this workflow already exists.";
                    var (lines, why) = DesktopWorkflows.Learn(scope);
                    if (lines is null) return "Error: " + why;
                    if (!await AskPerson($"Save this as the workflow {name}?", DesktopWorkflows.Describe(DesktopWorkflows.Compile(name, lines)))) return Declined;
                    return "Done: " + DesktopWorkflows.Handle(store, project, DesktopWorkflows.Draft(name, lines)).Message;
                default: return "Error: do must be list, run, save_last or delete.";
            }
        }
        catch (InvalidOperationException ex) { return "Error: " + ex.Message; }
    }

    private async Task<string> RunWorkflowAsync(WorkspaceSession scope, string project, DesktopWorkflow w, IReadOnlyDictionary<string, string>? inputs)
    {
        DesktopWorkflows.Bind(w, inputs); // wrong inputs are refused before anyone is asked
        if (!w.Approved)
        {
            if (!await AskPerson($"Run the workflow {w.Name}?", DesktopWorkflows.Describe(w))) return Declined;
            if (!DesktopWorkflows.Approve(store, project, w.Name, w.Hash)) return "Error: the workflow changed while you were looking at it. Nothing was run.";
        }
        var result = await DesktopWorkflows.RunAsync(w, inputs, scope.CallAsync, scope.Stop, (app, _) => OpenAppAsync(scope, app));
        return (result.Completed ? "Done: " : "Error: ") + result.Message;
    }

    /// <summary>Starts a listed app from its fixed path, after the usual app approval. Never a shell, never a typed path.</summary>
    private async Task<string> OpenAppAsync(WorkspaceSession scope, OpenCommand app)
    {
        if (app.Path is null) return $"Error: {app.Name} is not installed in a standard location.";
        if (DesktopControl.Denied(app.Name) || DesktopControl.Denied(Path.GetFileNameWithoutExtension(app.Path))) return $"Error: AgentDeck does not let agents use {app.Name}.";
        if (await ApproveApp(scope, app.Name) is { } refused) return refused;
        if (!scope.Active || scope.Stop.IsCancellationRequested) return "Error: this task was stopped, so nothing was opened.";
        var start = new ProcessStartInfo(app.Path) { UseShellExecute = false };
        if (app.Argument is not null) start.ArgumentList.Add(app.Argument);
        var ok = false;
        try { launchApp(start); ok = true; }
        catch (System.ComponentModel.Win32Exception) { return $"Error: could not open {app.Name}."; }
        finally { ToolAudit.Record("computer_open", true, ok, 0); }
        return $"Done: opened {app.Name}.";
    }
}
