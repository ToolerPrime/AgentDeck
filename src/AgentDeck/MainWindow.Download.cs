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

    internal static string DownloadFolder => TestDownloads ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AgentDeck");
    internal static string? TestDownloads; // tests keep their files out of the person's Downloads folder

    // The server suggests the name; only its last segment is kept, and an existing file is never overwritten.
    internal static string DownloadPath(string folder, string? suggested, IReadOnlySet<string>? taken = null)
    {
        var name = Path.GetFileName((suggested ?? "").Replace('/', '\\'));
        name = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim().TrimEnd('.');
        if (name.Length == 0) name = "download";
        if (name.Length > 120) name = name[..120];
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var path = Path.Combine(folder, name);
        for (var i = 2; File.Exists(path) || taken?.Contains(path) == true; i++) path = Path.Combine(folder, $"{stem} ({i}){extension}");
        return path;
    }

    /// <summary>One download a task is waiting for in a tab, and in any window that tab opens. Files that start while it is set belong to it.</summary>
    private sealed class DownloadWatch
    {
        /// <summary>Set around a plain click: a file that starts then was not asked for through browser_download, so it is stopped and reported.</summary>
        public bool Refuse { get; init; }
        public Func<string, Task<bool>> Approve { get; set; } = _ => Task.FromResult(false);
        public string Folder { get; init; } = "";
        /// <summary>What was clicked or opened, to recognise a second try at the same thing.</summary>
        public string What { get; init; } = "";
        /// <summary>The task that asked. The next task to get this tab never inherits its wait.</summary>
        public object? For { get; init; } = BrowserUser;
        public string? Name { get; init; }
        public string? Sha256 { get; init; }
        public TimeSpan Timeout { get; init; }
        public CancellationToken Stop { get; set; }
        public TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); // the site started a file; the user may still be deciding
        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<BrowserTab> Popups { get; } = [];
        public List<string> Stopped { get; } = [];
        public void Closed() => Result.TrySetResult("Error: the browser tab was closed before the download finished.");
    }

    private readonly HashSet<string> downloadTargets = new(StringComparer.OrdinalIgnoreCase); // names given out to downloads still running

    private void BrowserDownloadStarting(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e)
    {
        if (tab.Watch is not { } watch) return; // the person's own download
        var operation = e.DownloadOperation;
        var name = Path.GetFileName(e.ResultFilePath);
        if (watch.Refuse || watch.Seen.Task.IsCompleted || !NameFits(name, watch.Name))
        {
            e.Cancel = e.Handled = true;
            watch.Stopped.Add(name);
            if (watch.Refuse) watch.Seen.TrySetResult();
            return;
        }
        watch.Seen.TrySetResult();
        var target = DownloadPath(watch.Folder, e.ResultFilePath, downloadTargets);
        downloadTargets.Add(target);
        var size = operation.TotalBytesToReceive is > 0 and var total ? $" ({total / 1048576d:0.#} MB)" : "";
        var host = Uri.TryCreate(operation.Uri, UriKind.Absolute, out var source) ? source.Host : operation.Uri;
        var deferral = e.GetDeferral();
        Dispatcher.InvokeAsync(async () =>
        {
            var result = "Error: the user declined this download.";
            try
            {
                var allowed = false;
                try
                {
                    allowed = !watch.Stop.IsCancellationRequested && await watch.Approve($"Download {Path.GetFileName(target)}{size} from {host} into {watch.Folder}?");
                    if (allowed && File.Exists(target)) // the person may have saved that name while the question was open
                    {
                        downloadTargets.Remove(target);
                        downloadTargets.Add(target = DownloadPath(watch.Folder, target, downloadTargets));
                    }
                    if (allowed) { e.ResultFilePath = target; e.Handled = true; } // the agent reports the result; no browser download flyout
                    else e.Cancel = true;
                }
                catch { e.Cancel = true; throw; }
                finally { deferral.Complete(); }
                if (allowed) result = await FinishDownloadAsync(operation, target, watch);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or OperationCanceledException)
            { result = "Error: the download could not be saved. " + ShortError(ex); }
            finally { downloadTargets.Remove(target); watch.Result.TrySetResult(result); }
        });
    }

    /// <summary>Whether a file the site offers is the one asked for. * stands for anything; a " (2)" the browser added does not count against it.</summary>
    internal static bool NameFits(string name, string? wanted) => string.IsNullOrWhiteSpace(wanted) ||
        new[] { name, System.Text.RegularExpressions.Regex.Replace(name, @" \(\d+\)(?=\.[^.]*$|$)", "") }.Any(n =>
            System.Text.RegularExpressions.Regex.IsMatch(n, "^" + System.Text.RegularExpressions.Regex.Escape(wanted.Trim()).Replace("\\*", ".*") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    private async Task<string> FinishDownloadAsync(CoreWebView2DownloadOperation download, string target, DownloadWatch watch)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? s, object e) { if (download.State != CoreWebView2DownloadState.InProgress) finished.TrySetResult(); }
        download.StateChanged += Changed;
        try
        {
            Changed(null, EventArgs.Empty);
            using var stop = watch.Stop.Register(() => finished.TrySetResult());
            var done = await Task.WhenAny(finished.Task, Task.Delay(watch.Timeout)) == finished.Task;
            if (download.State != CoreWebView2DownloadState.Completed)
            {
                var why = watch.Stop.IsCancellationRequested ? "the task was stopped, so the download was cancelled"
                    : !done ? $"the download did not finish within {watch.Timeout.TotalSeconds:0} seconds and was cancelled" : $"the download failed ({download.InterruptReason})";
                download.Cancel(); // also removes the partial file of an interrupted transfer
                File.Delete(target); // this attempt's own name, unused before it
                return $"Error: {why}. Nothing was saved.";
            }
        }
        finally { download.StateChanged -= Changed; }
        // A sign-in, error or expired-link page saved under the file's name is not a download; say so instead of reporting success.
        var head = new byte[1024];
        int read;
        string hash;
        await using (var file = File.OpenRead(target))
        {
            read = await file.ReadAsync(head);
            file.Position = 0;
            hash = Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
        }
        if (NativeTools.NotTheFile(target, head.AsSpan(0, read)) is { } wrong)
        {
            File.Delete(target);
            Log("Agent download was not the file, deleted");
            return $"Error: the site sent {wrong} instead of the file, so AgentDeck deleted it. Usually the site wants you signed in, the link expired, or the wrong button was clicked. " +
                "Check the page with browser_read or browser_elements, use browser_ask_login if it needs a login, then try again.";
        }
        if (watch.Sha256 is { Length: > 0 } expected && !hash.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            return $"Error: the file's SHA-256 is {hash}, not the expected {expected.Trim().ToLowerInvariant()}, so AgentDeck deleted it.";
        }
        var bytes = new FileInfo(target).Length;
        Log($"Agent downloaded {target} ({bytes:N0} bytes)");
        AgentActivity.Report(ActivityKind.File, "Downloaded " + Path.GetFileName(target));
        return JsonSerializer.Serialize(new { saved = target, bytes, sha256 = hash, mime = download.MimeType, source = Uri.TryCreate(download.Uri, UriKind.Absolute, out var from) ? from.GetLeftPart(UriPartial.Path) : "" }); // a signed link's key is in its query
    }

    /// <summary>How long a download that had not started when the tool answered may still start and be counted as that attempt.</summary>
    internal static TimeSpan LateDownload = TimeSpan.FromSeconds(60);
    internal static TimeSpan DownloadStart = TimeSpan.FromSeconds(30);

    // Starts a download in the task's browser tab (by URL or by clicking a link) and reports the saved file only after
    // WebView2 says it completed, with its size and SHA-256 so the caller can verify the artifact.
    internal async Task<string> BrowserDownloadAsync(string? url, string? click, Func<string, Task<bool>> approve, TimeSpan timeout, string? folder = null, int? reference = null,
        string? name = null, string? sha256 = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) == (string.IsNullOrWhiteSpace(click) && reference is null)) return "Error: give either url, or ref (from browser_elements) or click (the button's visible text or a CSS selector).";
        Uri? address = null;
        if (url is not null && (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out address) || address.Scheme is not ("http" or "https")))
            return "Error: url must be an absolute http or https address.";
        folder ??= DownloadFolder;
        Directory.CreateDirectory(folder);
        var tab = await AgentTabAsync();
        var core = tab.Web.CoreWebView2;
        var before = core.Source;
        var what = address?.AbsoluteUri ?? (reference is { } r ? "ref " + r : click!.Trim());
        // A slow site may start the file after the last call gave up waiting. Trying again then waits for that one instead of asking for a second.
        var waiting = tab.Watch is { Refuse: false } late && late.What == what && late.Folder == folder && ReferenceEquals(late.For, BrowserUser) ? late : null;
        if (waiting is null && tab.Watch is { } left) Unwatch(left);
        var watch = waiting ?? new DownloadWatch { Approve = approve, Folder = folder, What = what, Name = name, Sha256 = sha256, Timeout = timeout, Stop = ct };
        if (waiting is not null) waiting.Approve = approve;
        var pending = false;
        async Task<bool> Started(TimeSpan limit, bool leaves)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!watch.Seen.Task.IsCompleted && !watch.Result.Task.IsCompleted && clock.Elapsed < limit && !ct.IsCancellationRequested &&
                !(leaves && (watch.Popups.Count > 0 || core.Source != before) && clock.Elapsed > limit / 3))
                await Task.WhenAny(watch.Seen.Task, watch.Result.Task, Task.Delay(250, ct));
            return watch.Seen.Task.IsCompleted || watch.Result.Task.IsCompleted;
        }
        try
        {
            if (waiting is null || !await Started(DownloadStart / 2, leaves: false) && !ct.IsCancellationRequested)
            {
                if (waiting is not null) Unwatch(waiting);
                if (waiting is not null) watch = new DownloadWatch { Approve = approve, Folder = folder, What = what, Name = name, Sha256 = sha256, Timeout = timeout, Stop = ct };
                tab.Watch = watch; // before the click, so a file that starts at once is not missed
                if (address is not null) { Log("Agent downloading from " + address.Host); core.Navigate(address.AbsoluteUri); }
                else
                {
                    Log("Agent clicked to download in the Browser");
                    var (_, error) = await TrustedClickAsync(core, reference, click);
                    if (error is not null) return error + $" (page: {core.Source})";
                }
                // Wait for the site to start a file: up to 30 seconds (download pages count down first), but a click that only opened the next
                // page ("Manual download" leads to "Slow download") is reported after 10 seconds so the agent clicks on instead of waiting.
                await Started(DownloadStart, leaves: address is null);
            }
            if (ct.IsCancellationRequested && !watch.Seen.Task.IsCompleted) return "Error: the task was stopped before a download started.";
            if (!watch.Seen.Task.IsCompleted && !watch.Result.Task.IsCompleted)
            {
                pending = true;
                watch.Stop = WorkspaceSession.Current.Value?.Stop ?? default; // this call's own token ends with the call; a late file must still stop with the task
                _ = ExpireAsync(watch);
                var page = watch.Popups.LastOrDefault(browserTabs.Contains)?.Web.CoreWebView2 ?? core;
                var other = watch.Stopped.Count == 0 ? "" : $" The site offered {string.Join(", ", watch.Stopped)}, which is not the file asked for, so it was stopped.";
                return page != core || page.Source != before
                    ? $"No file yet: the click opened another page, {page.DocumentTitle} at {page.Source}.{other} Call browser_elements and then browser_download with the ref of the button that downloads (for example \"Slow download\"). A countdown on the page is fine; browser_download waits for it."
                    : $"Error: no download started within {DownloadStart.TotalSeconds:0} seconds. The page is {page.DocumentTitle} at {page.Source}.{other} It may need another click or a sign-in. If the site is only slow, the same browser_download call waits for the file without clicking twice.";
            }
            if (watch == waiting)
            {
                // The file was asked for by the earlier call. What this call says about it counts as well.
                var arrived = await watch.Result.Task;
                if (!arrived.StartsWith("{", StringComparison.Ordinal)) return arrived;
                var got = JsonDocument.Parse(arrived).RootElement;
                var path = got.Str("saved")!;
                if (NameFits(Path.GetFileName(path), name) && (string.IsNullOrWhiteSpace(sha256) || sha256.Trim().Equals(got.Str("sha256"), StringComparison.OrdinalIgnoreCase))) return arrived;
                File.Delete(path);
                return $"Error: the file that arrived, {Path.GetFileName(path)} with SHA-256 {got.Str("sha256")}, is not the one asked for, so AgentDeck deleted it.";
            }
            return await watch.Result.Task; // the approval card, if any, is not on the 30 second clock
        }
        catch (OperationCanceledException) { return "Error: the task was stopped before the download finished."; }
        finally
        {
            if (!pending)
            {
                Unwatch(watch);
                // A window that only carried the download is empty now; the task goes back to the page it came from.
                foreach (var popup in watch.Popups.Where(p => browserTabs.Contains(p) && p.Web.CoreWebView2?.Source is null or "" or "about:blank").ToArray()) CloseBrowserTab(browserTabs.IndexOf(popup));
            }
        }
    }

    private void Unwatch(DownloadWatch watch)
    {
        foreach (var tab in browserTabs.Where(t => t.Watch == watch)) tab.Watch = null;
    }

    private async Task ExpireAsync(DownloadWatch watch)
    {
        await Task.Delay(LateDownload);
        if (!watch.Seen.Task.IsCompleted) Unwatch(watch);
    }
}
