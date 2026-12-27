using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>OpenRouter (openrouter.ai): one OpenAI-compatible key for the full hosted catalog (chat, vision, image generation, speech).
/// Reached with OPENROUTER_API_KEY from Settings > API keys. Its models join the roster as cloud models (Source "openrouter"):
/// local-only chats and Going Dark leave them out, rentals allowed or not.</summary>
internal static class OpenRouter
{
    internal const string KeyName = "OPENROUTER_API_KEY";
    internal const string Source = "openrouter";
    internal static readonly Uri Base = new("https://openrouter.ai/api/v1/");

    // Curated flagships stay at the top of the roster; every other catalog model follows and can still be searched, picked or routed.
    internal static readonly string[] Picks = ["amazon/ergo-1.0", "moonshotai/kimi-k3.1-pro", "~moonshotai/kimi-pro-latest", "deepseek/deepseek-v4.1-flash-1214",
        "~deepseek/deepseek-pro-latest", "z-ai/glm-5.4", "minimax/minimax-m4", "qwen/qwen4-max", "mistralai/mistral-large-4-0", "x-ai/grok-4.7",
        "mistralai/mistral-5-nano", "mistralai/mistral-5-flash", "nvidia/nemotron-3-nano-30b-a3b", "~deepseek/deepseek-flash-latest"];

    static readonly Dictionary<string, string[]> voices = new(StringComparer.Ordinal);
    static LocalModel[] last = [];

    public static async Task<LocalModel[]> DiscoverAsync(string? key, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return [];
        try
        {
            using var http = Client(key, TimeSpan.FromSeconds(20), handler);
            var pages = new List<JsonElement>();
            var path = "models?output_modalities=all&limit=500";
            for (var page = 0; page < 20; page++)
            {
                using var json = JsonDocument.Parse(await http.GetStringAsync(path, ct));
                pages.AddRange(json.RootElement.Get("data").Items().Select(m => m.Clone()));
                if (json.RootElement.Get("links").Str("next") is not { Length: > 0 } next) break;
                var q = next.IndexOf('?');
                path = q >= 0 ? "models" + next[q..] : next.TrimStart('/');
                if (path.StartsWith("api/v1/", StringComparison.Ordinal)) path = path[7..];
            }
            last = Models(pages, key);
            return last;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) { return []; }
    }

    internal static LocalModel[] Models(JsonElement list, string key) => Models(list.Get("data").Items(), key);

    internal static LocalModel[] Models(IEnumerable<JsonElement> data, string key)
    {
        voices.Clear();
        var models = data.Select(m => (Id: m.Str("id"), M: m)).Where(m => m.Id is { Length: > 0 and <= 200 } && m.Id.All(c => !char.IsControl(c)))
            .DistinctBy(m => m.Id)
            .OrderBy(m => Rank(m.Id!)).ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Select(m => Read(m.Id!, m.M, key)).ToArray();
        last = models;
        return models;
    }

    internal static int Rank(string id)
    {
        var trimmed = id.TrimStart('~');
        var index = Array.FindIndex(Picks, p => p == id || p.TrimStart('~') == trimmed);
        return index >= 0 ? index : Picks.Length;
    }

    internal static LocalModel[] Known => last;

    static LocalModel Read(string id, JsonElement m, string key)
    {
        if (m.Get("supported_voices").Items().Select(v => v.GetString()).OfType<string>().Where(v => v.Length > 0).ToArray() is { Length: > 0 } listed)
            voices[id] = listed;
        return new LocalModel($"OpenRouter · {id.TrimStart('~')}", Capabilities(m), Source: Source, Device: "OpenRouter API (cloud)", ContextTokens: m.Int("context_length") ?? 0)
            { Server = new("OpenRouter", Base, id, key), UsdPerMillion = UsagePreference.Blend(PerMillion(m, "prompt"), PerMillion(m, "completion")) };
    }

    /// <summary>Capabilities from OpenRouter architecture and supported_parameters. Missing architecture is treated as text chat, as older fixtures expect.</summary>
    internal static string[] Capabilities(JsonElement m)
    {
        var input = Modalities(m, "input_modalities");
        var output = Modalities(m, "output_modalities");
        var caps = new List<string>();
        if (output.Count == 0 || output.Contains("text")) caps.Add("completion");
        var parameters = m.Get("supported_parameters");
        if (parameters.ValueKind == JsonValueKind.Array && parameters.Items().Any(p => p.GetString() == "tools")) caps.Add("tools");
        if (parameters.ValueKind == JsonValueKind.Array && parameters.Items().Any(p => p.GetString() is "reasoning" or "include_reasoning" or "reasoning_effort")) caps.Add("thinking");
        if (input.Contains("image")) caps.Add("vision");
        if (input.Contains("audio")) caps.Add("audio");
        if (output.Contains("image")) caps.Add("image");
        if (output.Contains("speech") || output.Contains("audio")) caps.Add("speech");
        return [.. caps];
    }

    static HashSet<string> Modalities(JsonElement m, string field) =>
        [.. m.Get("architecture").Get(field).Items().Select(p => p.GetString()).OfType<string>()];

    // OpenRouter lists prices as text, in USD for one token.
    static double? PerMillion(JsonElement model, string part) =>
        double.TryParse(model.Get("pricing").Str(part), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var usd) ? usd * 1_000_000 : null;

    internal static bool ImageModel(LocalModel m) => m.Source == Source && m.Capabilities.Contains("image");
    internal static bool SpeechModel(LocalModel m) => m.Source == Source && m.Capabilities.Contains("speech");
    internal static bool AudioIn(LocalModel m) => m.Capabilities.Contains("audio");

    internal static bool NamesOpenRouter(string? text) =>
        text is { Length: > 0 } && text.Contains("openrouter", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a picture or speech may be charged to OpenRouter: the person asked for it or its model, or allowed paid APIs. An agent's own pick is not enough.</summary>
    internal static bool MaySpend(bool allowPaid, string? model, string asked) =>
        allowPaid || NamesOpenRouter(asked) || CatalogId(model) && asked.Contains(model!.Split('/')[^1].Split(':')[0], StringComparison.OrdinalIgnoreCase);
    internal const string Unasked = "OpenRouter charges for this and the person did not ask for it. Ask them first, or they can allow paid APIs in Settings.";

    internal static bool CatalogId(string? model) => model is { Length: > 0 } && model.Contains('/') && !model.Contains('\\');

    internal static bool WantsImage(string? model, string goal) =>
        model is "openrouter" || NamesOpenRouter(goal) || Named(model, ImageModel) || CatalogId(model);

    internal static bool WantsSpeech(string? model, string goal) =>
        model is "openrouter" || NamesOpenRouter(goal) || Named(model, SpeechModel) || CatalogId(model);

    internal static LocalModel? FindImage(string? name) => Named(name, ImageModel) ? Find(name, ImageModel) : name is "openrouter" or "auto" or null or "" ? DefaultImage() : null;
    internal static LocalModel? FindSpeech(string? name) => Named(name, SpeechModel) ? Find(name, SpeechModel) : name is "openrouter" ? DefaultSpeech() : null;

    static bool Named(string? name, Func<LocalModel, bool> match) => Find(name, match) is not null;

    static LocalModel? Find(string? name, Func<LocalModel, bool> match)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "auto" or "openrouter") return null;
        var trimmed = name.StartsWith("OpenRouter · ", StringComparison.Ordinal) ? name["OpenRouter · ".Length..] : name;
        trimmed = trimmed.Split(" @ ")[0];
        return last.FirstOrDefault(m => match(m) && (m.Server?.Model == trimmed || m.Server?.Model?.TrimStart('~') == trimmed.TrimStart('~')
            || m.Name.Equals("OpenRouter · " + trimmed.TrimStart('~'), StringComparison.OrdinalIgnoreCase) || m.Label.Equals(name, StringComparison.OrdinalIgnoreCase)));
    }

    internal static LocalModel? DefaultImage() => last.FirstOrDefault(m => ImageModel(m) && Rank(m.Server!.Model) < Picks.Length) ?? last.FirstOrDefault(ImageModel);
    internal static LocalModel? DefaultSpeech() => last.FirstOrDefault(m => SpeechModel(m) && m.Server?.Model == "qwen/qwen-audio-3.1-tts-plus")
        ?? last.FirstOrDefault(SpeechModel);

    /// <summary>Chat, vision, image-only or speech-only turn against OpenRouter. Local servers keep their own text route.</summary>
    public static async Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct, object? schema, Attachment[]? audio = null, HttpMessageHandler? handler = null)
    {
        var server = model.Server ?? throw new InvalidOperationException("This model is not served by OpenRouter.");
        if (!Hosted(server)) throw new UnauthorizedAccessException("OpenRouter calls must use the OpenRouter API.");
        if (SpeechModel(model) && !model.Completion)
        {
            var folder = MediaFolder();
            var path = await SpeakAsync(server.Key!, server.Model, prompt, folder, ct, handler);
            delta(path);
            return new AgentResult(path, null, null);
        }
        if (ImageModel(model) && !model.Completion)
        {
            var path = await GenerateImageAsync(server.Key!, server.Model, prompt, MediaFolder(), ct, handler);
            delta(path);
            return new AgentResult(path, null, null);
        }
        if (!model.Completion) throw new InvalidOperationException($"{model.Name} is not a chat, image or speech model.");
        if (images.Length > 0 && !model.Vision) throw new InvalidOperationException($"{model.Name} does not report the required capabilities.");
        if (audio is { Length: > 0 } && !AudioIn(model)) audio = [];
        using var http = Client(server.Key!, Timeout.InfiniteTimeSpan, handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(ChatRequest(server.Model, LocalSkills.Augment(prompt), images, audio ?? [], stream: true, schema).ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            string? message = null;
            try { message = JsonDocument.Parse(body).RootElement.Get("error") is var e && e.ValueKind == JsonValueKind.String ? e.GetString() : e.Str("message"); }
            catch (JsonException) { }
            var text = $"OpenRouter: {TextSafety.Clean(message ?? response.ReasonPhrase ?? response.StatusCode.ToString())}";
            if (message?.Contains("context", StringComparison.OrdinalIgnoreCase) == true) throw new InvalidOperationException(text + " (context length)");
            throw new HttpRequestException(text, null, response.StatusCode);
        }
        return await LocalInference.ReadCompletionAsync(response, delta, ct, "OpenRouter", schema is not null);
    }

    internal static JsonObject ChatRequest(string model, string prompt, Attachment[] images, Attachment[] audio, bool stream, object? schema)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = prompt } };
        foreach (var image in images)
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = DataUrl(image) } });
        foreach (var clip in audio)
            content.Add(new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject { ["data"] = Convert.ToBase64String(File.ReadAllBytes(clip.Path)), ["format"] = AudioFormat(clip.Name) } });
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = images.Length + audio.Length == 0 ? prompt : content } },
            ["stream"] = stream,
            ["temperature"] = 0.2
        };
        if (stream) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (schema is not null) body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "result", ["schema"] = JsonSerializer.SerializeToNode(schema) } };
        return body;
    }

    internal static JsonObject ImageRequest(string model, string prompt) => new()
    {
        ["model"] = model, ["prompt"] = prompt, ["n"] = 1, ["response_format"] = "b64_json"
    };

    internal static JsonObject SpeechRequest(string model, string text, string? voice) => new()
    {
        ["model"] = model, ["input"] = text, ["response_format"] = "mp3", ["voice"] = voice
    };

    public static async Task<string> GenerateImageAsync(string key, string model, string prompt, string folder, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (prompt.Trim().Length is < 1 or > 12000) throw new InvalidOperationException("Image prompts must contain 1 to 12,000 characters.");
        using var http = Client(key, TimeSpan.FromMinutes(4), handler);
        using var response = await http.PostAsync("images/generations", new StringContent(ImageRequest(model, prompt.Trim()).ToJsonString(), Encoding.UTF8, "application/json"), ct);
        var body = Encoding.UTF8.GetString(await ReadLimitedAsync(response.Content, 28 * 1024 * 1024, ct));
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"OpenRouter image generation returned {(int)response.StatusCode}: {TextSafety.Clean(body.Length > 300 ? body[..300] : body)}");
        using var json = JsonDocument.Parse(body);
        var first = json.RootElement.Get("data").Items().FirstOrDefault();
        byte[] bytes;
        if (first.Str("b64_json") is { Length: > 0 } encoded) bytes = Convert.FromBase64String(encoded);
        else if (first.Str("url") is { Length: > 0 } url)
        {
            using var download = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            using var fetched = await download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            fetched.EnsureSuccessStatusCode();
            bytes = await ReadLimitedAsync(fetched.Content, 20 * 1024 * 1024, ct);
        }
        else throw new InvalidOperationException("OpenRouter returned no image data.");
        return await SaveImageAsync(bytes, folder, ct);
    }

    public static async Task<string> SpeakAsync(string key, string model, string text, string folder, CancellationToken ct, HttpMessageHandler? handler = null, string? voice = null)
    {
        text = text.Trim();
        if (text.Length is < 1 or > 20000) throw new InvalidOperationException("Speech text must contain 1 to 20,000 characters.");
        voice ??= voices.GetValueOrDefault(model)?.FirstOrDefault();
        var payload = SpeechRequest(model, text, voice);
        if (voice is null) payload.Remove("voice");
        using var http = Client(key, TimeSpan.FromMinutes(2), handler);
        using var response = await http.PostAsync("audio/speech", new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"OpenRouter speech returned {(int)response.StatusCode}: {TextSafety.Clean(err.Length > 300 ? err[..300] : err)}");
        }
        var bytes = await ReadLimitedAsync(response.Content, 20 * 1024 * 1024, ct);
        if (bytes.Length < 16) throw new InvalidOperationException("OpenRouter returned no usable speech audio.");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "speech-" + Guid.NewGuid().ToString("N") + ".mp3");
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    internal static async Task<string> SaveImageAsync(byte[] bytes, string folder, CancellationToken ct)
    {
        if (bytes.Length > 20 * 1024 * 1024 || bytes.Length < 8) throw new InvalidOperationException("The provider did not return a supported image.");
        var ext = bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71 ? ".png"
            : bytes[0] == 0xFF && bytes[1] == 0xD8 ? ".jpg"
            : throw new InvalidOperationException("The provider did not return a supported PNG or JPEG image.");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ext);
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    static string DataUrl(Attachment image)
    {
        var ext = Path.GetExtension(image.Name).ToLowerInvariant();
        var mime = ext is ".jpg" or ".jpeg" ? "image/jpeg" : ext == ".webp" ? "image/webp" : ext == ".gif" ? "image/gif" : "image/png";
        return $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(image.Path))}";
    }

    static string AudioFormat(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp3" => "mp3", ".wav" => "wav", ".m4a" => "m4a", ".aac" => "aac", ".ogg" => "ogg", ".flac" => "flac", ".wma" => "wma", _ => "wav"
    };

    internal static string MediaFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "media");

    static async Task<byte[]> ReadLimitedAsync(HttpContent content, int max, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidOperationException("OpenRouter returned more data than AgentDeck will keep.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // One click instead of a pasted key: OpenRouter's PKCE sign-in mints a key on the person's own account. A localhost callback on any port is allowed.
    internal static async Task<string> SignInAsync(Action<Uri> openBrowser, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64(RandomNumberGenerator.GetBytes(16));
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var callback = $"http://localhost:{port}/callback";
        openBrowser(new Uri($"https://openrouter.ai/auth?callback_url={Uri.EscapeDataString(callback)}&code_challenge={challenge}&code_challenge_method=S256&key_label=AgentDeck&state={state}"));
        string? code = null;
        using (ct.Register(listener.Stop))
            while (code is null)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { ct.ThrowIfCancellationRequested(); throw; }
                var q = ctx.Request.QueryString;
                var denied = q["error"] is { Length: > 0 };
                if (ctx.Request.Url?.AbsolutePath == "/callback" && q["state"] == state && q["code"] is { Length: > 0 } got) code = got;
                var page = Encoding.UTF8.GetBytes("<p style='font-family:Segoe UI,sans-serif'>" + (code is not null ? "AgentDeck is connected to OpenRouter. You can close this tab."
                    : denied ? "OpenRouter sign-in was cancelled." : "Waiting for OpenRouter sign-in.") + "</p>");
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(page, ct);
                ctx.Response.Close();
                if (denied) throw new InvalidOperationException("OpenRouter sign-in was cancelled.");
            }
        using var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(20);
        using var response = await http.PostAsync("https://openrouter.ai/api/v1/auth/keys",
            JsonContent.Create(new { code, code_verifier = verifier, code_challenge_method = "S256" }), ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"OpenRouter refused the sign-in ({(int)response.StatusCode}). Try again.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.Str("key") ?? throw new InvalidOperationException("OpenRouter sent no key. Try again.");
    }

    internal static bool Hosted(OpenAiServer server) => server.Key is not null && server.Base.Host == Base.Host;

    internal static HttpClient Client(string key, TimeSpan timeout, HttpMessageHandler? handler = null) => Venice.Client(key, timeout, handler, Base);
}
