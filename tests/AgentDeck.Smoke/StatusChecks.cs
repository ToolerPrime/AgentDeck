using System.Net;
using System.Net.Http;
using AgentDeck;

/// <summary>Connection state behind every pill: HTTP answers map to the right state, Obsidian and phone-harness read right,
/// the startup qmd probe turns second brain search on, and one unfinished Connectors row never blocks the others from saving.</summary>
internal static class StatusChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    // Answers every request with one status and body, or throws like an unreachable host. Records the auth header and path.
    sealed class Answer(HttpStatusCode code, string body = "{}", bool unreachable = false) : HttpMessageHandler
    {
        public string? Auth, Path;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Auth = request.Headers.Authorization?.ToString(); Path = request.RequestUri?.AbsoluteUri;
            if (unreachable) throw new HttpRequestException("No connection could be made");
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    public static async Task RunAsync()
    {
        var ok = new Answer(HttpStatusCode.OK);
        var connected = await LiveCheck.OpenRouterKey("sk-or-test", ok);
        Require(connected == new ConnStatus(ConnState.Connected, "Connected") && ok.Auth == "Bearer sk-or-test" && ok.Path == "https://openrouter.ai/api/v1/key",
            "OpenRouter key check: 200 is Connected, the key travels only in the Authorization header");
        Require(await LiveCheck.OpenRouterKey("sk-or-test", new Answer(HttpStatusCode.Unauthorized)) is { State: ConnState.Failed, Text: "Key not accepted" }
            && await LiveCheck.VeniceKey("v-test", new Answer(HttpStatusCode.Forbidden)) is { State: ConnState.Failed, Text: "Key not accepted" },
            "401 and 403 are Failed: key not accepted");
        var venice = new Answer(HttpStatusCode.OK);
        Require(await LiveCheck.VeniceKey("v-test", venice) is { State: ConnState.Connected } && venice.Path == "https://api.venice.ai/api/v1/api_keys/rate_limits",
            "Venice key check uses its cheap rate-limits endpoint");
        Require(await LiveCheck.OpenRouterKey("sk-or-test", new Answer(HttpStatusCode.OK, unreachable: true)) == new ConnStatus(ConnState.Failed, "Could not reach OpenRouter"),
            "A network error is Failed with could not reach, never Not connected");
        Require(await LiveCheck.OpenRouterKey(null) == new ConnStatus(ConnState.NotConnected, "Not connected") && await LiveCheck.VeniceKey("  ") is { State: ConnState.NotConnected },
            "No key is Not connected, with no request made");
        Require(LiveCheck.FromHttp("Venice", HttpStatusCode.InternalServerError) == new ConnStatus(ConnState.Failed, "Venice answered 500"), "Any other answer is Failed with its code");

        Require(await LiveCheck.ObsidianAsync("obs", new Answer(HttpStatusCode.OK, """{"status":"OK","authenticated":true}""")) is { State: ConnState.Connected }
            && await LiveCheck.ObsidianAsync("obs", new Answer(HttpStatusCode.OK, """{"status":"OK","authenticated":false}""")) is { Text: "Key not accepted" }
            && await LiveCheck.ObsidianAsync("obs", new Answer(HttpStatusCode.OK, unreachable: true)) is { State: ConnState.Failed, Text: "Obsidian not open" }
            && await LiveCheck.ObsidianAsync(null) is { State: ConnState.NotConnected, Text: "Optional plugin off" },
            "Obsidian reads Connected, key not accepted, Obsidian not open, or optional plugin off");

        var cached = 0;
        Task<ConnStatus> Count() { cached++; return Task.FromResult(new ConnStatus(ConnState.Connected, "Connected")); }
        var id = "status-check:" + Guid.NewGuid();
        await LiveCheck.Run(id, Count); await LiveCheck.Run(id, Count);
        LiveCheck.Forget(id);
        await LiveCheck.Run(id, Count);
        Require(cached == 2, "Live checks are cached for a minute and forgotten after a sign-in or disconnect");

        // Brain probe: qmd already answering on 8181 turns search on at startup, without second brain setup.
        var health = new Answer(HttpStatusCode.OK);
        Connectors.BrainUp = false; Connectors.BrainChecked = false;
        Require(await Connectors.ProbeBrainAsync(health) && Connectors.BrainUp && Connectors.BrainChecked && health.Path == "http://127.0.0.1:8181/health",
            "Startup probe: qmd answering on 127.0.0.1:8181 marks second brain search up");
        Require(!await Connectors.ProbeBrainAsync(new Answer(HttpStatusCode.OK, unreachable: true)) && !Connectors.BrainUp && Connectors.BrainChecked,
            "Startup probe: nothing on 8181 marks it checked and down, not still checking");
        Connectors.BrainUp = false; Connectors.BrainChecked = false;

        // Per-row save: Obsidian ticked with no key stays off without prompting; AgentPhone's key and Orgo's toggle still save.
        var obsidian = Connectors.All.Single(c => c.Id == "obsidian");
        var orgo = Connectors.All.Single(c => c.Id == "orgo");
        var phone = Connectors.All.Single(c => c.Id == "agentphone");
        List<ConnectorState> saved = [new("obsidian", false, null), new("orgo", false, null, SignedIn: true, OAuthProviders: ["Codex"])];
        var (next, problems) = MainWindow.PlanConnectorSave(saved, [(obsidian, true, ""), (orgo, true, ""), (phone, true, "ap_test")]);
        Require(next.Count == 3 && next[0] == saved[0] && next[1] is { Id: "orgo", On: true, SignedIn: true } && next[2] is { Id: "agentphone", On: true, Secret: not null }
            && problems.Count == 0,
            "An empty optional Obsidian row stays off without blocking other connectors");
        var (configured, _) = MainWindow.PlanConnectorSave([], [(obsidian, true, "fixture")]);
        var (preserved, _) = MainWindow.PlanConnectorSave(configured, [(obsidian, true, "")]);
        Require(preserved.Single() is { On: true, Secret: not null } && preserved[0] == configured[0], "An opted-in REST connection keeps its key");
        var (_, signInProblem) = MainWindow.PlanConnectorSave([], [(orgo, true, "")]);
        Require(signInProblem["orgo"].StartsWith("Press Connect Codex or Connect Claude", StringComparison.Ordinal), "A sign-in connector's step names the Connect buttons");

        // phone-harness doctor: a ready phone is Connected with its name; otherwise the one next step.
        const string ready = "phone-harness doctor — android\n\n  [PASS] adb found (C:\\adb.exe)\n  [PASS] a phone is reachable and ready (state: ready)\n  [PASS] talking to Pixel 8 (39A1), screen 1080x2400\n\nall clear\n";
        const string none = "phone-harness doctor — android\n\n  [PASS] adb found (C:\\adb.exe)\n  [FAIL] a phone is reachable and ready (state: no-device) — plug in\n\nfix the FAILs above, then re-run\n";
        const string unauthorized = "  [PASS] adb found (C:\\adb.exe)\n  [FAIL] a phone is reachable and ready (state: unauthorized) — tap Allow\n";
        const string noAdb = "  [FAIL] adb found (adb) — install platform tools\n";
        Require(MainWindow.PhoneDoctor(0, ready) is ({ State: ConnState.Connected, Text: "Connected: Pixel 8" }, "Pixel 8")
            && MainWindow.PhoneDoctor(1, none) is ({ State: ConnState.NotConnected }, null)
            && MainWindow.PhoneDoctor(1, unauthorized).Status.Text.StartsWith("Tap Allow", StringComparison.Ordinal)
            && MainWindow.PhoneDoctor(1, noAdb).Status.Text.StartsWith("Install adb", StringComparison.Ordinal),
            "phone-harness doctor reads as Connected with the phone's name, No phone connected, Tap Allow or Install adb");
    }
}
