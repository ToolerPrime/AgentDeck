using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using AgentDeck;

/// <summary>A real MainWindow on its own UI thread with its own empty data folder, for checks that need the app's wiring and not only its parts.</summary>
internal static class TestWindow
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>Scripted models need no GPU: a fixed reading of an idle PC, so a suite never waits for whatever else this PC is running.</summary>
    public static void IdlePc()
    {
        OllamaClient.TestFreeVram = 15;
        typeof(ResourceGovernor).GetField("sampler", Any)!.SetValue(ResourceGovernor.Shared,
            (Func<CancellationToken, Task<ResourceSample>>)(_ => Task.FromResult(new ResourceSample(DateTimeOffset.Now, 5, 64, 48, 16, 15, 0, null, []))));
    }

    // One UI thread for every test window. WPF allows one Application per process and it belongs to the thread that made it: a window on a
    // second thread got WebView2 initialization that never completed (and ignored cancellation) and an Application.Shutdown that threw.
    private static readonly Lazy<Dispatcher> Ui = new(() =>
    {
        Dispatcher? ui = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            if (Application.Current is null) new App { IsTestHost = true, ShutdownMode = ShutdownMode.OnExplicitShutdown }.InitializeComponent();
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Test UI" };
        // Registered before WPF's own exit handler, which tears down data binding from the exiting thread and crashes a cleanup still running here.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { ui?.BeginInvokeShutdown(DispatcherPriority.Send); thread.Join(TimeSpan.FromSeconds(5)); };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return ui!;
    });

    /// <summary>Ends the UI thread before the process exits. Left running, WPF's ProcessExit cleanup empties its binding engine while the
    /// thread is still pumping, and a queued DataBindEngine.DoCleanup then throws NullReferenceException after every check has passed.</summary>
    public static void Stop()
    {
        if (!Ui.IsValueCreated) return;
        Ui.Value.BeginInvokeShutdown(DispatcherPriority.Send);
        Ui.Value.Thread.Join(TimeSpan.FromSeconds(10)); // bounded: a stuck UI thread must not hang a finished run
    }

    public static void Run(string folder, Func<MainWindow, DeckStore, Task> body, Settings? settings = null, bool show = false, TimeSpan? limit = null)
    {
        Exception? failed = null;
        Ui.Value.Invoke(() =>
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var store = new DeckStore(Path.Combine(folder, "window.db"));
                store.Save("settings", settings ?? new Settings(SetupComplete: true, UpdateNotify: false));
                store.Save("tour-done", true);
                var window = new MainWindow(store, folder) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -15000, Top = -15000 };
                if (show) window.Show();
                var frame = new DispatcherFrame();
                window.Dispatcher.BeginInvoke(new Action(async () =>
                {
                    try { await body(window, store).WaitAsync(limit ?? TimeSpan.FromMinutes(5)); }
                    catch (Exception ex) { failed = ex; Console.WriteLine("FAILED: " + ex); } // said now: closing the window can end the process first
                    finally { frame.Continue = false; }
                }));
                Dispatcher.PushFrame(frame);
                window.Close();
                // The app's window closing ends the process; here the UI thread lives on, so the window's clocks must not tick into its closed store.
                foreach (var field in typeof(MainWindow).GetFields(Any).Where(f => f.FieldType == typeof(DispatcherTimer)))
                    (field.GetValue(window) as DispatcherTimer)?.Stop();
            }
            catch (Exception ex) { failed ??= ex; }
        });
        if (failed is not null) throw new InvalidOperationException(failed.Message + (failed is InvalidOperationException ? "" : "\n" + failed), failed);
    }

    public static T Field<T>(this MainWindow window, string name) => (T)typeof(MainWindow).GetField(name, Any)!.GetValue(window)!;
    public static void Field(this MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, Any)!.SetValue(window, value);
    public static object? Invoke(this MainWindow window, string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Any)!.Invoke(window, args);
    public static Task<string> ToolForTests(this MainWindow window, string name, System.Text.Json.Nodes.JsonObject args, WorkspaceSession session, CancellationToken ct) => (Task<string>)window.Invoke("WorkspaceTool", name, args, session, ct)!;
    /// <summary>Makes these the window's projects and opens the first.</summary>
    public static void SetProjectsForTests(this MainWindow window, params Project[] projects)
    {
        var list = window.Field<System.Collections.IList>("projects");
        list.Clear();
        foreach (var p in projects) list.Add(p);
        window.Field("project", projects[0]);
    }
}
