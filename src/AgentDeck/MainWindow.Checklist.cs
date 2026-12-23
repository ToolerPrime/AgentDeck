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
        if (chat?.Checklist.HasActivity != true) return;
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
            if (active)
            {
                var spin = new RotateTransform();
                var ring = new Ellipse { Stroke = accent, StrokeThickness = 2, StrokeDashArray = [15, 8],
                    StrokeDashCap = PenLineCap.Round, RenderTransformOrigin = new Point(.5,.5), RenderTransform = spin };
                if (SystemParameters.ClientAreaAnimation)
                    spin.BeginAnimation(RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(
                        0, 360, TimeSpan.FromMilliseconds(950)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
                icon.Children.Add(ring);
                line.Loaded += (_, _) => line.BringIntoView();
            }
            else if (done)
                icon.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M 2,8 L 6,12 14,4"),
                    Stroke = ink, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
            else
            {
                var tone = blocked ? Brushes.Coral : muted;
                icon.Children.Add(new Ellipse { Stroke = tone, StrokeThickness = 1.3,
                    StrokeDashArray = blocked ? null : new DoubleCollection { 2, 2 } });
                if (blocked) icon.Children.Add(new TextBlock { Text = "!", FontSize = 11, FontWeight = FontWeights.Bold,
                    Foreground = tone, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            line.Children.Add(icon);
            var suffix = item.State switch { "blocked" => "   \u00b7   Failed or blocked", "unconfirmed" => "   \u00b7   Unconfirmed",
                "skipped" => "   \u00b7   Not run", _ => "" };
            line.Children.Add(new TextBlock { Text = item.Label + suffix, TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Foreground = active || done || blocked ? ink : muted, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal });
            System.Windows.Automation.AutomationProperties.SetName(line, item.State + " " + item.Label);
            rows.Children.Add(line);
        }
        var header = new StackPanel { MinWidth = 192 };
        header.Children.Add(new TextBlock { Text = $"Activity    {doneCount} of {items.Length} complete", FontSize = 14,
            FontWeight = FontWeights.SemiBold, Foreground = ink });
        header.Children.Add(new ProgressBar { Height = 3, Margin = new Thickness(0, 7, 0, 2),
            Minimum = 0, Maximum = items.Length, Value = doneCount, Foreground = accent,
            BorderThickness = new Thickness(0), Background = (Brush)FindResource("Line") });
        var expand = new Expander { Header = header, IsExpanded = livePlan?.Open ?? (items.Length <= 6 || items.Any(i => i.State != "done")), Content = new ScrollViewer {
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
