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
            // Paid sheet is a 4x3 grid of 112px tiles; centres at 56 + 112 * column/row.
            _ when name.Contains("claude") && name.Contains("opus") => (true, 168, 56),
            _ when name.Contains("claude") && name.Contains("sonnet") => (true, 280, 56),
            _ when name.Contains("claude") && name.Contains("haiku") => (true, 392, 56),
            _ when name.Contains("claude") || name.Contains("fable") => (true, 56, 56),
            _ when name.StartsWith("gpt") && name.Contains("astra") => name.Contains("6.2") ? (true, 56, 280) : (true, 392, 168),
            _ when name.StartsWith("gpt") && name.Contains("sol") => name.Contains("6.2") ? (true, 280, 280) : (true, 168, 280),
            _ when name.Contains("router") => (true, 392, 280),
            _ when name.Contains("codex") && !name.Contains("review") => (true, 280, 168),
            _ when name.Contains("codex") || name.StartsWith("gpt") => (true, 168, 168),
            _ when name.Contains("openclaw") => (false, 337, 148),
            _ when name.Contains("opencode") => (false, 560, 148),
            _ when name.Contains("hermes") && name.Contains("desktop") => (false, 1006, 148),
            _ when name.Contains("hermes") => (false, 783, 148),
            _ when name.Contains("droid") => (false, 783, 315),
            _ when name.Contains("cline") => (false, 1006, 315),
            _ when name.Contains("copilot") => (false, 560, 643),
            _ when name.Contains("oh my pi") || name.Contains("oh-my-pi") => (false, 337, 643),
            _ when name.Contains("terminal") => (false, 1006, 643),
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
