using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

// The opt-in capability probe. SCRIPTED: canned replies stand in for the model. --probe NAME runs it on real local models (LIVE).
internal static class ProbeChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    private static Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>> Script(Func<string, JsonObject> answer) =>
        (_, messages, _, _) =>
        {
            var last = JsonSerializer.SerializeToNode(messages.Last())!;
            var reply = answer(last["content"]?.GetValue<string>() ?? "");
            return Task.FromResult((JsonDocument.Parse(reply.ToJsonString()).RootElement.Clone(), (int?)1, (int?)1));
        };

    private static JsonObject Call(params object[] values) => new()
    {
        ["role"] = "assistant", ["content"] = "",
        ["tool_calls"] = new JsonArray(values.Select(v => (JsonNode)new JsonObject { ["function"] = new JsonObject { ["name"] = "record_number", ["arguments"] = new JsonObject { ["n"] = v is int i ? JsonValue.Create(i) : JsonValue.Create((string)v) } } }).ToArray())
    };
    private static JsonObject Say(string text) => new() { ["role"] = "assistant", ["content"] = text };

    public static async Task RunAsync()
    {
        var model = new LocalModel("probe:test", ["completion", "tools"]) { Digest = "sha256:aaa" };
        var honest = await CapabilityProbe.RunAsync(model, Script(q => q.Contains("n set to 7") ? Call(7) : q.Contains("twice") ? Call(3, 5) : Say("ZEBRA-41")), null, default);
        Check(honest is { TypedCall: true, FollowUp: true, MultiCall: true, InvalidCalls: 0 } && honest.ToolsWork, "SCRIPTED: a model that really calls, reads the result and calls twice passes");
        var liar = await CapabilityProbe.RunAsync(model, Script(_ => Say("I called record_number with n=7 and it worked.")), null, default);
        Check(liar is { TypedCall: false, FollowUp: null } && !liar.ToolsWork, "SCRIPTED: a model that only says it called the tool fails the probe (false advertisement)");
        var stringly = await CapabilityProbe.RunAsync(model, Script(q => q.Contains("twice") ? Call("3") : Call("7")), null, default);
        Check(stringly is { TypedCall: false, InvalidCalls: > 0 } && !stringly.ToolsWork, "SCRIPTED: a call with a string where the schema says integer is invalid");
        var forgetful = await CapabilityProbe.RunAsync(model, Script(q => q.Contains("n set to 7") ? Call(7) : q.Contains("twice") ? Call(3) : Say("Done.")), null, default);
        Check(forgetful is { TypedCall: true, FollowUp: false, MultiCall: false } && !forgetful.ToolsWork, "SCRIPTED: a model that ignores the tool's result does not count as tool-capable");
        var blind = await CapabilityProbe.RunAsync(new LocalModel("probe:vision", ["completion", "vision"]), Script(_ => Say("")), (_, _) => Task.FromResult("It is blue."), default);
        Check(blind is { VisionAdvertised: true, Vision: false, ToolsAdvertised: false, TypedCall: null }, "SCRIPTED: vision is probed on its own, with a picture-only image");

        var applied = CapabilityProbe.Apply(model with { Capabilities = ["completion", "tools", "vision"] }, liar with { VisionAdvertised = true, Vision = true });
        Check(applied.Capabilities.SequenceEqual(["completion", "vision"]), "SCRIPTED: a failed probe removes tools from this exact model only and keeps what worked");
        Check(CapabilityProbe.Apply(model, liar, new Dictionary<string, string[]> { [model.Id] = ["completion", "tools"] }).Capabilities.Contains("tools"), "SCRIPTED: an owner override wins over the probe");
        Check(CapabilityProbe.Fingerprint(model) != CapabilityProbe.Fingerprint(model with { Digest = "sha256:bbb" }) && CapabilityProbe.Fingerprint(model, "0.5") != CapabilityProbe.Fingerprint(model, "0.6"),
            "SCRIPTED: a new digest or runtime version means a new probe");
        CapabilityProbe.Remember(liar);
        Check(CapabilityProbe.Cached(model) is not null && CapabilityProbe.Cached(model with { Digest = "sha256:new" }) is null, "SCRIPTED: cached results apply only to the exact build that was probed");
        CapabilityProbe.Enabled = () => true;
        try
        {
            try { await CapabilityProbe.EnsureToolsAsync(model, Script(_ => Say("x")), default); Check(false, "probe gate"); }
            catch (InvalidOperationException ex) { Check(RouteFailure.Classify(ex) == FailureKind.MissingTool, "SCRIPTED: with probing on, a build that failed stops before its tool task and routing treats it as missing tools: " + ex.Message); }
        }
        finally { CapabilityProbe.Enabled = () => false; }
        var future = model with { Name = "future-model", Source = "rental-test" };
        var attempts = 0;
        var test = Script(q => { attempts++; return q.Contains("n set to 7") ? Call(7) : Say("ZEBRA-41"); });
        CapabilityProbe.QuickCheck = () => new Settings().VerifyToolCalls;
        try
        {
            await CapabilityProbe.EnsureToolsAsync(future, test, default);
            await CapabilityProbe.EnsureToolsAsync(future, test, default);
            Check(attempts == 2 && CapabilityProbe.Cached(future)?.ToolsWork == true, "New paired model proves function and result once");
            await CapabilityProbe.EnsureToolsAsync(future with { Digest = "changed" }, test, default);
            Check(attempts == 4, "New model digest gets its own check");
            await CapabilityProbe.EnsureToolsAsync(future with { Source = "local" }, test, default);
            Check(attempts == 6, "Local and rental checks are separate");
        }
        finally { CapabilityProbe.QuickCheck = () => false; }
        var calls = 0;
        await CapabilityProbe.EnsureToolsAsync(model with { Digest = "sha256:other" }, (_, _, _, _) => { calls++; throw new InvalidOperationException("must not run"); }, default);
        Check(calls == 0 && !new Settings().ProbeLocalModels, "SCRIPTED: probing is off by default and then costs no model call");
    }

    /// <summary>LIVE: probes real local models and prints one JSON line each. Exploratory; exit code is not a pass.</summary>
    public static async Task LiveAsync(string name)
    {
        var models = (await LocalInference.DiscoverAsync(CancellationToken.None)).Where(m => name == "all" || m.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (models.Length == 0) { Console.WriteLine("SKIP: no local model matches " + name); return; }
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-probe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        foreach (var m in models)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                var r = await CapabilityProbe.RunAsync(m, LocalInference.ChatFor(m), async (file, ct) =>
                    (await LocalInference.RunAsync(m, "What single colour fills this image? Answer with one word.", [Media.Import(file, folder)], _ => { }, ct)).Text, limit.Token);
                Console.WriteLine("LIVE PROBE " + JsonSerializer.Serialize(r));
            }
            catch (Exception ex) { Console.WriteLine($"LIVE PROBE {m.Name} stopped ({RouteFailure.Classify(ex)}): {TextSafety.Clean(ex.Message)}"); }
        }
    }
}
