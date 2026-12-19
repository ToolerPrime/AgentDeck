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
}

/// <summary>video_generate: local video on ComfyUI (Wan 2.2 TI2V-5B GGUF), the same way image_generate makes pictures. Cloud video
/// (Runway, fal.ai) stays a Store connector that Codex and Claude call; this tool never sends a prompt off the PC.</summary>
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
        return (ImageGeneration.AnimeRx.IsMatch(goal) ? wan.FirstOrDefault(u => ImageGeneration.AnimeRx.IsMatch(u)) : null) ?? wan.FirstOrDefault();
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
    internal static async Task<string> ComfyAsync(Uri server, string unet, VideoPrompts prompts, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false }, handler is null) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(60) };
        if (handler is null) await OllamaClient.ReleaseGpuAsync(ct);
        var mp4 = await ImageGeneration.ComfyRunAsync(client, server, Graph(unet, prompts), "video", 3600, handler is null ? 1000 : 1, ct);
        if (mp4.Length < 12 || !mp4.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidOperationException("ComfyUI did not return an mp4 video.");
        Directory.CreateDirectory(folder); var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllBytesAsync(path, mp4, ct); return path;
    }

    internal static async Task<string[]> UnetsAsync(Uri server, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
        var info = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("object_info/UnetLoaderGGUF", ct));
        // ["UnetLoaderGGUF"].input.required.unet_name[0] lists the GGUF files; a missing ComfyUI-GGUF node gives none.
        return info.RootElement.Get("UnetLoaderGGUF").Get("input").Get("required").Get("unet_name").Items().FirstOrDefault().Items().Select(e => e.GetString()).OfType<string>().ToArray();
    }
}
