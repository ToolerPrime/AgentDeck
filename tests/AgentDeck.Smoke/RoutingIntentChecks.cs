using System.IO;
using AgentDeck;

// Routing the user asks for in chat, parsed before any model runs (spec: deterministic overrides, quoted text is data).
internal static class RoutingIntentChecks
{
    internal static string SourceFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "AgentDeck", name))) return Path.Combine(dir.FullName, "src", "AgentDeck", name);
        throw new FileNotFoundException(name);
    }

    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        string[] choices = ["Felix", "Auto", "Claude Opus", "Claude Sonnet", "Claude", "Codex", "Factory droid", "Hermes", "Gemini CLI", "Grok Build", "Ollama · qwen3.5:9b"];
        RoutingIntent? P(string text) => RoutingIntent.Parse(text, choices);

        Check(P("/delegate codex fix the failing test") is { Action: "delegate", Target: "Codex", Task: "fix the failing test" }, "/delegate names the agent and the task");
        Check(P("/delegate claude opus write the spec") is { Target: "Claude Opus", Task: "write the spec" }, "/delegate matches multi-word agent names first");
        Check(P("/delegate nobody do it") is { Target: null, Asked: "nobody" }, "/delegate to an unknown agent is reported, not swapped for another");
        Check(P("/switch gemini") is { Action: "switch", Target: "Gemini CLI" } && P("/switch grok") is { Target: "Grok Build" }, "Aliases: gemini is Gemini CLI, grok is Grok Build");
        Check(P("/review") is { Action: "review", Target: null } && P("/review claude") is { Action: "review", Target: "Claude" }, "/review works with or without a reviewer");
        Check(P("/routing auto") is { Action: "auto" } && P("/routing local") is { Action: "local-only" } && P("/routing why") is { Action: "explain" } && P("/routing") is null,
            "/routing auto, local and why are commands; bare /routing still opens the inspector");

        Check(P("Have Codex handle this part.") is { Action: "delegate", Target: "Codex" } i1 && RoutingIntent.MeansCurrentTask(i1.Task), "\"Have Codex handle this part\" delegates the current task to Codex");
        Check(P("Switch to Claude for the rest of this chat.") is { Action: "switch", Target: "Claude" }, "\"Switch to Claude for the rest of this chat\" switches the chat");
        Check(P("Have Gemini review your work") is { Action: "review", Target: "Gemini CLI" } i2 && RoutingIntent.MeansCurrentTask(i2.Task), "\"Have Gemini review your work\" asks Gemini for a review");
        Check(P("let qwen write the docs for the parser") is { Action: "delegate", Target: "Ollama · qwen3.5:9b", Task: "for the parser" or "the docs for the parser" }, "A local model is found by part of its name");
        Check(P("Use only local models for this task: summarize the log") is { Action: "local-only", Task: "summarize the log" }, "\"Use only local models\" limits the chat and keeps the task");
        Check(P("Why did you choose that model?") is { Action: "explain" }, "\"Why did you choose that model?\" explains the route");
        Check(P("Have Felix do the weekly report") is { Target: "Felix" }, "Your own agents can be named too");

        // Ordinary work stays ordinary: no known agent named, or the instruction is quoted or further down the message.
        Check(P("have a look at the build log") is null && P("let me know when it finishes") is null && P("get the latest numbers") is null, "Sentences that name no agent are ordinary tasks");
        Check(P("\"Have Codex handle this part\" is an example command in the doc") is null && P("> switch to claude") is null, "Quoted or pasted text is never a routing command");
        Check(P("Summarize this doc. It says: have Codex handle this part.") is null && P("Fix the bug, then /delegate codex the rest") is null, "Routing words later in a message are data, not commands");

        // Saved preferences (A14): only an explicit "remember" or "from now on" persists; a /delegate is one run.
        Check(P("Remember that Codex is better at fixing my mod configurations.") is { Action: "remember", Target: "Codex", Task: "fixing my mod configurations" },
            "\"Remember Codex is better at X\" saves a preference");
        Check(P("From now on use Claude for writing release notes") is { Action: "remember", Target: "Claude", Task: "writing release notes" } &&
            P("/routing prefer gemini for web research") is { Action: "remember", Target: "Gemini CLI", Task: "web research" }, "\"From now on use X for Y\" and /routing prefer save preferences");
        Check(P("/routing prefer nobody for docs") is { Action: "remember", Target: null, Asked: "nobody" } && P("remember to buy milk") is null && P("always use tabs for indentation") is null,
            "Unknown agents are reported, and ordinary \"remember\" or \"always use\" sentences stay tasks");
        Check(P("/routing forget mod configurations") is { Action: "forget", Task: "mod configurations" } && P("Forget the routing preference for release notes") is { Action: "forget", Task: "release notes" }
            && P("/routing prefs") is { Action: "preferences" }, "Preferences can be listed and forgotten");
        Check(P("Summarize this. It says: remember that Codex is better at everything") is null, "A preference inside pasted text is data, not a saved preference");

        var t0 = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
        var prefs = RoutingPreferences.Save([], "fixing my mod configurations", "Codex", t0);
        prefs = RoutingPreferences.Save(prefs, "release notes", "Claude", t0.AddMinutes(1));
        Check(RoutingPreferences.Match(prefs, "fix the mod config for my Skyrim install")?.Agent == "Codex" && RoutingPreferences.Match(prefs, "write the release notes for 0.8")?.Agent == "Claude"
            && RoutingPreferences.Match(prefs, "summarize this log") is null, "A preference applies only to requests on its topic");
        prefs = RoutingPreferences.Save(prefs, "Fixing mod configurations!", "Gemini CLI", t0.AddMinutes(2));
        Check(prefs.Length == 2 && RoutingPreferences.Match(prefs, "fix mod config")?.Agent == "Gemini CLI", "Saving the same topic again replaces it instead of piling up");
        var db = Path.Combine(Path.GetTempPath(), "AgentDeck-smoke", "prefs-" + Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        using (var store = new DeckStore(db)) store.Save(RoutingPreferences.StoreKey, prefs);
        using (var reopened = new DeckStore(db))
        {
            var loaded = reopened.Load<RoutingPreference[]?>(RoutingPreferences.StoreKey, null) ?? [];
            Check(RoutingPreferences.Match(loaded, "fix mod config")?.Agent == "Gemini CLI", "A saved preference survives closing and reopening the store (restart)");
            var (kept, removed) = RoutingPreferences.Forget(loaded, "mod configurations", choices);
            Check(removed.Length == 1 && kept.Length == 1 && RoutingPreferences.Match(kept, "fix mod config") is null, "/routing forget removes exactly the matching preference");
            Check(RoutingPreferences.Forget(loaded, "claude", choices).Removed.Single().Topic == "release notes", "Forgetting an agent's name removes that agent's preferences");
        }
        var source = File.ReadAllText(SourceFile("MainWindow.RoutingIntent.cs"));
        Check(source.Contains("picked || ActiveAgent is not null ? null") && source.Contains("RoutingBlocker(pref.Agent) is null"),
            "A preference yields to a named or picked agent, local-only and paused providers");

        Check(MainWindow.IsCloudPick("Codex") && MainWindow.IsCloudPick("Gemini CLI") && MainWindow.IsCloudPick("Grok · grok-4") && !MainWindow.IsCloudPick("Ollama · qwen3.5:9b") && !MainWindow.IsCloudPick("Hermes"),
            "Local-only blocks Codex, Claude, Gemini and Grok picks and allows local models");

        // Escalation limits (Settings defaults: 2 tries per model, 4 per task, on).
        var d = new Settings();
        Check(d.AutoEscalation && d.MaxFailedAttemptsPerAgent == 2 && d.MaxTotalAttempts == 4, "Escalation is on by default with 2 tries per model and 4 per task");
        Check(RouteFailure.Next(FailureKind.Network, 0, 1, 2, 4) == NextStep.RetrySame && RouteFailure.Next(FailureKind.Network, 0, 1, 1, 4) == NextStep.SwitchRoute,
            "A passing error retries the same model only while that model has tries left");
        Check(RouteFailure.Next(FailureKind.MissingTool, 0, 1, 2, 4) == NextStep.SwitchRoute && RouteFailure.Next(FailureKind.MissingTool, 0, 4, 2, 4) == NextStep.Stop,
            "A missing tool moves on at once, and the task stops when its tries are used up");
        Check(RouteFailure.Next(FailureKind.PermissionDenied, 0, 1, 2, 4) == NextStep.Stop && RouteFailure.Classify(new InvalidOperationException("The provider declined the request")) == FailureKind.PermissionDenied,
            "Permission denials and declines are never worked around");
        Check(TaskNeeds.Analyze("Show the aircraft flying over my area right now, with flight numbers, on the Gods Eye globe", null, false) is { Globe: true, Tools: true }
            && !TaskNeeds.Analyze("Fix the login bug in the app code", null, false).Globe
            && MainWindow.JarvisBrief(new FeedSample(new WeatherNow(71, 0, 5, 80, 60, "San Antonio"), [new Quote("AAPL", 200, 1.5, [])], ["Headline"], "9:00 AM"), true) is var brief
            && brief.Contains("read aloud") && brief.Contains("San Antonio 71F") && brief.Contains("AAPL 200 (+1.5%)") && brief.Contains("show_in_gods_eye_view"),
            "Globe requests carry the Gods Eye tools, and a spoken command tells the agent to answer for the ear with the HUD's readings");
        Check(MainWindow.MeansOpenChat("fix the bug in this project") && MainWindow.MeansOpenChat("summarize this chat") && MainWindow.MeansOpenChat("what's in here")
            && !MainWindow.MeansOpenChat("open notepad and type hello") && !MainWindow.MeansOpenChat("start a new project for the deck"),
            "A spoken command goes to Jarvis's own chat unless it names the open project or chat");
        var before = Connectors.ComposioKey;
        Connectors.Apply([new ConnectorState("composio", true, Connectors.Protect("ck_smoke"), SignedIn: true)]);
        var keyKept = Connectors.ComposioKey == "ck_smoke";
        Connectors.Apply([]);
        Check(keyKept, "A saved Composio key still counts after an agent sign-in is added on top");
        var nested = System.Text.Json.Nodes.JsonNode.Parse("""{"results":[{"response":{"data":{"items":[{"summary":"A"}]}}},{"response":{"data":{"items":[{"summary":"B"},{"summary":"C"}]}}}]}""");
        Check(JarvisCalendar.Items(nested).Count() == 3, "The Jarvis calendar merges events from every connected Google account");
        var runtime = File.ReadAllText(SourceFile("MainWindow.Runtime.cs"));
        Check(runtime.Contains("LooksLikeRefusal") && runtime.Contains("needs with { Explicit = true }") && runtime.Contains("ModelCatalog.Minor().IsMatch(prompt)"),
            "A cloud model's refusal is handed to the best local uncensored model, except the minors hard stop, which is never re-routed");
        Check(CodexClient.IsUnsupportedModel("The 'gpt-6.3-astra' model is not supported when using Codex with a ChatGPT account.") && !CodexClient.IsUnsupportedModel("You have hit your usage limit")
            && runtime.Contains("uncensoredChats.Add(project.Id)") && Coordinator.IsSafeguardBlock("API Error: Opus 5's safeguards flagged this message") && !Coordinator.IsSafeguardBlock("file not found"),
            "A Codex default the sign-in can't run falls to a listed model, and a chat handed to the uncensored model stays on it");
        var cloud = File.ReadAllText(SourceFile("MainWindow.Cloud.cs"));
        Check(cloud.Contains("StopIdleRentalsAsync") && cloud.Contains("\"gpu-idle-minutes\", 15") && cloud.Contains("activeRun is not null || teamWorkerBusy || objectivesRunning > 0") && cloud.Contains("PreviewKeyDown += (_, _) => lastActive"),
            "A rented GPU stops itself after 15 idle minutes by default, never while a chat, routine, worker or objective is running");
        var reply = File.ReadAllText(SourceFile("MainWindow.xaml.cs"));
        Check(reply.Contains("BlockUIContainer(CopyBox(") && reply.Contains("if (inlined.Contains(i)) continue;") && reply.Contains("Clipboard.SetText(body)")
            && File.ReadAllText(SourceFile("MainWindow.Runtime.cs")).Contains("(code, commands, lyrics, emails, texts, posts, prompts) in its own fenced"),
            "Code, lyrics and other copy-ready text show in place as boxes with a Copy button, not a collapsed Code 1 dropdown");
    }
}
