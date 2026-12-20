using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentDeck;

// Motion rules (Emil Kowalski): strong ease-out, under 250ms, exits faster than entrances,
// nothing on keyboard shortcuts, everything off when Windows animations are off.
internal static class Motion
{
    public static bool On => SystemParameters.ClientAreaAnimation;
    public static readonly IEasingFunction Out = Frozen(new QuinticEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction InOut = Frozen(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly ConditionalWeakTable<ScrollViewer, Glide> glides = new();
    private static bool installed;

    private sealed class Glide { public double Target; public bool Active; }
    /// <summary>True while a wheel glide is moving this viewer: a scroll-to-end then is dragged back by the glide, which reads as the view bouncing.</summary>
    internal static bool Gliding(ScrollViewer viewer) => glides.TryGetValue(viewer, out var glide) && glide.Active;

    private static IEasingFunction Frozen(EasingFunctionBase ease) { ease.Freeze(); return ease; }

    public static void Install()
    {
        if (installed) return;
        installed = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(Wheel));
        EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, _) => Press((UIElement)s, 0.97, 100)), true);
        EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((s, _) => Press((UIElement)s, 1, 160)), true);
        EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.MouseLeaveEvent, new MouseEventHandler((s, _) => Press((UIElement)s, 1, 160)), true);
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => Pop((FrameworkElement)s)));
    }

    // WPF text boxes swallow the wheel even when they cannot scroll; hand it to the nearest viewer that can move, and glide there.
    private static void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        for (DependencyObject? node = (ScrollViewer)sender; node is not null and not Popup;
             node = (node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer viewer || viewer.ScrollableHeight <= 0) continue;
            var glide = glides.GetOrCreateValue(viewer);
            var from = glide.Active ? glide.Target : viewer.VerticalOffset;
            if (e.Delta > 0 ? from <= 0 : from >= viewer.ScrollableHeight) continue;
            e.Handled = true;
            if (viewer.CanContentScroll)
            {
                for (var i = 0; i < 3; i++) { if (e.Delta > 0) viewer.LineUp(); else viewer.LineDown(); }
                return;
            }
            glide.Target = Math.Clamp(from - e.Delta * 1.1, 0, viewer.ScrollableHeight);
            if (!On) { viewer.ScrollToVerticalOffset(glide.Target); return; }
            if (glide.Active) return;
            glide.Active = true;
            EventHandler? tick = null;
            tick = (_, _) =>
            {
                var gap = glide.Target - viewer.VerticalOffset;
                if (Math.Abs(gap) < 0.5 || !viewer.IsVisible)
                {
                    viewer.ScrollToVerticalOffset(glide.Target);
                    glide.Active = false;
                    CompositionTarget.Rendering -= tick;
                    return;
                }
                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + gap * 0.2);
            };
            CompositionTarget.Rendering += tick;
            return;
        }
        e.Handled = true;
    }

    private static void Press(UIElement element, double scale, int ms)
    {
        if (!On) return;
        if (element.RenderTransform is not ScaleTransform { IsFrozen: false } transform)
        {
            if (element.RenderTransform is not null && element.RenderTransform != Transform.Identity) return;
            if (scale == 1) return;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = transform = new ScaleTransform();
        }
        var animation = new DoubleAnimation(scale, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    public static void Enter(UIElement element, double rise = 8)
    {
        if (!On) return;
        var move = new TranslateTransform();
        element.RenderTransform = move;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = Out });
    }

    public static void SlideIn(UIElement element, double from = 28)
    {
        if (!On) return;
        var move = new TranslateTransform();
        element.RenderTransform = move;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = Out });
    }

    public static void Fade(UIElement element, int ms = 150)
    {
        if (On) element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
    }

    // Menus grow from the corner under their trigger, not from the middle.
    private static void Pop(FrameworkElement menu)
    {
        if (!On) return;
        var scale = new ScaleTransform(0.96, 0.96);
        menu.RenderTransformOrigin = new Point(0, 0);
        menu.RenderTransform = scale;
        var grow = new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) { EasingFunction = Out };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        menu.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
    }

    public static void Slide(TranslateTransform move, FrameworkElement bar, double x, double width, bool animate)
    {
        if (!animate || !On || bar.Width is 0 or double.NaN)
        {
            move.BeginAnimation(TranslateTransform.XProperty, null);
            bar.BeginAnimation(FrameworkElement.WidthProperty, null);
            move.X = x;
            bar.Width = width;
            return;
        }
        var time = TimeSpan.FromMilliseconds(220);
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, time) { EasingFunction = InOut });
        bar.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(width, time) { EasingFunction = InOut });
    }
}
