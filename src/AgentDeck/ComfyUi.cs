using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>What ComfyUI renders. Seed 0 means a new random one; an empty Model means the best one installed.</summary>
internal sealed record ImagePrompts(string Positive, string Negative = "", string Shape = "square", long Seed = 0, string Model = "")
{
    public (int Width, int Height) Size => Shape switch { "portrait" => (832, 1216), "landscape" => (1216, 832), _ => (1024, 1024) };
}

/// <summary>The image model files a ComfyUI install has.</summary>
internal sealed record ComfyModels(string[] Diffusion, string[] Checkpoints);

// ComfyUI from plain chat: know when the user asks for it, have a local model write the prompts (or take theirs word for word),
// and start ComfyUI when it is not running. The render itself is in ImageGeneration.
internal static partial class ComfyUi
{
    internal static readonly Uri Local = new("http://127.0.0.1:8188/");
    internal const string EntryTitle = "Generated image · ComfyUI";

    internal static bool IsServer(ImageProvider provider) => provider.On && ComputeDevices.Endpoint(provider.Url) is { IsLoopback: true, Port: 8188 };

    // ---------- what the user asked for ----------

    internal static bool Named(string text) => Name().IsMatch(text);

    /// <summary>A request for a picture from ComfyUI, and nothing after it ("then email it" still needs an agent).</summary>
    internal static bool Asks(string text) =>
        !NotAPicture().IsMatch(text) && (Named(text) && (Make().IsMatch(text) || Manual(text) is not null) || Manual(text) is { Positive.Length: > 0, Negative.Length: > 0 });

    /// <summary>"positive: ... negative: ..." typed by the user. Either part may be empty; null when neither label is there.</summary>
    internal static ImagePrompts? Manual(string text)
    {
        static string Line(Match m) => Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim(' ', ',', ';');
        var label = PositiveLabel().Match(text); var positive = Line(label); var negative = Line(NegativeLabel().Match(text));
        return positive.Length + negative.Length == 0 ? null : new(positive, negative, ShapeOf(label.Success ? text[..label.Index] : text));
    }

    internal static string ShapeOf(string text) => Regex.IsMatch(text, @"\b(landscape (?:format|orientation|image|shape)|wide ?screen|(?<!phone )wallpaper|banner|16:9|horizontal (?:format|image|picture))\b", RegexOptions.IgnoreCase) ? "landscape"
        : Regex.IsMatch(text, @"\b(portrait (?:format|orientation|shape)|9:16|vertical (?:format|image|picture)|phone wallpaper|tall image)\b", RegexOptions.IgnoreCase) ? "portrait" : "square";

    /// <summary>The prompts under a finished ComfyUI picture, so "make it darker" can change them. Null for any other message.</summary>
    internal static ImagePrompts? Read(Entry entry)
    {
        if (entry.Author != "AgentDeck" || !entry.Text.StartsWith(EntryTitle, StringComparison.Ordinal)) return null;
        string Field(string name) => Regex.Match(entry.Text, "^" + name + ": (.*)$", RegexOptions.Multiline).Groups[1].Value.Trim();
        return new(Field("Positive"), Field("Negative"), Field("Shape") is { Length: > 0 } shape ? shape : "square", long.TryParse(Field("Seed"), out var seed) ? seed : 0, entry.Text.Split('\n')[0][EntryTitle.Length..].Trim(' ', '·', '\r'));
    }

    internal static string Describe(ImagePrompts p) => $"{EntryTitle} · {p.Model}\n\nPositive: {p.Positive}\n\n{(p.Negative.Length > 0 ? $"Negative: {p.Negative}\n\n" : "")}Shape: {p.Shape}\n\nSeed: {p.Seed}";

    /// <summary>The picture this message wants changed or repeated: a short follow-up right after a ComfyUI picture. Null otherwise.</summary>
    internal static ImagePrompts? FollowUp(string text, IEnumerable<Entry> chat)
    {
        if (text.Length > 300 || !(Again().IsMatch(text) || Tweak().IsMatch(text)) || NotAPicture().IsMatch(text) || ImageGeneration.NamesCodex(text)) return null;
        return chat.Reverse().TakeWhile(e => e.Author != "You").Select(Read).FirstOrDefault(p => p is not null);
    }

    /// <summary>The newest picture in this chat came from ComfyUI, so the next one does too unless the user names another maker.</summary>
    internal static bool LastPicture(IEnumerable<Entry> chat) =>
        chat.LastOrDefault(e => e.Author == "AgentDeck" && e.Text.StartsWith("Generated image", StringComparison.Ordinal)) is { } last && Read(last) is not null;

    /// <summary>The image model named in the request, if any.</summary>
    internal static string? ModelNamed(string text) => Regex.Match(text, @"\b(z[- ]?image|klein|ideogram|schnell|sdxl|noob(ai)?|illustrious|pony|animagine)\b", RegexOptions.IgnoreCase).Value.ToLowerInvariant() switch
        { "" => null, "schnell" => "flux-schnell", var m when m.StartsWith('z') => "z-image", var m => m };

    internal static bool WantsAnother(string text) => Again().IsMatch(text);

    // ---------- prompts written by a local model ----------

    internal static string WriterBrief(string family) => $$"""
        You write prompts for a local image model. Reply with one JSON object and nothing else:
        {"positive": "...", "negative": "...", "shape": "square"}
        positive: {{(family == "sdxl" ? "comma-separated descriptive phrases, the subject first, 25 to 50 words" : "one plain English paragraph of 40 to 90 words")}}. Say what is visible: subject, what it is doing, setting, light, and the camera or art style. Keep every detail the person gave and never change it. Put words that must appear in the picture in double quotes, spelled exactly.
        negative: a short comma-separated list of what to keep out. Start with anything the person said they do not want, then the likely flaws for this kind of picture, such as blurry, low quality, watermark, extra fingers.
        When the person does not want something, also describe its absence in positive ("an empty street with no people"), because this model follows positive better. Never list something the person asked for in negative.
        shape: "square", "portrait" (tall: one standing person, a phone wallpaper, a poster) or "landscape" (wide: scenery, a desktop wallpaper, a banner).
        """;

    /// <summary>Turns a plain request into prompts. With <paramref name="previous"/>, changes that picture's prompts instead of starting over.</summary>
    internal static async Task<ImagePrompts> WriteAsync(string request, string family, ImagePrompts? previous, Func<object[], CancellationToken, Task<string>> chat, CancellationToken ct)
    {
        var ask = previous is null ? "Request: " + request
            : $"Last picture:\npositive: {previous.Positive}\nnegative: {previous.Negative}\nshape: {previous.Shape}\n\nChange it like this and keep everything else the same: {request}";
        var reply = await chat([new { role = "system", content = WriterBrief(family) }, new { role = "user", content = ask }], ct);
        return Parse(reply) is { } p ? p with { Seed = previous?.Seed ?? 0 } : throw new InvalidOperationException("the prompt writer did not answer in the expected form");
    }

    internal static ImagePrompts? Parse(string reply)
    {
        var start = reply.IndexOf('{'); var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var json = JsonDocument.Parse(reply[start..(end + 1)], new JsonDocumentOptions { AllowTrailingCommas = true });
            string Text(string name) => json.RootElement.Get(name) is { } v ? Regex.Replace(v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray()) : v.ToString(), @"\s+", " ").Trim() : "";
            var positive = Text("positive");
            return positive.Length == 0 ? null : new(MainWindow.Cap(positive, 4000), MainWindow.Cap(Text("negative"), 1000), Text("shape") is "portrait" or "landscape" ? Text("shape") : "square");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The request without "use ComfyUI to make a picture of": what is rendered when no model can write the prompts.</summary>
    internal static string Plain(string request)
    {
        request = NegativeLabel().Replace(request, " ");
        var text = Regex.Replace(request, @"\b(?:(?:please|can you|could you|hey|ultron|have|use|using|with|in|via|ask|tell|let|get)\b[\s,]*)*\bcomfy(?: ?ui)?\b[\s,:]*(?:to|and)?\b", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text.Trim(), @"^\s*(?:please\s+)?(?:can you\s+|could you\s+)?(?:do|run|generate|draw|render|paint|make|create|design)\s+(?:me\s+)?(?:(?:an?\s+|some\s+)?(?:image|picture|photo|illustration|generation|render|drawing|painting)s?\s+(?:of\s+)?)?", "", RegexOptions.IgnoreCase).Trim(' ', ',', '.', ':');
        return text.Length > 0 ? text : request.Trim();
    }

    // ---------- the program itself ----------

    private static string? found;
    private static bool searched;

    /// <summary>The ComfyUI folder named in Settings, else one found in the usual places.</summary>
    internal static string? Folder(string? saved)
    {
        if (saved is { Length: > 0 }) return Layout(saved) is null ? null : saved;
        if (searched) return found;
        searched = true;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => d.RootDirectory.FullName)
            .Concat([home, Path.Combine(home, "Desktop"), Path.Combine(home, "Documents"), Path.Combine(home, "Downloads")]).Where(Directory.Exists).ToArray();
        var quiet = new EnumerationOptions { IgnoreInaccessible = true };
        return found = roots.Concat(roots.SelectMany(r => Directory.EnumerateDirectories(r, "*", quiet)))
            .SelectMany(r => new[] { Path.Combine(r, "ComfyUI_windows_portable"), Path.Combine(r, "ComfyUI") }).FirstOrDefault(f => Layout(f) is not null);
    }

    /// <summary>How to start the ComfyUI in a folder: the portable download, or a checkout with its own environment.</summary>
    internal static (string Python, string[] Args)? Layout(string folder)
    {
        string[] common = ["--disable-auto-launch", "--listen", "127.0.0.1", "--port", "8188"];
        var portable = Path.Combine(folder, "python_embeded", "python.exe"); // ComfyUI's own spelling
        if (File.Exists(portable) && File.Exists(Path.Combine(folder, "ComfyUI", "main.py")))
            // The AMD download runs better with PyTorch's own attention (AMD's advice for ROCm).
            return (portable, ["-s", Path.Combine("ComfyUI", "main.py"), "--windows-standalone-build", .. common, .. File.Exists(Path.Combine(folder, "run_amd_gpu.bat")) ? new[] { "--use-pytorch-cross-attention" } : []]);
        return File.Exists(Path.Combine(folder, "main.py")) && new[] { ".venv", "venv" }.Select(v => Path.Combine(folder, v, "Scripts", "python.exe")).FirstOrDefault(File.Exists) is { } python
            ? (python, ["main.py", .. common]) : null;
    }

    private static Process? server;

    internal static async Task<bool> UpAsync(Uri url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        try { using var reply = await http.GetAsync(new Uri(url, "system_stats")); return reply.IsSuccessStatusCode; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }

    /// <summary>Starts ComfyUI if nothing answers on its port, and waits until it does. Only this PC can reach it.</summary>
    internal static async Task EnsureAsync(Uri url, string? folder, Action<string> report, CancellationToken ct)
    {
        if (await UpAsync(url)) return;
        if (!url.IsLoopback || url.Port != Local.Port)
            throw new InvalidOperationException("The configured ComfyUI endpoint did not respond. No local renderer was started.");
        if (folder is null || Layout(folder) is not { } run)
            throw new InvalidOperationException("ComfyUI is not running, and AgentDeck could not find it on this PC. Start it yourself, or set its folder in Settings, Devices and sharing.");
        report("Starting ComfyUI on this PC. Waiting for the local renderer...");
        if (server is not { HasExited: false })
        {
            var start = new ProcessStartInfo(run.Python) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in run.Args) start.ArgumentList.Add(arg);
            try { server?.Dispose(); server = ProcessJob.Start(start); }
            catch (System.ComponentModel.Win32Exception ex) { throw new InvalidOperationException("ComfyUI did not start: " + ex.Message); }
        }
        var startup = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(15);
        while (startup.Elapsed < TimeSpan.FromMinutes(6)) // a cold start from a USB drive measured 256 seconds
        {
            await Task.Delay(1000, ct);
            if (await UpAsync(url)) return;
            // A copy the user was already starting can win the port; ours then exits while theirs comes up.
            if (startup.Elapsed >= nextReport)
            {
                report($"Starting ComfyUI on this PC ({startup.Elapsed.TotalSeconds:0}s). Waiting for port 8188.");
                nextReport += TimeSpan.FromSeconds(15);
            }
            if (server is { HasExited: true } && startup.Elapsed.TotalSeconds > 20) throw new InvalidOperationException($"ComfyUI closed while starting. Run it once from {folder} to see why.");
        }
        throw new InvalidOperationException("ComfyUI on this PC did not respond within 6 minutes. No render was submitted. It may still be starting in the background. Check GPU Manager before retrying.");
    }

    /// <summary>Closes ComfyUI if AgentDeck started it. One the user started is left alone.</summary>
    internal static void Stop()
    {
        try { if (server is { HasExited: false }) server.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        server?.Dispose(); server = null;
    }

    internal static async Task<ComfyModels> ModelsAsync(Uri url, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(30) };
        async Task<string[]> List(string kind) => await http.GetFromJsonAsync<string[]>("models/" + kind, ct) ?? [];
        return new(await List("diffusion_models"), await List("checkpoints"));
    }

    // "comfy" alone is an everyday word ("a comfy chair"), so it only counts after a word that hands work to it.
    [GeneratedRegex(@"\bcomfy ?ui\b|\b(?:use|using|with|via|through|have|ask|tell|let|get)\s+comfy\b(?!\s+(?:chair|sofa|couch|bed|clothes|shoes|blanket|pillow|sweater|looking))", RegexOptions.IgnoreCase)] private static partial Regex Name();
    [GeneratedRegex(@"\b(?:make|create|generate|draw|render|paint|design|produce|imagine|show me|give me|(?:a|an|the|me|some)\s+(?:picture|image|photo)s?|(?:generations?|pictures?|images?|photos?)\s+of)\b", RegexOptions.IgnoreCase)] private static partial Regex Make();
    // Questions about ComfyUI, work on ComfyUI itself, other media, and jobs with a second step.
    [GeneratedRegex(@"^\s*(?:what|how|why|when|where|who|which|is|are|was|does|did|do you|can comfy|should|explain|describe|tell me about|install|update|fix|start|stop|open|close|launch|restart|uninstall|delete|remove comfy)\b|\b(?:write|edit|build|fix|change)\b.{0,60}\b(?:script|code|function|workflow|custom nodes?|plugin|api)\b|\b(?:make|create|generate|render|produce)\b.{0,30}\b(?:videos?|animation|gif|song|music|audio)\b|\b(?:and then|after that)\b|\band (?:also )?(?:send|e-?mail|text|post|upload|save|attach|open|set|use)\s+(?:it|that|this|them|the|me|my|to)\b", RegexOptions.IgnoreCase)] private static partial Regex NotAPicture();
    [GeneratedRegex(@"(?:^|[\s,.;])(?:positive(?:\s+prompts?)?|(?<!negative\s+)prompt)\s*[:=]\s*(.+?)(?=[\s,.;]*\bnegative(?:\s+prompts?)?\s*[:=]|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex PositiveLabel();
    [GeneratedRegex(@"\bnegative(?:\s+prompts?)?\s*[:=]\s*(.+?)(?=[\s,.;]*\bpositive(?:\s+prompts?)?\s*[:=]|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex NegativeLabel();
    private const string Lead = @"^\s*(?:(?:ok|okay|now|and|but|nice|great|cool|perfect|love it|good|hmm|no|please|can you|could you|ultron)[\s,.!]+)*";
    [GeneratedRegex(Lead + @"(?:(?:do|make|give me|try|show me|generate)\s+)?(?:(?:me\s+)?(?:another|one more)(?:\s+(?:one|version|variation|picture|image|take))?|again|(?:it|that|the same(?: one| thing)?) again|a different (?:one|version|take)|redo (?:it|that)|re-?roll(?: it)?)\s*(?:please)?[.!?]*\s*$", RegexOptions.IgnoreCase)] private static partial Regex Again();
    [GeneratedRegex(Lead + @"(?:(?:make|turn|try|give|put|move|zoom|crop|render|redo|change|paint|draw)\s+(?:it|him|her|them|that|this|the|in|out)\b|(?:add|remove|lose|get rid of|take out|swap|replace|use)\s+\w+|(?:more|less|darker|brighter|bigger|smaller|same)\b|(?:without|with)\s+\w+)", RegexOptions.IgnoreCase)] private static partial Regex Tweak();
}
