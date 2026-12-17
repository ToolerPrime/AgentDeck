using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

internal sealed record GpuOffer(string Provider, string Id, string Gpu, double VramGb, double PerHour, string Note)
{
    public override string ToString() => $"{Gpu} · {VramGb:0} GB VRAM · ${PerHour:0.00}/hr · {Provider}{(Note.Length > 0 ? " · " + Note : "")}";
}
internal sealed record RentedGpu(string Provider, string Id, string NodeId, string Gpu, double PerHour, DateTimeOffset Started, string Url = "");

// Rent a GPU machine that runs Ollama, with the user's own RunPod or Vast.ai key. Billing runs until Stop; AgentDeck never holds money.
// ponytail: the pod runs stock Ollama without its own auth. RunPod's proxy URL is HTTPS with an unguessable pod id; Vast.ai is plain HTTP
// to a public port, which the offer note says. A per-pod auth proxy is the upgrade if that matters.
internal static class GpuRental
{
    public const string Image = "ollama/ollama";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<JsonNode?> Send(HttpMethod method, string url, string key, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(40));
        using var response = await Http.SendAsync(request, timeout.Token);
        var text = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{new Uri(url).Host} refused ({(int)response.StatusCode}): {TextSafety.Clean(text)[..Math.Min(200, text.Length)]}");
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        if (json?["errors"] is JsonArray { Count: > 0 } errors) throw new InvalidOperationException("RunPod: " + TextSafety.Clean(errors[0]?["message"]?.ToString() ?? "error"));
        return json;
    }

    private static Task<JsonNode?> RunPod(string key, string query, CancellationToken ct) => Send(HttpMethod.Post, "https://api.runpod.io/graphql", key, new { query }, ct);

    public static async Task<GpuOffer[]> OffersAsync(string provider, string key, double minVramGb, CancellationToken ct)
    {
        if (provider == "RunPod")
        {
            var data = await RunPod(key, "query { gpuTypes { id displayName memoryInGb lowestPrice(input: { gpuCount: 1 }) { uninterruptablePrice stockStatus } } }", ct);
            return (data?["data"]?["gpuTypes"] as JsonArray ?? new JsonArray()).Select(g => (g, price: g?["lowestPrice"]?["uninterruptablePrice"]?.GetValue<double?>() ?? 0, stock: g?["lowestPrice"]?["stockStatus"]?.ToString()))
                .Where(x => x.price > 0 && x.stock is { Length: > 0 } and not "None" && (x.g?["memoryInGb"]?.GetValue<double>() ?? 0) >= minVramGb)
                .Select(x => new GpuOffer("RunPod", x.g!["id"]!.ToString(), x.g["displayName"]?.ToString() ?? x.g["id"]!.ToString(), x.g["memoryInGb"]!.GetValue<double>(), x.price, x.stock + " stock · HTTPS"))
                .OrderBy(o => o.PerHour).Take(30).ToArray();
        }
        var offers = await Send(HttpMethod.Post, "https://console.vast.ai/api/v0/bundles/", key, new Dictionary<string, object>
        {
            ["verified"] = new { eq = true }, ["rentable"] = new { eq = true }, ["num_gpus"] = new { eq = 1 }, ["direct_port_count"] = new { gte = 1 },
            ["gpu_ram"] = new { gte = minVramGb * 1000 }, ["order"] = new[] { new[] { "dph_total", "asc" } }, ["type"] = "on-demand", ["limit"] = 30
        }, ct);
        return (offers?["offers"] as JsonArray ?? new JsonArray()).Where(o => o is not null).Select(o => new GpuOffer("Vast.ai", o!["id"]!.ToString(), o["gpu_name"]?.ToString() ?? "GPU",
            (o["gpu_ram"]?.GetValue<double>() ?? 0) / 1024, o["dph_total"]?.GetValue<double>() ?? 0, (o["geolocation"]?.ToString() ?? "") + " · HTTP only, prompts not encrypted")).ToArray();
    }

    /// <summary>Starts the machine and returns its id. Billing starts now.</summary>
    public static async Task<string> LaunchAsync(GpuOffer offer, string key, CancellationToken ct)
    {
        if (offer.Provider == "RunPod")
        {
            var data = await RunPod(key, "mutation { podFindAndDeployOnDemand(input: { cloudType: ALL, gpuCount: 1, volumeInGb: 0, containerDiskInGb: 80, minVcpuCount: 2, minMemoryInGb: 15, " +
                $"gpuTypeId: {JsonSerializer.Serialize(offer.Id)}, name: \"agentdeck-ollama\", imageName: \"{Image}\", ports: \"11434/http\", env: [{{ key: \"OLLAMA_HOST\", value: \"0.0.0.0\" }}] }}) {{ id }} }}", ct);
            return data?["data"]?["podFindAndDeployOnDemand"]?["id"]?.ToString() ?? throw new InvalidOperationException("RunPod has no machine of that type free right now. Pick another.");
        }
        var made = await Send(HttpMethod.Put, $"https://console.vast.ai/api/v0/asks/{Uri.EscapeDataString(offer.Id)}/", key,
            new { image = Image, disk = 80, runtype = "args", env = new Dictionary<string, string> { ["-p 11434:11434"] = "1", ["OLLAMA_HOST"] = "0.0.0.0" } }, ct);
        return made?["new_contract"]?.ToString() ?? throw new InvalidOperationException("Vast.ai did not start the machine. Pick another offer.");
    }

    /// <summary>The machine's Ollama address once it answers, or null while it is still starting.</summary>
    public static async Task<string?> AddressAsync(RentedGpu rental, string key, CancellationToken ct)
    {
        string? url = rental.Provider == "RunPod" ? $"https://{rental.Id}-11434.proxy.runpod.net/" : null;
        if (url is null)
        {
            var info = (await Send(HttpMethod.Get, $"https://console.vast.ai/api/v0/instances/{Uri.EscapeDataString(rental.Id)}/", key, null, ct))?["instances"];
            if (info?["actual_status"]?.ToString() is "exited" or "offline" or "unknown") throw new InvalidOperationException("The Vast.ai machine stopped while starting. Stop it and pick another offer.");
            if (info?["actual_status"]?.ToString() != "running" || info["public_ipaddr"]?.ToString() is not { Length: > 0 } ip || info["ports"]?["11434/tcp"]?[0]?["HostPort"]?.ToString() is not { Length: > 0 } port) return null;
            url = $"http://{ip.Trim()}:{port}/";
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await Http.GetAsync(url + "api/tags", timeout.Token);
            return response.IsSuccessStatusCode ? url : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    // Streams progress so proxies with request timeouts (RunPod's is about 100 seconds) keep the connection open on big downloads.
    public static async Task PullAsync(string url, string model, Action<string> progress, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url + "api/pull") { Content = JsonContent.Create(new { model, stream = true }) };
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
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
    public static Task StopAsync(RentedGpu rental, string key, CancellationToken ct) => rental.Provider == "RunPod"
        ? RunPod(key, $"mutation {{ podTerminate(input: {{ podId: {JsonSerializer.Serialize(rental.Id)} }}) }}", ct)
        : Send(HttpMethod.Delete, $"https://console.vast.ai/api/v0/instances/{Uri.EscapeDataString(rental.Id)}/", key, null, ct);
}
