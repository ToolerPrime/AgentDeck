using System.Net;
using System.Net.Http;
using System.Text.Json;
using AgentDeck;

/// <summary>Venice API models: read from /models with the saved key, tools only where Venice says so, cloud-only (never in a local-only chat or
/// Going Dark). AGENTDECK_VENICE_LIVE=1 with VENICE_API_KEY set also lists the real models and asks one a question.</summary>
internal static class VeniceChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    sealed class Fake(string body) : HttpMessageHandler
    {
        public string? Auth, Path;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Auth = request.Headers.Authorization?.ToString(); Path = request.RequestUri?.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    sealed class Exchange : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"key":"sk-or-test"}""") };
        }
    }

    const string List = """
        {"data":[
          {"id":"venice-uncensored-1-2","type":"text","model_spec":{"availableContextTokens":128000,"capabilities":{"supportsFunctionCalling":true}}},
          {"id":"small-chat","type":"text","model_spec":{"availableContextTokens":32000,"capabilities":{"supportsFunctionCalling":false}}},
          {"id":"flux-dev","type":"image","model_spec":{}}]}
        """;

    public static async Task RunAsync()
    {
        var fake = new Fake(List);
        var models = await Venice.DiscoverAsync("test-key", CancellationToken.None, fake);
        Require(fake.Auth == "Bearer test-key" && fake.Path == "/api/v1/models?type=text", "Venice models are listed from /models with the saved key as a bearer token");
        Require(models.Length == 2 && models[0] is { Name: "Venice · venice-uncensored-1-2", Source: "venice", ContextTokens: 128000 } && models[0].Capabilities.Contains("tools")
            && !models[1].Capabilities.Contains("tools") && models.All(m => m.Server is { Profile: "Venice", Key: "test-key" } s && Venice.Hosted(s)),
            "Text models join the roster as Venice cloud models; tools only where Venice says the model calls functions; image models are left out");
        Require((await Venice.DiscoverAsync(null, CancellationToken.None, fake)).Length == 0 && (await Venice.DiscoverAsync("k", CancellationToken.None, new Fake("not json"))).Length == 0,
            "No key or a bad answer means no Venice models, never an error");
        Require(!Venice.Hosted(new OpenAiServer("LM Studio", new Uri("http://127.0.0.1:1234/v1/"), "m")) && !Venice.Hosted(new OpenAiServer("x", new Uri("https://evil.example/v1/"), "m", "k")),
            "Only api.venice.ai with a key is treated as hosted; local servers keep their loopback rule");
        using (var or = System.Text.Json.JsonDocument.Parse("""{"data":[{"id":"amazon/ergo-1.0","context_length":1048576,"supported_parameters":["tools"]},{"id":"amazon/ergo-1.0:batch","supported_parameters":["tools"]},{"id":"~moonshotai/kimi-pro-latest","context_length":1048576,"supported_parameters":["tools","temperature"]},{"id":"some/random-model","supported_parameters":["tools"]}]}"""))
        {
            var routed = OpenRouter.Models(or.RootElement, "k");
            Require(routed.Length == 2 && routed[0] is { Name: "OpenRouter · amazon/ergo-1.0", Source: "openrouter", ContextTokens: 1048576 } && routed[1].Name == "OpenRouter · moonshotai/kimi-pro-latest"
                && routed.All(m => m.Capabilities.Contains("tools") && m.Server is { } s && OpenRouter.Hosted(s) && LocalServers.HostedApi(s) && s.Model.Length > 0),
                "OpenRouter brings in only the picked flagship models (Amazon Ergo, Kimi, ...) as keyed cloud models with tools");

        // Sign in with OpenRouter: a fake browser follows the auth link to the localhost callback; the exchange must carry the verifier for the challenge.
        var exchange = new Exchange();
        string? challenge = null;
        using var signInLimit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var minted = await OpenRouter.SignInAsync(u =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            challenge = q["code_challenge"];
            _ = Task.Run(async () => { using var browser = new HttpClient(); await browser.GetStringAsync($"{q["callback_url"]}?code=abc123&state={q["state"]}"); });
        }, signInLimit.Token, exchange);
        using var sent = JsonDocument.Parse(exchange.Body!);
        var verifier = sent.RootElement.GetProperty("code_verifier").GetString()!;
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Require(minted == "sk-or-test" && sent.RootElement.GetProperty("code").GetString() == "abc123" && expected == challenge,
            "Sign in with OpenRouter catches the localhost callback and trades the code with the matching PKCE verifier for a key");
        }
        Require(await RuntimeAttestation.LocalDispatchBlockerAsync(models[0], new Uri("http://127.0.0.1:11434/"), CancellationToken.None) is { } why && why.Contains("local only"),
            "A local-only chat (and Going Dark) never sends anything to Venice");

        if (Environment.GetEnvironmentVariable("AGENTDECK_VENICE_LIVE") == "1" && Environment.GetEnvironmentVariable(Venice.KeyName) is { Length: > 0 } key)
        {
            var live = await Venice.DiscoverAsync(key, CancellationToken.None);
            Require(live.Length > 0, $"LIVE: Venice listed {live.Length} text models");
            var model = live.FirstOrDefault(m => m.Name.Contains("uncensored")) ?? live[0];
            var reply = await LocalServers.RunAsync(model, "Reply with the single word: ready", [], _ => { }, CancellationToken.None, null);
            Require(reply.Text.Contains("ready", StringComparison.OrdinalIgnoreCase), $"LIVE: {model.Name} answered");
        }
    }
}
