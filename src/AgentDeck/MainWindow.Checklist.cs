using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AgentDeck;

public partial class MainWindow
{
    private void DrawChecklist(LiveChat? chat)
    {
        ChecklistSlot.Content = null;
        if (chat?.Checklist.Items.Length is not >= 2) return;
        ChecklistSlot.Content = ChecklistCard(chat.Checklist.Items, chat.Checklist);
        FollowEnd();
    }

    private Border ChecklistCard(WorkItem[] items, WorkChecklist? livePlan = null)
    {
        var rows = new StackPanel { Margin = new Thickness(4, 6, 4, 2) };
        var muted = (Brush)FindResource("Muted");
        var ink = (Brush)FindResource("Text");
        var accent = (Brush)FindResource("Mint");
        var doneCount = items.Count(i => i.State == "done");
        foreach (var item in items)
        {
            bool done = item.State == "done", active = item.State == "active", blocked = item.State == "blocked";
            var line = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var icon = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
            icon.Children.Add(new Ellipse { Stroke = active ? accent : muted, StrokeThickness = active ? 2 : 1.3,
                StrokeDashArray = item.State == "pending" ? new DoubleCollection { 2, 2 } : null,
                Fill = done ? muted : Brushes.Transparent });
            if (active) icon.Children.Add(new Ellipse { Fill = accent, Width = 7, Height = 7 });
            if (done || blocked) icon.Children.Add(new TextBlock { Text = done ? "✓" : "!", FontSize = 11, FontWeight = FontWeights.Bold,
                Foreground = done ? (Brush)FindResource("Panel") : ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(icon);
            var suffix = blocked ? " (blocked)" : item.State == "unconfirmed" ? " (unconfirmed)" : "";
            line.Children.Add(new TextBlock { Text = item.Label + suffix, TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Foreground = active || blocked ? ink : muted, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal });
            System.Windows.Automation.AutomationProperties.SetName(line, item.State + " · " + item.Label);
            rows.Children.Add(line);
        }
        var header = new TextBlock { Text = $"Work plan   ·   {doneCount} of {items.Length} complete", FontSize = 14,
            FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(2,0,0,0) };
        var expand = new Expander { Header = header, IsExpanded = livePlan?.Open == true, Content = new ScrollViewer {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 285 } };
        if (livePlan is not null)
        {
            expand.Collapsed += (_, _) => livePlan.Open = false;
            expand.Expanded += (_, _) => livePlan.Open = true;
        }
        return new Border { Child = expand, Padding = new Thickness(12,10,12,10), Margin = new Thickness(0,4,0,12),
            BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
    }
}
