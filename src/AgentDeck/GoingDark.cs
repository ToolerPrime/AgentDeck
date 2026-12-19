using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Going Dark: one switch that keeps work on this PC (local uncensored models, no capture, sync or cloud), shows hidden chats,
/// sends the AgentDeck browser through Tor and starts the user's VPN. It never relaxes the minors stop and never bypasses bot checks.</summary>
internal static partial class GoingDark
{
    internal const string Summary = "Going Dark: local uncensored models only, hidden chats shown, browser through Tor, VPN enforced.";
    internal const string Guidance = "Not done for you (set these yourself if you want them): DNS over HTTPS in Windows or the router, random Wi-Fi hardware addresses, " +
        "BitLocker, and a WireGuard tunnel with AllowedIPs = 0.0.0.0/0 for a system-wide kill switch. AgentDeck's own kill switch only stops AgentDeck's network tools.";
    internal const string Theme = "GitHub Dark";
    internal const int TorBrowserPort = 9150, TorDaemonPort = 9050;
    internal static readonly string[] VpnClients = ["proton", "nord", "mullvad", "windscribe", "wireguard"];

    /// <summary>Settings with Going Dark applied: a working copy, so turning it off restores every choice.</summary>
    internal static Settings Effective(Settings s) => s.GoingDark ? s with { CaptureChats = false, BrainSearch = false, JarvisShare = false } : s;

    /// <summary>A hidden chat shows only while Going Dark is on.</summary>
    internal static bool Shows(Project p, Settings s) => !p.Hidden || s.GoingDark;

    /// <summary>Chats that may leave the window (capture, sharing, sync, search index): never a hidden one.</summary>
    internal static IEnumerable<Project> Leakable(IEnumerable<Project> chats) => chats.Where(p => !p.Hidden);

    /// <summary>The uncensored local model for this turn: Going Dark or a chat that already switched. Never for a prompt the minors stop matches.</summary>
    internal static bool Uncensored(Settings s, bool chatUncensored, string prompt) => (s.GoingDark || chatUncensored) && !ModelCatalog.Minor().IsMatch(prompt);

    internal static bool LocalOnly(Settings s, bool chatLocalOnly) => s.GoingDark || chatLocalOnly;

    internal static int TorPort(Settings s) => s.TorMode == "daemon" ? TorDaemonPort : TorBrowserPort;

    /// <summary>WebView2 arguments for a Tor browser: SOCKS through loopback, and every DNS lookup refused locally so names resolve inside Tor.</summary>
    internal static string TorArguments(int port) =>
        $"--proxy-server=\"socks5://127.0.0.1:{port}\" --host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"";

    internal static bool BrowserTor(Settings s) => s.GoingDark && s.GoingDarkTor;

    /// <summary>The installed VPN client's launcher and arguments (ArgumentList, never a command string). Null when unknown or not installed.</summary>
    internal static (string File, string[] Args)? VpnLaunch(string client, string conf, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string? First(params string[] paths) => paths.FirstOrDefault(exists);
        return client switch
        {
            "proton" when First(Path.Combine(programs, "Proton", "VPN", "ProtonVPN.Launcher.exe")) is { } p => (p, []),
            "nord" when First(Path.Combine(programs, "NordVPN", "nordvpn.exe"), Path.Combine(programs, "NordVPN", "NordVPN.exe")) is { } p => (p, ["-c"]),
            "mullvad" when First(Path.Combine(programs, "Mullvad VPN", "resources", "mullvad.exe")) is { } p => (p, ["connect"]),
            "windscribe" when First(Path.Combine(programs, "Windscribe", "windscribe-cli.exe")) is { } p => (p, ["connect"]),
            // The .conf path is passed through as an argument; its contents are never read or logged.
            "wireguard" when conf.Length > 0 && First(Path.Combine(programs, "WireGuard", "wireguard.exe")) is { } p => (p, ["/installtunnelservice", conf]),
            _ => null
        };
    }

    [GeneratedRegex(@"proton|wireguard|nordlynx|nordvpn|mullvad|windscribe|openvpn|tap-windows", RegexOptions.IgnoreCase)]
    private static partial Regex VpnAdapter();

    /// <summary>True when a VPN tunnel adapter is up (read-only poll; Tailscale does not count, it is a private network, not an exit).</summary>
    internal static bool VpnUp(IEnumerable<(string Name, string Description, bool Up)> adapters) =>
        adapters.Any(a => a.Up && (VpnAdapter().IsMatch(a.Name) || VpnAdapter().IsMatch(a.Description)) && !a.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase));

    internal static bool VpnUp() => VpnUp(NetworkInterface.GetAllNetworkInterfaces().Select(n => (n.Name, n.Description, n.OperationalStatus == OperationalStatus.Up)));

    /// <summary>AgentDeck's own kill switch: with Going Dark on and a VPN chosen, its network tools refuse while no VPN adapter is up.</summary>
    internal static string? NetworkRefusal(Settings s, string tool, Func<bool> vpnUp) =>
        s.GoingDark && s.VpnClient.Length > 0 && DeckTools.IsOpenWorld(tool) && tool is not ("image_generate" or "video_generate") && !vpnUp()
            ? $"Going Dark: {tool} is blocked because the VPN is not connected. Connect {s.VpnClient} and try again." : null;

    /// <summary>Asks check.torproject.org through the SOCKS port whether traffic leaves through Tor. Null means it could not be checked.</summary>
    internal static async Task<bool?> VerifyTorAsync(int port, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        try
        {
            using var client = new HttpClient(handler ?? new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{port}"), UseProxy = true }) { Timeout = TimeSpan.FromSeconds(45) };
            var json = JsonNode.Parse(await client.GetStringAsync("https://check.torproject.org/api/ip", ct));
            return json?["IsTor"]?.GetValue<bool>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Starts tor.exe from the Tor Expert Bundle the user put in TorDir (loopback SOCKS only). Null when it is not there.</summary>
    internal static Process? StartTor(string dir)
    {
        var exe = Path.Combine(dir, "tor", "tor.exe") is var nested && File.Exists(nested) ? nested : Path.Combine(dir, "tor.exe");
        if (!File.Exists(exe)) return null;
        var data = Path.Combine(dir, "data");
        Directory.CreateDirectory(data);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--SocksPort", $"127.0.0.1:{TorDaemonPort}", "--DataDirectory", data, "--ClientOnly", "1" }) start.ArgumentList.Add(arg);
        return Process.Start(start);
    }

    // Tor Expert Bundle 16.0.4, Windows x86_64, from dist.torproject.org; SHA-256 from sha256sums-signed-build.txt (2026-12-19).
    internal static readonly Uri TorBundle = new("https://dist.torproject.org/torbrowser/16.0.4/tor-expert-bundle-windows-x86_64-16.0.4.tar.gz");
    internal const string TorBundleSha256 = "a604c095282582fb7a466a47c945715f0ea148cbe8bbfe71a070970c702dbbd9";
    internal const long TorBundleBytes = 23_887_396;

    /// <summary>Puts tor.exe in dir from the pinned Tor Expert Bundle when it is not there yet. The download is checked against the
    /// pinned SHA-256 before anything is unpacked. Returns false when it was already there.</summary>
    internal static async Task<bool> InstallTorAsync(string dir, Action<string>? progress, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(dir, "tor", "tor.exe")) || File.Exists(Path.Combine(dir, "tor.exe"))) return false;
        var download = await NativeTools.DownloadAsync(TorBundle, Path.Combine(dir, "download"), progress, ct, "tor-expert-bundle.tar.gz", TorBundleSha256, expectedBytes: TorBundleBytes, owner: "going-dark");
        await using (var file = File.OpenRead(download.Path))
            Unpack(new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress), dir);
        File.Delete(download.Path);
        return true;
    }

    /// <summary>Extracts a tar stream into dir: plain files and folders only, and nothing that would land outside dir.</summary>
    internal static void Unpack(Stream tar, string dir)
    {
        var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        using var reader = new System.Formats.Tar.TarReader(tar);
        while (reader.GetNextEntry() is { } entry)
        {
            var target = Path.GetFullPath(Path.Combine(root, entry.Name));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The Tor bundle has a path outside its folder: " + entry.Name);
            if (entry.EntryType == System.Formats.Tar.TarEntryType.Directory) Directory.CreateDirectory(target);
            else if (entry.EntryType is System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
    }

    internal static string DefaultTorDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "tor");
}
