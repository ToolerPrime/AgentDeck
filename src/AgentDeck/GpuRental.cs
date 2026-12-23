using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal sealed record GpuOffer(string Provider, string Id, string Gpu, double VramGb, double PerHour, string Note, string Location = "")
{
    public override string ToString() => $"{Gpu} · {VramGb:0} GB VRAM · ${PerHour:0.00}/hr · {Provider}{(Note.Length > 0 ? " · " + Note : "")}";
}
internal sealed record RentedGpu(string Provider, string Id, string NodeId, string Gpu, double PerHour, DateTimeOffset Started, string Url = "", string ProtectedToken = "", double VramGb = 0);
internal sealed record VastInstance(string Id, string Gpu, double VramGb, string Location, string Status, double PerHour, string? Url, double? Utilization = null, int SshPort = 0, string? ProxyHost = null, int ProxyPort = 0);

// Rent a GPU machine that runs Ollama, with the user's own RunPod or Vast.ai key. Billing runs until Stop; AgentDeck never holds money.
// RunPod: stock Ollama behind RunPod's HTTPS proxy with an unguessable pod id. Vast.ai: Vast's own Ollama image, whose Caddy proxy requires
// a per-rental bearer token and serves HTTPS with a self-signed certificate; AgentDeck pins that certificate on first contact.
internal static class GpuRental
{
    public const string Image = "ollama/ollama";
    // Vast.ai maintains this image (Ollama + Caddy auth proxy). Pinned to a tag so a Vast change cannot silently drop the auth layer.
    public const string VastImage = "vastai/openwebui:v0.14.0";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<JsonNode?> Send(HttpMethod method, string url, string key, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(40));
        using var response = await Http.SendAsync(request, timeout.Token);
        var text = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode) { var clean = TextSafety.Clean(text); throw new InvalidOperationException($"{new Uri(url).Host} refused ({(int)response.StatusCode}): {clean[..Math.Min(200, clean.Length)]}", new HttpRequestException(null, null, response.StatusCode)); }
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        if (json is JsonObject obj && obj["success"]?.ToString() == "false") throw new InvalidOperationException("Provider request failed: " + TextSafety.Clean((obj["msg"] ?? obj["error"])?.ToString() ?? "unknown error"));
        if (json?["errors"] is JsonArray { Count: > 0 } errors) throw new InvalidOperationException("RunPod: " + TextSafety.Clean(errors[0]?["message"]?.ToString() ?? "error"));
        return json;
    }

    /// <summary>True for a failed call that says nothing about the machine: network, timeout, rate limit or a provider server error.</summary>
    internal static bool Transient(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        (ex is HttpRequestException or OperationCanceledException or JsonException ||
         ex.InnerException is HttpRequestException { StatusCode: { } code } && ((int)code == 429 || (int)code >= 500));

    private static Task<JsonNode?> RunPod(string key, string query, CancellationToken ct) => Send(HttpMethod.Post, "https://api.runpod.io/graphql", key, new { query }, ct);

    public static async Task<GpuOffer[]> OffersAsync(string provider, string key, double minVramGb, CancellationToken ct, string gpuSearch = "", bool usOnly = false)
    {
        if (provider == "RunPod")
        {
            if (usOnly) throw new InvalidOperationException("US-only search is supported for Vast.ai, not RunPod’s GPU-type price list.");
            var data = await RunPod(key, "query { gpuTypes { id displayName memoryInGb lowestPrice(input: { gpuCount: 1 }) { uninterruptablePrice stockStatus } } }", ct);
            return (data?["data"]?["gpuTypes"] as JsonArray ?? new JsonArray()).Select(g => (g, price: g?["lowestPrice"]?["uninterruptablePrice"]?.GetValue<double?>() ?? 0, stock: g?["lowestPrice"]?["stockStatus"]?.ToString()))
                .Where(x => x.price > 0 && x.stock is { Length: > 0 } and not "None" && (x.g?["memoryInGb"]?.GetValue<double>() ?? 0) >= minVramGb)
                .Select(x => new GpuOffer("RunPod", x.g!["id"]!.ToString(), x.g["displayName"]?.ToString() ?? x.g["id"]!.ToString(), x.g["memoryInGb"]!.GetValue<double>(), x.price, x.stock + " stock · HTTPS"))
                .Where(o => MatchesGpu(o.Gpu, gpuSearch)).OrderBy(o => o.PerHour).Take(100).ToArray();
        }
        var offers = await Send(HttpMethod.Post, "https://console.vast.ai/api/v0/bundles/", key, VastOfferQuery(minVramGb, gpuSearch, usOnly), ct);
        if (offers?["offers"] is not JsonArray rows) throw new InvalidOperationException("Vast.ai returned an invalid offers response.");
        return rows.OfType<JsonObject>().Where(o => o["id"] is not null).Select(o => new GpuOffer("Vast.ai", o["id"]!.ToString(), o["gpu_name"]?.ToString() ?? "GPU",
            (o["gpu_ram"]?.GetValue<double>() ?? 0) / 1024, o["dph_total"]?.GetValue<double>() ?? 0, (o["geolocation"]?.ToString() ?? "Unknown location") + " · HTTPS + password", o["geolocation"]?.ToString() ?? ""))
            .Where(o => (!usOnly || IsUs(o.Location)) && MatchesGpu(o.Gpu, gpuSearch) && double.IsFinite(o.PerHour) && o.PerHour > 0 && o.VramGb >= minVramGb).OrderBy(o => o.PerHour).ToArray();
    }

    internal static bool IsUs(string location) => location.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) || location.Trim().EndsWith(", US", StringComparison.OrdinalIgnoreCase);
    internal static bool MatchesGpu(string name, string search) => name.Replace('_', ' ').Contains(search.Trim().Replace('_', ' '), StringComparison.OrdinalIgnoreCase);
    internal static Dictionary<string, object> VastOfferQuery(double minVramGb, string gpuSearch, bool usOnly)
    {
        var query = new Dictionary<string, object>
        {
            ["verified"] = new { eq = true }, ["rentable"] = new { eq = true }, ["num_gpus"] = new { eq = 1 }, ["direct_port_count"] = new { gte = 1 }, ["cuda_max_good"] = new { gte = 12.4 },
            ["gpu_ram"] = new { gte = minVramGb * 1024 }, ["order"] = new[] { new[] { "dph_total", "asc" } }, ["type"] = "ondemand", ["limit"] = 100
        };
        if (usOnly) query["geolocation"] = new { @in = new[] { "US" } };
        if (gpuSearch.Trim().Length > 0) query["gpu_name"] = new { eq = gpuSearch.Trim().Replace(' ', '_') };
        return query;
    }

    public static async Task<VastInstance[]> InstancesAsync(string key, CancellationToken ct) => ParseInstances(await Send(HttpMethod.Get, "https://console.vast.ai/api/v1/instances/?owner=me", key, null, ct));
    internal static VastInstance[] Unpaired(IEnumerable<VastInstance> instances, IEnumerable<ComputeNode> nodes, IEnumerable<RentedGpu> rentals) =>
        instances.Where(x => x.Status == "running" &&
            !nodes.Any(n => n.On && n.Id == "vast-existing-" + x.Id) &&
            !rentals.Any(r => r.Provider == "Vast.ai" && r.Id == x.Id)).ToArray();

    internal static VastInstance[] ParseInstances(JsonNode? data)
    {
        if (data?["instances"] is not JsonArray rows) throw new InvalidOperationException("Vast.ai returned an invalid instance list; check the provider dashboard for running rentals.");
        return rows.OfType<JsonObject>().Where(x => x["id"] is not null).Select(x =>
        {
            string? url = null;
            var port = (x["ports"] as JsonObject)?["11434/tcp"] as JsonArray;
            if (System.Net.IPAddress.TryParse(x["public_ipaddr"]?.ToString(), out var ip) && int.TryParse(port?.FirstOrDefault()?["HostPort"]?.ToString(), out var number) && number is > 0 and <= 65535)
                url = new UriBuilder("https", ip.ToString(), number).Uri.AbsoluteUri;
            var direct = ((x["ports"] as JsonObject)?["22/tcp"] as JsonArray)?.FirstOrDefault()?["HostPort"]?.ToString();
            int.TryParse(direct, out var ssh);
            int.TryParse(x["ssh_port"]?.ToString(), out var proxy);
            return new VastInstance(x["id"]!.ToString(), x["gpu_name"]?.ToString() ?? "GPU", (x["gpu_ram"]?.GetValue<double>() ?? 0) / 1024, x["geolocation"]?.ToString() ?? "Unknown location", x["actual_status"]?.ToString() ?? "unknown", x["dph_total"]?.GetValue<double>() ?? 0, url, x["gpu_util"] is JsonValue val && val.TryGetValue<double>(out var u) && u is >= 0 and <= 100 ? u : null, ssh, x["ssh_host"]?.ToString(), proxy);
        }).ToArray();
    }

    // Imported rentals stay externally managed: never terminate them with AgentDeck’s idle timer.
    internal static async Task PauseExistingAsync(string id, string key, CancellationToken ct)
    {
        if (id.Length == 0 || !id.All(char.IsAsciiDigit)) throw new InvalidOperationException("Invalid instance ID.");
        var reply = await Send(HttpMethod.Put, "https://console.vast.ai/api/v0/instances/" + id, key, new { state = "stopped" }, ct);
        if (reply?["success"]?.GetValue<bool>() != true) throw new InvalidOperationException("Stop not acknowledged.");
    }

    public static async Task<ComputeNode> ConnectExistingAsync(VastInstance instance, string token, string? fingerprint, CancellationToken ct)
    {
        if (instance.Status != "running" || instance.Url is null || !double.IsFinite(instance.VramGb) || instance.VramGb <= 0 || token.Length < 16)
            throw new InvalidOperationException("The instance must be running with known VRAM, an exposed HTTPS Ollama port and its own API token.");
        var uri = ComputeDevices.Endpoint(instance.Url);
        // Never send credentials to an unverified certificate. A self-signed endpoint needs the user-supplied SHA-256 fingerprint.
        var pin = fingerprint?.Replace(":", "").Trim().ToUpperInvariant() ?? "";
        if (pin.Length > 0 && (pin.Length != 64 || pin.Any(c => !Uri.IsHexDigit(c)))) throw new InvalidOperationException("Enter the server certificate SHA-256 fingerprint (64 hexadecimal characters).");
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        if (pin.Length > 0) handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null && ComputeDevices.Thumbprint(cert) == pin;
        using var test = new HttpClient(handler) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(10) };
        using var denied = await test.GetAsync("api/tags", ct);
        if (denied.StatusCode is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)) throw new InvalidOperationException("Ollama must reject requests without a token. Configure an authenticated HTTPS proxy first.");
        test.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var accepted = await test.GetAsync("api/tags", ct); accepted.EnsureSuccessStatusCode();
        var node = new ComputeNode("vast-existing-" + instance.Id, $"{instance.Gpu} (Vast.ai #{instance.Id})", uri.AbsoluteUri, Connectors.Protect(token), true, "ollama", instance.VramGb, pin);
        if (pin.Length > 0) ComputeDevices.PinCertificate(uri.Host, pin);
        var probe = await ComputeDevices.ProbeAsync(node, ct);
        if (probe.Manifest is null) throw new InvalidOperationException("Could not read Ollama inventory. " + probe.Status);
        return node;
    }

    /// <summary>The account's remaining credit in USD, for the usage panel.</summary>
    public static async Task<double?> BalanceAsync(string provider, string key, CancellationToken ct)
    {
        if (provider == "RunPod")
            return (await RunPod(key, "query { myself { clientBalance } }", ct))?["data"]?["myself"]?["clientBalance"]?.GetValue<double?>();
        return (await Send(HttpMethod.Get, "https://console.vast.ai/api/v0/users/current/", key, null, ct))?["credit"]?.GetValue<double?>();
    }

    /// <summary>Starts the machine and returns its id. Billing starts now. Vast.ai machines only answer requests that carry <paramref name="token"/>.</summary>
    public static async Task<string> LaunchAsync(GpuOffer offer, string key, string token, CancellationToken ct)
    {
        var label = "agentdeck-ollama-" + Guid.NewGuid().ToString("N")[..8];
        try { return await CreateAsync(offer, key, token, label, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or JsonException
            or HttpRequestException { HttpRequestError: not (HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError) })
        {
            // The reply was lost, but the machine may be billing: find it by its label and carry on with it.
            for (var tries = 0; tries < 4; tries++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                try { if (await FindLaunchedAsync(offer.Provider, key, label, ct) is { } id) return id; }
                catch (Exception look) when (!ct.IsCancellationRequested && look is InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException) { }
            }
            throw new InvalidOperationException($"{offer.Provider} did not confirm the rental. A machine named {label} may be running and billing. Check the {offer.Provider} website before renting again.", ex);
        }
    }

    private static async Task<string?> FindLaunchedAsync(string provider, string key, string label, CancellationToken ct) => LaunchedId(provider == "RunPod"
        ? (await RunPod(key, "query { myself { pods { id name } } }", ct))?["data"]?["myself"]?["pods"]
        : (await Send(HttpMethod.Get, "https://console.vast.ai/api/v1/instances/?owner=me", key, null, ct))?["instances"], label);

    internal static string? LaunchedId(JsonNode? machines, string label) => (machines as JsonArray)?.OfType<JsonObject>()
        .FirstOrDefault(x => x["name"]?.ToString() == label || x["label"]?.ToString() == label)?["id"]?.ToString();

    private static async Task<string> CreateAsync(GpuOffer offer, string key, string token, string label, CancellationToken ct)
    {
        if (offer.Provider == "RunPod")
        {
            var data = await RunPod(key, "mutation { podFindAndDeployOnDemand(input: { cloudType: ALL, gpuCount: 1, volumeInGb: 0, containerDiskInGb: 80, minVcpuCount: 2, minMemoryInGb: 15, " +
                $"gpuTypeId: {JsonSerializer.Serialize(offer.Id)}, name: \"{label}\", imageName: \"{Image}\", ports: \"11434/http\", env: [{{ key: \"OLLAMA_HOST\", value: \"0.0.0.0\" }}] }}) {{ id }} }}", ct);
            return data?["data"]?["podFindAndDeployOnDemand"]?["id"]?.ToString() ?? throw new InvalidOperationException("RunPod has no machine of that type free right now. Pick another.");
        }
        var made = await Send(HttpMethod.Put, $"https://console.vast.ai/api/v0/asks/{Uri.EscapeDataString(offer.Id)}/", key,
            new { image = VastImage, disk = 80, label, runtype = "args", env = VastEnv(token) }, ct);
        return made?["new_contract"]?.ToString() ?? throw new InvalidOperationException("Vast.ai did not start the machine. Pick another offer.");
    }

    // Only the Ollama API port is published, and Caddy guards it: no Open WebUI, Jupyter or portal port reaches the internet.
    internal static Dictionary<string, string> VastEnv(string token) => new()
    {
        ["-p 11434:11434"] = "1", ["OPEN_BUTTON_TOKEN"] = token, ["WEB_PASSWORD"] = token, // Vast overwrites OPEN_BUTTON_TOKEN; its proxy takes WEB_PASSWORD as the bearer token
        ["OPEN_BUTTON_PORT"] = "11434", ["ENABLE_AUTH"] = "true", ["ENABLE_HTTPS"] = "true",
        ["PORTAL_CONFIG"] = "localhost:11434:21434:/:Ollama API", ["OLLAMA_MODELS"] = "/workspace/ollama/models"
    };

    /// <summary>The machine's Ollama address and pinned certificate once it answers, or null while it is still starting.</summary>
    public static async Task<(string Url, string Pin)?> AddressAsync(RentedGpu rental, string key, string token, CancellationToken ct)
    {
        if (rental.Provider == "RunPod")
        {
            var runpod = $"https://{rental.Id}-11434.proxy.runpod.net/";
            return await AnswersAsync(new ComputeNode(rental.NodeId, rental.Gpu, runpod, Connectors.Protect(token), true, "ollama"), ct) ? (runpod, "") : null;
        }
        var info = (await Send(HttpMethod.Get, $"https://console.vast.ai/api/v0/instances/{Uri.EscapeDataString(rental.Id)}/", key, null, ct))?["instances"];
        if (info?["actual_status"]?.ToString() is "exited" or "offline" or "unknown") throw new InvalidOperationException("The Vast.ai machine stopped while starting. Stop it and pick another offer.");
        if (info?["actual_status"]?.ToString() != "running" || info["public_ipaddr"]?.ToString() is not { Length: > 0 } ip || info["ports"]?["11434/tcp"]?[0]?["HostPort"]?.ToString() is not { Length: > 0 } port) return null;
        var url = $"https://{ip.Trim()}:{port}/";
        // First contact: accept the self-signed certificate, remember it, then require the same one for the life of the rental.
        var pin = await ComputeDevices.FirstCertificateAsync(new Uri(url), ct);
        if (pin is null) return null;
        ComputeDevices.PinCertificate(new Uri(url).Host, pin);
        return await AnswersAsync(new ComputeNode(rental.NodeId, rental.Gpu, url, Connectors.Protect(token), true, "ollama", Pin: pin), ct) ? (url, pin) : null;
    }

    private static async Task<bool> AnswersAsync(ComputeNode node, CancellationToken ct)
    {
        try
        {
            using var client = ComputeDevices.Client(node);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await client.GetAsync("api/tags", timeout.Token);
            if ((int)response.StatusCode is 401 or 403) throw new UnauthorizedAccessException("The rented machine is up but refused AgentDeck's access token.");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    // Streams progress so proxies with request timeouts (RunPod's is about 100 seconds) keep the connection open on big downloads.
    public static async Task PullAsync(ComputeNode node, string model, Action<string> progress, CancellationToken ct)
    {
        using var client = ComputeDevices.Client(node);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/pull") { Content = JsonContent.Create(new { model, stream = true }) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new System.IO.StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var step = line.Length > 0 ? JsonNode.Parse(line) : null;
            if (step?["error"] is { } error) throw new InvalidOperationException("The rented machine could not download " + model + ": " + TextSafety.Clean(error.ToString()));
            if (step?["total"]?.GetValue<double>() is > 0 and var total) progress($"Downloading {model}: {(step["completed"]?.GetValue<double>() ?? 0) / total:P0}");
        }
    }

    /// <summary>Ends the machine and its billing.</summary>
    public static async Task StopAsync(RentedGpu rental, string key, CancellationToken ct)
    {
        if (rental.Provider == "RunPod")
        {
            try { await RunPod(key, $"mutation {{ podTerminate(input: {{ podId: {JsonSerializer.Serialize(rental.Id)} }}) }}", ct); }
            // Already terminated on the RunPod website: as for Vast.ai below, only a live list without it clears the record.
            catch (InvalidOperationException) when (!ct.IsCancellationRequested)
            {
                if ((await RunPod(key, "query { myself { pods { id } } }", ct))?["data"]?["myself"]?["pods"] is not JsonArray pods || pods.Any(x => x?["id"]?.ToString() == rental.Id)) throw;
            }
            return;
        }
        try { await Send(HttpMethod.Delete, $"https://console.vast.ai/api/v0/instances/{Uri.EscapeDataString(rental.Id)}/", key, null, ct); }
        // Already destroyed on the Vast website: confirm against the live list, then treat it as stopped so the record can clear.
        catch (InvalidOperationException) when (!ct.IsCancellationRequested) { if ((await InstancesAsync(key, ct)).Any(x => x.Id == rental.Id)) throw; }
    }
}
