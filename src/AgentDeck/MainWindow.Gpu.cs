using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

// GPU pill in the header, next to RAM and Usage: shows a rented GPU and its running cost at a glance, green while billing.
// Click with none rented opens Find compute; click while renting stops it and ends billing.
public partial class MainWindow
{
    private static readonly Brush GpuOn = (SolidColorBrush)new SolidColorBrush(Color.FromRgb(0x41, 0xCB, 0x7E)).GetAsFrozen(); // Grok green; a static brush must be frozen to cross threads
    private DispatcherTimer? gpuClock;

    private void InitGpu()
    {
        gpuClock = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, async (_, _) => { if (closed) return; ShowGpu(); await MonitorVastAsync(); }, Dispatcher);
        ShowGpu();
    }

    internal void ShowGpu()
    {
        if (closed) return; // a tick or a provider answer that lands after closing
        CheckGpuReminders(); var rentals = Rentals();
        if (rentals.Count == 0)
        {
            GpuButton.Content = computeNodes.Any(n => n.On && n.Kind == "ollama") ? "GPU | " + string.Join(", ", computeNodes.Where(n => n.On && n.Kind == "ollama").Select(n => n.Name.Split('(')[0].Trim())) : "GPU";
            if (!settings.GoingDark && unpairedVast.Length > 0)
                GpuButton.Content += $" | {unpairedVast.Length} to pair";
            GpuButton.ClearValue(ForegroundProperty);
            GpuButton.ToolTip = "Open GPU Manager. Website rentals keep billing until stopped at the provider.";
            return;
        }
        var cost = rentals.Sum(r => (DateTimeOffset.Now - r.Started).TotalHours * r.PerHour);
        var rate = rentals.Sum(r => r.PerHour);
        GpuButton.Content = $"GPU \u25CF ${rate:0.00}/hr";
        GpuButton.Foreground = GpuOn;
        GpuButton.ToolTip = $"{string.Join(", ", rentals.Select(r => r.Gpu))} running \u00B7 about ${cost:0.00} so far. Click for GPU Manager and stop controls.";
    }

    private void GpuClick(object sender, RoutedEventArgs e)
    {
        CheckGpuReminders(); var rentals = Rentals();
        if (rentals.Count == 0) { FindCompute(); return; }
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = GpuButton };
        var manage = new System.Windows.Controls.MenuItem { Header = "GPU Manager and remote workspace" };
        manage.Click += (_, _) => FindCompute();
        var stop = new System.Windows.Controls.MenuItem { Header = "Stop managed rentals..." };
        stop.Click += async (_, _) => await StopManagedAsync();
        menu.Items.Add(manage); menu.Items.Add(stop); menu.IsOpen = true;
    }

    private async Task StopManagedAsync()
    {
        var rentals = Rentals();
        if (rentals.Count == 0) return;
        if (DeckBox.Show(this, $"Stop {string.Join(", ", rentals.Select(r => r.Gpu))} now? Billing on your provider account ends when it stops.",
            "Stop rented GPU", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        GpuButton.Content = "Stopping\u2026";
        foreach (var rental in rentals)
            try { await StopRentalAsync(rental); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
            { Log($"Could not stop {rental.Gpu}: {ShortError(ex)} Stop it on the {rental.Provider} website so billing ends."); }
        ShowGpu();
    }
}
