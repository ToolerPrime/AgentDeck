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
        !provider.On || model == "codex" || NamesCodex(goal);
    internal static bool NamesCodex(string goal) => System.Text.RegularExpressions.Regex.IsMatch(goal, @"\b(codex|chatgpt)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static readonly string[] ComfyChoices = ["comfyui", "klein", "z-image", "ideogram", "flux-schnell", "sdxl"];

    /// <summary>ComfyUI draws when the user names it, types their own prompts or changes a picture it made, when it is the saved provider,
    /// and when nothing else may or can (a chat limited to local models, or Codex signed out).</summary>
    internal static bool UsesComfy(ImageProvider provider, string goal, string? model, bool continuing, bool installed, bool codexAllowed, bool preferLocal = false)
    {
        if (ComfyUi.Asks(goal) || ComfyUi.Named(goal)) return true;
        if (model == "codex" || NamesCodex(goal)) return false;
        return continuing || ComfyUi.IsServer(provider) || installed && (ComfyChoices.Contains(model) || !provider.On && (!codexAllowed || preferLocal && model is null or "auto"));
    }

    public static async Task<string> GenerateAsync(ImageProvider provider, string prompt, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (prompt.Trim().Length is < 1 or > 12000) throw new InvalidOperationException("Image prompts must contain 1 to 12,000 characters.");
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

    /// <summary>ComfyUI on this PC (its default port 8188), so images are free and local. The model (see ComfyPick) picks the graph.
    /// Local chat models leave the GPU first and ComfyUI frees it after, since a 12 GB card holds one of them at a time.</summary>
    internal static async Task<string> ComfyAsync(Uri server, string model, ImagePrompts prompts, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false }, handler is null) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
        if (handler is null) await OllamaClient.ReleaseGpuAsync(ct); // AgentDeck's own models only; another app's model keeps its VRAM
        var png = await ComfyRunAsync(client, server, ComfyGraph(model, prompts), "image", 1800, handler is null ? 1000 : 1, ct);
        return await SaveAsync(png, folder, ct);
    }

    /// <summary>Queues a graph on ComfyUI, waits for its output node "9" (SaveImage or SaveVideo), downloads the file and frees the GPU.
    /// Stop ends the render too. Shared by images and video.</summary>
    internal static async Task<byte[]> ComfyRunAsync(HttpClient client, Uri server, object graphObject, string kind, int maxPolls, int pollMs, CancellationToken ct)
    {
        var graph = JsonSerializer.SerializeToNode(graphObject);
        HttpResponseMessage queued;
        try { queued = await client.PostAsJsonAsync("prompt", new { prompt = graph }, ct); }
        catch (HttpRequestException) { throw new InvalidOperationException("ComfyUI stopped answering on port 8188. Ask again to start it."); }
        using (queued)
        {
            var body = await queued.Content.ReadAsStringAsync(ct);
            if (!queued.IsSuccessStatusCode) throw new InvalidOperationException($"ComfyUI refused the {kind} job ({(int)queued.StatusCode}). Check that the model's files are in ComfyUI's models folders: " + TextSafety.Clean(body.Length > 300 ? body[..300] : body));
            var id = JsonDocument.Parse(body).RootElement.Str("prompt_id") ?? throw new InvalidOperationException("ComfyUI did not return a job id.");
            var finished = false; var silent = 0;
            try
            {
                for (var wait = 0; wait < maxPolls; wait++) // the first render after a start loads the model from disk
                {
                    await Task.Delay(pollMs, ct);
                    string reply; // ComfyUI can miss a check while loading a large model, so one miss must not interrupt the render
                    try { reply = await client.GetStringAsync("history/" + id, ct); silent = 0; }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                    {
                        if (++silent < 10) continue;
                        throw new InvalidOperationException($"ComfyUI stopped answering while rendering the {kind}.");
                    }
                    using var history = JsonDocument.Parse(reply);
                    if (history.RootElement.Get(id) is not { ValueKind: JsonValueKind.Object } job) continue;
                    finished = true;
                    if (job.Get("status").Str("status_str") == "error") throw new InvalidOperationException($"ComfyUI failed to render the {kind}: " + (RenderError(job) ?? "its log (ComfyUI\\user\\comfyui.log) shows why") + ".");
                    var outputs = job.Get("outputs");
                    var output = outputs.Get("9").Get("images").Items().FirstOrDefault(); // SaveVideo reports its file under "images" too
                    if (output.Str("filename") is not { Length: > 0 } && outputs.ValueKind == JsonValueKind.Object) // the LTX graph saves from node 20
                        output = outputs.EnumerateObject().SelectMany(o => o.Value.Get("images").Items()).FirstOrDefault(i => i.Str("filename") is { Length: > 0 });
                    if (output.Str("filename") is not { Length: > 0 } name)
                    {
                        if (job.Get("status").True("completed") || job.Get("status").Str("status_str") == "success")
                            throw new InvalidOperationException($"ComfyUI finished without a saved {kind}. Check the workflow output node. No file was attached.");
                        finished = false;
                        continue;
                    }
                    var bytes = await client.GetByteArrayAsync($"view?filename={Uri.EscapeDataString(name)}&subfolder={Uri.EscapeDataString(output.Str("subfolder") ?? "")}&type={Uri.EscapeDataString(output.Str("type") ?? "output")}", ct);
                    return bytes;
                }
                throw new InvalidOperationException($"ComfyUI did not finish the {kind} within {maxPolls * Math.Max(pollMs, 1) / 60000} minutes.");
            }
            finally
            {
                await FinishComfyAsync(client, id, !finished);
            }
        }
    }

    // Cancellation must not dispose the client before cleanup. Older servers interrupt
    // the current job regardless of prompt_id, so check the running ID first.
    internal static async Task FinishComfyAsync(HttpClient client, string id, bool stop)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = limit.Token;
        try
        {
            if (stop)
            {
                using var removed = await client.PostAsJsonAsync("queue", new { delete = new[] { id } }, token);
                using var queue = JsonDocument.Parse(await client.GetStringAsync("queue", token));
                if (queue.RootElement.Get("queue_running").Items().Any(row =>
                    row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > 1 && row[1].ToString() == id))
                {
                    using var interrupted = await client.PostAsJsonAsync("interrupt", new { prompt_id = id }, token);
                }
            }
            for (var attempt = 0; attempt < (stop ? 12 : 1); attempt++)
            {
                using var state = JsonDocument.Parse(await client.GetStringAsync("prompt", token));
                var count = state.RootElement.Get("exec_info").Get("queue_remaining");
                if (count.ValueKind != JsonValueKind.Number) return;
                if (count.TryGetInt32(out var remaining) && remaining == 0)
                {
                    using var freed = await client.PostAsJsonAsync("free", new { unload_models = true, free_memory = true }, token);
                    return;
                }
                if (stop) await Task.Delay(250, token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { }
    }

    private static string? RenderError(JsonElement job) => job.Get("status").Get("messages").Items().Where(m => m.ValueKind == JsonValueKind.Array && m.GetArrayLength() > 1 && m[0].ToString() == "execution_error")
        .Select(m => m[1].Str("exception_message")).OfType<string>().Select(e => TextSafety.Clean(MainWindow.Cap(e.Trim().TrimEnd('.'), 300))).FirstOrDefault();

    // Anime/illustration lives in SDXL-family checkpoints (NoobAI, Illustrious, Pony, Animagine). These names also let the user name one.
    internal static readonly System.Text.RegularExpressions.Regex AnimeRx = new(@"cartoon|comic[ _-]?(?:book|strip)|hand[ _-]?drawn|line[ _-]?art|anime|manga|waifu|chibi|cel.?shad|illustration|booru|noob(ai)?|illustrious|pony|animagine|aam", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The image family a request wants by its content, or null to keep the default order. anime/illustration -> an SDXL checkpoint,
    /// words-in-image -> Ideogram, photoreal -> Z-Image. The user naming a model still wins (ComfyPick's wanted).</summary>
    internal static string? ContentFamily(string goal) =>
        AnimeRx.IsMatch(goal) ? "sdxl"
        : System.Text.RegularExpressions.Regex.IsMatch(goal, @"\b(logo|poster|sign|banner|typograph|text that says|label|flyer|billboard|infographic|album cover|book cover)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "ideogram"
        : System.Text.RegularExpressions.Regex.IsMatch(goal, @"\b(photos?|photograph(?:s|ic|y)?|photo[ -]?real(?:istic|ism)?|realistic|portrait|headshot|product shot|dslr|cinematic|hyperrealistic|live[ -]action)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "z-image"
        : null;

    /// <summary>The model to render with: the wanted one when it is installed, else the content-type family (anime, text, photo), else the
    /// best one that is. Names are the files ComfyUI lists.</summary>
    internal static string ComfyPick(string? wanted, string? content, ComfyModels have, double localVramGb = 0)
    {
        // A single SDXL checkpoint avoids staging a separate multi-billion parameter
        // text encoder and diffusion model together on smaller local cards.
        if (localVramGb is > 0 and <= 12.5 && wanted is null or "" or "auto" or "comfyui" &&
            content is null or "z-image" && have.Checkpoints.FirstOrDefault(c =>
                c.Equals("sd_xl_base_1.0.safetensors", StringComparison.OrdinalIgnoreCase)) is { } compact)
            return compact;
        // ComfyUI can list video GGUFs, upscalers and unsupported diffusion weights alongside pictures.
        // Only pass known UNET families to our image graphs, even for an exact filename.
        var diffusion = have.Diffusion.Where(d => d.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            && !d.Contains("9b", StringComparison.OrdinalIgnoreCase)
            && (ComfyFamily(d) is "flux2-klein" or "z-image" or "ideogram" or "flux-schnell"
                || d.Contains("klein", StringComparison.OrdinalIgnoreCase))).ToArray();
        if (have.Checkpoints.Concat(diffusion).FirstOrDefault(f => f.Equals(wanted, StringComparison.OrdinalIgnoreCase) || ComfyLabel(f) == wanted) is { } exact) return exact;
        // A named anime checkpoint ("render with pony") matches the file that carries that name.
        if (wanted is { Length: > 2 } w && AnimeRx.IsMatch(w) && have.Checkpoints.FirstOrDefault(c => c.Contains(w, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        var anime = content == "sdxl"; // ContentFamily only returns "sdxl" for anime/illustration, which prefers an anime checkpoint
        string? File(string family) => family == "sdxl"
            ? (anime ? have.Checkpoints.FirstOrDefault(c => AnimeRx.IsMatch(c)) : null) ?? have.Checkpoints.FirstOrDefault(c => c.Equals("sd_xl_base_1.0.safetensors", StringComparison.OrdinalIgnoreCase))
                ?? have.Checkpoints.FirstOrDefault(c => !c.Contains("flux", StringComparison.OrdinalIgnoreCase) && !c.Contains("wan", StringComparison.OrdinalIgnoreCase))
            : diffusion.FirstOrDefault(d => ComfyFamily(d) == family);
        string[] wantedOrder = wanted switch { "klein" => ["klein", "flux2-klein"], "flux2-klein" or "z-image" or "ideogram" or "flux-schnell" or "sdxl" => [wanted], _ => [] };
        string[] contentOrder = content is { } c ? [c] : [];
        return wantedOrder.Concat(contentOrder).Concat(["klein", "flux2-klein", "z-image", "flux-schnell", "sdxl", "ideogram"]).Select(File).FirstOrDefault(f => f is not null)
            ?? throw new InvalidOperationException("ComfyUI is running but has no image model AgentDeck can use. Add FLUX Klein, Z-Image Turbo, FLUX.1 schnell, Ideogram or an SDXL checkpoint to its models folders.");
    }

    internal static string ComfyLabel(string model) => ComfyFamily(model) switch { "klein" => "FLUX 3 Klein", "flux2-klein" => "FLUX.2 Klein", "z-image" => "Z-Image Turbo", "ideogram" => "Ideogram 4.6", "flux-schnell" => "FLUX.1 schnell", _ => System.IO.Path.GetFileNameWithoutExtension(model) };

    internal static string ComfyFamily(string model) => model.ToLowerInvariant() switch
    {
        var m when m.Contains("z_image") || m.Contains("z-image") => "z-image",
        var m when (m.Contains("flux-2") || m.Contains("flux2")) && m.Contains("klein") => "flux2-klein",
        var m when m.Contains("ideogram") => "ideogram",
        var m when m.Contains("schnell") || m.Contains("flux1") || m.Contains("flux-1") => "flux-schnell",
        var m when m.Contains("sdxl") || m.Contains("sd_xl") || m.EndsWith(".safetensors") && !m.Contains("flux") && !m.Contains("klein") => "sdxl",
        _ => "klein",
    };

    // Node graphs follow each model's own ComfyUI workflow and recommended sampler settings.
    // The few-step models ignore a negative prompt at guidance 1. A little guidance lets it count; more burns the picture (measured: Klein 2, Z-Image 1.5).
    internal static Dictionary<string, object> ComfyGraph(string model, ImagePrompts prompts)
    {
        var (prompt, negative, _, seed, _) = prompts; var (width, height) = prompts.Size;
        static object[] At(string node, int slot = 0) => [node, slot];
        string File(string usual) => model.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ? model : usual;
        var family = ComfyFamily(model);
        var graph = new Dictionary<string, object>
        {
            ["5"] = new { class_type = family switch { "sdxl" => "EmptyLatentImage", "flux-schnell" or "z-image" => "EmptySD3LatentImage", _ => "EmptyFlux2LatentImage" }, inputs = new { width, height, batch_size = 1 } },
            ["9"] = new { class_type = "SaveImage", inputs = new { filename_prefix = "agentdeck", images = At("8") } },
        };
        object Sampler(int steps, double cfg, string sampler, string scheduler, object model) => new { class_type = "KSampler", inputs = new { seed, steps, cfg, sampler_name = sampler, scheduler, denoise = 1.0,
            model, positive = At("6"), negative = At("7"), latent_image = At("5") } };
        if (family == "sdxl")
        {
            graph["1"] = new { class_type = "CheckpointLoaderSimple", inputs = new { ckpt_name = File("sd_xl_base_1.0.safetensors") } };
            graph["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = prompt, clip = At("1", 1) } };
            graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = negative.Length > 0 ? negative : "blurry, low quality, watermark, text, deformed", clip = At("1", 1) } };
            graph["10"] = Sampler(28, 6.0, "dpmpp_2m", "karras", At("1"));
            graph["8"] = new { class_type = "VAEDecode", inputs = new { samples = At("10"), vae = At("1", 2) } };
            return graph;
        }
        graph["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = prompt, clip = At("2") } };
        graph["8"] = new { class_type = "VAEDecode", inputs = new { samples = At("10"), vae = At("3") } };
        switch (family)
        {
            case "flux2-klein": // FLUX.2 Klein 4B distilled: 4 steps
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = File("flux-2-klein-4b.safetensors"), weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen_3_4b.safetensors", type = "flux2" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "flux2-vae.safetensors" } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = negative, clip = At("2") } };
                graph["11"] = new { class_type = "CFGGuider", inputs = new { model = At("1"), positive = At("6"), negative = At("7"), cfg = negative.Length > 0 ? 2.0 : 1.0 } };
                graph["12"] = new { class_type = "KSamplerSelect", inputs = new { sampler_name = "euler" } };
                graph["13"] = new { class_type = "RandomNoise", inputs = new { noise_seed = seed } };
                graph["14"] = new { class_type = "Flux2Scheduler", inputs = new { steps = 4, width, height } };
                graph["10"] = new { class_type = "SamplerCustomAdvanced", inputs = new { noise = At("13"), guider = At("11"), sampler = At("12"), sigmas = At("14"), latent_image = At("5") } };
                break;
            case "z-image": // Z-Image Turbo: 8 steps
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = File("z_image_turbo_int8_convrot.safetensors"), weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen_3_4b.safetensors", type = "lumina2" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "ae.safetensors" } };
                graph["4"] = new { class_type = "ModelSamplingAuraFlow", inputs = new { model = At("1"), shift = 3.0 } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = negative, clip = At("2") } };
                graph["10"] = Sampler(8, negative.Length > 0 ? 1.5 : 1.0, "res_multistep", "simple", At("4"));
                break;
            case "ideogram": // 12 steps, no guidance (Ideogram's V4_6_TURBO_12 preset)
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = File("ideogram_4.6_int8_convrot.safetensors"), weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen3vl_8b_int8_convrot.safetensors", type = "ideogram4" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "flux2-vae.safetensors" } };
                graph["11"] = new { class_type = "BasicGuider", inputs = new { model = At("1"), conditioning = At("6") } };
                graph["12"] = new { class_type = "KSamplerSelect", inputs = new { sampler_name = "euler" } };
                graph["13"] = new { class_type = "RandomNoise", inputs = new { noise_seed = seed } };
                graph["14"] = new { class_type = "Ideogram4Scheduler", inputs = new { steps = 12, width, height, mu = 1.25, std = 2.25 } };
                graph["10"] = new { class_type = "SamplerCustomAdvanced", inputs = new { noise = At("13"), guider = At("11"), sampler = At("12"), sigmas = At("14"), latent_image = At("5") } };
                break;
            case "flux-schnell": // 4 steps, no guidance; weights cast to fp8 so the 12B model fits beside the encoders
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = File("flux1-schnell.safetensors"), weight_dtype = "fp8_e4m3fn" } };
                graph["2"] = new { class_type = "DualCLIPLoader", inputs = new { clip_name1 = "clip_l.safetensors", clip_name2 = "t5xxl_fp8_e4m3fn.safetensors", type = "flux" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "ae.safetensors" } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = "", clip = At("2") } };
                graph["10"] = Sampler(4, 1.0, "euler", "simple", At("1"));
                break;
            default: // FLUX 3 Klein distilled: 16 steps, no guidance, shift log(16)
                graph["1"] = new { class_type = "UNETLoader", inputs = new { unet_name = File("flux3-image-klein-nvfp4.safetensors"), weight_dtype = "default" } };
                graph["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "qwen3vl_4b_int8_convrot.safetensors", type = "flux3" } };
                graph["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "flux2-vae.safetensors" } };
                graph["4"] = new { class_type = "ModelSamplingFlux", inputs = new { model = At("1"), max_shift = Math.Log(16), base_shift = Math.Log(16), width, height } };
                graph["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = "", clip = At("2") } };
                graph["10"] = Sampler(16, 1.0, "euler", "simple", At("4"));
                break;
        }
        return graph;
    }
}
