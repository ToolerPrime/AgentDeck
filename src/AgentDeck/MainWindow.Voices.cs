using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using KokoroSharp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AgentDeck;

// Jarvis's big voices: Fish Audio (S1-mini, S2 Pro) and Higgs Audio v2, each in its own Python under runtimes\voice, served on port 7861.
// A PC with a strong graphics card runs the server; others point at it over Tailscale (never a public port). Kokoro stays the fallback.
internal sealed record VoiceEngine(string Id, string Name, string Note);

public partial class MainWindow
{
    internal static readonly VoiceEngine[] VoiceEngines =
    [
        new("kokoro", "Kokoro (built in)", "Runs on any PC with no setup."),
        new("fish-s1-mini", "Fish Audio S1-mini", "0.5B. Needs about 4 GB of graphics memory and a free Hugging Face read token saved as HF_TOKEN under API keys, after you accept the model's license on huggingface.co/fishaudio/s1-mini. Downloads about 4 GB."),
        new("fish-s2-pro", "Fish Audio S2 Pro", "4B, the most natural Fish voice. Needs a 16 GB+ graphics card. Downloads about 15 GB."),
        new("higgs-v2", "Higgs Audio v2", "3B, very expressive. Needs a 12 GB+ graphics card. Downloads about 14 GB."),
        new("pocket-jarvis", "Pocket (Jarvis cloned voice)", "0.6B. The actual cloned Jarvis voice from Jarvis V5. Runs on CPU or any graphics card. Downloads about 220 MB."),
    ];
    private const int VoicePort = 7861;
    private string VoiceRoot => Path.Combine(data, "runtimes", "voice");
    internal bool VoiceInstalled(string engine) => File.Exists(Path.Combine(VoiceRoot, engine + ".ready"));
    private static Process? voiceServer;
    private static string? voiceServerEngine;
    private DateTime voiceDownUntil;
    private static DateTime voiceStarted;
    private static readonly HttpClient voiceHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>The voice server this PC talks to: the one typed in Settings, else the one AgentDeck runs here.</summary>
    private string VoiceServerUrl => settings.JarvisServer.Trim() is { Length: > 0 } url ? url.TrimEnd('/') : $"http://{(GoingDark.Effective(settings).JarvisShare ? TailscaleAddress() ?? "127.0.0.1" : "127.0.0.1")}:{VoicePort}";

    /// <summary>This PC's Tailscale address (100.64.0.0/10), so a shared server is reachable from the tailnet and nowhere else.</summary>
    internal static string? TailscaleAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [100, var b, _, _] && b is >= 64 and < 128)?.ToString();

    /// <summary>Starts (or restarts) the local voice server when an installed big voice is picked and no other server is named.</summary>
    internal void ApplyVoiceServer()
    {
        var engine = settings.JarvisEngine;
        voiceDownUntil = default; // a changed setting gets a fresh try
        var share = GoingDark.Effective(settings).JarvisShare; // Going Dark keeps the voice server off the tailnet
        var wanted = engine != "kokoro" && settings.JarvisServer.Trim().Length == 0 && VoiceInstalled(engine) && (settings.Jarvis || share);
        var host = share ? TailscaleAddress() ?? "127.0.0.1" : "127.0.0.1";
        if (voiceServer is { HasExited: false } && (!wanted || voiceServerEngine != engine + "@" + host)) StopVoiceServer();
        if (!wanted || voiceServer is { HasExited: false }) return;
        var python = Path.Combine(VoiceRoot, engine + "-python", "Scripts", "python.exe");
        var checkpoints = Path.Combine(VoiceRoot, "checkpoints");
        var gpu = File.ReadAllText(Path.Combine(VoiceRoot, engine + ".ready")).Trim();
        var listen = $"{host}:{VoicePort}";
        string[] args = engine == "higgs-v2"
            ? [Path.Combine(AppContext.BaseDirectory, "Voice", "higgs_server.py"), "--checkpoints", checkpoints, "--listen", listen]
            : engine == "pocket-jarvis"
            ? [Path.Combine(AppContext.BaseDirectory, "Voice", "pocket_server.py"), "--checkpoints", Path.Combine(checkpoints, "pocket"),
               "--voices", Path.Combine(AppContext.BaseDirectory, "Voice", "voices"), "--listen", listen]
            : ["tools/api_server.py", "--listen", listen, "--llama-checkpoint-path", Path.Combine(checkpoints, engine[5..]),
               "--decoder-checkpoint-path", Path.Combine(checkpoints, engine[5..], "codec.pth"), "--decoder-config-name", "modded_dac_vq", .. gpu == "cpu" ? new[] { "--device", "cpu" } : []];
        // Pocket ships its server as an absolute path and keeps no source tree, so it runs from the voice root.
        var workdir = engine == "pocket-jarvis" ? VoiceRoot : Path.Combine(VoiceRoot, engine + "-source");
        var start = new ProcessStartInfo(python) { WorkingDirectory = workdir, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["HF_HUB_OFFLINE"] = "1"; // weights are already on disk; the server never phones home
        // Install keeps Pocket's weights here, so the offline server finds them whatever HF_HOME the PC had at install time.
        if (Directory.Exists(Path.Combine(checkpoints, "hf"))) start.Environment["HF_HOME"] = Path.Combine(checkpoints, "hf");
        try
        {
            voiceServer = ProcessJob.Start(start);
            voiceServerEngine = engine + "@" + host; voiceStarted = DateTime.UtcNow;
            Dispatcher.ShutdownStarted -= OnShutdownStopVoice;
            Dispatcher.ShutdownStarted += OnShutdownStopVoice;
        }
        catch (System.ComponentModel.Win32Exception ex) { ComposerStatus.Text = "Jarvis's voice server didn't start: " + ex.Message; }
    }

    private void OnShutdownStopVoice(object? sender, EventArgs e) => StopVoiceServer();

    private static void StopVoiceServer()
    {
        try { if (voiceServer is { HasExited: false }) voiceServer.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        voiceServer?.Dispose(); voiceServer = null; voiceServerEngine = null;
    }

    /// <summary>Installs a big voice on this PC with Voice\install.ps1 (pinned source, its own Python, the weights).</summary>
    internal async Task InstallVoiceAsync(string engine, Action<string> report, CancellationToken ct)
    {
        Directory.CreateDirectory(VoiceRoot);
        report("Installing " + VoiceEngines.First(v => v.Id == engine).Name + ". This downloads several GB and can take 20 minutes or more.");
        var environment = new Dictionary<string, string> { ["PYTHONUTF8"] = "1" };
        if (Vault.Key("HF_TOKEN") is { } token) environment["HF_TOKEN"] = token;
        using var cli = new ProviderProcess("powershell", VoiceRoot, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(AppContext.BaseDirectory, "Voice", "install.ps1"), "-Destination", VoiceRoot, "-Engine", engine], environment);
        var log = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0) throw await cli.FailureAsync("Voice install", ct);
        report(log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "Installed.");
    }

    /// <summary>The voice is fixed by a short clip: your own clip when one is set (voice cloning), else the chosen Kokoro voice,
    /// so every sentence from Fish or Higgs sounds like the same person.</summary>
    private async Task<(string Audio, string Text)?> VoiceReferenceAsync(string voice)
    {
        if (settings.JarvisClip is { Length: > 0 } clip && settings.JarvisClipText.Trim().Length > 0 && File.Exists(clip))
        {
            var key = clip + "|" + File.GetLastWriteTimeUtc(clip).Ticks;
            if (clipCache?.Key != key)
            {
                var pcm = await Task.Run(() => ClipPcm(clip, 24000));
                using var wav = new MemoryStream();
                using (var writer = new WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(wav), new WaveFormat(24000, 16, 1))) writer.Write(pcm, 0, pcm.Length);
                clipCache = (key, Convert.ToBase64String(wav.ToArray()));
            }
            return (clipCache.Value.Audio, settings.JarvisClipText.Trim());
        }
        const string text = "Good evening. All systems are online and running smoothly. What shall we work on today?";
        var path = Path.Combine(VoiceRoot, "reference-" + voice + ".wav");
        if (!File.Exists(path))
        {
            if (await LoadVoiceAsync(null) is not { } model) return null;
            byte[] pcm;
            try { pcm = await model.SynthesizeAsync(text, KokoroVoiceManager.GetVoice(voice)); }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return null; } // the voice files are not downloaded yet
            Directory.CreateDirectory(VoiceRoot);
            using var file = new WaveFileWriter(path, new WaveFormat(24000, 16, 1));
            file.Write(pcm, 0, pcm.Length);
        }
        return (Convert.ToBase64String(await File.ReadAllBytesAsync(path)), text);
    }

    /// <summary>One sentence from the voice server, as 24 kHz 16-bit mono PCM like Kokoro. Null when the server can't be reached.</summary>
    internal async Task<byte[]?> ServerVoiceAsync(string sentence, string voice)
    {
        if (settings.JarvisEngine == "kokoro" || DateTime.UtcNow < voiceDownUntil) return null;
        try
        {
            // A server AgentDeck just started is still loading its model: wait for it (up to 20 s) rather than answer in Kokoro.
            for (var i = 0; i < 40 && voiceServer is { HasExited: false } && DateTime.UtcNow - voiceStarted < TimeSpan.FromSeconds(60); i++)
            {
                try { using var health = await voiceHttp.GetAsync(VoiceServerUrl + "/v1/health"); if (health.IsSuccessStatusCode) break; } catch (HttpRequestException) { }
                await Task.Delay(500);
            }
            var reference = settings.JarvisEngine == "pocket-jarvis" ? null : await VoiceReferenceAsync(voice); // Pocket speaks its saved clone; a reference clip would be ignored
            var body = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["text"] = sentence, ["format"] = "wav", ["use_memory_cache"] = "on",
                ["references"] = reference is { } r ? new[] { new { audio = r.Audio, text = r.Text } } : Array.Empty<object>(),
            });
            using var reply = await voiceHttp.PostAsync(VoiceServerUrl + "/v1/tts", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            return ToKokoroPcm(await reply.Content.ReadAsByteArrayAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or FormatException or IOException)
        {
            voiceDownUntil = DateTime.UtcNow.AddMinutes(1); // a dead server costs one try a minute, not one per sentence
            _ = Dispatcher.BeginInvoke(() => ComposerStatus.Text = $"Jarvis's {VoiceEngines.FirstOrDefault(v => v.Id == settings.JarvisEngine)?.Name} voice server isn't answering at {VoiceServerUrl}, so he's using Kokoro.");
            return null;
        }
    }

    private static (string Key, string Audio)? clipCache;

    /// <summary>A voice clip (wav, mp3, m4a, flac) as 16-bit mono PCM at the given rate, first 30 seconds only: cloning needs 10 to 30.</summary>
    internal static byte[] ClipPcm(string path, int rate)
    {
        using var reader = new MediaFoundationReader(path);
        var samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = samples.ToMono();
        if (samples.WaveFormat.SampleRate != rate) samples = new WdlResamplingSampleProvider(samples, rate);
        var pcm16 = samples.Take(TimeSpan.FromSeconds(30)).ToWaveProvider16();
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        for (int read; (read = pcm16.Read(buffer, 0, buffer.Length)) > 0;) output.Write(buffer, 0, read);
        return output.ToArray();
    }

    internal static byte[] ToKokoroPcm(byte[] wav)
    {
        using var reader = new WaveFileReader(new MemoryStream(wav));
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = samples.ToMono();
        if (samples.WaveFormat.SampleRate != 24000) samples = new WdlResamplingSampleProvider(samples, 24000);
        var pcm16 = samples.ToWaveProvider16();
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        for (int read; (read = pcm16.Read(buffer, 0, buffer.Length)) > 0;) output.Write(buffer, 0, read);
        return output.ToArray();
    }
}
