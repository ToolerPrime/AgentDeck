using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace AgentDeck;

public sealed class ModelBadgeConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string name ? ModelBadges.Find(name) : value is Agent agent ? ModelBadges.Find(agent.ToString()) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal static class ModelBadges
{
    private static readonly Lazy<BitmapSource> Local = new(() => Load("model-icons-local.png"));
    private static readonly Lazy<BitmapSource> Cloud = new(() => Load("model-icons-cloud.png"));
    private static readonly Dictionary<(bool Cloud, int X, int Y), ImageSource> Cache = [];

    internal static ImageSource? Find(string model)
    {
        var name = model.ToLowerInvariant().Replace("ollama · ", "").Replace("ollama / ", "");
        var region = name switch
        {
            _ when name.Contains("claude") && name.Contains("opus") => (true, 337, 285),
            _ when name.Contains("claude") && name.Contains("sonnet") => (true, 783, 131),
            _ when name.Contains("claude") && name.Contains("haiku") => (true, 1006, 131),
            _ when name.Contains("claude") => (true, 337, 131),
            _ when name.Contains("codex") || name.StartsWith("gpt") => (true, 337, 489),
            _ when name.Contains("deepseek") => (false, 337, 315),
            _ when name.Contains("qwen") => (false, 560, 315),
            _ when name.Contains("codellama") || name.Contains("code-llama") => (false, 783, 643),
            _ when name.Contains("llama") && !name.StartsWith("ollama") => (false, 337, 480),
            _ when name.Contains("mistral") || name.Contains("mixtral") => (false, 560, 480),
            _ when name.Contains("gemma") => (false, 1006, 480),
            _ when name.StartsWith("phi") || name.Contains(" phi") || name.Contains("/phi") => (false, 783, 480),
            _ => (false, 0, 0)
        };
        if (region.Item2 == 0) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(region, out var cached)) return cached;
            var (cloud, x, y) = region;
            var image = new CroppedBitmap(cloud ? Cloud.Value : Local.Value, new Int32Rect(x - 56, y - 56, 112, 112));
            image.Freeze();
            Cache[region] = image;
            return image;
        }
    }

    internal static FrameworkElement? Icon(string name, double size) => Find(name) is { } source
        ? new Ellipse { Width = size, Height = size, Fill = new ImageBrush(source), ToolTip = name, VerticalAlignment = VerticalAlignment.Center }
        : null;

    private static BitmapSource Load(string name)
    {
        var location = new Uri($"/AgentDeck;component/artwork/{name}", UriKind.Relative);
        using var stream = Application.GetResourceStream(location)?.Stream ??
            throw new InvalidOperationException($"Model icon sheet is missing ({name}).");
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        image.Freeze();
        return image;
    }
}
