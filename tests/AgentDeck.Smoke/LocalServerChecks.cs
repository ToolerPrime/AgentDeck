using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentDeck;

// OpenAI-compatible servers on this PC (LM Studio, Lemonade, llama-server), checked against a fake loopback server.
internal static class LocalServerChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static async Task RunAsync()
    {
        Check(new Settings().LocalServers is null && LocalServers.Urls.Length == 0, "Local servers are off by default");
        Check(LocalServers.Parse("http://127.0.0.1:1234/v1")?.AbsoluteUri == "http://127.0.0.1:1234/v1/" && LocalServers.Parse("http://localhost:13305/v1/") is not null && LocalServers.Parse("http://[::1]:8080/v1") is not null,
            "Addresses on this PC are accepted");
        Check(LocalServers.Parse("https://api.openai.com/v1") is null && LocalServers.Parse("http://100.87.144.23:1234/v1") is null && LocalServers.Parse("http://192.168.1.5:1234/v1") is null
            && LocalServers.Parse("http://user:pw@127.0.0.1:1234/v1") is null && LocalServers.Parse("file:///C:/x") is null, "Cloud, LAN, tailnet, credential and file addresses are refused");
        Check(LocalServers.ProfileOf(LocalServers.Parse("http://127.0.0.1:1234/v1")!) == "LM Studio" && LocalServers.ProfileOf(LocalServers.Parse("http://127.0.0.1:9999/v1")!) == "Local server", "Known ports are named; others are a plain local server");

        Check(LocalServers.StudioWindow(100, 0, 32768) == 8192 && LocalServers.StudioWindow(3000, 4096, 32768) == 4096,
            "Cold studio starts small and reuses a smaller compatible window");
        Check(OllamaClient.NextWindow(7000, 8192, 32768) == 8192 && OllamaClient.NextWindow(7500, 8192, 32768) == 16384
            && OllamaClient.NextWindow(10, 16384, 32768) == 16384, "Follow-ups only resize when the answer reserve runs out");
        var oversizedRefused = false;
        try { LocalServers.StudioWindow(12000, 0, 8192); }
        catch (InvalidOperationException) { oversizedRefused = true; }
        Check(oversizedRefused, "Reject an oversized request before loading");
        Check(QuickReplies.StandaloneFact("Which month follows April? Answer in one word.") &&
            QuickReplies.StandaloneFact("What is the capital of France? Reply with a single word.") &&
            !QuickReplies.StandaloneFact("What was my previous choice? Answer in one word.") &&
            !QuickReplies.StandaloneFact("Which file did he mention? Reply in one word.") &&
            !QuickReplies.StandaloneFact("Who wrote Hamlet? Answer in one word. Then send it."),
            "Compact standalone questions preserve context for follow-ups and multi-step work");
        Check(!TaskNeeds.Analyze("Put these three colors in alphabetical order: red, blue, green.", null, false).Tools &&
            !TaskNeeds.Analyze("List the numbers in descending order", null, false).Tools &&
            TaskNeeds.Analyze("Order a pizza", null, false).Browser, "Sorting is text, purchasing still requires live browsing");
        var nano = new LocalModel("nemotron-3-nano:4b", ["completion"], Bytes: 2800000000L, Parameters: 4, ContextTokens: 131072);
        var shortText = TaskNeeds.Analyze("Write one four-word headline about spring rain. Only the headline.", null, false);
        var smallRoster = new Roster(false, false, [nano]);
        Check(CapabilityRouter.SmallText(new Settings(), smallRoster, shortText, 9) == nano &&
              CapabilityRouter.SmallText(new Settings(OffModels: [nano.Id]), smallRoster, shortText, 9) == null &&
              CapabilityRouter.SmallText(new Settings(), smallRoster, shortText with { Browser = true }, 9) == null,
              "Light text can avoid cold heavyweight models without bypassing disabled models or tool requirements");
        var detail = LocalServers.StudioDetails(JsonSerializer.SerializeToElement(new { models = new[] { new
        {
            key = "qwen4-35b-a3b", type = "llm", size_bytes = 32935823904L, loaded_instances = Array.Empty<string>(),
            capabilities = new { trained_for_tool_use = false, vision = true }
        } } }), false)["qwen4-35b-a3b"];
        Check(!detail.Loaded && detail.Bytes == 32935823904L && !detail.Capabilities.Contains("tools") && detail.Capabilities.Contains("vision"),
            "LM Studio preserves actual size, loaded state and capability flags");
        var cold = new LocalModel("qwen4-35b-a3b", ["completion", "tools"], Device: "LM Studio on this PC", Bytes: detail.Bytes, Parameters: 35, ContextTokens: 65536)
            { Server = new("LM Studio", new Uri("http://127.0.0.1:1234/v1/"), "qwen4-35b-a3b") };
        var choices = new Roster(true, false, [cold]);
        Check(CapabilityRouter.FitsGpu(choices, 16, true).Models.Length == 0 &&
            CapabilityRouter.Select(new Settings(), choices, TaskNeeds.Analyze("Browse https://example.com", null, false),
                new WorkspaceAccess(Browser: true), [], DateTimeOffset.Now).Agent == Agent.Codex, "Avoid a cold 35B local server for routine browsing");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        string? body = null;
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch (Exception) { return; }
                var path = context.Request.Url!.AbsolutePath;
                var response = context.Response;
                byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
                byte[] reply;
                if (path == "/v1/models") { response.ContentType = "application/json"; reply = Text("{\"object\":\"list\",\"data\":[{\"id\":\"qwen3-8b\"},{\"id\":\"gemma-3-4b\"}]}"); }
                else if (path == "/tensor/models")
                {
                    response.ContentType = "application/json";
                    reply = Text("""{"data":[{"id":"small","context_length":4096,"capabilities":{"context_fitted":true,"folded_memory":false,"text_generation":true,"call_gates":true}},{"id":"ocr","capabilities":{"context_fitted":true,"folded_memory":false,"text_generation":false}},{"id":"plain","capabilities":{"context_fitted":false,"folded_memory":false,"text_generation":true,"plain_only":true,"call_gates":true}}]}""");
                }
                else if (path == "/tensor/chat/completions")
                {
                    response.ContentType = "application/json";
                    reply = Text("""{"choices":[{"message":{"role":"assistant","tool_calls":[{"type":"function","function":{"name":"lookup","arguments":"{}"}}]}}]}""");
                }
                else if (path == "/v1/chat/completions")
                {
                    body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                    if (body.Contains("TOO LONG", StringComparison.Ordinal)) { response.StatusCode = 400; reply = Text("{\"error\":{\"message\":\"the request exceeds the available context size\"}}"); }
                    else { response.ContentType = "text/event-stream"; reply = Text("data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\" there\"}}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2}}\n\ndata: [DONE]\n\n"); }
                }
                else if (path == "/moved/models" || path == "/moved/chat/completions") { response.StatusCode = 302; response.RedirectLocation = "https://example.com/v1/models"; reply = []; }
                else { response.StatusCode = 404; reply = []; }
                await response.OutputStream.WriteAsync(reply);
                response.Close();
            }
        });
        try
        {
            var url = $"http://127.0.0.1:{port}/v1";
            var models = await LocalServers.DiscoverAsync([url, "https://api.openai.com/v1", $"http://127.0.0.1:{port}/moved"], CancellationToken.None);
            Check(models.Length == 2 && models.All(m => m.Server is { } s && s.Base.Port == port && !m.ViaOllama && m.Source == "local") && models[0].Name == "Local server · qwen3-8b",
                "Models are listed from the local server only; the cloud address and the redirecting server add nothing");
            var tensor = await LocalServers.DiscoverAsync([$"http://127.0.0.1:{port}/tensor"], CancellationToken.None);
            Check(tensor.Length == 2 && tensor[0].Server?.Profile == "TensorFold" && tensor[0].Capabilities.Contains("tools") &&
                !tensor[1].Capabilities.Contains("tools") && LocalInference.ToolWindow(tensor[0]) == 4096, "TensorFold metadata filters non-chat and plain-only capabilities");
            var (message, _, _) = await LocalServers.ToolChatAsync(tensor[0], [new { role = "user", content = "test" }],
                [new { type = "function", function = new { name = "lookup" } }], CancellationToken.None);
            Check(message.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString() == "lookup", "TensorFold loopback tool reply");
            var streamed = new StringBuilder();
            var result = await LocalInference.RunAsync(models[0], "Say hello", [], d => streamed.Append(d), CancellationToken.None);
            using (var sent = JsonDocument.Parse(body!))
                Check(result.Text == "Hello there" && streamed.ToString() == "Hello there" && result.InputTokens == 7 && result.OutputTokens == 2 && sent.RootElement.GetProperty("model").GetString() == "qwen3-8b",
                    "A chat streams through the server with the served model id and real token counts");
            try { await LocalInference.RunAsync(models[0], "TOO LONG", [], _ => { }, CancellationToken.None); Check(false, "context error"); }
            catch (InvalidOperationException ex) { Check(RouteFailure.Classify(ex) == FailureKind.ContextLimit, "A context overflow from the server is classified as a context limit, not retried as is"); }
            try { await LocalInference.RunAsync(models[0], "look", [new Attachment("a.png", "a.png", 1, 1, 1)], _ => { }, CancellationToken.None); Check(false, "image"); }
            catch (InvalidOperationException ex) { Check(RouteFailure.Classify(ex) == FailureKind.MissingTool, "An image sent to a text-only server route is a missing ability"); }
            var moved = models[0] with { Server = models[0].Server! with { Base = new Uri($"http://127.0.0.1:{port}/moved/") } };
            try { await LocalInference.RunAsync(moved, "hi", [], _ => { }, CancellationToken.None); Check(false, "redirect"); }
            catch (HttpRequestException) { Check(true, "A server that redirects is not followed off this PC"); }
            var tampered = models[0] with { Server = models[0].Server! with { Base = new Uri("https://api.openai.com/v1/") } };
            try { await LocalInference.RunAsync(tampered, "hi", [], _ => { }, CancellationToken.None); Check(false, "cloud"); }
            catch (UnauthorizedAccessException) { Check(true, "A model pointing anywhere but this PC is refused before any request"); }

            LocalServers.Urls = [url];
            var all = await LocalInference.DiscoverAsync(CancellationToken.None);
            Check(all.Count(m => m.Server is { Key: null }) == 2, "With the setting on, discovery includes the server's models next to Ollama and GGUF");
        }
        finally { LocalServers.Urls = []; server.Stop(); }
    }
}
