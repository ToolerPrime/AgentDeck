using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

// RAM button in the header: free memory at a glance, amber when low. A click frees AgentDeck's own memory; the right-click menu offers the whole PC.
public partial class MainWindow
{
    private static readonly Brush LowMemory = (SolidColorBrush)new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x47)).GetAsFrozen(); // a static may be created on another thread; only a frozen brush can be used from both
    private DispatcherTimer? memoryClock;
    private bool freeingMemory;

    private void InitMemory()
    {
        memoryClock = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => ShowMemory(), Dispatcher);
        ShowMemory();
        var menu = new ContextMenu();
        var own = new MenuItem { Header = "Free AgentDeck's memory" };
        own.Click += (_, _) => _ = FreeMemoryAsync(false);
        var all = new MenuItem { Header = "Advanced: free memory on the whole PC…" };
        all.Click += (_, _) =>
        {
            if (DeckBox.Show(this, "This also moves other apps' memory out of RAM and, when AgentDeck runs as administrator, clears the Windows file cache. " +
                "Nothing closes and no data is lost, but other apps and games can stutter while they load it back.", "Free memory on the whole PC?", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                _ = FreeMemoryAsync(true);
        };
        menu.Items.Add(own);
        menu.Items.Add(all);
        MemoryButton.ContextMenu = menu;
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

    private void FreeMemoryClick(object sender, RoutedEventArgs e) => _ = FreeMemoryAsync(false);

    private async Task FreeMemoryAsync(bool wholePc)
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
            var summary = await MemoryOptimizer.FreeAsync(wholePc);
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
