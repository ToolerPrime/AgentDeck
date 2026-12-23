using AgentDeck;
using System.IO;

internal static class ReferenceChecks
{
    public static async Task RunAsync(bool includeLive = true)
    {
        static void Check(bool result, string name)
        {
            if (!result) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }
        var model = new LocalModel("test", [], Bytes: 7L << 30, ContextTokens: 65536);
        Check(OllamaClient.ContextCeiling(model, 10) == 8192, "VRAM estimate rounds down");
        Check(OllamaClient.ContextCeiling(model, 0) == 2048 && OllamaClient.ContextCeiling(model, -1) == 8192, "Busy and unknown GPU");
        Check(OllamaClient.ContextCeiling(model with { ContextTokens = 4096 }, 20) == 4096, "Small model cap");
        Check(OllamaClient.ContextCeiling(model, 24) == 32768, "Long window cap");
        var resident = model with { Loaded = true, ResidentVram = model.Bytes, SampledAt = Environment.TickCount64 };
        Check(OllamaClient.ContextCeiling(resident, 3) == 8192 && OllamaClient.ContextCeiling(resident with { SampledAt = Environment.TickCount64 - 20000 }, 3) == 2048, "Only credit recent resident weights");
        using (var ps = System.Text.Json.JsonDocument.Parse("""{"models":[{"name":"test","size_vram":4294967296,"context_length":8192},{"name":"other","size_vram":4294967296,"context_length":4096}]}"""))
            Check(OllamaClient.LiveContext(model, ps.RootElement, 2) == (8192, 8192) && OllamaClient.LiveContext(model with { Name = "new" }, ps.RootElement, 2) == (8192, 0) && OllamaClient.LiveContext(model, default, 2) == (2048, 0),
                "Memory held by resident Ollama models counts as free for the next window");
        using (var tight = System.Text.Json.JsonDocument.Parse("""{"models":[{"name":"test","size":8053063680,"size_vram":8053063680,"context_length":4096}]}"""))
        using (var spilled = System.Text.Json.JsonDocument.Parse("""{"models":[{"name":"test","size":8053063680,"size_vram":7516192768,"context_length":4096}]}"""))
            Check(OllamaClient.LiveContext(model, tight.RootElement, 0.5) == (4096, 4096) && OllamaClient.LiveContext(model, spilled.RootElement, 0.5) == (2048, 0),
                "A window already running fully on the GPU is kept, one that spills to the CPU is not");
        Check(OllamaClient.PlannedContext(model with { Name = "running", Loaded = true, ResidentVram = model.Bytes, ResidentContext = 4096, SampledAt = Environment.TickCount64 }) >= 4096, "A running model never plans a smaller window than it has");
        Check(OllamaClient.Mmap(7L << 30, 16) == false && OllamaClient.Mmap(15L << 30, 16) is null && OllamaClient.Mmap(0, 16) is null && OllamaClient.Mmap(7L << 30, 0) is null, "Weights leave RAM only when the whole model fits the GPU");
        var victoria = new AgentProfile("v","Victoria","Auto");
        Check(ReaVideo.Wants("Break down this reel", victoria), "Victoria reference");
        Check(!ReaVideo.Wants("transcript only", victoria) && !ReaVideo.Wants("analyze this without REA Video", victoria), "Opt out");
        Check(!ReaVideo.Wants("analyze this", null) && ReaVideo.Wants("Use REA Video", null), "Explicit session");
        Check(StoreCatalog.SuggestPack("reference video") == "Video production" && StoreCatalog.Packs.Single(p => p.Name == "Video production").SkillSearches.Contains("rea-video"), "Pack");
        Check(DeckTools.AllowedWhenReadOnly("video_analyze") && !DeckTools.IsOpenWorld("video_analyze"), "Local read");
        var needs = TaskNeeds.Analyze("break down this reference", null, false);
        using var empty = new WorkspaceSession { Needs = needs, Invoke = (_,_,_) => throw new Exception() };
        Check(!empty.Allowed.Contains("video_analyze"), "No unbound access");
        if (!includeLive) return;
        if (Environment.GetEnvironmentVariable("AD_STUDIO_SMOKE") == "1")
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = limit.Token;
            const string url = "http://127.0.0.1:1234/v1/";
            var models = await LocalServers.DiscoverAsync([url], ct);
            if (models.Any(m => m.Loaded)) throw new Exception("Studio busy");
            var small = models.Single(m => m.Server!.Model == "nanbeige4.3-3b" && m.Bytes is > 0 and < 3000000000);
            using var http = new System.Net.Http.HttpClient();
            async Task<(string? Id, int? Window)> Status()
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(url + "../api/v1/models", ct));
                var item = doc.RootElement.Get("models").Items().Single(m => m.Str("key") == small.Server!.Model).Get("loaded_instances").Items().Single();
                return (item.Str("id"), item.Get("config").Int("context_length"));
            }
            try
            {
                await LocalServers.RunAsync(small, "Reply only with 42.", [], _ => { }, ct, null);
                var first = await Status();
                Check(first.Id?.StartsWith("agentdeck-") == true && first.Window == 8192, $"Live Studio instance at {first.Window}");
                await LocalServers.RunAsync(small, "Reply only with 43.", [], _ => { }, ct, null);
                Check(await Status() == first, "Studio reused the same instance");
            }
            finally { await LocalServers.UnloadAsync(); }
        }
        if (Environment.GetEnvironmentVariable("AD_NEMOTRON_SMOKE") == "1")
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = limit.Token;
            var models = await OllamaClient.DiscoverAsync(ct);
            if (models.Any(m => m.Loaded)) throw new Exception("Ollama busy");
            var nano = models.Single(m => m.Name == "nemotron-3-nano:4b");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var response = await OllamaClient.RunAsync(nano, "Reply only with the number 42.", [], _ => { }, ct, includeLocalSkills: false);
                Check(response.Text.Contains("42"), $"Chat in {clock.ElapsedMilliseconds} ms");
                var ctx = OllamaClient.PlannedContext(nano);
                clock.Restart();
                var tool = new { type = "function", function = new { name = "lookup", description = "Retrieve an order status", parameters = new { type = "object", properties = new { order = new { type = "integer" } }, required = new[] { "order" } } } };
                var answer = await OllamaClient.ChatAsync(nano, [new { role = "user", content = "Use the lookup tool once to retrieve the status of order 482. Do not guess." }], [tool], ct);
                var call = answer.Message.GetProperty("tool_calls")[0].GetProperty("function");
                Check(call.GetProperty("name").GetString() == "lookup" && call.GetProperty("arguments").GetProperty("order").ToString() == "482", $"Tool selection in {clock.ElapsedMilliseconds} ms");
                Check(ctx == 8192 && ctx == OllamaClient.PlannedContext(nano), "Shared 8K window");
            }
            finally { await OllamaClient.UnloadAllAsync(); }
        }
        if (Environment.GetEnvironmentVariable("AD_REA_FIXTURE") is not { } path) return;
        var video = new ReaVideo(new Attachment(Path.GetFileName(path),path,new FileInfo(path).Length,0,0),Path.GetTempPath());
        using var session = new WorkspaceSession { Needs = needs, ReferenceVideo = video, Invoke = (_,_,ct) => video.AnalyzeAsync(ct) };
        var text = await session.CallAsync("video_analyze",new(),default);
        Console.WriteLine(text.Split('\n')[0]);
        Check(text.Contains("10 shots") && text.Contains("#01 ") && text.Length < 4500, "dual_role timeline");
        Check(text == await session.CallAsync("video_analyze",new(),default), "Cached report");
    }
}
