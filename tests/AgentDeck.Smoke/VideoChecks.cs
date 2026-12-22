using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using AgentDeck;

/// <summary>video_generate: a video request is never a silent no-op, the tool is offered when it fires, and the ComfyUI round trip saves an mp4.
/// AGENTDECK_VIDEO_LIVE=1 also renders a real 2 second clip on this PC's ComfyUI.</summary>
internal static class VideoChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class FakeComfy(byte[] video) : HttpMessageHandler
    {
        public string Queued = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/prompt" && request.Method == HttpMethod.Get) return Json("""{"exec_info":{"queue_remaining":0}}""");
            if (path == "/prompt") { Queued = await request.Content!.ReadAsStringAsync(ct); return Json("{\"prompt_id\":\"p1\"}"); }
            if (path == "/history/p1") return Json("{\"p1\":{\"status\":{\"status_str\":\"success\"},\"outputs\":{\"9\":{\"images\":[{\"filename\":\"video_00001_.mp4\",\"subfolder\":\"agentdeck\",\"type\":\"output\"}],\"animated\":[true]}}}}");
            if (path == "/view") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(video) };
            return Json("{}");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public static async Task RunAsync()
    {
        var before = VideoGeneration.LocalReady;
        try
        {
            VideoGeneration.LocalReady = () => true;
            foreach (var ask in new[] { "make a 5 second video of a cat", "generate a video of waves on a beach", "render a clip of a rocket launch", "animate a dragon flying over mountains" })
                Require(TaskNeeds.Analyze(ask, null, false) is { VideoGeneration: true, NoExecutor: null } n && WorkspaceSession.Names(n, null).Contains("video_generate") && n.Tools,
                    "Video request with ComfyUI on this PC gets video_generate: " + ask);
            Require(!TaskNeeds.Analyze("what is a good video editor?", null, false).VideoGeneration && !TaskNeeds.Analyze("make me a photo of a red car", null, false).VideoGeneration, "Questions and pictures are not video jobs");
            VideoGeneration.LocalReady = () => false;
            var none = TaskNeeds.Analyze("make a 5 second video of a cat", null, false);
            Require(none.VideoGeneration || none.Connector || none.NoExecutor == "video generation", "Without ComfyUI a video request is never a silent no-op: it routes to a connector or says what to connect");
        }
        finally { VideoGeneration.LocalReady = before; }

        Require(VideoGeneration.Seconds("a 7 second clip") == 7 && VideoGeneration.Seconds("a 30 second clip") == 10 && VideoGeneration.Seconds("a clip") == 5, "Length is read from the request and kept to 2 to 10 seconds");
        Require(VideoGeneration.AspectOf("a tiktok of a dog") == "9:16" && VideoGeneration.AspectOf("square video") == "1:1" && VideoGeneration.AspectOf("a video") == "16:9", "Shape follows the request: vertical, square or wide");
        Require(new VideoPrompts("x", Seconds: 5).Frames == 121 && new VideoPrompts("x", Seconds: 2).Frames % 4 == 1 && new VideoPrompts("x", Aspect: "9:16").Size == (544, 960), "Frames are 24 fps in 4n+1 steps; sizes are multiples of 32");
        string[] unets = ["Wan2.2-I2V-A14B-HighNoise-Q4_K_M.gguf", "Wan2.2-TI2V-5B-Q8_0.gguf", "ltx-2.5-22b-distilled-Q4_K_M.gguf"];
        Require(VideoGeneration.Pick(unets, "a cat") == "Wan2.2-TI2V-5B-Q8_0.gguf" && VideoGeneration.Pick(["flux.gguf"], "a cat") is null, "The Wan 2.2 TI2V model is picked; with none, no model is guessed");
        Require(VideoGeneration.Pick([.. unets, "Wan2.2-TI2V-5B-anime-Q8_0.gguf"], "an anime girl dancing") == "Wan2.2-TI2V-5B-anime-Q8_0.gguf", "An anime request prefers an anime Wan finetune when one is installed");

        string[] styles = ["Wan2.2-TI2V-5B-cartoon.gguf", "Wan2.2-TI2V-5B-realistic.gguf", .. unets];
        Require(VideoGeneration.Pick(styles, "a hand-drawn cartoon of a castle") == styles[0]
            && VideoGeneration.Pick(styles, "a realistic clip of a castle") == styles[1]
            && VideoGeneration.Pick(styles, "a castle") == unets[1]
            && !VideoGeneration.PrefersLtx("auto", "silent clip of a talking bird")
            && VideoGeneration.PrefersLtx("auto", "a cartoon with lip sync")
            && !VideoGeneration.PrefersLtx("wan", "a cartoon with lip sync"),
            "Video style honors matching installed weights, a neutral fallback, explicit silence and a named engine");

        var mp4 = new byte[64]; "ftypisom"u8.CopyTo(mp4.AsSpan(4));
        var fake = new FakeComfy(mp4);
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-video-" + Guid.NewGuid().ToString("N"));
        var saved = await VideoGeneration.ComfyAsync(new Uri("http://127.0.0.1:8188/"), "Wan2.2-TI2V-5B-Q8_0.gguf", new("a cat walking", Seconds: 3, Seed: 9), folder, CancellationToken.None, fake);
        Require(saved.EndsWith(".mp4") && File.ReadAllBytes(saved).SequenceEqual(mp4) && fake.Queued.Contains("UnetLoaderGGUF") && fake.Queued.Contains("SaveVideo") && fake.Queued.Contains("\"length\":73"),
            "The Wan graph is queued on ComfyUI and the mp4 it returns is saved");
        await Require2(async () => await VideoGeneration.ComfyAsync(new Uri("http://127.0.0.1:8188/"), "w.gguf", new("x"), folder, CancellationToken.None, new FakeComfy(new byte[64])), "A file that is not an mp4 is refused");
        Directory.Delete(folder, true);

        // LTX 2.5: only a complete set (GGUF, with-proj encoder, both VAEs) is used; the plain Gemma file found on JARVIS is not enough.
        string[] ltxUnets = ["Wan2.2-TI2V-5B-Q8_0.gguf", "ltx-2.5-22b-distilled-Q4_K_M.gguf"], vaes = ["Wan2.2_VAE.safetensors", "ltx-2.5-video-vae-conv-bf16.safetensors", "ltx-2.5-audio-vae-bf16.safetensors"];
        Require(VideoGeneration.Ltx(ltxUnets, ["LTX-2.5-text_encoder-INT8-ConvRot.safetensors"], vaes) is { Unet: not null, Encoder: null }, "LTX without the with-proj text encoder is reported as missing it, not run with the wrong encoder");
        var ltx = VideoGeneration.Ltx(ltxUnets, ["gemma4-12b-with-proj-ltx-2.5-bf16.safetensors", "gemma4-12b-with-proj-ltx-2.5-comfy-int8-convrot.safetensors"], vaes);
        Require(ltx.Encoder == "gemma4-12b-with-proj-ltx-2.5-comfy-int8-convrot.safetensors", "With both LTX encoders installed, the smaller int8 one is used");
        Require(ltx is ("ltx-2.5-22b-distilled-Q4_K_M.gguf", not null, "ltx-2.5-video-vae-conv-bf16.safetensors", "ltx-2.5-audio-vae-bf16.safetensors"), "A complete LTX set is found by name");
        Require(VideoGeneration.PrefersLtx("auto", "a video of a man talking to the camera") && VideoGeneration.PrefersLtx("ltx", "a cat") && !VideoGeneration.PrefersLtx("auto", "a cat walking") && !VideoGeneration.PrefersLtx("wan", "with sound"),
            "LTX is chosen when named or when the request wants sound; Wan stays the default");
        Require(new VideoPrompts("x", Seconds: 5).LtxFrames == 121 && new VideoPrompts("x", Seconds: 3).LtxFrames % 8 == 1 && new VideoPrompts("x", Aspect: "9:16").LtxSize is (480, 832), "LTX frames are 8n+1 at 24 fps and sides are multiples of 32");
        var ltxFake = new FakeComfy(mp4);
        var ltxSaved = await VideoGeneration.ComfyAsync(new Uri("http://127.0.0.1:8188/"), VideoGeneration.LtxGraph(ltx.Unet!, ltx.Encoder!, ltx.VideoVae!, ltx.AudioVae!, new("a man says hello", Seconds: 2, Seed: 3)), folder, CancellationToken.None, ltxFake);
        Require(File.Exists(ltxSaved) && ltxFake.Queued.Contains("LTXVDualCFGGuider") && ltxFake.Queued.Contains("LTXVAudioVAEDecode") && ltxFake.Queued.Contains("\"type\":\"ltxv\"") && ltxFake.Queued.Contains("\"length\":49"),
            "The LTX graph samples sound and picture together and the mp4 is saved");
        Directory.Delete(folder, true);

        // Higgsfield: submitted with the key, polled on its own status link, and the video fetched without the key.
        var hf = new FakeHiggsfield(mp4);
        var said = new List<string>();
        var clip = await Higgsfield.GenerateAsync("id", "secret", new("a red kayak", Seconds: 2, Aspect: "9:16"), folder, said.Add, CancellationToken.None, hf, TimeSpan.Zero);
        Require(File.ReadAllBytes(clip).SequenceEqual(mp4) && hf.Body.Contains("\"duration\":3") && hf.Body.Contains("\"aspect_ratio\":\"9:16\"") && hf.ApiAuth == "Key id:secret" && hf.CdnAuth is null && said.Count > 0,
            "Higgsfield: Kling 4.5 at 3 s minimum, the key sent only to api.higgsfield.ai, the mp4 saved");
        Directory.Delete(folder, true);
        var shaky = await Higgsfield.GenerateAsync("id", "secret", new("x"), folder, _ => { }, CancellationToken.None, new FakeHiggsfield(mp4) { Misses = 1 }, TimeSpan.Zero);
        Require(File.ReadAllBytes(shaky).SequenceEqual(mp4), "Higgsfield: a 503 on a status check or the download is retried, so a paid clip is not lost");
        Directory.Delete(folder, true);
        await Require2(async () => await Task.FromResult(Higgsfield.Own("https://evil.example/requests/1/status")), "A Higgsfield status link on another host is refused, so the key never leaves");
        await Require2(async () => await Higgsfield.GenerateAsync("id", "secret", new("x"), folder, _ => { }, CancellationToken.None, new FakeHiggsfield(mp4) { Final = "nsfw" }, TimeSpan.Zero), "A moderated Higgsfield request is an error, not an empty result");
        Require(DeckTools.IsOpenWorld("video_generate") && GoingDark.LocalOnly(new Settings { GoingDark = true }, false), "Going Dark makes every chat local-only, which refuses the Higgsfield route");

        if (Environment.GetEnvironmentVariable("AGENTDECK_VIDEO_LIVE") == "1")
        {
            var started = DateTime.Now;
            var path = await VideoGeneration.ComfyAsync(ComfyUi.Local, "Wan2.2-TI2V-5B-Q8_0.gguf", new("a red fox running through snow, cinematic", Seconds: 2, Aspect: "1:1", Seed: 7), Path.GetTempPath(), CancellationToken.None);
            Require(new FileInfo(path).Length > 20_000, $"LIVE: ComfyUI rendered a 2 second Wan 2.2 video in {(DateTime.Now - started).TotalSeconds:0} s: {path}");
        }
    }

    private sealed class FakeHiggsfield(byte[] video) : HttpMessageHandler
    {
        public string Body = "", ApiAuth = "", Final = "completed";
        public string? CdnAuth = "unset";
        public int Misses;
        private int polls, statusMisses, cdnMisses;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (request.Method == HttpMethod.Get && (url.Host == "cdn.higgsfield.ai" ? cdnMisses++ : statusMisses++) < Misses) return new(HttpStatusCode.ServiceUnavailable);
            if (url.Host == "cdn.higgsfield.ai") { CdnAuth = request.Headers.Authorization?.ToString(); return new(HttpStatusCode.OK) { Content = new ByteArrayContent(video) }; }
            ApiAuth = request.Headers.Authorization?.ToString() ?? "";
            if (request.Method == HttpMethod.Post) { Body = await request.Content!.ReadAsStringAsync(ct); return Json("{\"status\":\"queued\",\"request_id\":\"r1\",\"status_url\":\"https://api.higgsfield.ai/requests/r1/status\"}"); }
            return Json(polls++ == 0 ? "{\"status\":\"in_progress\"}" : $"{{\"status\":\"{Final}\",\"video\":{{\"url\":\"https://cdn.higgsfield.ai/v.mp4\"}}}}");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static async Task Require2(Func<Task> act, string message)
    {
        try { await act(); }
        catch (InvalidOperationException) { Require(true, message); return; }
        Require(false, message);
    }
}
