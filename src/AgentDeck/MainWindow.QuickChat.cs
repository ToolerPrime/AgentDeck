using System.IO;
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
}
