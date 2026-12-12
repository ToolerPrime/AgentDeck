using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AgentDeck;

// Jarvis's HUD: a rotating reactor ring whose core swells with your voice and his, the state, what he heard and what he's saying.
// Always on top, never steals focus. Click the core to talk, drag to move, Esc or the x to close.
internal sealed class JarvisPanel : Window
{
    private static readonly Color Cyan = Color.FromRgb(0x5C, 0xE1, 0xFF);
    private readonly ScaleTransform pulse = new(1, 1);
    private readonly TextBlock state = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = new SolidColorBrush(Cyan), Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock heard = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xB4, 0xBC)), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock said = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0), MaxHeight = 140, TextTrimming = TextTrimming.WordEllipsis };
    private readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(6) };
    internal string Current { get; private set; } = "";
    // The call so far as turn bubbles, like Grok Bot's voice dock; Copy and Add to chat keep it after the panel closes.
    internal List<(bool You, string Text)> Transcript { get; } = [];
    private readonly StackPanel turns = new();
    private readonly ScrollViewer turnScroll;
    private readonly StackPanel turnActions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };

    public JarvisPanel(Action talk, Action closed, Action<string>? keep = null)
    {
        turnScroll = new ScrollViewer { Content = turns, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        Button Small(string text, Action act)
        {
            var b = new Button { Content = text, FontSize = 11.5, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0), Background = Brushes.Transparent, Foreground = new SolidColorBrush(Cyan),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, Cyan.R, Cyan.G, Cyan.B)), Cursor = Cursors.Hand };
            b.Click += (_, _) => act();
            return b;
        }
        turnActions.Children.Add(Small("Copy", () => Clipboard.SetText(TranscriptText())));
        if (keep is not null) turnActions.Children.Add(Small("Add to chat", () => keep(TranscriptText())));
        MouseEnter += (_, _) => hide.Stop(); // reading the transcript keeps the panel open
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        ResizeMode = ResizeMode.NoResize; Width = 340; SizeToContent = SizeToContent.Height; Title = "Jarvis";
        hide.Tick += (_, _) => { hide.Stop(); Close(); };
        Closed += (_, _) => { hide.Stop(); closed(); };

        var reactor = Reactor();
        reactor.Cursor = Cursors.Hand;
        reactor.ToolTip = "Talk to Jarvis";
        reactor.MouseLeftButtonUp += (_, e) => { e.Handled = true; talk(); };
        var close = new Button { Content = new Path { Data = Geometry.Parse("M0,0 L9,9 M9,0 L0,9"), Stroke = new SolidColorBrush(Color.FromRgb(0x9F, 0xB4, 0xBC)), StrokeThickness = 1.4 }, Width = 28, Height = 28, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xB4, 0xBC)), HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand, ToolTip = "Close (Esc)" };
        AutomationProperties.SetName(close, "Close Jarvis");
        close.Click += (_, _) => Close();
        Content = new Border
        {
            Margin = new Thickness(14), Padding = new Thickness(18, 8, 18, 20), CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x07, 0x10, 0x14)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, Cyan.R, Cyan.G, Cyan.B)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Cyan, BlurRadius = 28, ShadowDepth = 0, Opacity = 0.35 },
            Child = new StackPanel { Children = { close, reactor, state, heard, said, turnScroll, turnActions } },
        };
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { DragMove(); } catch (InvalidOperationException) { } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 16; Top = area.Bottom - ActualHeight - 16;
        };
        State("Standing by");
    }

    private Grid Reactor()
    {
        Ellipse Ring(double size, double thickness, double opacity, DoubleCollection? dash = null) => new()
        {
            Width = size, Height = size, Stroke = new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), Cyan.R, Cyan.G, Cyan.B)), StrokeThickness = thickness,
            StrokeDashArray = dash, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(),
        };
        void Spin(Ellipse ring, double seconds, bool reverse)
        {
            if (SystemParameters.ClientAreaAnimation is false) return; // Windows "show animations" off: keep the rings still
            ((RotateTransform)ring.RenderTransform).BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(reverse ? 360 : 0, reverse ? 0 : 360, TimeSpan.FromSeconds(seconds)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        var outer = Ring(150, 2, 0.55, [6, 4]);
        var middle = Ring(118, 6, 0.35, [1, 3]);
        var inner = Ring(86, 1.5, 0.8, [18, 6]);
        Spin(outer, 22, false); Spin(middle, 14, true); Spin(inner, 9, false);
        var core = new Ellipse
        {
            Width = 54, Height = 54, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = pulse,
            Fill = new RadialGradientBrush(Colors.White, Color.FromArgb(0, Cyan.R, Cyan.G, Cyan.B)) { GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Cyan, 0.45), new GradientStop(Color.FromArgb(0, Cyan.R, Cyan.G, Cyan.B), 1) } },
        };
        AutomationProperties.SetName(core, "Talk to Jarvis");
        return new Grid { Width = 160, Height = 160, HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent, Children = { outer, middle, inner, core } };
    }

    // States: Listening, Thinking, Speaking, Standing by.
    public void State(string name, string? detail = null)
    {
        hide.Stop();
        Current = name;
        state.Text = string.Join(" ", name.ToUpperInvariant().ToCharArray()); // letter-spaced label
        if (name == "Listening") { heard.Text = ""; said.Text = ""; }
        if (name == "Speaking" && detail is not null) { Turn(false, detail); said.Text = ""; }
        else if (detail is not null) said.Text = detail;
        if (name is "Standing by" or "Thinking") Level(0);
        Reveal();
    }

    public void Heard(string text) => Turn(true, text);

    internal void Turn(bool you, string text)
    {
        if (text.Trim().Length == 0) return;
        Transcript.Add((you, text.Trim()));
        if (Transcript.Count > 40) { Transcript.RemoveAt(0); turns.Children.RemoveAt(0); }
        turns.Children.Add(new Border
        {
            HorizontalAlignment = you ? HorizontalAlignment.Right : HorizontalAlignment.Left, MaxWidth = 250, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(you ? Color.FromArgb(0x55, Cyan.R, Cyan.G, Cyan.B) : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            Child = new TextBlock { Text = text.Trim(), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, FontSize = 13 },
        });
        turnScroll.Visibility = turnActions.Visibility = Visibility.Visible;
        turnScroll.ScrollToEnd();
    }

    internal string TranscriptText() => string.Join("\n", Transcript.Select(t => (t.You ? "You: " : "Jarvis: ") + t.Text));

    public void Level(double level)
    {
        var scale = 1 + Math.Min(0.6, level * 6);
        pulse.ScaleX = pulse.ScaleY = scale;
    }

    public void HideSoon() { hide.Stop(); hide.Interval = TimeSpan.FromSeconds(Transcript.Count > 0 ? 20 : 6); hide.Start(); }

    public void Reveal() { if (!IsVisible) Show(); }
}
