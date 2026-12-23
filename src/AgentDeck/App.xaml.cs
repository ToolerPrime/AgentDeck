using System.IO;
using System.Windows;

namespace AgentDeck;

public partial class App : Application
{
    internal bool IsTestHost { get; init; }
    private EventWaitHandle? showRequest; // kept alive for the life of the app
    private DeckStore? store;
    private Mutex? desktopInstance;
    internal string? StartOnExit { get; set; } // the build or installer a restart opens, once this instance has let go of its lock

    private void FrameLoaded(object sender, RoutedEventArgs e) => Glass.DarkFrame((Window)sender);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (IsTestHost) return;
        if (e.Args is [ClaudeApproval.Switch, var pipe, var session, var owner])
        {
            Shutdown(ClaudeApproval.RunHook(pipe, session, owner));
            return;
        }
        if (e.Args is ["--mcp"])
        {
            Shutdown(DeckTools.RunMcp());
            return;
        }
        if (e.Args is ["--browser-proxy", .. var which])
        {
            Shutdown(Task.Run(() => BrowserProxy.RunAsync(which)).GetAwaiter().GetResult());
            return;
        }
        if (e.Args is ["--transcribe", var wav, var output]) // voice self-test for the installed single-file build
        {
            try { System.IO.File.WriteAllText(output, Task.Run(() => AgentDeck.MainWindow.Transcribe(System.IO.File.ReadAllBytes(wav)[44..])).GetAwaiter().GetResult()); }
            catch (Exception ex) { System.IO.File.WriteAllText(output, "ERROR " + ex); }
            Shutdown(0);
            return;
        }
        if (e.Args is ["--watts-check", var checkedTo]) // scripts/Test-Assets.ps1: Watts's pictures, from this build's own folder
        {
            var failed = false;
            try { System.IO.File.WriteAllText(checkedTo, WattsArt.Check(WattsArt.Folder)); }
            catch (Exception ex) { failed = true; System.IO.File.WriteAllText(checkedTo, "ERROR " + ex.Message); }
            Shutdown(failed ? 1 : 0);
            return;
        }
        // One failed click (a locked file, a busy clipboard) should say what went wrong, not close the app.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            // WPF throws this inside its own resource lookup and swallows it (a DynamicResource read before its element joins a window). Not a failure.
            if (error.Exception is ResourceReferenceKeyNotFoundException && error.Exception.StackTrace?.Contains("FindResourceHelper") == true) return;
            ReportError(error.Exception);
        };
        // Failures on background tasks used to vanish; they go to errors.log and never close the app.
        TaskScheduler.UnobservedTaskException += (_, error) => { error.SetObserved(); LogError(error.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, error) => { if (error.ExceptionObject is Exception ex) LogError(ex); };
        // The graphics card draws the app (software drawing made the drawers and shadowed sheets lag). AGENTDECK_SOFTWARE_RENDER=1 is the off switch for a bad driver.
        if (Environment.GetEnvironmentVariable("AGENTDECK_SOFTWARE_RENDER") == "1") System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        try
        {
            desktopInstance = new Mutex(true, "Local\\AgentDeck.Desktop." + Environment.UserName, out var first);
            // Started again while already running (it may be hidden in the tray): ask the running one to show its window, then leave.
            var showName = "Local\\AgentDeck.Show." + Environment.UserName;
            if (!first)
            {
                if (EventWaitHandle.TryOpenExisting(showName, out var running)) { running.Set(); running.Dispose(); }
                desktopInstance.Dispose(); desktopInstance = null; Shutdown(0); return;
            }
            showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, showName);
            ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.RestoreFromTray()), null, Timeout.Infinite, false);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var data = Path.Combine(home, "AgentDeck");
            Directory.CreateDirectory(data);
            store = new DeckStore(Path.Combine(data, "agentdeck.db"));
            try { store.TrimJournal(); } catch (InvalidOperationException ex) { LogError(ex); } // a busy database trims at the next start
            BrowserTool.Own = OwnBrowser.Saved(store.Load("settings", new Settings()).OwnBrowser);
            MainWindow = new MainWindow(store, data);
            MainWindow.Show();
            _ = ((MainWindow)MainWindow).SetUpSecondBrainAsync();
        }
        catch (Exception ex)
        {
            DeckBox.Show(ex.Message, "AgentDeck startup", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal static string ErrorLog => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "errors.log");
    private static DateTime lastShown; private static string? lastMessage;

    internal static void LogError(Exception ex)
    {
        try
        {
            if (File.Exists(ErrorLog) && new FileInfo(ErrorLog).Length > 2 * 1024 * 1024) File.Move(ErrorLog, ErrorLog + ".old", true);
            File.AppendAllText(ErrorLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {TextSafety.Clean(ex.ToString())}\n\n");
        }
        catch (Exception log) when (log is IOException or UnauthorizedAccessException) { } // logging must never be the second failure
    }

    /// <summary>Plain words first, the technical line second, full detail in errors.log. The same error is not shown twice in a row.</summary>
    internal static void ReportError(Exception ex)
    {
        LogError(ex);
        var message = Friendly(ex);
        if (message == lastMessage && DateTime.Now - lastShown < TimeSpan.FromSeconds(10)) return;
        lastMessage = message; lastShown = DateTime.Now;
        var owner = Current?.MainWindow is { } main ? AgentDeck.MainWindow.LiveOwner(main) : null;
        if (owner is null) DeckBox.Show(message, "AgentDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
        else DeckBox.Show(owner, message, "AgentDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static string Friendly(Exception ex)
    {
        if (ex is AggregateException { InnerExceptions.Count: > 0 } many) ex = many.InnerExceptions[0];
        var what = ex switch
        {
            UnauthorizedAccessException => "Windows blocked access to a file or folder. Check that it is not open elsewhere and that you may change it.",
            IOException => "A file could not be read or written. It may be open in another program, or the disk may be full.",
            System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException => "A network request did not go through. Check the connection and try again.",
            OperationCanceledException => "That took too long and was stopped. Try again.",
            System.ComponentModel.Win32Exception => "Windows could not start a program AgentDeck needs. Check that it is installed.",
            System.Text.Json.JsonException => "AgentDeck received data it could not read. Try again.",
            _ => "Something went wrong with that action. Nothing else was changed."
        };
        return what + "\n\nDetails: " + TextSafety.Clean(ex.Message) + "\n\nFull details are in " + ErrorLog;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LocalInference.Shutdown(force: true);
        ScreenFinder.Shutdown();
        store?.Dispose();
        desktopInstance?.ReleaseMutex(); desktopInstance?.Dispose();
        if (StartOnExit is { } next)
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(next) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(next)! })?.Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { LogError(ex); } // no window is left to own a DeckBox; a declined installer prompt lands here
        base.OnExit(e);
    }
}
