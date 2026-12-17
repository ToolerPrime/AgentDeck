using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

public partial class MainWindow
{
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

    // Finds what to click: a CSS selector, else visible text. Among visible links and buttons the exact text wins, then text that starts
    // with it, then text that contains it as words, so "Download" picks the download button, not the "Download history" link in a menu.
    internal const string ClickScript = "(q=>{let el=null;try{el=document.querySelector(q)}catch{}" +
        "if(!el){const t=q.trim().toLowerCase().replace(/\\s+/g,' ');const esc=t.replace(/[.*+?^${}()|[\\]\\\\]/g,'\\\\$&');" +
        "const seen=x=>{const r=x.getBoundingClientRect();return r.width>0&&r.height>0&&getComputedStyle(x).visibility!=='hidden'};" +
        "const text=x=>(x.innerText||x.value||x.getAttribute('aria-label')||x.title||'').trim().toLowerCase().replace(/\\s+/g,' ');" +
        "const all=[...document.querySelectorAll('a,button,[role=button],input[type=submit],input[type=button]')].filter(seen);" +
        "const menu=x=>x.closest('nav,header,footer,[role=navigation],[role=menu],[role=menubar]')?1:0;all.sort((a,b)=>menu(a)-menu(b));" +
        "el=all.find(x=>text(x)===t)||all.find(x=>text(x).startsWith(t))||all.find(x=>new RegExp('\\\\b'+esc+'\\\\b').test(text(x)))}" +
        "if(!el)return 'none';el.scrollIntoView({block:'center'});el.click();return 'clicked'})";

    // Starts a download in the visible browser tab (by URL or by clicking a link) and reports the saved file only after
    // WebView2 says it completed, with its size and SHA-256 so the caller can verify the artifact.
    internal async Task<string> BrowserDownloadAsync(string? url, string? click, Func<string, Task<bool>> approve, TimeSpan timeout, string? folder = null)
    {
        if (string.IsNullOrWhiteSpace(url) == string.IsNullOrWhiteSpace(click)) return "Error: give either url or click (a CSS selector or the link's visible text).";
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
            if (address is not null) { Log("Agent downloading " + address.AbsoluteUri); core.Navigate(address.AbsoluteUri); }
            else
            {
                Log("Agent clicked to download: " + click);
                var clicked = await core.ExecuteScriptAsync(ClickScript + "(" + JsonSerializer.Serialize(click) + ")");
                if (clicked.Contains("none")) return $"Error: no element matching \"{click}\" on {core.Source}. Use browser_read to find the link.";
            }
            // Wait for the site to start a file: up to 30 seconds (download pages count down first), but a click that only opened the next
            // page ("Manual download" leads to "Slow download") is reported after 10 seconds so the agent clicks on instead of waiting.
            var before = core.Source;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!seen.Task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(30) && !(click is not null && core.Source != before && clock.Elapsed > TimeSpan.FromSeconds(10)))
                await Task.WhenAny(seen.Task, Task.Delay(500));
            if (!seen.Task.IsCompleted)
                return core.Source != before
                    ? $"No file yet: the click opened another page, {core.DocumentTitle} at {core.Source}. Read it and call browser_download again with the button that downloads (for example \"Slow download\"). A countdown on the page is fine; browser_download waits for it."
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
