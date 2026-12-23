using System.Diagnostics;
using System.IO;

namespace AgentDeck;

// World Monitor (Elie Habib, AGPL-3.0): a real-time global-intelligence dashboard. AgentDeck runs the user's own checkout
// (installed by WorldMonitor\install.ps1, never bundled) as a loopback sidecar so Jarvis's HUD can show it as a panel;
// Jarvis queries its data through the worldmonitor-free MCP (WorldMonitor\mcp.mjs) that install.ps1 registers. Mirrors Gods Eye.
public partial class MainWindow
{
    internal const int WorldMonitorPort = 4180;
    private static Process? worldMonitor;

    /// <summary>The World Monitor checkout to run: the folder typed in Settings, else the default install folder.</summary>
    internal static string WorldMonitorDirOrDefault(Settings s) => s.WorldMonitorDir.Trim() is { Length: > 0 } dir ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "WorldMonitor", "worldmonitor");

    /// <summary>Starts or stops the World Monitor dashboard server the HUD's World panel frames.</summary>
    internal void ApplyWorldMonitorServer()
    {
        var dir = WorldMonitorDirOrDefault(settings);
        var wanted = settings.Jarvis && settings.WorldMonitor && File.Exists(Path.Combine(dir, "package.json"));
        if (worldMonitor is { HasExited: false } && !wanted) StopWorldMonitorServer();
        if (!wanted || worldMonitor is { HasExited: false }) return;
        // Its documented local run is the Vite dev server (a production build needs its blog and Pro sites too); loopback only.
        var start = new ProcessStartInfo("cmd.exe", $"/c npm run dev -- --host 127.0.0.1 --port {WorldMonitorPort} --strictPort")
        { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true };
        try
        {
            worldMonitor = ProcessJob.Start(start);
            ReportSidecarExit(worldMonitor, () => worldMonitor, "World Monitor", WorldMonitorPort);
            Dispatcher.ShutdownStarted -= OnShutdownStopWorldMonitor;
            Dispatcher.ShutdownStarted += OnShutdownStopWorldMonitor;
        }
        catch (System.ComponentModel.Win32Exception ex) { ComposerStatus.Text = "World Monitor didn't start (is Node.js installed?): " + ex.Message; }
    }

    private void OnShutdownStopWorldMonitor(object? sender, EventArgs e) => StopWorldMonitorServer();

    private static void StopWorldMonitorServer()
    {
        try { if (worldMonitor is { HasExited: false }) worldMonitor.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        worldMonitor?.Dispose(); worldMonitor = null;
    }
}
