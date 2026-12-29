using System.IO;
using System.Net;
using System.Net.Http;
using AgentDeck;

/// <summary>Going Dark: one switch forces local-only and the uncensored model everywhere, the minors stop still fires, hidden chats stay out of
/// capture and sync and are sealed on disk, the browser's Tor arguments block DNS leaks, VPN launch uses argument lists, and the kill switch blocks network tools.</summary>
internal static class GoingDarkChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    sealed class Answer(string body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }

    public static async Task RunAsync()
    {
        var off = new Settings();
        var on = off with { GoingDark = true };
        Require(GoingDark.LocalOnly(on, false) && !GoingDark.LocalOnly(off, false) && GoingDark.LocalOnly(off, true), "Going Dark makes every chat local only; off leaves each chat's own choice");
        Require(GoingDark.Uncensored(on, false, "write an explicit scene between two adults") && !GoingDark.Uncensored(off, false, "write an explicit scene between two adults"),
            "Going Dark routes every chat to the uncensored local model");
        Require(!GoingDark.Uncensored(on, false, "explicit story about a 16 year old") && !GoingDark.Uncensored(on, true, "kids") && ModelCatalog.Minor().IsMatch("a 16 year old"),
            "The minors stop still fires with Going Dark on");
        Require(GoingDark.Effective(on) is { CaptureChats: false, BrainSearch: false, JarvisShare: false } && GoingDark.Effective(off with { JarvisShare = true }).JarvisShare && on.CaptureChats,
            "Going Dark turns capture, brain search and voice sharing off in a working copy; the saved choices come back when it is off");

        var hidden = new Project("h", "Hidden", null, "default", Hidden: true);
        var plain = new Project("p", "Plain", null, "default");
        Require(!GoingDark.Shows(hidden, off) && GoingDark.Shows(hidden, on) && GoingDark.Shows(plain, off), "Hidden chats show only in Going Dark");
        Require(GoingDark.Leakable([hidden, plain]).Single() == plain, "Hidden chats are left out of capture, sharing and sync");

        var file = Path.Combine(Path.GetTempPath(), "agentdeck-dark-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var store = new DeckStore(file))
            {
                store.Sealed = key => key == "entries:h";
                store.Save("entries:h", new List<string> { "secret plan" });
                store.Save("entries:p", new List<string> { "open plan" });
                Require(store.Load<List<string>>("entries:h", []).Single() == "secret plan" && store.Load<List<string>>("entries:p", []).Single() == "open plan", "Sealed and plain chats both load back");
                store.Sealed = null;
                Require(store.Load<List<string>>("entries:h", []).Single() == "secret plan", "A sealed chat still opens after it is unhidden (re-saved plain at the next save)");
                store.Save("entries:other", "dpapi:AAAA"); // sealed by another Windows account
            }
            using (var store = new DeckStore(file))
            {
                Require(store.Load<List<string>>("entries:other", []).Count == 0 && store.Unreadable("entries:other") && !store.Unreadable("entries:h"), "A sealed chat this Windows account cannot open reads as empty instead of stopping AgentDeck");
                store.Save("entries:other", new List<string> { "replacement" });
                store.SealAgain("%:other");
                store.Save("routine-history:r", new List<string> { "old result" }); // plain, as an earlier version left it
                store.Settle();
                store.Sealed = key => key == "routine-history:r";
                store.SealAgain("%:r");
                Require(store.Load<List<string>>("routine-history:r", []).Single() == "old result", "A value that is sealed later still loads");
            }
            var raw = File.ReadAllText(file + (File.Exists(file + "-wal") ? "-wal" : ""), System.Text.Encoding.Latin1) + File.ReadAllText(file, System.Text.Encoding.Latin1);
            Require(!raw.Contains("secret plan") && raw.Contains("open plan"), "A hidden chat's messages are DPAPI-sealed on disk, not plain text");
            Require(!raw.Contains("old result"), "A value that is sealed later leaves no readable copy in the file");
            Require(raw.Contains("dpapi:AAAA") && !raw.Contains("replacement"), "A sealed chat that cannot be opened is never overwritten");
        }
        finally { foreach (var f in new[] { file, file + "-wal", file + "-shm" }) try { File.Delete(f); } catch (IOException) { } }

        var tor = GoingDark.TorArguments(9150);
        Require(tor.Contains("socks5://127.0.0.1:9150") && tor.Contains("MAP * ~NOTFOUND") && GoingDark.TorPort(off with { TorMode = "browser" }) == 9150 && GoingDark.TorPort(off with { TorMode = "daemon" }) == 9050 && GoingDark.TorPort(off, () => true) == 9150 && GoingDark.TorPort(off, () => false) == 9050 && tor.Contains("disable_non_proxied_udp"),
            "Tor browser goes through loopback SOCKS and refuses local DNS (no DNS leak)");
        Require(GoingDark.Address("duckduckgogg42xjoc72x3sjasowoarfbgcmvfimaftt6twagswzczad.onion", true).AbsoluteUri.StartsWith("http://duckduckgogg42")
            && GoingDark.Address("https://example.com/a", true).AbsoluteUri == "https://example.com/a" && GoingDark.Address("example.com", true).Scheme == "https"
            && GoingDark.Address("best vpn", true).Host.EndsWith(".onion") && GoingDark.Address("best vpn", false).Host == "www.google.com"
            && GoingDark.Onion("http://abc.onion/x") && !GoingDark.Onion("onion.example.com") && new Settings().GoingDarkTor && new Settings().TorMode == "auto",
            "Going Dark opens .onion names over http, searches DuckDuckGo's onion, still loads normal sites, and uses Tor by default (Tor Browser or AgentDeck's own tor.exe)");
        Require(GoingDark.TorBypass(on with { GoingDarkTor = true }, "web_search") is { } bypass && bypass.Contains("browser_open") && GoingDark.TorBypass(on with { GoingDarkTor = true }, "browser_open") is null
            && GoingDark.TorBypass(off with { GoingDarkTor = true }, "web_read") is null && GoingDark.TorBypass(on with { GoingDarkTor = false }, "download_file") is null,
            "With the browser on Tor, web_search, web_read and download_file point to the Tor browser instead of leaking the real address");
        Require(GoingDark.BrowserTor(on with { GoingDarkTor = true }) && !GoingDark.BrowserTor(off with { GoingDarkTor = true }), "The Tor browser is used only inside Going Dark");
        Require(await GoingDark.VerifyTorAsync(9150, CancellationToken.None, new Answer("""{"IsTor":true,"IP":"1.2.3.4"}""")) == true
            && await GoingDark.VerifyTorAsync(9150, CancellationToken.None, new Answer("""{"IsTor":false}""")) == false
            && await GoingDark.VerifyTorAsync(9150, CancellationToken.None, new Answer("down", HttpStatusCode.BadGateway)) is null,
            "Tor is claimed only when check.torproject.org says so; no answer means unknown");

        Require(GoingDark.VpnLaunch("proton", "", _ => true) is { File: var p, Args.Length: 0 } && p.EndsWith("ProtonVPN.Launcher.exe"), "Proton VPN starts from its installed launcher");
        Require(GoingDark.VpnLaunch("wireguard", @"C:\vpn\home.conf", _ => true) is { Args: ["/installtunnelservice", @"C:\vpn\home.conf"] } && GoingDark.VpnLaunch("wireguard", "", _ => true) is null,
            "WireGuard gets the tunnel path as one argument (never read); no path, no launch");
        Require(GoingDark.VpnLaunch("proton", "", _ => false) is null && GoingDark.VpnLaunch("other", "", _ => true) is null, "A VPN that is not installed or not supported is not launched");
        Require(GoingDark.VpnUp([("ProtonVPN", "ProtonVPN Tunnel", true)]) && !GoingDark.VpnUp([("Tailscale", "Tailscale Tunnel", true), ("Ethernet", "Realtek", true)]) && !GoingDark.VpnUp([("ProtonVPN", "WireGuard Tunnel", false)]),
            "A VPN counts only when its adapter is up; Tailscale is not a VPN exit");

        var dark = on with { VpnClient = "proton" };
        Require(GoingDark.NetworkRefusal(dark, "web_search", () => false) is { } r && r.Contains("VPN") && GoingDark.NetworkRefusal(dark, "web_search", () => true) is null,
            "Kill switch: network tools are refused while the VPN is down, allowed once it is up");
        Require(GoingDark.NetworkRefusal(dark, "image_generate", () => false) is null && GoingDark.NetworkRefusal(dark, "file_read", () => false) is null
            && GoingDark.NetworkRefusal(off with { VpnClient = "proton" }, "web_search", () => false) is null, "Local tools and Going Dark off are not blocked");

        // Tor download: pinned to dist.torproject.org with a SHA-256, and unpacking never writes outside the tor folder.
        Require(GoingDark.TorBundle is { Scheme: "https", Host: "dist.torproject.org" } && System.Text.RegularExpressions.Regex.IsMatch(GoingDark.TorBundleSha256, "^[0-9a-f]{64}$") && GoingDark.TorBundleBytes > 1_000_000,
            "The Tor Expert Bundle download is pinned: https from dist.torproject.org with its SHA-256 and length");
        var torDir = Path.Combine(Path.GetTempPath(), "agentdeck-tor-" + Guid.NewGuid().ToString("N"));
        static MemoryStream Tar(string name)
        {
            var tar = new MemoryStream();
            using (var writer = new System.Formats.Tar.TarWriter(tar, leaveOpen: true))
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name) { DataStream = new MemoryStream("MZ"u8.ToArray()) });
            tar.Position = 0; return tar;
        }
        GoingDark.Unpack(Tar("tor/tor.exe"), torDir);
        Require(File.Exists(Path.Combine(torDir, "tor", "tor.exe")), "The bundle's tor/tor.exe is unpacked where StartTor looks for it");
        var escaped = false;
        try { GoingDark.Unpack(Tar("../escape.exe"), torDir); } catch (InvalidDataException) { escaped = !File.Exists(Path.Combine(Path.GetDirectoryName(torDir)!, "escape.exe")); }
        Require(escaped, "An archive path that climbs out of the tor folder is refused and nothing is written outside it");
        Require(!await GoingDark.InstallTorAsync(torDir, null, CancellationToken.None), "With tor.exe already there, nothing is downloaded");
        Directory.Delete(torDir, true);

        foreach (var name in new[] { "GoingDark", "VpnClient", "WireguardConf", "TelemetryOff" })
            Require(MainWindow.ChangeSetting(off, name, "true", null).Error is not null && !MainWindow.SettingsList(off).Contains(name), $"Agents cannot see or change {name}; only the person flips Going Dark");
    }
}
