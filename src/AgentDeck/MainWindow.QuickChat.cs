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

    internal static bool QuickChatKey(int msg, nint w) => msg == 0x0312 && w == 0x4448;

    private void ToggleQuickChat()
    {
        if (quickChat is { IsVisible: true }) { quickChat.Hide(); return; }
        quickChatTarget = DesktopControl.Foreground()?.Handle ?? 0; // the app in front before the bar opens
        (quickChat ??= BuildQuickChat()).Show();
        quickChat.Activate();
        DesktopControl.Focus(new System.Windows.Interop.WindowInteropHelper(quickChat).Handle);
    }

    private Window BuildQuickChat()
    {
        var ink = (Brush)FindResource("Text");
        var input = new TextBox { FontSize = 16, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = ink, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
            ToolTip = "Ask anything. Enter sends, Esc closes." };
        var screen = new CheckBox { Content = "Include the app I was looking at", Foreground = ink, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
        var answer = new TextBox { IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = ink, TextWrapping = TextWrapping.Wrap, FontSize = 14,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var open = new Button { Content = "Open in AgentDeck", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Children = { new TextBlock { Text = "Ask AgentDeck", FontSize = 11, Opacity = 0.6, Foreground = ink, Margin = new Thickness(0, 0, 0, 4) }, input, screen, answer, open } };
        var window = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, Width = 620, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Title = "AgentDeck quick chat",
            Content = new Border { Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(16), Child = panel, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.35 } },
        };
        window.Loaded += (_, _) => { var area = SystemParameters.WorkArea; window.Left = area.Left + (area.Width - window.ActualWidth) / 2; window.Top = area.Top + area.Height * 0.22; };
        window.Activated += (_, _) => Keyboard.Focus(input);
        window.Deactivated += (_, _) => { if (!busyQuick) window.Hide(); };
        window.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { window.Hide(); e.Handled = true; return; }
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || string.IsNullOrWhiteSpace(input.Text) || busyQuick) return;
            e.Handled = true;
            answer.Visibility = Visibility.Visible; open.Visibility = Visibility.Collapsed;
            answer.Text = "Thinking…";
            answer.Text = await QuickAskAsync(input.Text.Trim(), screen.IsChecked == true);
            open.Visibility = Visibility.Visible;
            input.Clear();
        };
        open.Click += (_, _) => { window.Hide(); Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); };
        return window;
    }

    private bool busyQuick;

    /// <summary>Sends one message through the composer in the open project and returns the reply, leaving the person's draft as it was.</summary>
    private async Task<string> QuickAskAsync(string text, bool includeScreen)
    {
        if (preparing || activeRun is not null || routineRunning) return "AgentDeck is busy with another task. Try again when it finishes.";
        if (project is null) return "Open a project in AgentDeck first.";
        busyQuick = true;
        var prompt = Prompt.Text; var attachments = draft.ToArray(); var before = entries.Count;
        try
        {
            draft.Clear();
            if (includeScreen && quickChatTarget != 0)
            {
                var (path, _, _, _) = DesktopControl.Capture(Path.Combine(data, "browser-shots"), quickChatTarget);
                ImportFiles([path]);
            }
            Prompt.Text = text;
            await SubmitPromptAsync();
            var reply = entries.Skip(before).LastOrDefault(e => e.Author != "You");
            return reply is null ? (ComposerStatus.Text is { Length: > 0 } status ? status : "No reply.") : TextSafety.Answer(reply.Text);
        }
        catch (Exception ex) { return "Could not ask: " + ShortError(ex); }
        finally
        {
            Prompt.Text = prompt; draft.Clear(); draft.AddRange(attachments); RefreshDraft();
            busyQuick = false;
        }
    }
}
