using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

// RAM button in the header: free memory at a glance, amber when low; a click runs MemoryOptimizer.
public partial class MainWindow
{
    private static readonly Brush LowMemory = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x47));
    private DispatcherTimer? memoryClock;
    private bool freeingMemory;

    private void InitMemory()
    {
        memoryClock = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => ShowMemory(), Dispatcher);
        ShowMemory();
    }

    private void ShowMemory()
    {
        if (freeingMemory) return;
        var (total, free) = ComputeHost.Memory();
        MemoryButton.Content = MemoryOptimizer.Label(free);
        MemoryButton.ToolTip = MemoryOptimizer.Tip(free, total, ResourceGovernor.Shared.Latest?.LoadedModels ?? []);
        if (MemoryOptimizer.Low(free)) MemoryButton.Foreground = LowMemory;
        else MemoryButton.ClearValue(ForegroundProperty);
    }

    private async void FreeMemoryClick(object sender, RoutedEventArgs e)
    {
        if (freeingMemory) return;
        // Same test as the idle GPU stop: unloading under a running task would only make its next step load the model again.
        if (routineRunning || preparing || activeRun is not null || teamWorkerBusy || objectivesRunning > 0)
        {
            MemoryButton.ToolTip = "A task is running. Free memory once it finishes.";
            return;
        }
        freeingMemory = true;
        MemoryButton.Content = "Freeing…";
        try
        {
            var summary = await MemoryOptimizer.FreeAsync();
            Log("Memory: " + summary);
            MemoryButton.Content = summary.Split(':')[0]; // "Freed 3.1 GB"
            MemoryButton.ToolTip = summary;
            await Task.Delay(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            MemoryButton.ToolTip = "Could not free memory: " + ex.Message;
        }
        finally
        {
            freeingMemory = false;
            ShowMemory();
        }
    }
}
