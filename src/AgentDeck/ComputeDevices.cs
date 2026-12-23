using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentDeck;

// Kind "ollama" is a plain Ollama server (a rented GPU machine): no AgentDeck manifest, so its inventory comes from /api/tags and Gb is its VRAM.
// Pin is the SHA-256 of a self-signed certificate seen on first contact (Vast.ai rentals); only that certificate is accepted for the node's host.
internal sealed record ComputeNode(string Id, string Name, string Url, string ProtectedKey, bool On = true, string Kind = "agentdeck", double Gb = 0, string Pin = "");
internal sealed record ComputeShare(bool On = false, string[]? Models = null, int ContextTokens = 16384, bool Browser = false, bool Computer = false);
internal sealed record ComputeManifest(int Protocol, string Device, double RamGb, double AvailableRamGb, bool Busy, int ContextTokens, bool Browser, bool Computer, LocalModel[] Models);
internal sealed record ComputeProbe(ComputeNode Node, ComputeManifest? Manifest, string Status, double LatencyMs);

internal static class ComputeDevices
{
    private static IReadOnlyDictionary<string, ComputeNode> nodes = new Dictionary<string, ComputeNode>();
    private static readonly ConcurrentDictionary<string, string> pins = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SocketsHttpHandler Handler = new()
    {
        UseProxy = false, AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (sender, cert, _, errors) => errors == SslPolicyErrors.None ||
            cert is not null && (sender as SslStream)?.TargetHostName is { Length: > 0 } host && pins.TryGetValue(host, out var pin) && pin == Thumbprint(cert) }
    };
    public static void Configure(IEnumerable<ComputeNode> saved)
    {
        nodes = saved.Where(n => n.On).ToDictionary(n => n.Id);
        foreach (var node in nodes.Values.Where(n => n.Pin.Length > 0)) PinCertificate(new Uri(node.Url).Host, node.Pin);
    }
    public static string Thumbprint(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
    public static void PinCertificate(string host, string pin) => pins[host] = pin;

    /// <summary>The SHA-256 of whatever certificate the server shows, valid or not, or null when it does not speak TLS yet. Sends no credentials.</summary>
    public static async Task<string?> FirstCertificateAsync(Uri url, CancellationToken ct)
    {
        string? seen = null;
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, cert, _, _) => { if (cert is not null) seen = Thumbprint(cert); return cert is not null; } } };
        using var client = new HttpClient(handler);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try { using var _ = await client.GetAsync(new Uri(url, "api/tags"), timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { }
        return seen;
    }
    public static Uri Endpoint(string value, bool allowHttp = false)
    {
        if (!Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && (uri.IsLoopback || allowHttp)))
            throw new InvalidOperationException("Use a private HTTPS device URL, or an HTTP loopback tunnel. Credentials belong in the pairing-key field.");
        return uri;
    }
    internal static HttpClient Client(ComputeNode node)
    {
        // Keep the exact certificate bound to this rental, even on shared IP addresses.
        var transport = node.Pin.Length == 0 ? new HttpClient(Handler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && Thumbprint(cert) == node.Pin });
        var client = transport;
        client.BaseAddress = Endpoint(node.Url, node.Kind == "ollama");
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Connectors.Unprotect(node.ProtectedKey));
        return client;
    }
    internal static HttpClient? Client(LocalModel model) => model.Source == "local" ? null
        : nodes.TryGetValue(model.Source, out var node) && (GoingDark.Turn.ApprovedNode is not { } approved || approved == node) ? Client(node) : throw new InvalidOperationException($"Compute device {model.Device} is disabled or no longer paired. Refresh devices.");

    public static async Task<ComputeProbe> ProbeAsync(ComputeNode node, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var client = Client(node);
            if (node.Kind == "ollama") return new(node, await OllamaManifestAsync(client, node, ct), "Rented · ready", clock.Elapsed.TotalMilliseconds);
            using var response = await client.GetAsync("agentdeck/node", ct);
            if (!response.IsSuccessStatusCode) return new(node, null, response.StatusCode == System.Net.HttpStatusCode.Unauthorized ? "Pairing key rejected or revoked" : $"Device refused ({(int)response.StatusCode}); use its Tailscale Serve URL", clock.Elapsed.TotalMilliseconds);
            var manifest = await response.Content.ReadFromJsonAsync<ComputeManifest>(ct) ?? throw new InvalidOperationException("No device manifest returned.");
            if (manifest is not { Protocol: 1, Models: { Length: <= 128 }, ContextTokens: >= 2048 and <= 65536 } || manifest.RamGb < 0 || manifest.AvailableRamGb < 0 ||
                manifest.Models.Any(m => m is null || string.IsNullOrWhiteSpace(m.Name) || m.Name.Length > 180 || m.Name.Any(char.IsControl) || m.Capabilities is not { Length: <= 32 } || m.Bytes < 0 || m.ContextTokens < 0))
                throw new InvalidOperationException("Unsupported or invalid device inventory.");
            return new(node, manifest, manifest.Busy ? "Busy" : $"Ready · {manifest.Models.Length} models", clock.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException)
        { return new(node, null, ex is OperationCanceledException ? "Offline or timed out" : TextSafety.Clean(ex.Message)[..Math.Min(160, TextSafety.Clean(ex.Message).Length)], clock.Elapsed.TotalMilliseconds); }
    }
    // Keep the existing 20% reserve and 1.5 GiB for runtime/context. Rentals report
    // installed VRAM in Gb. Paired AgentDeck hosts report free system RAM instead.
    internal static double RequiredGb(long bytes) => bytes > 0 ? (bytes / 1073741824d + 1.5) / 0.8 : 0;
    private static bool Fits(ComputeNode node, ComputeManifest manifest, LocalModel model)
    {
        if (node.Kind != "ollama")
            return model.Loaded || model.Bytes == 0 || RequiredGb(model.Bytes) <= manifest.AvailableRamGb;
        // A model resident on a rental may be partly on CPU. Require a known fit before routing.
        var capacity = Math.Min(node.Gb, manifest.AvailableRamGb);
        return model.Bytes > 0 && double.IsFinite(capacity) && RequiredGb(model.Bytes) <= capacity;
    }

    public static LocalModel[] Models(IEnumerable<ComputeProbe> probes) => probes.Where(p => p.Node.On && p.Manifest is { Busy: false }).SelectMany(p => p.Manifest!.Models
        .Where(m => Fits(p.Node, p.Manifest, m))
        .Select(m => m with { Source = p.Node.Id, Device = p.Node.Name, ContextTokens = Math.Min(m.ContextTokens == 0 ? p.Manifest.ContextTokens : m.ContextTokens, p.Manifest.ContextTokens), LatencyMs = p.LatencyMs })).ToArray();

    private static async Task<ComputeManifest> OllamaManifestAsync(HttpClient client, ComputeNode node, CancellationToken ct)
    {
        var tags = await client.GetFromJsonAsync<JsonElement>("api/tags", ct);
        if (tags.Get("models").ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Expected an Ollama model list.");
        var models = new List<LocalModel>();
        foreach (var model in tags.Get("models").Items().Take(32))
        {
            if (model.Str("name") is not { Length: > 0 and <= 180 } name) continue;
            if (model.Get("size") is not { ValueKind: JsonValueKind.Number } size || !size.TryGetInt64(out var bytes) ||
                bytes <= 0 || !double.IsFinite(node.Gb) || RequiredGb(bytes) > node.Gb) continue;
            using var shown = await client.PostAsJsonAsync("api/show", new { model = name }, ct);
            var capabilities = shown.IsSuccessStatusCode ? (await shown.Content.ReadFromJsonAsync<JsonElement>(ct)).Get("capabilities").Items().Select(c => c.GetString() ?? "").Where(c => c.Length > 0).Take(32).ToArray() : ["completion"];
            models.Add(new LocalModel(name, capabilities, Bytes: bytes,
                Parameters: LocalServers.Size(model.Get("details").Str("parameter_size") ?? name)) { Digest = model.Str("digest") });
        }
        return new ComputeManifest(1, node.Name, node.Gb, node.Gb, false, 65536, false, false, models.ToArray()); // 64K, the ceiling local models get too
    }
}
