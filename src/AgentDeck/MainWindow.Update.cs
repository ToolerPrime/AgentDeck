using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace AgentDeck;

// Finds a newer AgentDeck build on this PC (a published install or a fresh build in the source folder) and lets you restart into it.
internal static class UpdateCheck
{
    public static string? SourceFolder(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "AgentDeck", "AgentDeck.csproj"))) return dir.FullName;
        return null;
    }

    /// <summary>Newest AgentDeck.exe under the source folder that is clearly newer than the running one, or null.</summary>
    public static string? Newer(string running, string? folder)
    {
        folder ??= SourceFolder(Path.GetDirectoryName(running)!);
        if (folder is null || !Directory.Exists(folder)) return null;
        var runningTime = File.GetLastWriteTimeUtc(running);
        var candidates = new List<string>();
        foreach (var root in new[] { Path.Combine(folder, "artifacts", "desktop"), Path.Combine(folder, "src", "AgentDeck", "bin") })
            if (Directory.Exists(root))
                candidates.AddRange(Directory.EnumerateFiles(root, "AgentDeck.exe", SearchOption.AllDirectories));
        // Other worktrees of the same project (A:\AgentDeck-x next to A:\AgentDeck-y) publish builds to their own artifacts folder.
        if (Path.GetDirectoryName(folder) is { } parent)
            foreach (var sibling in Directory.EnumerateDirectories(parent, Path.GetFileName(folder).Split('-')[0] + "*"))
                if (!string.Equals(sibling, folder, StringComparison.OrdinalIgnoreCase) && Path.Combine(sibling, "artifacts", "desktop") is { } other && Directory.Exists(other))
                    candidates.AddRange(Directory.EnumerateFiles(other, "AgentDeck.exe", SearchOption.AllDirectories));
        return candidates.Where(c => !string.Equals(Path.GetFullPath(c), Path.GetFullPath(running), StringComparison.OrdinalIgnoreCase)
                && File.GetLastWriteTimeUtc(c) > runningTime.AddSeconds(15))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
}

public partial class MainWindow
{
    private string? pendingUpdate;
    private string RunningExe => Environment.ProcessPath ?? "";

    private void StartUpdateWatch()
    {
        CheckForUpdate(false);
        _ = CheckOnlineAsync();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(45), DispatcherPriority.Background, (_, _) => CheckForUpdate(false), Dispatcher);
        var online = new DispatcherTimer(TimeSpan.FromMinutes(15), DispatcherPriority.Background, (_, _) => _ = CheckOnlineAsync(), Dispatcher);
        Closed += (_, _) => { timer.Stop(); online.Stop(); };
    }

    // Installed copies have no source folder to watch, so also ask GitHub for the newest public installer (each main commit is a release).
    private const string Releases = "nealcaffery2/AgentDeck";
    private Version? onlineVersion;
    private (string Url, string Sha256)? onlineSetup;

    /// <summary>The release's installer and its SHA-256 from GitHub's asset digest, or null when either is missing or points elsewhere.</summary>
    internal static (string Url, string Sha256)? SetupAsset(System.Text.Json.JsonElement release, string repo)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
            if (asset.TryGetProperty("name", out var name) && name.GetString() == "AgentDeck-Setup.exe"
                && asset.TryGetProperty("browser_download_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var link)
                && link.Scheme == "https" && link.Host == "github.com" && link.AbsolutePath.StartsWith($"/{repo}/releases/download/", StringComparison.Ordinal)
                && asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } d && System.Text.RegularExpressions.Regex.IsMatch(d, "^sha256:[0-9a-f]{64}$"))
                return (link.AbsoluteUri, d[7..]);
        return null;
    }

    internal static bool SetupMatches(byte[] file, string sha256) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Security.Cryptography.SHA256.HashData(file), Convert.FromHexString(sha256));
    private static Version Running => typeof(MainWindow).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);
    private bool OnlineNewer => onlineVersion is not null && onlineVersion > Running;

    private async Task CheckOnlineAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AgentDeck");
            using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Releases}/releases/latest"));
            if (Version.TryParse(doc.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v'), out var latest)) { onlineVersion = latest; onlineSetup = SetupAsset(doc.RootElement, Releases); }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { } // offline: keep the last answer
        CheckForUpdate(false);
    }

    // Returns the newer build if there is one. The banner only appears when notifications are on (or when you asked by pressing Check now).
    internal string? CheckForUpdate(bool asked)
    {
        pendingUpdate = RunningExe.Length == 0 ? null : UpdateCheck.Newer(RunningExe, settings.UpdateFolder.Length > 0 ? settings.UpdateFolder : null);
        var online = pendingUpdate is null && OnlineNewer;
        var show = (pendingUpdate is not null || online) && (settings.UpdateNotify || asked);
        UpdateBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Content = online ? "Download and install" : "Restart now";
        if (show) UpdateText.Text = online ? $"AgentDeck v{onlineVersion} is out (you have v{Running}). Download it now?"
            : $"A newer AgentDeck build is ready ({File.GetLastWriteTime(pendingUpdate!):MMM d, h:mm tt}).";
        return pendingUpdate ?? (online ? $"v{onlineVersion}" : null);
    }

    private async void RestartForUpdate(object sender, RoutedEventArgs e)
    {
        if (pendingUpdate is not null || !OnlineNewer) { Relaunch(pendingUpdate ?? RunningExe); return; }
        if (onlineSetup is not { } asset) { UpdateText.Text = "This release has no verifiable installer. Get it from agentdeck-preview.pages.dev."; return; }
        UpdateButton.IsEnabled = false;
        UpdateText.Text = $"Downloading AgentDeck v{onlineVersion}…";
        try
        {
            // The exact file the release lists, checked against GitHub's digest, in a folder of its own so nothing can swap it before it runs.
            // shortcut: a digest catches a broken or swapped download, not a stolen release account; sign the installer to close that.
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            var bytes = await http.GetByteArrayAsync(asset.Url);
            if (!SetupMatches(bytes, asset.Sha256)) { UpdateText.Text = "The download did not match the release, so it was not run. Try again later."; return; }
            var setup = Path.Combine(Path.GetTempPath(), "AgentDeck-update-" + Guid.NewGuid().ToString("N"), "AgentDeck-Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
            await File.WriteAllBytesAsync(setup, bytes);
            Relaunch(setup); // the installer replaces this install in place and reopens AgentDeck
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            UpdateText.Text = "Download failed. Get the installer from agentdeck-preview.pages.dev.";
        }
        finally { UpdateButton.IsEnabled = true; }
    }
    private void DismissUpdate(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    internal async void Relaunch(string exe)
    {
        if (live.Count > 0 && DeckBox.Show(this, "A run is in progress. Restart anyway? It will be cancelled.", "Restart AgentDeck", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        if (!File.Exists(exe)) { DeckBox.Show(this, "The build to open is no longer there: " + exe, "Restart AgentDeck"); return; }
        HoldRoutines(); // or a waiting routine takes a stopped run's place
        foreach (var id in live.Keys.ToArray()) StopRun(id); // the close below is refused while a run is live
        for (var i = 0; i < 100 && live.Count > 0; i++) await Task.Delay(100);
        // App.OnExit starts it: a second AgentDeck that finds this one still open only shows this window and leaves.
        if (Application.Current is App app) app.StartOnExit = exe;
        quitting = true; // not a close to the tray
        Close();
    }
}
