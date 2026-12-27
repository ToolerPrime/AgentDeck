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
        return $"Allowed. Downloads from {site} no longer ask (Settings, Computer and browser)";
    }

    internal static string DownloadFolder => TestDownloads ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AgentDeck");
    internal static string? TestDownloads; // tests keep their files out of the person's Downloads folder

    // The server suggests the name; only its last segment is kept, and an existing file is never overwritten.
    internal static string DownloadPath(string folder, string? suggested, IReadOnlySet<string>? taken = null)
    {
        var name = DownloadName(suggested);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var path = Path.Combine(folder, name);
        for (var i = 2; File.Exists(path) || taken?.Contains(path) == true; i++) path = Path.Combine(folder, $"{stem} ({i}){extension}");
        return path;
    }

    /// <summary>The file name a download is saved under: the last segment only, no characters Windows refuses, and without the " (1)" the
    /// browser adds when its own Downloads folder already has the name (AgentDeck numbers copies in the real folder itself).</summary>
    internal static string DownloadName(string? suggested)
    {
        var name = Path.GetFileName((suggested ?? "").Replace('/', '\\'));
        name = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim().TrimEnd('.');
        name = System.Text.RegularExpressions.Regex.Replace(name, @" \(\d+\)(?=\.[^.]*$|$)", "");
        if (name.Length == 0) name = "download";
        return name.Length > 120 ? name[..120] : name;
    }

    /// <summary>One download a task is waiting for in a tab, and in any window that tab opens. Files that start while it is set belong to it.</summary>
    private sealed class DownloadWatch
    {
        /// <summary>Set around a plain click: a file that starts then was not asked for through browser_download, so it is stopped and reported.</summary>
        public bool Refuse { get; init; }
        public Func<string, Task<bool>> Approve { get; set; } = _ => Task.FromResult(false);
        /// <summary>What was clicked or opened, on which page, into which folder, for which file. A retry may add a name or checksum.</summary>
        public DownloadRequest Request { get; set; } = new("", "", "", null, null);
        public string Folder => Request.Folder;
        public string? Name => Request.Name;
        public string? Sha256 => Request.Sha256;
        /// <summary>The operation: kept by a retry of the same request, named in the receipt, and part of the file's name while it downloads.</summary>
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        /// <summary>The task that asked. The next task to get this tab never inherits its wait.</summary>
        public object? For { get; init; } = BrowserUser;
        public TimeSpan Timeout { get; init; }
        public CancellationToken Stop { get; set; }
        /// <summary>The tab it was set in and how long a late file may still arrive, for when another request replaced it there.</summary>
        public BrowserTab? Home { get; set; }
        public DateTime Until { get; set; } = DateTime.MaxValue;
        public TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); // the site started a file; the user may still be deciding
        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<BrowserTab> Popups { get; } = [];
        public List<string> Stopped { get; } = [];
        public void Closed() => Result.TrySetResult("Error: the browser tab was closed before the download finished.");
    }

    /// <summary>Requests that were still waiting for a late file when the task asked for a different one in the same tab. A file that fits one
    /// of them is stopped and never credited to the newer request; they expire with their wait.</summary>
    private readonly List<DownloadWatch> superseded = [];

    private void Supersede(DownloadWatch old, BrowserTab tab)
    {
        Unwatch(old);
        if (old.Refuse || old.Seen.Task.IsCompleted || old.Result.Task.IsCompleted) return;
        old.Home ??= tab;
        superseded.Add(old);
    }

    /// <summary>The request may still take a file: its task runs, its tab is open, it was not stopped, closed or settled.</summary>
    private bool Live(DownloadWatch watch, BrowserTab tab) => !watch.Stop.IsCancellationRequested && !watch.Result.Task.IsCompleted && browserTabs.Contains(tab)
        && watch.For is not (WorkspaceSession { Active: false } or BrowserOwner { Active: false });

    private void BrowserDownloadStarting(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e)
    {
        var watch = tab.Watch;
        var name = DownloadName(e.ResultFilePath);
        if (watch is not { Refuse: true })
        {
            superseded.RemoveAll(w => w.Seen.Task.IsCompleted || w.Result.Task.IsCompleted || DateTime.UtcNow > w.Until);
            var earlier = superseded.Where(w => w.Home == tab || w.Popups.Contains(tab)).ToList();
            if (earlier.Count > 0 && ArtifactLedger.Owner(name, watch is { Seen.Task.IsCompleted: false } ? watch.Request : null, earlier.Select(w => w.Request).ToList()) is >= 0 and var at)
            {
                // Most likely the late file of a request the task has since replaced. Saving it would credit the wrong request, so it is stopped.
                e.Cancel = e.Handled = true;
                var late = earlier[at];
                superseded.Remove(late);
                late.Seen.TrySetResult();
                late.Result.TrySetResult($"Error: {name} arrived after another download was asked for in this tab, so it was stopped and not saved.");
                watch?.Stopped.Add(name + " (it may be the late file of an earlier request)");
                Log("A late download from an earlier request was stopped");
                return;
            }
        }
        if (watch is null) return; // the person's own download
        var operation = e.DownloadOperation;
        if (watch.Refuse || watch.Seen.Task.IsCompleted || !NameFits(name, watch.Name))
        {
            e.Cancel = e.Handled = true;
            watch.Stopped.Add(name);
            if (watch.Refuse) watch.Seen.TrySetResult();
            return;
        }
        watch.Seen.TrySetResult();
        // The bytes go to a name only this operation uses; the file appears under its real name once checked.
        var staging = ArtifactLedger.Staging(watch.Folder, name, watch.Id);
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
                    allowed = Live(watch, tab) && await watch.Approve($"Download {name}{size} from {host} into {watch.Folder}?");
                    // The answer can take minutes: the task may have stopped or its tab closed meanwhile. Then the approval no longer applies.
                    if (allowed && !Live(watch, tab)) { allowed = false; result = "Error: the task stopped or its tab closed while the download waited for approval, so nothing was saved."; }
                    if (allowed) { e.ResultFilePath = staging; e.Handled = true; } // the agent reports the result; no browser download flyout
                    else e.Cancel = true;
                }
                catch { e.Cancel = true; throw; }
                finally { deferral.Complete(); }
                if (allowed) result = await FinishDownloadAsync(operation, staging, name, watch);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or OperationCanceledException)
            {
                try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } // this operation's own bytes only
                result = "Error: the download could not be saved. " + ShortError(ex);
            }
            finally { watch.Result.TrySetResult(result); }
        });
    }

    /// <summary>Whether a file the site offers is the one asked for. * stands for anything; a " (2)" the browser added does not count against it.</summary>
    internal static bool NameFits(string name, string? wanted) => string.IsNullOrWhiteSpace(wanted) ||
        new[] { name, System.Text.RegularExpressions.Regex.Replace(name, @" \(\d+\)(?=\.[^.]*$|$)", "") }.Any(n =>
            System.Text.RegularExpressions.Regex.IsMatch(n, "^" + System.Text.RegularExpressions.Regex.Escape(wanted.Trim()).Replace("\\*", ".*") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    private async Task<string> FinishDownloadAsync(CoreWebView2DownloadOperation download, string staging, string name, DownloadWatch watch)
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
                File.Delete(staging); // this operation's own name
                return $"Error: {why}. Nothing was saved.";
            }
        }
        finally { download.StateChanged -= Changed; }
        // A sign-in, error or expired-link page saved under the file's name is not a download; say so instead of reporting success.
        var head = new byte[1024];
        int read;
        string hash;
        await using (var file = File.OpenRead(staging))
        {
            read = await file.ReadAsync(head);
            file.Position = 0;
            hash = Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
        }
        if (NativeTools.NotTheFile(name, head.AsSpan(0, read)) is { } wrong)
        {
            File.Delete(staging);
            Log("Agent download was not the file, deleted");
            return $"Error: the site sent {wrong} instead of the file, so AgentDeck deleted it. Usually the site wants you signed in, the link expired, or the wrong button was clicked. " +
                "Check the page with browser_read or browser_elements, use browser_ask_login if it needs a login, then try again.";
        }
        // A retry may have added a name or checksum while the file was on its way; the file is checked against what is asked for now.
        if (!NameFits(name, watch.Name) || watch.Sha256 is { Length: > 0 } expected && !hash.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(staging);
            return $"Error: the file that arrived, {name} with SHA-256 {hash}, is not the one asked for" +
                (watch.Sha256 is { Length: > 0 } sum ? $" (expected SHA-256 {sum.Trim().ToLowerInvariant()})" : $" ({watch.Name})") + ", so it was not saved.";
        }
        var target = ArtifactLedger.Promote(staging, watch.Folder, name);
        var bytes = new FileInfo(target).Length;
        Log($"Agent downloaded {target} ({bytes:N0} bytes)");
        AgentActivity.Report(ActivityKind.File, "Downloaded " + Path.GetFileName(target));
        var matched = new[] { watch.Sha256 is { Length: > 0 } ? "SHA-256" : null, watch.Name is { } exact && !exact.Contains('*') ? "name" : null }.OfType<string>().ToArray();
        return JsonSerializer.Serialize(new { saved = target, bytes, sha256 = hash, mime = download.MimeType, source = ArtifactLedger.Source(download.Uri), operation = watch.Id, // a signed link's key is in its query
            identity = matched.Length == 0 ? VerifiedDownload.TransportOnly : "matched expected " + string.Join(" and ", matched) });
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
        // Pressing a download button is a press like any other, also when it turns out not to save a file.
        if (address is null && tab.Guesses.Count > 0 && (await FindTargetAsync(core, reference, click)).Target is { } spot
            && await GuessRefusalAsync(tab, spot.X, spot.Y, spot.Print, spot.Name, listed: true) is { } declined) return declined;
        var before = core.Source;
        var what = address?.AbsoluteUri ?? (reference is { } r ? "ref " + r : click!.Trim());
        // The same click text on another page, or another file name or checksum, is another request (a link is the same request anywhere).
        var request = new DownloadRequest(what, address is null ? before : "", folder, name, sha256);
        // A slow site may start the file after the last call gave up waiting. Trying again then waits for that one instead of asking for a second.
        var waiting = tab.Watch is { Refuse: false } late && ReferenceEquals(late.For, BrowserUser) && late.Request.SameAs(request) ? late : null;
        if (waiting is null && tab.Watch is { } left) Supersede(left, tab); // a file it still gets is stopped, not credited to this request
        var watch = waiting ?? new DownloadWatch { Approve = approve, Request = request, Timeout = timeout, Stop = ct };
        if (waiting is not null) { waiting.Approve = approve; waiting.Request = waiting.Request.Tighten(request); }
        var pending = false;
        async Task<bool> Started(TimeSpan limit, bool leaves)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // A new tab that is still blank has not gone anywhere yet.
            bool Left() => core.Source != before || watch.Popups.Any(p => !browserTabs.Contains(p) || p.Web.CoreWebView2?.Source is not (null or "about:blank"));
            while (!watch.Seen.Task.IsCompleted && !watch.Result.Task.IsCompleted && clock.Elapsed < limit && !ct.IsCancellationRequested &&
                !(leaves && clock.Elapsed > limit / 3 && Left()))
                await Task.WhenAny(watch.Seen.Task, watch.Result.Task, Task.Delay(250, ct));
            return watch.Seen.Task.IsCompleted || watch.Result.Task.IsCompleted;
        }
        try
        {
            if (waiting is null || !await Started(DownloadStart / 2, leaves: false) && !ct.IsCancellationRequested)
            {
                if (waiting is not null) Unwatch(waiting);
                // The same request clicked again: same operation, so whichever of its files comes first is the one, and a second is stopped.
                if (waiting is not null) watch = new DownloadWatch { Approve = approve, Request = waiting.Request, Id = waiting.Id, Timeout = timeout, Stop = ct };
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
                watch.Home = tab;
                watch.Until = DateTime.UtcNow + LateDownload;
                _ = ExpireAsync(watch);
                var page = watch.Popups.LastOrDefault(browserTabs.Contains)?.Web.CoreWebView2 ?? core;
                var other = watch.Stopped.Count == 0 ? "" : $" The site offered {string.Join(", ", watch.Stopped)}, which is not the file asked for, so it was stopped.";
                return page != core || page.Source != before
                    ? $"No file yet: the click opened another page, {page.DocumentTitle} at {page.Source}.{other} Call browser_elements and then browser_download with the ref of the button that downloads (for example \"Slow download\"). A countdown on the page is fine; browser_download waits for it."
                    : $"Error: no download started within {DownloadStart.TotalSeconds:0} seconds. The page is {page.DocumentTitle} at {page.Source}.{other} It may need another click or a sign-in. If the site is only slow, the same browser_download call waits for the file without clicking twice.";
            }
            if (watch == waiting)
            {
                // The file was asked for by the earlier call. What this call says about it counts as well. It was saved under the earlier
                // request, so a mismatch is reported and the file left where it is: a later request never deletes an earlier one's file.
                var arrived = await watch.Result.Task;
                if (!arrived.StartsWith("{", StringComparison.Ordinal)) return arrived;
                var got = JsonDocument.Parse(arrived).RootElement;
                var path = got.Str("saved")!;
                if (NameFits(Path.GetFileName(path), name) && (string.IsNullOrWhiteSpace(sha256) || sha256.Trim().Equals(got.Str("sha256"), StringComparison.OrdinalIgnoreCase))) return arrived;
                return $"Error: the file that arrived, {Path.GetFileName(path)} with SHA-256 {got.Str("sha256")}, is not the one asked for. The earlier request saved it at {path}; it is left there and does not count as this download.";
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
        if (!watch.Seen.Task.IsCompleted) { Unwatch(watch); superseded.Remove(watch); }
    }
}
