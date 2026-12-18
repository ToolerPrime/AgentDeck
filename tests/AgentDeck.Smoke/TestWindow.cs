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
    public static void IdlePc() => typeof(ResourceGovernor).GetField("sampler", Any)!.SetValue(ResourceGovernor.Shared,
        (Func<CancellationToken, Task<ResourceSample>>)(_ => Task.FromResult(new ResourceSample(DateTimeOffset.Now, 5, 64, 48, 16, 15, 0, null, []))));

    public static void Run(string folder, Func<MainWindow, DeckStore, Task> body, Settings? settings = null, bool show = false, TimeSpan? limit = null)
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var app = (App?)Application.Current ?? new App { IsTestHost = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (app.Resources.Count == 0) app.InitializeComponent();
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
                    catch (Exception ex) { failed = ex; }
                    finally { frame.Continue = false; }
                }));
                Dispatcher.PushFrame(frame);
                window.Close();
                app.Shutdown();
            }
            catch (Exception ex) { failed ??= ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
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
