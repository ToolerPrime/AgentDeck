using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>AgentDeck's own message box: same calls and results as MessageBox.Show, drawn in the app's theme instead of a grey Windows dialog.</summary>
internal static class DeckBox
{
    public static MessageBoxResult Show(string text, string caption = "AgentDeck", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None) =>
        Show(null, text, caption, buttons, image);

    public static MessageBoxResult Show(Window? owner, string text, string caption = "AgentDeck", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None, CancellationToken close = default)
    {
        var app = Application.Current;
        // Before the theme loads (a startup failure) there is nothing to draw with, so Windows' box is the only option.
        if (app?.TryFindResource("Canvas") is not Brush canvas) return MessageBox.Show(text, caption, buttons, image);
        Brush Res(string key) => (Brush)app.FindResource(key);
        owner ??= app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? app.MainWindow;
        if (owner is { IsLoaded: false }) owner = null;

        var result = buttons is MessageBoxButton.OK ? MessageBoxResult.OK : buttons is MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;
        var (mark, tint) = image switch
        {
            MessageBoxImage.Error => ("", Brushes.IndianRed as Brush),
            MessageBoxImage.Warning => ("", Brushes.Goldenrod as Brush),
            MessageBoxImage.Question => ("", Res("Mint")),
            MessageBoxImage.Information => ("", Res("Mint")),
            _ => ((string?)null, Res("Mint")),
        };
        var window = new Window
        {
            Title = caption, Owner = owner, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height, Width = 460, ShowInTaskbar = owner is null, Topmost = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        Button Add(string label, MessageBoxResult value, bool primary)
        {
            var button = new Button { Content = label, MinWidth = 88, Padding = new Thickness(16, 7, 16, 7), Margin = new Thickness(8, 0, 0, 0), IsDefault = primary };
            if (primary) { button.Background = Res("Mint"); button.Foreground = canvas; button.FontWeight = FontWeights.SemiBold; }
            else button.Style = (Style)app.FindResource("QuietButton");
            button.Click += (_, _) => { result = value; window.Close(); };
            row.Children.Add(button);
            return button;
        }
        var choices = buttons switch
        {
            MessageBoxButton.YesNo => new[] { ("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes) },
            MessageBoxButton.YesNoCancel => [("Cancel", MessageBoxResult.Cancel), ("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes)],
            MessageBoxButton.OKCancel => [("Cancel", MessageBoxResult.Cancel), ("OK", MessageBoxResult.OK)],
            _ => [("OK", MessageBoxResult.OK)],
        };
        var primaryResult = defaultResult != MessageBoxResult.None && choices.Any(c => c.Item2 == defaultResult) ? defaultResult : choices[^1].Item2;
        Button? focus = null;
        foreach (var (label, value) in choices) { var b = Add(label, value, value == primaryResult); if (value == primaryResult) focus = b; }

        var title = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        if (mark is not null) title.Children.Add(new TextBlock { Text = mark, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 18, Foreground = tint, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        title.Children.Add(new TextBlock { Text = caption, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Res("Text"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var body = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Res("Text"),
            FontSize = 13, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0), IsTabStop = false,
        };
        window.Content = new Border
        {
            Background = canvas, BorderBrush = Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(22, 18, 22, 18), Margin = new Thickness(12),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, Opacity = 0.45, ShadowDepth = 4 },
            Child = new StackPanel { Children = { title, body, row } },
        };
        window.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) window.DragMove(); };
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape && buttons != MessageBoxButton.YesNo) window.Close(); else if (e.Key == Key.Escape) { result = MessageBoxResult.No; window.Close(); } };
        window.Loaded += (_, _) => focus?.Focus();
        using var gone = close.Register(() => window.Dispatcher.BeginInvoke(window.Close));
        window.ShowDialog();
        return result;
    }
}
