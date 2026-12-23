using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

// Each ComfyUI graph is wired end to end; `--comfy klein,ideogram` also renders them on a running ComfyUI.
internal static class ComfyChecks
{
    public static async Task RunAsync(string[]? live = null)
    {
        Require(ImageGeneration.ComfyFamily("") == "klein" && ImageGeneration.ComfyFamily("auto") == "klein" && ImageGeneration.ComfyFamily("ideogram") == "ideogram"
            && ImageGeneration.ComfyFamily("flux-schnell") == "flux-schnell" && ImageGeneration.ComfyFamily("realisticStockPhoto_v10.safetensors") == "sdxl"
            && ImageGeneration.ComfyFamily("flux3-image-klein-nvfp4.safetensors") == "klein", "Image model names pick the right ComfyUI graph, FLUX 3 Klein by default");
        var checkpoints = new ComfyModels([], ["custom.safetensors", "sd_xl_base_1.0.safetensors"]);
        Require(ImageGeneration.ComfyPick("sdxl", null, checkpoints) == checkpoints.Checkpoints[1]
            && ImageGeneration.ComfyPick("custom.safetensors", null, checkpoints) == checkpoints.Checkpoints[0],
            "SDXL prefers the base checkpoint but still honors a named model");
        foreach (var family in new[] { "klein", "flux2-klein", "z-image", "ideogram", "flux-schnell", "sdxl" })
        {
            var graph = JsonSerializer.SerializeToNode(ImageGeneration.ComfyGraph(family, new("a red barn", "people", "landscape", 1)))!.AsObject();
            var links = graph.SelectMany(n => n.Value!["inputs"]!.AsObject()).Select(i => i.Value).OfType<JsonArray>().Select(a => a[0]!.ToString()).ToArray();
            Require(links.All(graph.ContainsKey) && graph["9"]!["class_type"]!.ToString() == "SaveImage" && graph.Count >= 7, $"The {family} graph links only to nodes it has and ends in a saved image");
        }
        var pc = checkpoints with { Diffusion = ["flux3-image-klein-nvfp4.safetensors", "z_image_turbo_int8_convrot.safetensors"] };
        Require(ImageGeneration.ComfyPick("auto", null, pc, 12) == pc.Checkpoints[1] &&
            ImageGeneration.ComfyPick("auto", "z-image", pc, 12) == pc.Checkpoints[1] &&
            ImageGeneration.ComfyPick("z-image", null, pc, 12) == pc.Diffusion[1] &&
            ImageGeneration.ComfyPick("auto", null, pc, 24) == pc.Diffusion[0], "Compact local Auto preserves explicit image picks and larger cards");
        foreach (var own in new[] { true, false })
        {
            var fixture = new QueueFixture(own);
            using var client = new System.Net.Http.HttpClient(fixture) { BaseAddress = ComfyUi.Local };
            await ImageGeneration.FinishComfyAsync(client, "mine", true);
            Require(fixture.Calls.Contains("/interrupt") == own && fixture.Calls.Contains("/free") == own,
                own ? "Cancel interrupts own job and releases idle GPU" : "Cancel leaves other jobs and busy GPU alone");
        }
        var local = new ImageProvider(true, "http://127.0.0.1:8188/", "auto");
        const string truck = "Generate one square image of a blue toy truck on a white background.";
        var needs = TaskNeeds.Analyze(truck, null, false);
        Require(MainWindow.DirectLocalPicture(needs, truck, local) && !MainWindow.DirectLocalPicture(needs, truck + " Use my H200.", local)
            && !MainWindow.DirectLocalPicture(needs with { Browser = true }, truck, local) &&
            !MainWindow.DirectLocalPicture(needs, truck, new ImageProvider()), "Simple picture, remote-only, mixed and unconfigured requests stay separate");
        using (var incomplete = new System.Net.Http.HttpClient(new MissingOutput()) { BaseAddress = ComfyUi.Local })
        {
            try { await ImageGeneration.ComfyRunAsync(incomplete, ComfyUi.Local, new {}, "image", 2, 1, default); Require(false, "No result"); }
            catch (InvalidOperationException e) { Require(e.Message.Contains("finished without"), "A missed history check is polled again; a completed queue without output fails immediately"); }
        }
        Prompts();
        await WriterAsync();
        foreach (var family in live ?? [])
        {
            var started = DateTime.Now;
            var path = await ImageGeneration.ComfyAsync(new Uri("http://127.0.0.1:8188/"), family, new("A single blue toy truck, miniature blue pickup, white seamless studio background, product photo, square", "people, text", Seed: 7), Path.GetTempPath(), CancellationToken.None);
            Require(new FileInfo(path).Length > 100_000, $"ComfyUI rendered {family} in {(DateTime.Now - started).TotalSeconds:0} s: {path}");
        }
    }

    // Plain chat in, the right picture job out.
    private static void Prompts()
    {
        foreach (var yes in new[] { "use comfyui to make a castle on a hill", "Have Comfy UI do a generation of a red dragon", "can you get comfy to draw me a cat", "ComfyUI: picture of a boy reading files in a folder", "positive: a castle\nnegative: people" })
            Require(ComfyUi.Asks(yes) && TaskNeeds.Analyze(yes, null, false) is { ImageGeneration: true, Files: false, Browser: false, Terminal: false, Edits: false }, $"ComfyUI picture request: \"{yes.Replace('\n', ' ')}\"");
        foreach (var no in new[] { "what is comfyui?", "write a script that uses comfyui to generate images", "update comfyui", "make me a comfy blanket plan", "use comfyui to make a castle and email it to Sam", "can comfyui make videos?", "I want a comfy chair picture" })
            Require(!ComfyUi.Asks(no), $"Not a plain ComfyUI picture request: \"{no}\"");

        Require(ComfyUi.Manual("Use ComfyUI, portrait format\npositive: a knight,\n  silver armor\nnegative prompt: blurry, extra fingers") is { Positive: "a knight, silver armor", Negative: "blurry, extra fingers", Shape: "portrait" },
            "Prompts the user types are taken word for word, with the shape they asked for");
        Require(ComfyUi.Manual("use comfyui to make a market, negative: people") is { Positive: "", Negative: "people" } && ComfyUi.Manual("positive: a fox\nnegative: ") is { Positive: "a fox", Negative: "" } && ComfyUi.Manual("a fox") is null,
            "Either prompt can be left out, and then only that one is written for the user");
        Require(ComfyUi.Plain("Use ComfyUI to make me a picture of a lighthouse at dusk") == "a lighthouse at dusk" && ComfyUi.Plain("hey ultron, can you have comfy ui draw a fox, negative: snow") == "a fox", "The request loses \"use ComfyUI to make\" before it becomes a prompt");

        var made = new ImagePrompts("a fox in snow", "people", "landscape", 42, "FLUX.2 Klein");
        Entry You(string text) => new("You", text, []); Entry Deck(string text) => new("AgentDeck", text, []);
        Require(ComfyUi.Read(Deck(ComfyUi.Describe(made))) == made && ComfyUi.Read(Deck("Generated image · Codex")) is null && ComfyUi.Read(You(ComfyUi.Describe(made))) is null, "A finished picture keeps its prompts, shape, seed and model in the chat");
        Entry[] chat = [You("use comfyui to make a fox"), Deck(ComfyUi.Describe(made)), Deck("Here's your image.")];
        foreach (var follow in new[] { "make it darker", "ok now add a red scarf", "another one", "do it again", "without the snow", "nice, zoom in on the face" })
            Require(ComfyUi.FollowUp(follow, chat) == made, $"\"{follow}\" changes the picture above it");
        foreach (var other in new[] { "make me a meal plan", "what time is it", "make it darker with codex", "thanks!" })
            Require(ComfyUi.FollowUp(other, chat) is null, $"\"{other}\" is a new request");
        Require(ComfyUi.FollowUp("make it shorter", [.. chat, You("write a poem"), Deck("Roses are red")]) is null && ComfyUi.WantsAnother("give me another one") && !ComfyUi.WantsAnother("add another tree"), "Only the message right after a picture can change it");
        Require(ComfyUi.LastPicture(chat) && !ComfyUi.LastPicture([.. chat, Deck("Generated image · Codex")]), "A chat stays with whoever made its last picture");

        ImageProvider none = new(), own = new(true, "http://127.0.0.1:8188", "auto");
        bool Comfy(string goal, ImageProvider? p = null, string? model = null, bool installed = true, bool codex = true, bool on = false) => ImageGeneration.UsesComfy(p ?? none, goal, model, on, installed, codex);
        Require(Comfy("use comfyui to make a cat") && Comfy("make a cat", own) && Comfy("make a cat", model: "klein") && Comfy("make a cat", codex: false) && Comfy("draw a dog", on: true)
            && !Comfy("make a cat") && !Comfy("use codex to make a cat", own, on: true) && !Comfy("make a cat", codex: false, installed: false), "ComfyUI draws when named, saved, continued or the only one allowed; Codex still draws the rest");

        var have = new ComfyModels(["flux-2-klein-4b.safetensors", "z_image_turbo_int8_convrot.safetensors", "Wan2.2.safetensors"], []);
        Require(ImageGeneration.ComfyPick("auto", null, have).StartsWith("flux-2") && ImageGeneration.ComfyPick("z-image", null, have).StartsWith("z_image") && ImageGeneration.ComfyPick("Z-Image Turbo", null, have).StartsWith("z_image") && ImageGeneration.ComfyPick("sdxl", null, have).StartsWith("flux-2")
            && ImageGeneration.ComfyPick(null, null, new([], ["juggernaut.safetensors"])) == "juggernaut.safetensors", "The model is one ComfyUI has, the named one when it is there");
        Require(ImageGeneration.ContentFamily("draw an anime girl") == "sdxl" && ImageGeneration.ContentFamily("a poster that says SALE") == "ideogram" && ImageGeneration.ContentFamily("a photo of a dog") == "z-image" && ImageGeneration.ContentFamily("a fox") is null,
            "Content type picks the family: anime to sdxl, words to ideogram, photo to z-image");
        Require(ImageGeneration.ComfyPick(null, "sdxl", new(["flux-2-klein-4b.safetensors"], ["noobaiXL_v10.safetensors", "juggernaut.safetensors"])) == "noobaiXL_v10.safetensors"
            && ImageGeneration.ComfyPick("pony", null, new([], ["ponyDiffusionV6XL.safetensors"])) == "ponyDiffusionV6XL.safetensors", "Anime routes to an anime checkpoint, and a named anime model is honored");
        var media = new ComfyModels(["Wan2.2-I2V-A14B-HighNoise-Q4_K_M.gguf", "ltx-2.5.gguf", .. have.Diffusion], ["sd_xl_base_1.0.safetensors"]);
        Require(ImageGeneration.ComfyPick(null, ImageGeneration.ContentFamily("cartoon fox"), media) == "sd_xl_base_1.0.safetensors"
            && ImageGeneration.ComfyPick(null, ImageGeneration.ContentFamily("photorealistic fox"), media).StartsWith("z_image")
            && ImageGeneration.ComfyPick("klein", "sdxl", media).StartsWith("flux-2")
            && ImageGeneration.ComfyPick("auto", null, media).StartsWith("flux-2")
            && ImageGeneration.ComfyPick("ltx-2.5.gguf", null, media).StartsWith("flux-2"),
            "Cartoons, photorealism and named image models stay on compatible image graphs with mixed media installed");
        try { ImageGeneration.ComfyPick("auto", null, new(["Wan2.2.safetensors"], [])); Require(false, "A video model is never picked for a picture"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("no image model")) { Console.WriteLine("PASS A video model is never picked for a picture"); }
        string Json(ImagePrompts p) => JsonSerializer.Serialize(ImageGeneration.ComfyGraph("flux-2-klein-4b.safetensors", p));
        Require(Json(new("a fox", "people", "landscape", 9)) is var g && g.Contains("\"people\"") && g.Contains("\"cfg\":2") && g.Contains("\"width\":1216") && g.Contains("\"noise_seed\":9") && Json(new("a fox")).Contains("\"cfg\":1"), "A negative prompt turns on the guidance it needs, and the shape and seed reach the graph");
    }

    private static async Task WriterAsync()
    {
        object[] sent = [];
        Func<object[], CancellationToken, Task<string>> Says(string reply) => (messages, _) => { sent = messages; return Task.FromResult(reply); };
        var fresh = await ComfyUi.WriteAsync("a fox, no people", "flux2-klein", null, Says("Sure!\n```json\n{\"positive\": \"A red fox\\n in snow\", \"negative\": [\"people\", \"blurry\"], \"shape\": \"landscape\"}\n```"), default);
        Require(fresh == new ImagePrompts("A red fox in snow", "people, blurry", "landscape"), "The written prompts are read even with chatter or a list around them");
        var changed = await ComfyUi.WriteAsync("make it night", "flux2-klein", new("A red fox", "people", "square", 42), Says("{\"positive\":\"A red fox at night\",\"negative\":\"people\",\"shape\":\"square\"}"), default);
        Require(changed.Seed == 42 && JsonSerializer.Serialize(sent).Contains("A red fox") && JsonSerializer.Serialize(sent).Contains("make it night"), "A change starts from the last picture's prompts and keeps its seed, so the scene stays");
        var badReply = false;
        try { await ComfyUi.WriteAsync("a fox", "sdxl", null, Says("I can't do that."), default); }
        catch (InvalidOperationException) { badReply = true; }
        Require(badReply, "A reply without prompts is reported");
    }

    private sealed class MissingOutput : System.Net.Http.HttpMessageHandler
    {
        private bool missed;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
        {
            if (!missed && request.RequestUri!.AbsolutePath == "/history/sample") { missed = true; throw new TaskCanceledException("fixture timeout"); }
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/history/sample" => """{"sample":{"status":{"completed":true},"outputs":{}}}""",
                "/prompt" => """{"prompt_id":"sample"}""",
                _ => "{}"
            };
            return Task.FromResult(new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StringContent(body) });
        }
    }

    private sealed class QueueFixture(bool own) : System.Net.Http.HttpMessageHandler
    {
        internal List<string> Calls = [];
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(path);
            var json = path switch
            {
                "/queue" => own ? """{"queue_running":[[1,"mine"]]}""" : """{"queue_running":[[1,"other"]]}""",
                "/prompt" => own ? """{"exec_info":{"queue_remaining":0}}""" : """{"exec_info":{"queue_remaining":1}}""",
                _ => "{}"
            };
            return Task.FromResult(new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StringContent(json) });
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
