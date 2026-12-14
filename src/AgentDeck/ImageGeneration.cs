using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentDeck;

internal sealed record ImageProvider(bool On = false, string Url = "", string Model = "", string ProtectedKey = "");
internal static class ImageGeneration
{
    /// <summary>Codex draws when the user names it or the agent picks it, and whenever no image provider is set up.</summary>
    internal static bool UsesCodex(ImageProvider provider, string goal, string? model) =>
        !provider.On || model == "codex" || System.Text.RegularExpressions.Regex.IsMatch(goal, @"\b(codex|chatgpt)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static async Task<string> GenerateAsync(ImageProvider provider, string prompt, string folder, CancellationToken ct, HttpMessageHandler? handler = null, string? model = null)
    {
        if (prompt.Trim().Length is < 1 or > 12000) throw new InvalidOperationException("Image prompts must contain 1 to 12,000 characters.");
        if (provider.On && ComputeDevices.Endpoint(provider.Url) is { IsLoopback: true, Port: 8188 } comfy)
            return await ComfyAsync(comfy, model is { Length: > 0 } and not "auto" ? model : provider.Model, prompt.Trim(), folder, ct, handler);
        if (!provider.On || provider.Model.Length == 0) throw new InvalidOperationException("Configure and enable an image provider in Settings first.");
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }, handler is null) { BaseAddress = ComputeDevices.Endpoint(provider.Url), Timeout = TimeSpan.FromMinutes(4) };
        if (provider.ProtectedKey.Length > 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Connectors.Unprotect(provider.ProtectedKey));
        using var request = new HttpRequestMessage(HttpMethod.Post, "images/generations") { Content = JsonContent.Create(new { model = provider.Model, prompt, n = 1, response_format = "b64_json" }) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Image provider returned {(int)response.StatusCode}. Check the endpoint, model and account.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream(); var bytes = new byte[16384]; int count;
        while ((count = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + count > 28 * 1024 * 1024) throw new InvalidOperationException("Generated image exceeds the 20 MB limit.");
            buffer.Write(bytes, 0, count);
        }
        using var json = JsonDocument.Parse(buffer.ToArray());
        var encoded = json.RootElement.Get("data").Items().FirstOrDefault().Str("b64_json") ?? throw new InvalidOperationException("The image provider must return base64 image data.");
        return await SaveAsync(Convert.FromBase64String(encoded), folder, ct);
    }

    internal static async Task<string> SaveAsync(byte[] png, string folder, CancellationToken ct)
    {
        if (png.Length > 20 * 1024 * 1024 || png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidOperationException("The provider did not return a supported PNG image.");
        Directory.CreateDirectory(folder); var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(path, png, ct); return path;
    }

    /// <summary>ComfyUI on this PC (its default port 8188), so images are free and local. The model picks the graph:
    /// FLUX 3 Klein by default (fast, photoreal), Ideogram 4.6 for words in the image, FLUX.1 schnell, or any SDXL checkpoint file.
    /// Local chat models leave the GPU first and ComfyUI frees it after, since a 12 GB card holds one of them at a time.</summary>
    internal static async Task<string> ComfyAsync(Uri server, string model, string prompt, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false }, handler is null) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
        if (handler is null) await OllamaClient.ReleaseGpuAsync();
        var graph = JsonSerializer.SerializeToNode(ComfyGraph(model, prompt, Random.Shared.NextInt64(1, 1L << 48)));
        HttpResponseMessage queued;
        try { queued = await client.PostAsJsonAsync("prompt", new { prompt = graph }, ct); }
        catch (HttpRequestException) { throw new InvalidOperationException("ComfyUI is not running on port 8188. Start it (run_nvidia_gpu.bat in the ComfyUI folder) and ask again."); }
        using (queued)
        {
            var body = await queued.Content.ReadAsStringAsync(ct);
            if (!queued.IsSuccessStatusCode) throw new InvalidOperationException($"ComfyUI refused the image job ({(int)queued.StatusCode}). Check that the model's files are in ComfyUI's models folders: " + TextSafety.Clean(body.Length > 300 ? body[..300] : body));
            var id = JsonDocument.Parse(body).RootElement.Str("prompt_id") ?? throw new InvalidOperationException("ComfyUI did not return a job id.");
            for (var wait = 0; wait < 1800; wait++) // the first image after a start loads the model from disk
            {
                await Task.Delay(handler is null ? 1000 : 1, ct);
                using var history = JsonDocument.Parse(await client.GetStringAsync("history/" + id, ct));
                if (history.RootElement.Get(id) is not { ValueKind: JsonValueKind.Object } job) continue;
                if (job.Get("status").Str("status_str") == "error") throw new InvalidOperationException("ComfyUI failed to render the image. Its console shows why.");
                var image = job.Get("outputs").Get("9").Get("images").Items().FirstOrDefault();
                if (image.Str("filename") is not { } name) continue;
                var png = await client.GetByteArrayAsync($"view?filename={Uri.EscapeDataString(name)}&subfolder={Uri.EscapeDataString(image.Str("subfolder") ?? "")}&type={Uri.EscapeDataString(image.Str("type") ?? "output")}", ct);
                try { (await client.PostAsJsonAsync("free", new { unload_models = true, free_memory = true }, ct)).Dispose(); } catch (HttpRequestException) { }
                Directory.CreateDirectory(folder); var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
                await File.WriteAllBytesAsync(path, png, ct); return path;
            }
            throw new InvalidOperationException("ComfyUI did not finish the image within 30 minutes.");
        }
    }

    internal static string ComfyFamily(string model) => model.ToLowerInvariant() switch
    {
        var m when m.Contains("ideogram") => "ideogram",
        var m when m.Contains("schnell") || m.Contains("flux1") || m.Contains("flux-1") => "flux-schnell",
        var m when m.Contains("sdxl") || m.Contains("sd_xl") || m.EndsWith(".safetensors") && !m.Contains("flux") && !m.Contains("klein") => "sdxl",
        _ => "klein",
    };

    // Node graphs follow each model's own ComfyUI workflow and recommended sampler settings.
    internal static Dictionary<string, object> ComfyGraph(string model, string prompt, long seed)
    {
        const int size = 1024;
        static object[] At(string node, int slot = 0) => [node, slot];
        var family = ComfyFamily(model);
        var graph = new Dictionary<string, object>
        {
            ["5"] = new { class_type = family switch { "sdxl" => "EmptyLatentImage", "flux-schnell" => "EmptySD3LatentImage", _ => "EmptyFlux2LatentImage" }, inputs = new { width = size, height = size, batch_size = 1 } },
            ["9"] = new { class_type = "SaveImage", inputs = new { filename_prefix = "agentdeck", images = At("8") } },
        };
        object Sampler(int steps, double cfg, string sampler, string scheduler, object model) => new { class_type = "KSampler", inputs = new { seed, steps, cfg, sampler_name = sampler, scheduler, denoise = 1.0,
            model, positive = At("6"), negative = At("7"), latent_image = At("5") } };
        if (family == "sdxl")
        {
            graph["1"] = new { class_type = "CheckpointLoaderSimple", inputs = new { ckpt_name = model.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ? model : "sd_xl_base_1.0.safetensors" } };
            graph["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = prompt, clip = At("1", 1) } };
            graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = "blurry, low quality, watermark, text, deformed", clip = At("1", 1) } };
            graph["10"] = Sampler(28, 6.0, "dpmpp_2m", "karras", At("1"));
            graph["8"] = new { class_type = "VAEDecode", inputs = new { samples = At("10"), vae = At("1", 2) } };
            return graph;
        }
        graph["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = prompt, clip = At("2") } };
        graph["8"] = new { class_type = "VAEDecode", inputs = new { samples = At("10"), vae = At("3") } };
        switch (family)
        {
            case "ideogram": // 12 steps, no guidance (Ideogram's V4_6_TURBO_12 preset)
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = "ideogram_4.6_int8_convrot.safetensors", weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen3vl_8b_int8_convrot.safetensors", type = "ideogram4" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "flux2-vae.safetensors" } };
                graph["11"] = new { class_type = "BasicGuider", inputs = new { model = At("1"), conditioning = At("6") } };
                graph["12"] = new { class_type = "KSamplerSelect", inputs = new { sampler_name = "euler" } };
                graph["13"] = new { class_type = "RandomNoise", inputs = new { noise_seed = seed } };
                graph["14"] = new { class_type = "Ideogram4Scheduler", inputs = new { steps = 12, width = size, height = size, mu = 1.25, std = 2.25 } };
                graph["10"] = new { class_type = "SamplerCustomAdvanced", inputs = new { noise = At("13"), guider = At("11"), sampler = At("12"), sigmas = At("14"), latent_image = At("5") } };
                break;
            case "flux-schnell": // 4 steps, no guidance; weights cast to fp8 so the 12B model fits beside the encoders
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = "flux1-schnell.safetensors", weight_dtype = "fp8_e4m3fn" } };
                graph["2"] = new { class_type = "DualCLIPLoader", inputs = new { clip_name1 = "clip_l.safetensors", clip_name2 = "t5xxl_fp8_e4m3fn.safetensors", type = "flux" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "ae.safetensors" } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = "", clip = At("2") } };
                graph["10"] = Sampler(4, 1.0, "euler", "simple", At("1"));
                break;
            default: // FLUX 3 Klein distilled: 16 steps, no guidance, shift log(16)
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = "flux3-image-klein-nvfp4.safetensors", weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen3vl_4b_int8_convrot.safetensors", type = "flux3" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "flux2-vae.safetensors" } };
                graph["4"] = new { class_type = "ModelSamplingFlux", inputs = new { model = At("1"), max_shift = Math.Log(16), base_shift = Math.Log(16), width = size, height = size } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = "", clip = At("2") } };
                graph["10"] = Sampler(16, 1.0, "euler", "simple", At("4"));
                break;
        }
        return graph;
    }
}
