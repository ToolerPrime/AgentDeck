using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using AgentDeck;

internal static class TrayChecks
{
    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-tray", Guid.NewGuid().ToString("N"));
        TestWindow.Run(folder, (window, store) =>
        {
            var project = new Project("tray", "Tray test", null, "");
            window.SetProjectsForTests(project);
            var pick = (ComboBox)window.Invoke("CloseBehaviorPick")!;
            var app = (App)Application.Current;
            var host = typeof(App).GetProperty("IsTestHost", BindingFlags.Instance | BindingFlags.NonPublic)!;

            bool CloseDuringRun(int index)
            {
                pick.SelectedIndex = index;
                using var stop = new CancellationTokenSource();
                window.Invoke("BeginRun", project, new List<Entry>(), stop, false);
                try
                {
                    // Only the close event needs production behavior. Keep startup and teardown isolated.
                    host.SetValue(app, false);
                    window.Close();
                    return stop.IsCancellationRequested;
                }
                finally
                {
                    host.SetValue(app, true);
                    window.Invoke("EndRun", project.Id);
                }
            }

            if (!CloseDuringRun(2)) throw new InvalidOperationException("Quit did not cancel the first run.");
            Console.WriteLine("PASS: Quit cancels the first run.");
            if (CloseDuringRun(1) || store.Load("close-behavior", "ask") != "tray" ||
                !window.Field<System.Windows.Forms.NotifyIcon>("tray").Visible)
                throw new InvalidOperationException("An interrupted quit overrode the tray preference on a new run.");
            Console.WriteLine("PASS: A later close keeps the new run alive in the tray.");
            return Task.CompletedTask;
        }, new Settings(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false));
    }
}
