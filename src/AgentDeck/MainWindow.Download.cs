using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

public partial class MainWindow
{
    /// <summary>Whether downloads from this site are trusted: the site itself or a subdomain of a trusted site, never a look-alike.</summary>
    /// <summary>The site a download comes from, for trust: a web address's host without www, or "" for anything else (a blank tab, a file).</summary>
    internal static string DownloadSite(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? SiteOf(url) : "";

    internal static bool TrustedSite(string site, string[]? trusted) =>
        site.Length > 0 && trusted?.Any(t => t.Length > 0 && (site == t || site.EndsWith("." + t, StringComparison.Ordinal))) == true;

    private string TrustDownloads(string site)
    {
        settings = settings with { TrustedDownloadSites = [.. (settings.TrustedDownloadSites ?? []).Append(site).Distinct().Order()] };
        store.Save("settings", settings);
        Log("Downloads from " + site + " are trusted");
        return $"Allowed. Downloads from {site} no longer ask (Settings, Devices and tools)";
    }

    internal static string DownloadFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AgentDeck");

    // The server suggests the name; only its last segment is kept, and an existing file is never overwritten.
    internal static string DownloadPath(string folder, string? suggested)
    {
        var name = Path.GetFileName((suggested ?? "").Replace('/', '\\'));
        name = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim().TrimEnd('.');
        if (name.Length == 0) name = "download";
        if (name.Length > 120) name = name[..120];
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var path = Path.Combine(folder, name);
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{stem} ({i}){extension}");
        return path;
    }

    // Starts a download in the visible browser tab (by URL or by clicking a link) and reports the saved file only after
    // WebView2 says it completed, with its size and SHA-256 so the caller can verify the artifact.
    internal async Task<string> BrowserDownloadAsync(string? url, string? click, Func<string, Task<bool>> approve, TimeSpan timeout, string? folder = null, int? reference = null)
    {
        if (string.IsNullOrWhiteSpace(url) == (string.IsNullOrWhiteSpace(click) && reference is null)) return "Error: give either url, or ref (from browser_elements) or click (the button's visible text or a CSS selector).";
        Uri? address = null;
        if (url is not null && (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out address) || address.Scheme is not ("http" or "https")))
            return "Error: url must be an absolute http or https address.";
        folder ??= DownloadFolder;
        Directory.CreateDirectory(folder);
        var core = (await OpenBrowserForAgentAsync()).CoreWebView2;
        var started = new TaskCompletionSource<CoreWebView2DownloadOperation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // the site started a file; the user may still be deciding
        void Starting(object? sender, CoreWebView2DownloadStartingEventArgs e)
        {
            if (!seen.TrySetResult()) return; // only the first download belongs to this call
            var operation = e.DownloadOperation;
            var target = DownloadPath(folder, e.ResultFilePath);
            var size = operation.TotalBytesToReceive is > 0 and var total ? $" ({total / 1048576d:0.#} MB)" : "";
            var host = Uri.TryCreate(operation.Uri, UriKind.Absolute, out var source) ? source.Host : operation.Uri;
            var deferral = e.GetDeferral();
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (await approve($"Download {Path.GetFileName(target)}{size} from {host} into {folder}?"))
                    {
                        e.ResultFilePath = target;
                        e.Handled = true; // the agent reports the result; no browser download flyout
                        started.TrySetResult(operation);
                    }
                    else { e.Cancel = true; started.TrySetResult(null); }
                }
                finally { deferral.Complete(); }
            });
        }
        // Chromium blocks a site's second scripted download in a tab ("tried to download multiple files"). While the agent is downloading,
        // that is the point; each file still goes through the approval above.
        void Permission(object? sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            if (e.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads) e.State = CoreWebView2PermissionState.Allow;
        }
        core.DownloadStarting += Starting;
        core.PermissionRequested += Permission;
        try
        {
            var before = core.Source;
            if (address is not null) { Log("Agent downloading " + address.AbsoluteUri); core.Navigate(address.AbsoluteUri); }
            else
            {
                Log("Agent clicked to download in the Browser");
                var (_, error) = await TrustedClickAsync(core, reference, click);
                if (error is not null) return error + $" (page: {core.Source})";
            }
            // Wait for the site to start a file: up to 30 seconds (download pages count down first), but a click that only opened the next
            // page ("Manual download" leads to "Slow download") is reported after 10 seconds so the agent clicks on instead of waiting.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!seen.Task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(30) && !(address is null && core.Source != before && clock.Elapsed > TimeSpan.FromSeconds(10)))
                await Task.WhenAny(seen.Task, Task.Delay(500));
            if (!seen.Task.IsCompleted)
                return core.Source != before
                    ? $"No file yet: the click opened another page, {core.DocumentTitle} at {core.Source}. Call browser_elements and then browser_download with the ref of the button that downloads (for example \"Slow download\"). A countdown on the page is fine; browser_download waits for it."
                    : $"Error: no download started within 30 seconds. The page is {core.DocumentTitle} at {core.Source}; it may need another click or a sign-in.";
            var download = await started.Task; // the approval card, if any, is not on the 30 second clock
            if (download is null) return "Error: the user declined this download.";
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? s, object e) { if (download.State != CoreWebView2DownloadState.InProgress) finished.TrySetResult(); }
            download.StateChanged += Changed;
            Changed(null, EventArgs.Empty);
            if (await Task.WhenAny(finished.Task, Task.Delay(timeout)) != finished.Task)
            {
                download.Cancel();
                return $"Error: the download did not finish within {timeout.TotalSeconds:0} seconds and was cancelled.";
            }
            if (download.State != CoreWebView2DownloadState.Completed)
                return $"Error: the download failed ({download.InterruptReason}).";
            var path = download.ResultFilePath;
            // A sign-in, error or expired-link page saved under the file's name is not a download; say so instead of reporting success.
            var head = new byte[1024];
            int read;
            await using (var file = File.OpenRead(path)) read = await file.ReadAsync(head);
            if (NativeTools.NotTheFile(path, head.AsSpan(0, read)) is { } wrong)
            {
                File.Delete(path);
                Log("Agent download was not the file, deleted");
                return $"Error: the site sent {wrong} instead of the file, so AgentDeck deleted it. Usually the site wants you signed in, the link expired, or the wrong button was clicked. " +
                    "Check the page with browser_read or browser_elements, use browser_ask_login if it needs a login, then try again.";
            }
            string hash;
            await using (var file = File.OpenRead(path)) hash = Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
            var bytes = new FileInfo(path).Length;
            Log($"Agent downloaded {path} ({bytes:N0} bytes)");
            AgentActivity.Report(ActivityKind.File, "Downloaded " + Path.GetFileName(path));
            return JsonSerializer.Serialize(new { saved = path, bytes, sha256 = hash, mime = download.MimeType, source = download.Uri });
        }
        finally { core.DownloadStarting -= Starting; core.PermissionRequested -= Permission; }
    }
}
