using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

// The agent editor's Thinking and Worker fields: a field you click to open a searchable, labeled model list.
// The selection lives in the button's Tag so the save code reads it like a ComboBox's SelectedItem.
public partial class MainWindow
{
    // What a stored model string is good at, for the subtitle under each row. Strips the local prefix, then asks the catalog.
    // A paid API model's price follows.
    private string ModelGoodAt(string item)
    {
        if (item == "None") return "No worker; the thinking model does everything";
        if (item == AgentKit.Auto) return "AgentDeck picks the model for each task";
        var name = item.StartsWith("Ollama · ", StringComparison.Ordinal) ? item[9..] : item.StartsWith("GGUF · ", StringComparison.Ordinal) ? item[7..] : item;
        return ModelCatalog.GoodAt(name) + (roster.Models.FirstOrDefault(m => m.Label == name) is { } m && UsagePreference.Price(m) is { } price ? " · " + price : "");
    }

    private Button ModelPicker(string[] items, string selected)
    {
        var button = new Button { Tag = selected, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8, 10, 8),
            Margin = new Thickness(0, 4, 0, 12), Background = (Brush)FindResource("Control"), BorderBrush = (Brush)FindResource("Line"), Cursor = Cursors.Hand };
        void Paint()
        {
            var value = (string)button.Tag;
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = Watts.Shown(value), FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis });
            if (ModelGoodAt(value) is { Length: > 0 } good) text.Children.Add(new TextBlock { Text = good, FontSize = 11.5, Foreground = (Brush)FindResource("Muted"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) });
            var caret = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L4,4 8,0"), Stroke = (Brush)FindResource("Muted"), StrokeThickness = 1.4, VerticalAlignment = VerticalAlignment.Center,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            DockPanel.SetDock(caret, Dock.Right);
            var logo = Brand.Badge(value, 24); logo.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(logo, Dock.Left);
            button.Content = new DockPanel { Children = { caret, logo, text } };
            System.Windows.Automation.AutomationProperties.SetName(button, Watts.Shown(value) + (ModelGoodAt(value) is { Length: > 0 } g ? ", good at " + g : ""));
        }
        Paint();
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, MinWidth = button.ActualWidth };
            var rows = new List<(MenuItem Item, string Text)>();
            if (items.Length > 8)
            {
                var filter = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Search models", MinWidth = 300 };
                System.Windows.Automation.AutomationProperties.SetName(filter, "Search models");
                filter.TextChanged += (_, _) =>
                {
                    var words = filter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var (row, text) in rows) row.Visibility = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed;
                };
                filter.KeyDown += (_, k) =>
                {
                    if (k.Key != Key.Enter || rows.FirstOrDefault(r => r.Item.IsVisible).Item is not { } first) return;
                    first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); menu.IsOpen = false; k.Handled = true;
                };
                menu.Items.Add(new MenuItem { Header = filter, StaysOpenOnClick = true, Background = Brushes.Transparent, Padding = new Thickness(0) });
                menu.Opened += (_, _) => Dispatcher.BeginInvoke(() => filter.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            }
            foreach (var option in items)
            {
                var header = new StackPanel();
                header.Children.Add(new TextBlock { Text = Watts.Shown(option), FontSize = 13 });
                if (ModelGoodAt(option) is { Length: > 0 } good) header.Children.Add(new TextBlock { Text = good, FontSize = 11.5, Foreground = (Brush)FindResource("Muted") });
                var item = new MenuItem { Header = header, Icon = Brand.Badge(option, 18), IsChecked = option == (string)button.Tag };
                item.Click += (_, _) => { button.Tag = option; Paint(); };
                menu.Items.Add(item);
                rows.Add((item, Watts.Shown(option) + " " + ModelGoodAt(option)));
            }
            menu.IsOpen = true;
        };
        return button;
    }
}
