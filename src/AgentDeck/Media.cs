using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentDeck;

internal static class Media
{
    private const int MaximumBytes = 12 * 1024 * 1024;
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tiff", ".tif" };

    public static Attachment Import(string path, string data)
    {
        var file = new FileInfo(path);
        if (file.Length > MaximumBytes)
            throw new InvalidOperationException($"{file.Name} exceeds the 12 MB attachment limit.");
        var width = 0;
        var height = 0;
        if (ImageTypes.Contains(file.Extension))
        {
            using var input = file.OpenRead();
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            if ((long)width * height > 30_000_000)
                throw new InvalidOperationException($"{file.Name} exceeds the 30 megapixel preview limit.");
        }
        var target = NewPath(data, file.Extension);
        File.Copy(file.FullName, target);
        return new Attachment(file.Name, target, file.Length, width, height);
    }

    public static Attachment ImportClipboard(BitmapSource image, string data)
    {
        if ((long)image.PixelWidth * image.PixelHeight > 30_000_000)
            throw new InvalidOperationException("Clipboard image exceeds the 30 megapixel preview limit.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        if (buffer.Length > MaximumBytes)
            throw new InvalidOperationException("Clipboard image exceeds the 12 MB attachment limit.");
        var target = NewPath(data, ".png");
        File.WriteAllBytes(target, buffer.ToArray());
        return new Attachment($"Screenshot {DateTime.Now:HH-mm-ss}.png", target, buffer.Length, image.PixelWidth, image.PixelHeight);
    }

    public static Attachment ImportPage(string text, string data)
    {
        var target = NewPath(data, ".txt");
        File.WriteAllText(target, text);
        return new Attachment("Browser page.txt", target, new FileInfo(target).Length, 0, 0);
    }

    private static string NewPath(string data, string extension)
    {
        var folder = Path.Combine(data, "attachments");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
    }

    public static void Preview(Window owner, Attachment[] attachments)
    {
        var window = new Window { Owner = owner, Title = attachments.Length == 1 ? "Image preview" : "Compare images",
            Width = 970, Height = 660, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var grid = new Grid { Margin = new Thickness(12) };
        foreach (var attachment in attachments)
        {
            var index = grid.ColumnDefinitions.Count;
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var panel = new DockPanel { Margin = new Thickness(5) };
            var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(toolbar, Dock.Top);
            panel.Children.Add(toolbar);
            toolbar.Children.Add(new TextBlock { Text = $"{attachment.Name}  ·  {attachment.Detail}", Margin = new Thickness(0, 8, 8, 0), MaxWidth = 270, TextTrimming = TextTrimming.CharacterEllipsis });
            using var input = File.OpenRead(attachment.Path);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frames = decoder.Frames;
            var image = new Image { Source = frames[0], Stretch = Stretch.Uniform, Width = Math.Min(attachment.Width, 520) };
            var scroller = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = image, PanningMode = PanningMode.Both };
            Point? drag = null;
            scroller.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.Source != image) return;
                drag = e.GetPosition(scroller);
                scroller.CaptureMouse();
            };
            scroller.PreviewMouseMove += (_, e) =>
            {
                if (drag is not Point prior || e.LeftButton != MouseButtonState.Pressed) return;
                var next = e.GetPosition(scroller);
                scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset + prior.X - next.X);
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + prior.Y - next.Y);
                drag = next;
            };
            scroller.PreviewMouseLeftButtonUp += (_, _) => { drag = null; scroller.ReleaseMouseCapture(); };
            foreach (var (label, factor) in new[] { ("−", 0.8), ("+", 1.25) })
            {
                var button = new Button { Content = label, Padding = new Thickness(7, 2, 7, 2) };
                button.Click += (_, _) => image.Width = Math.Clamp(image.Width * factor, 40, 16000);
                toolbar.Children.Add(button);
            }
            if (decoder is GifBitmapDecoder && frames.Count > 1)
            {
                var position = 0;
                var timer = new DispatcherTimer();
                TimeSpan Delay(BitmapFrame frame) => TimeSpan.FromMilliseconds(
                    frame.Metadata is BitmapMetadata meta && meta.GetQuery("/grctlext/Delay") is ushort delay ? Math.Max(20, delay * 10) : 100);
                timer.Interval = Delay(frames[0]);
                timer.Tick += (_, _) => { position = (position + 1) % frames.Count; image.Source = frames[position]; timer.Interval = Delay(frames[position]); };
                timer.Start();
                window.Closed += (_, _) => timer.Stop();
            }
            panel.Children.Add(scroller);
            Grid.SetColumn(panel, index);
            grid.Children.Add(panel);
        }
        window.Content = grid;
        window.Show();
    }
}
