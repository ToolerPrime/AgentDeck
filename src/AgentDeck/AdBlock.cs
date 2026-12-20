using System.IO;
using System.IO.Compression;
using System.Net.Http;
using Microsoft.Web.WebView2.Core;

namespace AgentDeck;

// Real ad and tracker blocking for the in-app browser: uBlock Origin, which Strict tracking prevention alone cannot do (cosmetic ads, YouTube).
// Downloaded once from the official release into the app's data folder and loaded as an unpacked extension; uBO refreshes its own lists at runtime.
// shortcut: uBO ships Manifest V2; if a future WebView2 runtime drops V2, the load fails and browsing continues without the blocker. Bump to a V3 build then.
internal static class AdBlock
{
    const string Version = "1.77.4";
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "extensions");
    static Task<string?>? install;

    // The unpacked extension folder, downloading it once if missing; null if the download or extract fails.
    static Task<string?> PathAsync() => install ??= InstallAsync();

    static async Task<string?> InstallAsync()
    {
        try
        {
            var dir = Path.Combine(Root, "ublock-" + Version);
            var manifest = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "manifest.json", SearchOption.AllDirectories).FirstOrDefault() : null;
            if (manifest is null)
            {
                Directory.CreateDirectory(dir);
                var zip = Path.Combine(dir, "ublock.zip");
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) })
                await using (var s = await http.GetStreamAsync($"https://github.com/gorhill/uBlock/releases/download/{Version}/uBlock0_{Version}.chromium.zip"))
                await using (var f = File.Create(zip)) await s.CopyToAsync(f);
                ZipFile.ExtractToDirectory(zip, dir, overwriteFiles: true);
                File.Delete(zip);
                manifest = Directory.EnumerateFiles(dir, "manifest.json", SearchOption.AllDirectories).FirstOrDefault();
            }
            return manifest is null ? null : Path.GetDirectoryName(manifest);
        }
        catch (Exception) { return null; }
    }

    // Loads uBlock Origin into the browser profile once. Safe to call on every tab: the profile keeps a single copy.
    public static async Task EnsureAsync(CoreWebView2 core)
    {
        if (core.Profile is not { } profile || await PathAsync() is not { } path) return;
        var loaded = await profile.GetBrowserExtensionsAsync();
        if (!loaded.Any(e => e.Name.Contains("uBlock", StringComparison.OrdinalIgnoreCase)))
            await profile.AddBrowserExtensionAsync(path);
    }
}
