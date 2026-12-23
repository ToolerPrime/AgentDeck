using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>What video_generate renders on this PC's ComfyUI. Seed 0 means a new random one.</summary>
internal sealed record VideoPrompts(string Positive, string Negative = "", int Seconds = 5, string Aspect = "16:9", long Seed = 0)
{
    // Wan 2.2 TI2V-5B: sides in steps of 32, about half its native 1280x704 so a 16 GB card renders a 5 second clip in minutes.
    public (int Width, int Height) Size => Aspect switch { "9:16" => (544, 960), "1:1" => (704, 704), _ => (960, 544) };
    // 24 fps; the latent takes 4n+1 frames.
    public int Frames => Math.Clamp(Seconds, 2, 10) * 24 / 4 * 4 + 1;
    // LTX 2.5: sides in steps of 32 and 8n+1 frames at 24 fps.
    public (int Width, int Height) LtxSize => Aspect switch { "9:16" => (480, 832), "1:1" => (640, 640), _ => (832, 480) };
    public int LtxFrames => Math.Clamp(Seconds, 2, 10) * 24 / 8 * 8 + 1;
}

/// <summary>video_generate: local video on ComfyUI (Wan 2.2 TI2V-5B or LTX 2.5 GGUF), the same way image_generate makes pictures.
/// The only cloud route is Higgsfield, and only when the call names it (Higgsfield.cs); local runs never send a prompt off the PC.</summary>
internal static class VideoGeneration
{
    /// <summary>ComfyUI is on this PC, so a video request can be made here (the model file is checked when it renders). Asked only for a
    /// video request, since finding ComfyUI looks through the drives once.</summary>
    public static Func<bool> LocalReady { get; set; } = () => false;

    /// <summary>"make a 5 second video of a cat", "animate this", "render a clip": a request to make a video, not to edit or describe one.</summary>
    internal static bool Asks(string text) =>
        Regex.IsMatch(text, @"\b(generate|make|create|render|produce|animate)\b.{0,60}\b(videos?|clips?|animation|reel|short film|movie|mp4)\b|\banimate (a|an|this|it|that|the|my)\b|\b\d+\s*-?\s*second (video|clip|animation)\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)
        && !Regex.IsMatch(text, @"\b(edit|trim|cut|transcribe|summari[sz]e|watch|download)\b.{0,30}\b(this|my|the) (video|clip)\b", RegexOptions.IgnoreCase);

    internal static int Seconds(string text) => Regex.Match(text, @"\b(\d{1,2})\s*-?\s*(?:second|sec|s)\b", RegexOptions.IgnoreCase) is { Success: true } m ? Math.Clamp(int.Parse(m.Groups[1].Value), 2, 10) : 5;

    internal static string AspectOf(string text) => Regex.IsMatch(text, @"\b(9:16|vertical|portrait|tiktok|reels?|shorts|story)\b", RegexOptions.IgnoreCase) ? "9:16"
        : Regex.IsMatch(text, @"\b(1:1|square)\b", RegexOptions.IgnoreCase) ? "1:1" : "16:9";

    /// <summary>The Wan 2.2 TI2V GGUF this ComfyUI has, preferring an anime finetune when the request is anime. Null when there is none.</summary>
    internal static string? Pick(IEnumerable<string> unets, string goal)
    {
        var wan = unets.Where(u => u.Contains("wan", StringComparison.OrdinalIgnoreCase) && u.Contains("ti2v", StringComparison.OrdinalIgnoreCase) && u.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToArray();
        var style = ImageGeneration.ContentFamily(goal);
        bool Real(string file) => Regex.IsMatch(file, "realistic|photoreal|live[ _-]?action|cinematic", RegexOptions.IgnoreCase);
        bool Toon(string file) => ImageGeneration.AnimeRx.IsMatch(file);
        // Prefer a neutral base over a mismatched specialization. Preserve ComfyUI order on ties.
        return wan.OrderBy(file => style == "sdxl" && Toon(file) || style == "z-image" && Real(file) ? 0
            : !Toon(file) && !Real(file) ? 1 : 2).FirstOrDefault();
    }

    /// <summary>The LTX 2.5 set this ComfyUI has: a GGUF unet, the Gemma text encoder WITH the LTX projection, and both LTX VAEs.
    /// Null names the first missing piece, so the error can say what to add.</summary>
    internal static (string? Unet, string? Encoder, string? VideoVae, string? AudioVae) Ltx(IEnumerable<string> unets, IEnumerable<string> encoders, IEnumerable<string> vaes)
    {
        static bool Has(string name, params string[] parts) => parts.All(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
        return (unets.FirstOrDefault(u => Has(u, "ltx") && u.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)),
            // The plain Gemma file has no text_embedding_projection, and ComfyUI then loads it as the wrong model; only "with-proj" works.
            // A quantized encoder (int8/fp8, about 15 GB) before bf16 (26 GB): far less RAM, same prompts.
            encoders.Where(e => Has(e, "with-proj", "ltx")).OrderBy(e => Has(e, "int8") || Has(e, "fp8") ? 0 : 1).FirstOrDefault(),
            vaes.FirstOrDefault(v => Has(v, "ltx", "video")), vaes.FirstOrDefault(v => Has(v, "ltx", "audio")));
    }

    /// <summary>LTX first when the call asks for it, or for sound (LTX renders synchronized audio); Wan otherwise.</summary>
    internal static bool PrefersLtx(string model, string goal) => model == "ltx"
        || model != "wan" && (Regex.IsMatch(goal, @"\bltx\b", RegexOptions.IgnoreCase) ||
            !Regex.IsMatch(goal, @"\b(silent|muted?|no (?:sound|audio|dialogue)|without (?:sound|audio|dialogue))\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(goal, @"\b(with (sound|audio)|sound effects?|dialogue|talking|speaks?|sings?|lip[ -]?sync|voice[ -]?over)\b", RegexOptions.IgnoreCase));

    // Stage one of ComfyUI's own LTX 2.5 text-to-video template (video_ltx2_5_t2v): distilled sigmas, dual CFG 1, audio and video latents
    // sampled together, tiled decode. The template's x2 latent upscale is left out, so this renders at the final size directly.
    // Verified live on JARVIS 2026-12-19 with gemma4-12b-with-proj-ltx-2.5-bf16 (unsloth mirror, SHA-256 checked): 49 frames at 512x288 with
    // an aac track in about 22 minutes on the first load (the 26 GB encoder offloads from a 16 GB card); later runs skip the load.
    internal static Dictionary<string, object> LtxGraph(string unet, string encoder, string videoVae, string audioVae, VideoPrompts p)
    {
        static object[] At(string node, int slot = 0) => [node, slot];
        var (width, height) = p.LtxSize;
        return new()
        {
            ["1"] = new { class_type = "UnetLoaderGGUF", inputs = new { unet_name = unet } },
            ["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = encoder, type = "ltxv", device = "default" } },
            ["3"] = new { class_type = "VAELoader", inputs = new { vae_name = videoVae } },
            ["4"] = new { class_type = "VAELoader", inputs = new { vae_name = audioVae } },
            ["5"] = new { class_type = "CLIPTextEncode", inputs = new { text = p.Positive, clip = At("2") } },
            ["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = p.Negative.Length > 0 ? p.Negative : "pc game, console game, video game, cartoon, childish, ugly", clip = At("2") } },
            ["7"] = new { class_type = "LTXVConditioning", inputs = new { positive = At("5"), negative = At("6"), frame_rate = 24.0 } },
            ["8"] = new { class_type = "EmptyLTXVLatentVideo", inputs = new { width, height, length = p.LtxFrames, batch_size = 1 } },
            ["9"] = new { class_type = "LTXVEmptyLatentAudio", inputs = new { frames_number = p.LtxFrames, frame_rate = 24, batch_size = 1, audio_vae = At("4") } },
            ["10"] = new { class_type = "LTXVConcatAVLatent", inputs = new { video_latent = At("8"), audio_latent = At("9") } },
            ["11"] = new { class_type = "LTXVDualCFGGuider", inputs = new { model = At("1"), positive = At("7"), negative = At("7", 1), video_cfg = 1.0, audio_cfg = 1.0 } },
            ["12"] = new { class_type = "RandomNoise", inputs = new { noise_seed = p.Seed } },
            ["13"] = new { class_type = "KSamplerSelect", inputs = new { sampler_name = "euler_ancestral" } },
            ["14"] = new { class_type = "ManualSigmas", inputs = new { sigmas = "1.0, 0.99375, 0.9875, 0.98125, 0.975, 0.909375, 0.725, 0.421875, 0.0" } },
            ["15"] = new { class_type = "SamplerCustomAdvanced", inputs = new { noise = At("12"), guider = At("11"), sampler = At("13"), sigmas = At("14"), latent_image = At("10") } },
            ["16"] = new { class_type = "LTXVSeparateAVLatent", inputs = new { av_latent = At("15") } },
            ["17"] = new { class_type = "VAEDecodeTiled", inputs = new { samples = At("16"), vae = At("3"), tile_size = 512, overlap = 64, temporal_size = 64, temporal_overlap = 16 } },
            ["18"] = new { class_type = "LTXVAudioVAEDecode", inputs = new { samples = At("16", 1), audio_vae = At("4") } },
            ["19"] = new { class_type = "CreateVideo", inputs = new { images = At("17"), fps = 24.0, audio = At("18") } },
            ["20"] = new { class_type = "SaveVideo", inputs = new { video = At("19"), filename_prefix = "agentdeck/video", format = "auto", codec = "auto" } },
        };
    }

    // ComfyUI's own Wan 2.2 TI2V-5B workflow: GGUF unet (ComfyUI-GGUF), umt5 text encoder, Wan 2.2 VAE, shift 8, 20 uni_pc steps at cfg 5.
    // Verified live on JARVIS 2026-12-18: 49 frames at 640x352 rendered to an mp4 in about 7 minutes with the first model load.
    internal static Dictionary<string, object> Graph(string unet, VideoPrompts p)
    {
        static object[] At(string node, int slot = 0) => [node, slot];
        var (width, height) = p.Size;
        return new()
        {
            ["1"] = new { class_type = "UnetLoaderGGUF", inputs = new { unet_name = unet } },
            ["2"] = new { class_type = "CLIPLoader", inputs = new { clip_name = "umt5_xxl_fp8_e4m3fn_scaled.safetensors", type = "wan" } },
            ["3"] = new { class_type = "VAELoader", inputs = new { vae_name = "Wan2.2_VAE.safetensors" } },
            ["4"] = new { class_type = "ModelSamplingSD3", inputs = new { model = At("1"), shift = 8.0 } },
            ["6"] = new { class_type = "CLIPTextEncode", inputs = new { text = p.Positive, clip = At("2") } },
            ["7"] = new { class_type = "CLIPTextEncode", inputs = new { text = p.Negative.Length > 0 ? p.Negative : "blurry, static, low quality, watermark, text, deformed", clip = At("2") } },
            ["5"] = new { class_type = "Wan22ImageToVideoLatent", inputs = new { vae = At("3"), width, height, length = p.Frames, batch_size = 1 } },
            ["10"] = new { class_type = "KSampler", inputs = new { seed = p.Seed, steps = 20, cfg = 5.0, sampler_name = "uni_pc", scheduler = "simple", denoise = 1.0,
                model = At("4"), positive = At("6"), negative = At("7"), latent_image = At("5") } },
            ["8"] = new { class_type = "VAEDecode", inputs = new { samples = At("10"), vae = At("3") } },
            ["11"] = new { class_type = "CreateVideo", inputs = new { images = At("8"), fps = 24 } },
            ["9"] = new { class_type = "SaveVideo", inputs = new { video = At("11"), filename_prefix = "agentdeck/video", format = "auto", codec = "auto" } },
        };
    }

    /// <summary>Renders on ComfyUI and saves the mp4 in folder. Local chat models leave the GPU first, as for images.</summary>
    internal static Task<string> ComfyAsync(Uri server, string unet, VideoPrompts prompts, string folder, CancellationToken ct, HttpMessageHandler? handler = null) =>
        ComfyAsync(server, Graph(unet, prompts), folder, ct, handler);

    internal static async Task<string> ComfyAsync(Uri server, Dictionary<string, object> graph, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false }, handler is null) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(60) };
        if (handler is null) await OllamaClient.ReleaseGpuAsync(ct);
        var mp4 = await ImageGeneration.ComfyRunAsync(client, server, graph, "video", 3600, handler is null ? 1000 : 1, ct);
        if (mp4.Length < 12 || !mp4.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidOperationException("ComfyUI did not return an mp4 video.");
        Directory.CreateDirectory(folder); var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllBytesAsync(path, mp4, ct); return path;
    }

    internal static Task<string[]> UnetsAsync(Uri server, CancellationToken ct) => ChoicesAsync(server, "UnetLoaderGGUF", "unet_name", ct);

    /// <summary>The files a ComfyUI loader node offers, e.g. ("CLIPLoader", "clip_name"). A node that is missing gives none.</summary>
    internal static async Task<string[]> ChoicesAsync(Uri server, string node, string input, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
        var info = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("object_info/" + node, ct));
        // [node].input.required.<input>[0] lists the files.
        return info.RootElement.Get(node).Get("input").Get("required").Get(input).Items().FirstOrDefault().Items().Select(e => e.GetString()).OfType<string>().ToArray();
    }
}
