using System.Diagnostics;
using System.IO;

namespace AgentDeck;

// Gods Eye View (Bilawal Sidhu, MIT): a Cesium globe that runs as a loopback web app. AgentDeck runs it as a sidecar so
// Jarvis's HUD can embed its panel at :4173, and its shipped MCP server (registered by GodsEye\install.ps1) drives that
// same panel through the panel-key file both share in the one checkout. Mirrors the voice-server lifecycle in MainWindow.Voices.cs.
public partial class MainWindow
{
    internal const int GodsEyePort = 4173;
    private static Process? godsEye;
    /// <summary>The globe's shipped MCP server (stdio.js) while Gods Eye is on and installed; agents get it for globe tasks.</summary>
    internal static string? GodsEyeStdio;

    /// <summary>The Gods Eye View checkout to run: the folder typed in Settings, else the default install folder.</summary>
    internal static string GodsEyeDirOrDefault(Settings s) => s.GodsEyeDir.Trim() is { Length: > 0 } dir ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "GodsEye", "gods-eye-view");

    /// <summary>Starts or stops the Gods Eye View preview server the HUD globe panel and its MCP both use.</summary>
    internal void ApplyGodsEyeServer()
    {
        var dir = GodsEyeDirOrDefault(settings);
        var wanted = settings.Jarvis && settings.GodsEye && File.Exists(Path.Combine(dir, "package.json"));
        GodsEyeStdio = wanted && Path.Combine(dir, "server", "mcp", "stdio.js") is var stdio && File.Exists(stdio) ? stdio : null;
        if (godsEye is { HasExited: false } && !wanted) StopGodsEyeServer();
        if (!wanted || godsEye is { HasExited: false }) return;
        // npm is a .cmd shim on Windows, so go through cmd; `vite preview` serves the built panel on loopback only.
        var start = new ProcessStartInfo("cmd.exe", $"/c npm run preview -- --host 127.0.0.1 --port {GodsEyePort} --strictPort")
        { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true };
        // The globe ships X-Frame-Options: DENY; let only the HUD's WebView2 origin frame it (build\embed-framing.js).
        start.Environment["GEV_EMBED_FRAME_ANCESTORS"] = "https://agentdeck.jarvis";
        try
        {
            godsEye = ProcessJob.Start(start);
            ReportSidecarExit(godsEye, () => godsEye, "Gods Eye View", GodsEyePort);
            Dispatcher.ShutdownStarted -= OnShutdownStopGodsEye;
            Dispatcher.ShutdownStarted += OnShutdownStopGodsEye;
        }
        catch (System.ComponentModel.Win32Exception ex) { ComposerStatus.Text = "Gods Eye View didn't start (is Node.js installed?): " + ex.Message; }
    }

    // A stop AgentDeck asked for clears the field first, so only a server that ended by itself is reported.
    private void ReportSidecarExit(Process? server, Func<Process?> current, string name, int port)
    {
        if (server is null) return;
        server.Exited += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (current() == server) ComposerStatus.Text = $"{name} stopped (exit code {server.ExitCode}). Check that Node.js is installed and port {port} is free.";
        });
        server.EnableRaisingEvents = true;
    }

    private void OnShutdownStopGodsEye(object? sender, EventArgs e) => StopGodsEyeServer();

    private static void StopGodsEyeServer()
    {
        try { if (godsEye is { HasExited: false }) godsEye.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        godsEye?.Dispose(); godsEye = null;
    }
}
