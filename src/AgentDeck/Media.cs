using System.IO;
using System.Diagnostics;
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

    public static bool VideoType(string extension) => extension.ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" or ".webm" or ".mkv" or ".avi" or ".wmv";

    public static async Task<BitmapSource?> ThumbnailAsync(Attachment attachment)
    {
        try
        {
            return await Task.Run(async () =>
            {
                using var buffer = new MemoryStream();
                if (attachment.IsVideo)
                {
                    var exe = ToolPath.Find("ffmpeg");
                    if (exe is null) return null;
                    var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var arg in new[] { "-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe", "-i", attachment.Path, "-frames:v", "1", "-vf", "scale=480:270:force_original_aspect_ratio=decrease", "-f", "image2pipe", "-c:v", "mjpeg", "pipe:1" }) start.ArgumentList.Add(arg);
                    using var process = Process.Start(start)!;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var error = process.StandardError.ReadToEndAsync(timeout.Token);
                    try
                    {
                        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(buffer, timeout.Token), process.WaitForExitAsync(timeout.Token), error);
                        if (process.ExitCode != 0) return null;
                    }
                    finally { if (!process.HasExited) process.Kill(true); }
                }
                else if (attachment.IsImage)
                {
                    using var file = File.OpenRead(attachment.Path);
                    await file.CopyToAsync(buffer);
                }
                else return null;
                buffer.Position = 0;
                var image = new BitmapImage();
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 480; image.StreamSource = buffer; image.EndInit(); image.Freeze();
                return (BitmapSource)image;
            });
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or FormatException) { return null; }
    }

    public static Attachment Import(string path, string data)
    {
        var file = new FileInfo(path);
        var maximum = VideoType(file.Extension) ? 200 * 1024 * 1024 : MaximumBytes;
        if (file.Length > maximum)
            throw new InvalidOperationException($"{file.Name} exceeds the {maximum / 1024 / 1024} MB attachment limit.");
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

    /// <summary>A text file AgentDeck wrote itself, attached like any other.</summary>
    public static Attachment FromText(string name, string text, string data)
    {
        var target = NewPath(data, Path.GetExtension(name));
        File.WriteAllText(target, text);
        return new Attachment(name, target, new FileInfo(target).Length, 0, 0);
    }

    private static string NewPath(string data, string extension)
    {
        var folder = Path.Combine(data, "attachments");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
    }

    public static void Preview(Window owner, Attachment[] attachments)
    {
        var window = new Window { Owner = MainWindow.LiveOwner(owner), Title = attachments.Length == 1 ? "Image preview" : "Compare images",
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

    public static void PreviewVideo(Window owner, Attachment attachment)
    {
        var window = new Window { Owner = MainWindow.LiveOwner(owner), Title = attachment.Name, Width = 960, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var player = new MediaElement { Source = new Uri(attachment.Path), Volume = 0, LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform, ScrubbingEnabled = true };
        var body = new DockPanel { Margin = new Thickness(16) };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var play = new Button { Content = "Play / pause" }; var restart = new Button { Content = "Restart" };
        var status = new TextBlock { Text = "Local video preview", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var playing = false;
        play.Click += (_, _) => { if (playing) player.Pause(); else { player.Volume = 1; player.Play(); } playing = !playing; };
        restart.Click += (_, _) => { player.Position = TimeSpan.Zero; player.Volume = 1; player.Play(); playing = true; };
        player.MediaOpened += (_, _) => { player.Pause(); playing = false; };
        player.MediaEnded += (_, _) => { player.Pause(); playing = false; };
        player.MediaFailed += (_, _) => status.Text = "This video codec cannot play here. Open the original file in your video player.";
        controls.Children.Add(play); controls.Children.Add(restart); controls.Children.Add(status);
        DockPanel.SetDock(controls, Dock.Bottom); body.Children.Add(controls); body.Children.Add(player);
        window.Content = body; window.Closed += (_, _) => player.Close(); window.Show(); player.Play();
    }
}
