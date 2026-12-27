using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentDeck;

/// <summary>OpenRouter catalog: every /models entry is kept, picks stay first, capabilities follow architecture, vision/image/speech payloads
/// are serialized, and local-only / Going Dark still refuse the cloud models.</summary>
internal static class OpenRouterChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public string? Auth, Path, Body;
        public List<string> Paths { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Auth = request.Headers.Authorization?.ToString();
            Path = request.RequestUri?.PathAndQuery;
            if (Path is not null) Paths.Add(Path);
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return reply(request);
        }
    }

    const string Catalog = """
        {"data":[
          {"id":"amazon/ergo-1.0","context_length":1048576,"supported_parameters":["tools","reasoning"],"architecture":{"input_modalities":["text"],"output_modalities":["text"]},"pricing":{"prompt":"0.0000002","completion":"0.000001"}},
          {"id":"some/random-model","supported_parameters":["tools"],"architecture":{"input_modalities":["text"],"output_modalities":["text"]}},
          {"id":"deepseek/deepseek-r2","supported_parameters":["reasoning","include_reasoning"],"architecture":{"input_modalities":["text"],"output_modalities":["text"]},"pricing":{"prompt":"0.0000004","completion":"0.0000016"}},
          {"id":"google/gemini-vision","supported_parameters":["tools"],"architecture":{"input_modalities":["text","image","audio"],"output_modalities":["text"]}},
          {"id":"google/gemini-nano-banana-3","architecture":{"input_modalities":["text","image"],"output_modalities":["image","text"]},"pricing":{"prompt":"0.000001","completion":"0.000002"}},
          {"id":"black-forest-labs/flux-3-1-image","architecture":{"input_modalities":["text"],"output_modalities":["image"]}},
          {"id":"qwen/qwen-audio-3.1-tts-plus","architecture":{"input_modalities":["text"],"output_modalities":["speech"]},"supported_voices":["longanlingxin_v3.1"],"pricing":{"prompt":"0.00003","completion":"0"}},
          {"id":"openai/whisper-large","architecture":{"input_modalities":["audio"],"output_modalities":["transcription"]}},
          {"id":"cohere/embed-multilingual-v3.0","architecture":{"input_modalities":["text"],"output_modalities":["embeddings"]}},
          {"id":"amazon/ergo-1.0:batch","supported_parameters":["tools"],"architecture":{"input_modalities":["text"],"output_modalities":["text"]}}
        ],"links":{"next":null}}
        """;

    public static async Task RunAsync()
    {
        var fake = new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Catalog) });
        var models = await OpenRouter.DiscoverAsync("or-key", CancellationToken.None, fake);
        Require(fake.Auth == "Bearer or-key" && fake.Path == "/api/v1/models?output_modalities=all&limit=500",
            "OpenRouter lists every modality from /models?output_modalities=all with the saved key");
        Require(models.Length == 10 && models[0].Name == "OpenRouter · amazon/ergo-1.0" && models.Any(m => m.Name == "OpenRouter · some/random-model")
            && models.Any(m => m.Server?.Model == "amazon/ergo-1.0:batch"),
            "The full catalog is kept, curated picks stay first, and models outside the old 14-pick list are not discarded");
        Require((await OpenRouter.DiscoverAsync(null, CancellationToken.None, fake)).Length == 0 && (await OpenRouter.DiscoverAsync("k", CancellationToken.None, new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") }))).Length == 0,
            "No key or a bad answer means no OpenRouter models, never an error");
        var pages = 0;
        var paged = new Fake(_ =>
        {
            pages++;
            var body = pages == 1
                ? """{"data":[{"id":"amazon/ergo-1.0","architecture":{"input_modalities":["text"],"output_modalities":["text"]}}],"links":{"next":"/api/v1/models?output_modalities=all&offset=500&limit=500"}}"""
                : """{"data":[{"id":"qwen/qwen-audio-3.1-tts-plus","architecture":{"input_modalities":["text"],"output_modalities":["speech"]}}],"links":{"next":null}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var pagedModels = await OpenRouter.DiscoverAsync("or-key", CancellationToken.None, paged);
        Require(pages == 2 && paged.Paths is [var first, var second] && first == "/api/v1/models?output_modalities=all&limit=500"
            && second.Contains("offset=500", StringComparison.Ordinal) && pagedModels.Length == 2 && pagedModels.Any(OpenRouter.SpeechModel),
            "Discovery follows OpenRouter pagination so later pages of image and speech models are not dropped");

        using var parsed = JsonDocument.Parse(Catalog);
        var roster = OpenRouter.Models(parsed.RootElement, "k");
        LocalModel Find(string id) => roster.Single(m => m.Server?.Model == id);
        Require(Find("amazon/ergo-1.0").Capabilities.Contains("completion") && Find("amazon/ergo-1.0").Capabilities.Contains("tools") && Find("amazon/ergo-1.0").Capabilities.Contains("thinking"),
            "A tool-capable chat pick is tagged completion, tools and reasoning");
        Require(Find("deepseek/deepseek-r2") is { } reason && reason.Capabilities.Contains("completion") && reason.Capabilities.Contains("thinking") && !reason.Capabilities.Contains("tools"),
            "A reasoning model without tools is kept and tagged for chat and reasoning");
        Require(Find("google/gemini-vision") is { Vision: true } vision && vision.Capabilities.Contains("audio") && vision.Completion,
            "Vision and audio input come from architecture.input_modalities");
        Require(Find("google/gemini-nano-banana-3") is { Completion: true } both && both.Capabilities.Contains("image") && both.Vision,
            "A multimodal chat model that also draws is tagged completion, vision and image");
        Require(Find("black-forest-labs/flux-3-1-image") is { Completion: false } draw && draw.Capabilities.Contains("image") && OpenRouter.ImageModel(draw),
            "An image-only model is kept, tagged image, and is not treated as a chat model");
        Require(Find("qwen/qwen-audio-3.1-tts-plus") is { Completion: false } tts && tts.Capabilities.Contains("speech") && OpenRouter.SpeechModel(tts),
            "A TTS model such as qwen/qwen-audio-3.1-tts-plus is kept and tagged speech");
        Require(Find("openai/whisper-large") is { Completion: false } && !Find("openai/whisper-large").Capabilities.Contains("speech") && Find("cohere/embed-multilingual-v3.0") is { Completion: false },
            "Transcription and embedding models stay on the roster without being offered as chat");
        Require(Find("amazon/ergo-1.0").UsdPerMillion is { } usd && Math.Abs(usd - .4) < 1e-9 && Find("some/random-model").UsdPerMillion is null,
            "OpenRouter prices blend 3 input to 1 output; a missing price stays unknown");
        Require(ModelCatalog.ProviderOf(Find("google/gemini-vision").Name) == "OpenRouter" && ModelCatalog.LocalTags(Find("google/gemini-vision")).Contains("Vision")
            && ModelCatalog.LocalTags(Find("qwen/qwen-audio-3.1-tts-plus")).Contains("Speech") && ModelCatalog.LocalTags(Find("black-forest-labs/flux-3-1-image")).Contains("Image"),
            "The roster groups OpenRouter models together and tags vision, image and speech");

        var image = Path.Combine(Path.GetTempPath(), "or-vision-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(image, [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0]);
        var chat = OpenRouter.ChatRequest("google/gemini-vision", "what is this?", [new Attachment("shot.png", image, 12, 8, 8)], [], stream: true, schema: null);
        Require(chat["messages"]![0]!["content"] is System.Text.Json.Nodes.JsonArray parts && parts.Count == 2 && parts[1]!["type"]!.GetValue<string>() == "image_url"
            && parts[1]!["image_url"]!["url"]!.GetValue<string>().StartsWith("data:image/png;base64,", StringComparison.Ordinal),
            "Vision chat sends image attachments as OpenRouter image_url parts instead of stripping them");
        var textOnly = OpenRouter.ChatRequest("amazon/ergo-1.0", "hello", [], [], stream: false, schema: null);
        Require(textOnly["messages"]![0]!["content"]!.GetValue<string>() == "hello" && textOnly["stream"]!.GetValue<bool>() == false,
            "Text chat still sends a plain string content body");
        File.Delete(image);

        var audio = Path.Combine(Path.GetTempPath(), "or-audio-" + Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(audio, [0, 1, 2, 3]);
        var heard = OpenRouter.ChatRequest("google/gemini-vision", "transcribe", [], [new Attachment("clip.wav", audio, 4, 0, 0)], stream: false, schema: null);
        Require(heard["messages"]![0]!["content"] is System.Text.Json.Nodes.JsonArray sound && sound[1]!["type"]!.GetValue<string>() == "input_audio"
            && sound[1]!["input_audio"]!["format"]!.GetValue<string>() == "wav",
            "Audio input is forwarded as input_audio when the model lists audio");
        File.Delete(audio);

        Require(OpenRouter.ImageRequest("black-forest-labs/flux-3-1-image", "a red barn") is { } img && img["model"]!.GetValue<string>() == "black-forest-labs/flux-3-1-image"
            && img["response_format"]!.GetValue<string>() == "b64_json",
            "Image generation posts model, prompt and b64_json to the OpenRouter images endpoint");
        Require(OpenRouter.SpeechRequest("qwen/qwen-audio-3.1-tts-plus", "hello", "longanlingxin_v3.1") is { } speech && speech["input"]!.GetValue<string>() == "hello"
            && speech["response_format"]!.GetValue<string>() == "mp3",
            "TTS posts to the OpenAI-compatible /audio/speech shape with mp3 output");

        var png = Convert.ToBase64String([137, 80, 78, 71, 13, 10, 26, 10, 0, 1, 2, 3, 4, 5, 6, 7]);
        var drawCall = new Fake(req => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[{\"b64_json\":\"" + png + "\"}]}") });
        var folder = Path.Combine(Path.GetTempPath(), "or-img-" + Guid.NewGuid().ToString("N"));
        var saved = await OpenRouter.GenerateImageAsync("or-key", "black-forest-labs/flux-3-1-image", "a red barn", folder, CancellationToken.None, drawCall);
        Require(drawCall.Path == "/api/v1/images/generations" && drawCall.Body!.Contains("black-forest-labs/flux-3-1-image") && File.Exists(saved) && saved.EndsWith(".png"),
            "OpenRouter image generation saves the returned PNG from /images/generations");

        var speak = new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("ID3fake-mp3-bytes!!")) });
        var spoken = await OpenRouter.SpeakAsync("or-key", "qwen/qwen-audio-3.1-tts-plus", "hello there", folder, CancellationToken.None, speak);
        Require(speak.Path == "/api/v1/audio/speech" && speak.Body!.Contains("qwen/qwen-audio-3.1-tts-plus") && speak.Body.Contains("longanlingxin_v3.1") && File.Exists(spoken) && spoken.EndsWith(".mp3"),
            "OpenRouter TTS posts /audio/speech, picks a listed voice, and saves the MP3");

        var visionModel = Find("google/gemini-vision");
        var shot = Path.Combine(Path.GetTempPath(), "or-run-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(shot, [137, 80, 78, 71, 13, 10, 26, 10]);
        var stream = new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"a cat\"}}]}\n\ndata: {\"choices\":[{\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n")
        });
        var seen = await OpenRouter.RunAsync(visionModel, "what is this?", [new Attachment("shot.png", shot, 8, 8, 8)], _ => { }, CancellationToken.None, null, handler: stream);
        Require(stream.Path == "/api/v1/chat/completions" && stream.Body!.Contains("image_url") && seen.Text.Contains("a cat"),
            "A vision chat turn forwards the image to OpenRouter chat completions and reads the streamed reply");
        File.Delete(shot);

        Require(!OpenRouter.Hosted(new OpenAiServer("LM Studio", new Uri("http://127.0.0.1:1234/v1/"), "m")) && OpenRouter.Hosted(Find("amazon/ergo-1.0").Server!),
            "Only openrouter.ai with a key is treated as hosted OpenRouter");
        Require(await RuntimeAttestation.LocalDispatchBlockerAsync(Find("amazon/ergo-1.0"), new Uri("http://127.0.0.1:11434/"), CancellationToken.None) is { } why && why.Contains("local only"),
            "A local-only chat (and Going Dark) never sends anything to OpenRouter");
        Require(UsagePreference.PaidApi(Find("some/random-model")) && !GoingDark.OnPc(Find("some/random-model")),
            "OpenRouter models count as paid cloud APIs and never as on-PC models");
        Require(CapabilityRouter.Exclusion(Find("black-forest-labs/flux-3-1-image"), new Settings(), TaskNeeds.Analyze("Tell a joke", null, false)) == "cannot chat"
            && CapabilityRouter.Exclusion(Find("google/gemini-vision"), new Settings(AllowPaidApiAuto: true), TaskNeeds.Analyze("what is in this picture?", null, true)) is null,
            "Image-only models cannot take a chat task; a vision model can take an image question");
        Require(OpenRouter.WantsImage("openrouter", "draw a fox") && OpenRouter.WantsImage(null, "draw with OpenRouter") && OpenRouter.WantsImage("black-forest-labs/flux-3-1-image", "draw a fox")
            && !OpenRouter.WantsImage("codex", "draw a fox") && OpenRouter.FindImage("missing/image-model") is null
            && !ImageGeneration.UsesComfy(new(), "draw with OpenRouter", null, false, true, true),
            "Naming OpenRouter selects its image route and does not send the job to ComfyUI");
        Require(OpenRouter.WantsSpeech("qwen/qwen-audio-3.1-tts-plus", "say hello") && OpenRouter.FindSpeech("missing/tts-model") is null,
            "An explicit OpenRouter speech model is required to resolve; a missing id is not treated as the Windows voice");
        Require(!OpenRouter.MaySpend(false, "black-forest-labs/flux-3-1-image", "draw a fox") && !OpenRouter.MaySpend(false, null, "say hello") && !OpenRouter.MaySpend(false, "openrouter", "draw a fox")
            && OpenRouter.MaySpend(false, null, "draw it with OpenRouter") && OpenRouter.MaySpend(false, "black-forest-labs/flux-3-1-image", "draw a fox with flux-3-1-image") && OpenRouter.MaySpend(true, null, "draw a fox"),
            "An agent's own pick never spends OpenRouter credit: the person names it or allows paid APIs");
        var history = LocalServers.OpenAiHistory([new { role = "user", content = "hear this", audio = new[] { new { data = "AAAA", format = "wav" } } }]);
        Require(history[0]!["content"] is System.Text.Json.Nodes.JsonArray audioParts && audioParts[1]!["type"]!.GetValue<string>() == "input_audio",
            "Tool-chat history forwards OpenRouter audio attachments as input_audio parts");
        Require(OpenRouter.FindSpeech("qwen/qwen-audio-3.1-tts-plus")?.Server?.Model == "qwen/qwen-audio-3.1-tts-plus" && OpenRouter.DefaultSpeech()?.Server?.Model == "qwen/qwen-audio-3.1-tts-plus",
            "Speech routing can name qwen/qwen-audio-3.1-tts-plus or fall back to that TTS pick");

        try { Directory.Delete(folder, true); } catch (IOException) { }
    }
}
