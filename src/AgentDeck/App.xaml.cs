using System.IO;
using System.Windows;

namespace AgentDeck;

public partial class App : Application
{
    private DeckStore? store;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is [EmbeddedBrowserMcp.Argument])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await EmbeddedBrowserMcp.RunStdioAsync(); }
            finally { Shutdown(); }
            return;
        }
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var data = Path.Combine(home, "AgentDeck");
            Directory.CreateDirectory(data);
            store = new DeckStore(Path.Combine(data, "agentdeck.db"));
            MainWindow = new MainWindow(store, data);
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "AgentDeck startup", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        store?.Dispose();
        base.OnExit(e);
    }
}
