using System.IO;
using AgentDeck;

var exitCode = await ProviderChecks.StandInAsync(args) ?? FakeDevTools.StandIn(args) ?? NativeAgentChecks.StandIn(args) ?? AcpChecks.StandIn(args) ?? await RunAsync(args);
TestWindow.Stop();
return exitCode;

// Agents working together: model fit, the own browser choice, plan cards, ask_user, agent messages and sub-agents. No live model.
static async Task RunTeamwork()
{
    ModelFitChecks.Run();
    OwnBrowserChecks.Run();
    await ManagedBrowserChecks.RunAsync();
    PlanCardChecks.Run();
    await AskUserChecks.RunAsync();
    PhoneChecks.Run();
    ContrastChecks.Run();
    await AgentToolsChecks.RunAsync();
    await SubAgentChecks.RunAsync();
}

static async Task<int> RunAsync(string[] args)
{
        // Scripted, so these suites pass with Ollama closed. --scope covers the real lookup.
        if (args is [] or ["--ultron"] or ["--voices"]) RuntimeAttestation.ListenersOn = port => port == RuntimeAttestation.OllamaPort ? [new(77, "ollama")] : [];
    try
    {
        if (args.Contains("--private-gpu"))
        {
            PrivateRoutingChecks.Run(Require);
            ComputeChecks.RentalSearchChecks();
            using var gpuDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await ComputeChecks.RentedVastChecks(Require, gpuDeadline.Token);
            CapabilityChecks.Run();
            return 0;
        }
        if (args.Contains("--phone")) { PhoneChecks.Run(); return 0; }
        if (args.Contains("--contrast")) { ContrastChecks.Run(); return 0; }
        if (args.Contains("--phone-live")) { PhoneChecks.Run(live: true); return 0; }
        if (args.Contains("--phone-approvals")) { PhoneApprovalChecks.Run(); return 0; }
        if (args.Contains("--phone-approvals-live")) { PhoneApprovalChecks.Run(live: true); return 0; }
        if (args.Contains("--agent-chats")) { AgentChatChecks.Run(); return 0; }
        // Live check against this PC: static init order once left Ollama with no address and nothing else caught it.
        if (args.Contains("--discover")) { var watch = System.Diagnostics.Stopwatch.StartNew(); try { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25)); foreach (var m in await LocalInference.DiscoverAsync(limit.Token)) Console.WriteLine(m.Name); } catch (Exception ex) { Console.WriteLine("FAILED: " + ex); } Console.WriteLine($"{watch.ElapsedMilliseconds} ms"); return 0; }
        if (Array.IndexOf(args, "--gguf") is var ggufIndex && ggufIndex >= 0)
        {
            try
            {
            using var localTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var localModels = await LocalInference.DiscoverAsync(localTimeout.Token);
            var model = ggufIndex + 1 < args.Length
                ? localModels.Single(m => m.GgufPath is not null && m.Name == args[ggufIndex + 1])
                : localModels.First(m => m.GgufPath is not null);
            using var schema = System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"string","enum":["MINT"]}},"required":["answer"],"additionalProperties":false}""");
            var streamed = new System.Text.StringBuilder();
            var result = await LocalInference.RunAsync(model, "Answer with an answer property containing MINT.",
                [], chunk => streamed.Append(chunk), localTimeout.Token, schema.RootElement);
            using var answer = System.Text.Json.JsonDocument.Parse(result.Text);
            Require(answer.RootElement.GetProperty("answer").GetString() == "MINT", "Portable GGUF returns schema-constrained text");
            Require(streamed.Length > 0, "Portable GGUF streams text");
            Require(result.InputTokens > 0 && result.OutputTokens > 0, "Portable GGUF reports token usage");
            Console.WriteLine($"{model.Name}: {result.Text} ({result.InputTokens}/{result.OutputTokens} tokens)");
            return 0;
            }
            finally { LocalInference.Shutdown(force: true); }
        }
        if (args.Contains("--connections")) { await CommunicationChecks.RunAsync(); await EmailCampaignChecks.RunAsync(); return 0; }
        if (args.Contains("--github-live"))
        {
            using var liveDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var accounts = await GitHubSync.Import(liveDeadline.Token);
            Require(accounts.Length > 0, "Live GitHub CLI account discovery and API identity validation");
            foreach (var account in accounts) { var repos = await GitHubSync.Repos(account, liveDeadline.Token); Require(repos.Length > 0, "Live repository listing for " + account.Login + " (" + repos.Length + " repositories)"); }
            return 0;
        }
        if (Array.IndexOf(args, "--comfy") is var at and >= 0) { await ComfyChecks.RunAsync(args.ElementAtOrDefault(at + 1)?.Split(',')); return 0; }
        if (args.Contains("--github")) { await GitHubChecks.RunAsync(); await ModelInstallChecks.RunAsync(); return 0; }
        if (args.Contains("--remote-checks")) { await RemoteCheckChecks.RunAsync(); return 0; }
        if (args is ["--live-tools", var engine, var localName, var testCase])
        {
            LiveToolChecks.Run(engine, localName, testCase);
            return 0;
        }
        if (args.Contains("--dictation-check"))
        {
            using var fixtureAudio = new MemoryStream();
            using (var voice = new System.Speech.Synthesis.SpeechSynthesizer())
            {
                voice.SetOutputToAudioStream(fixtureAudio, new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000,
                    System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
                voice.Speak("Show numbers on the screen.");
            }
            for (var pass = 0; pass < 2; pass++)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var transcript = await Task.Run(() => MainWindow.Transcribe(fixtureAudio.ToArray()));
                Require(transcript.Contains("numbers", StringComparison.OrdinalIgnoreCase), $"Whisper pass {pass + 1} recognized the fixture in {elapsed.ElapsedMilliseconds} ms");
            }
            return 0;
        }
        if (Array.IndexOf(args, "--vault-skills") is var vi && vi >= 0)
        {
            var vaultSkills = CapabilityRegistry.VaultSkills(args[vi + 1]);
            foreach (var group in vaultSkills.GroupBy(s => s.Compatibility)) Console.WriteLine($"{group.Key}: {group.Count()}");
            foreach (var vaultSkill in vaultSkills.Where(s => s.Portable)) _ = CapabilityRegistry.Instructions(vaultSkill);
            foreach (var vaultSkill in vaultSkills.Where(s => AutoSkills.DefaultNames.Contains(s.Name) || s.Name is "compr-content" or "seo-audit" || s.Name.Contains("video")))
                Console.WriteLine($"{vaultSkill.Name}: {vaultSkill.Compatibility}");
            Require(vaultSkills.Length > 0 && vaultSkills.Any(s => s.Portable), "Vault skills read and portable instructions validated");
            return 0;
        }
        if (args.Contains("--routing"))
        {
            CapabilityChecks.Run();
            await AdaptiveRoutingChecks.RunAsync();
            await LocalServerChecks.RunAsync();
            GgufRuntimeChecks.Run();
            PrivateRoutingChecks.Run(Require);
            await GeneralWorkspaceChecks.RunAsync();
            await ComputeChecks.RunAsync();
            return 0;
        }
        if (Array.IndexOf(args, "--audit") is var a and >= 0) { Exception? fail = null; var t = new Thread(() => { try { RenderAudit.Run(args[a + 1]); } catch (Exception e) { fail = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (fail is not null) throw fail; return 0; }
        if (Array.IndexOf(args, "--voice-live") is var vl and >= 0) { Exception? fail = null; var t = new Thread(() => { try { JarvisChecks.VoiceLive(args[vl + 1]); } catch (Exception e) { fail = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (fail is not null) throw fail; return 0; }
        if (Array.IndexOf(args, "--jarvis-live") is var j and >= 0) { Exception? fail = null; var t = new Thread(() => { try { JarvisChecks.Live(args[j + 1]); } catch (Exception e) { fail = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (fail is not null) throw fail; return 0; }
        if (args.Contains("--ultron")) { RunUltron(); return 0; }
        if (args.Contains("--voices")) { VoicesChecks.Run(); return 0; }
        if (args.Contains("--desktopworkflows")) { await DesktopWorkflowChecks.RunAsync(); return 0; }
        if (args.Contains("--desktopguard")) { DesktopGuardChecks.Run(); return 0; }
        if (args.Contains("--desktopexecutor")) { Exception? fail = null; var t = new Thread(() => { try { DesktopExecutorChecks.Run(args); } catch (Exception e) { fail = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (fail is not null) throw fail; return 0; }
        if (args.Contains("--desktopvision")) { DesktopVisionChecks.Run(); return 0; }
        if (args.Contains("--finder")) return await FinderChecks.RunAsync(args); // approval of guessed presses, and the finder's server
        if (Array.IndexOf(args, "--desktopbench") is var bench and >= 0) { if (args.ElementAtOrDefault(bench + 1) == "fixture") DesktopBenchmark.RunFixture(); else DesktopBenchmark.Run(args.ElementAtOrDefault(bench + 1) ?? "native", args.ElementAtOrDefault(bench + 2)); return 0; }
        if (Array.IndexOf(args, "--ultron-live") is var u and >= 0) { Exception? fail = null; var t = new Thread(() => { try { UltronChecks.Live(args[u + 1], args[u + 2], args[u + 3], args[(u + 4)..]); } catch (Exception e) { fail = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (fail is not null) throw fail; return 0; }
        if (args.Contains("--builder")) { BuilderChecks.Run(); return 0; }
        if (args.Contains("--board")) { BoardChecks.Run(); return 0; }
        if (args.Contains("--builder-live")) { await BuilderChecks.Live(); return 0; }
        if (args.Contains("--tray")) { TrayChecks.Run(); return 0; }
        if (args.Contains("--sidebar")) { WorkspaceUiChecks.Run(sidebarOnly: true); return 0; }
        if (args.Contains("--browser")) { BrowserControlChecks.Run(); return 0; }
        if (args.Contains("--browser-find") || args.Contains("--browser-find-live")) { BrowserFindChecks.Run(live: args.Contains("--browser-find-live")); return 0; } // the finder as a backup in the Browser tab
        if (args.Contains("--browser-live")) { ReleaseBrowserChecks.Run(); return 0; }
        if (args.Contains("--reference")) { await ReferenceChecks.RunAsync(includeLive: false); return 0; }
        if (args.Contains("--rea-video")) { await ReferenceChecks.RunAsync(); return 0; }
        if (args.Contains("--checklist")) { RecoveryChecks.ChecklistChecks(); return 0; }
        if (args.Contains("--codemode")) { await JevChecks.RunAsync(); return 0; }
        if (args.Contains("--all")) return await SuiteRunner.RunAsync(args);
        if (args.Contains("--suites")) { SuiteRunnerChecks.Run(); LiveBenchChecks.Run(); return 0; }
        if (args.Contains("--probe-checks")) { await ProbeChecks.RunAsync(); return 0; }
        if (Array.IndexOf(args, "--probe") is var pr and >= 0 && pr + 1 < args.Length) { await ProbeChecks.LiveAsync(args[pr + 1]); return 0; }
        if (Array.IndexOf(args, "--browser-model") is >= 0 and var live && live + 1 < args.Length) return await LiveBench.BrowserModelAsync(args, args[live + 1]);
        if (args.Contains("--config")) { ConfigEditChecks.Run(); return 0; }
        if (args.Contains("--websearch")) { await WebSearchChecks.RunAsync(); return 0; }
        if (args.Contains("--actions")) { await ActionLedgerChecks.RunAsync(); return 0; }
        if (args.Contains("--claude-approval")) { ClaudeApprovalChecks.Run(); return 0; }
        if (args.Contains("--native")) { NativeAgentChecks.Run(args.FirstOrDefault(a => a is "claude" or "codex" or "team" or "handover")); return 0; } // Claude Code and Codex as themselves in Build and Full mode
        if (args.Contains("--change-comments")) { ChangeCommentChecks.Run(); return 0; }
        if (args.Contains("--native-live")) { await NativeAgentChecks.LiveAsync(); return 0; }
        if (args.Contains("--acp")) { AcpChecks.Run(); return 0; } // added agents over the Agent Client Protocol, with a stand-in agent
        if (args.Contains("--scope")) { await ScopeChecks.RunAsync(args); return 0; }
        if (args.Contains("--voicecontrol")) { VoiceControlChecks.Run(); return 0; }
        if (args.Contains("--watts")) { var wattsFolder = Directory.CreateTempSubdirectory("agentdeck-watts-").FullName; WattsChecks.Run(wattsFolder); Directory.Delete(wattsFolder, true); return 0; }
        if (Array.IndexOf(args, "--watts-live") is var wl and >= 0) { WattsChecks.Live(args[wl + 1], args.Contains("--codex-once")); return 0; }
        if (Array.IndexOf(args, "--team-live") is var tl and >= 0) { TeamRoutingChecks.Live(args[tl + 1]); return 0; }
        if (Array.IndexOf(args, "--finder-live") is var fl and >= 0) { await FinderChecks.LiveAsync(args[fl + 1], args[fl + 2]); return 0; }
        if (args.Contains("--surfaces")) { await SurfaceChecks.RunAsync(); return 0; }
        if (args.Contains("--artifacts")) { await ArtifactChecks.RunAsync(); return 0; }
        if (args.Contains("--recovery")) { await RecoveryChecks.RunAsync(); return 0; }
        if (args.Contains("--providers")) { ProviderChecks.Run(); return 0; }
        if (args.Contains("--assets")) { await AssetChecks.RunAsync(); return 0; }
        if (args.Contains("--project-team")) { ProjectWorkerChecks.Run(); ProjectTeamChecks.Run(); return 0; }
        if (args.Contains("--team")) { TeamRoutingChecks.Run(); return 0; }
        if (args.Contains("--teamwork")) { await RunTeamwork(); return 0; }
        if (args.Contains("--build-info")) { BuildInfoChecks.Run(); return 0; }
        if (args.Contains("--governor")) { await GovernorChecks.RunAsync(); return 0; }
        if (args.Contains("--memory")) { await MemoryChecks.RunAsync(); return 0; }
        if (args.Contains("--continuity")) { ContinuityChecks.Run(); return 0; }
        if (args.Contains("--documents")) { await DocumentChecks.RunAsync(); return 0; }
        if (args.Contains("--grok")) { GrokToolChecks.Run(); return 0; }
        if (args.Contains("--video")) { await VideoChecks.RunAsync(); return 0; }
        if (args.Contains("--seo")) { await SeoHarvestChecks.RunAsync(); return 0; }
        if (args.Contains("--dark")) { await GoingDarkChecks.RunAsync(); return 0; }
        if (args.Contains("--venice")) { await VeniceChecks.RunAsync(); await StatusChecks.RunAsync(); return 0; }
        if (args.Contains("--openrouter")) { await OpenRouterChecks.RunAsync(); return 0; }
        if (args.Contains("--runtime")) { RuntimePlanChecks.Run(); return 0; }
        if (args.Contains("--skills")) { LocalSkillChecks.Run(); return 0; }
        if (args.Contains("--attest")) { AttestationChecks.Run(); return 0; }
        if (args.Contains("--lessons")) { await LessonChecks.RunAsync(); return 0; }
        if (Array.IndexOf(args, "--lesson-live") is var ll and >= 0) { await LessonChecks.LiveAsync(args[ll + 1], args[ll + 2]); return 0; }
        if (args.Contains("--arena")) { await ArenaChecks.RunAsync(); return 0; }
        if (Array.IndexOf(args, "--arena-live") is var al and >= 0) { var arenaOk = await ArenaChecks.LiveAsync(args[al + 1]); return args.Contains("--strict") && !arenaOk ? 1 : 0; }
        if (args.Contains("--swarm")) { using var swarmLimit = new CancellationTokenSource(TimeSpan.FromMinutes(2)); await SchedulerChecks.RunAsync(swarmLimit.Token); await OrchestrationChecks.RunAsync(swarmLimit.Token); return 0; }
        if (args.Contains("--lifecycle")) { LifecycleChecks.Run(); return 0; }
        if (args.Contains("--proof")) { await ProofChecks.RunAsync(); return 0; }
        if (args.Contains("--background")) { BackgroundChecks.Run(); return 0; }
        if (args.Contains("--agent-brain")) { AgentBrainChecks.Run(); return 0; }
        if (args.Contains("--swarm-live"))
        {
            var liveFolder = Path.Combine(Path.GetTempPath(), "AgentDeck-swarm-live", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(liveFolder);
            using var liveLimit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            await SchedulerChecks.RunLiveAsync(liveFolder, liveLimit.Token);
            return 0;
        }
        if (args.Contains("--mission"))
        {
            Exception? missionFailed = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var app = new App { IsTestHost = true, ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                    var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-ui-smoke", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(folder);
                    OrchestrationChecks.RunUi(folder);
                    app.Shutdown();
                }
                catch (Exception ex) { missionFailed = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (missionFailed is not null) throw missionFailed;
            return 0;
        }
        if (args.Contains("--intent")) { RoutingIntentChecks.Run(); await DelegationChecks.RunAsync(); return 0; }
        if (args.Contains("--orchestration")) { OrchestrationIntentChecks.Run(); return 0; }
        if (args.Contains("--leadership")) { using var leadLimit = new CancellationTokenSource(TimeSpan.FromMinutes(2)); await LeadershipChecks.RunAsync(leadLimit.Token); return 0; }
        // The default run in two halves that can go side by side: --first-half and --second-half. Without either, both run.
        if (!args.Contains("--second-half"))
        {
            WorkspaceUiChecks.Run(args.Contains("--browser-local"));
            RunUltron();
            VoicesChecks.Run();
            await GitHubChecks.RunAsync();
            await CommunicationChecks.RunAsync();
            await EmailCampaignChecks.RunAsync();
            await ModelInstallChecks.RunAsync();
            await ComfyChecks.RunAsync();
            ConnectorChecks.Run();
            await ClaudeApprovalChecks.RunAloneAsync();
            await StatusChecks.RunAsync();
            if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_COMPOSIO") is not null) await ConnectorChecks.LiveComposioAsync();
            if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_COMPOSIO_KEY") is { Length: > 0 } composioKey) await ConnectorChecks.LiveComposioKeyAsync(composioKey);
            LocalSkillChecks.Run();
            SmartChecks.Run();
            if (args.Contains("--first-half")) return 0;
        }
        // The window checks above left their closed database and their settings wired into the probe; later checks use fixture models that must not be probed.
        CapabilityProbe.Store = null; CapabilityProbe.Enabled = () => false; CapabilityProbe.QuickCheck = () => false;
        await JevChecks.RunAsync();
        await GovernorChecks.RunAsync();
        await MemoryChecks.RunAsync();
        ContinuityChecks.Run();
        await DocumentChecks.RunAsync();
        CapabilityChecks.Run();
        RoutingIntentChecks.Run();
        await DelegationChecks.RunAsync();
        await AdaptiveRoutingChecks.RunAsync();
        await LocalServerChecks.RunAsync();
        await GeneralWorkspaceChecks.RunAsync();
        await ComputeChecks.RunAsync();
        VaultChecks.Run();
        KeyChecks.Run();
        BrowserControlChecks.Run();
        // In a process of its own: a WebView2 never starts here once the window checks above ended the thread that owned the app.
        Require(await SuiteRunner.RunAsync(["--only", "teamwork"]) == 0, "Agents working together: the --teamwork suite passes");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), "AgentDeck-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var db = Path.Combine(directory, "test.db");
        using (var store = new DeckStore(db))
            store.Save("settings", new Settings(Mode: "Local-first"));
        using (var store = new DeckStore(db))
            Require(store.Load("settings", new Settings()).Mode == "Local-first", "SQLite settings persist after reopening");
        Require(TextSafety.Clean("password=example-secret") == "password=[redacted]", "Basic secret redaction");

        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(repo);
        var file = Path.Combine(repo, "test.txt");
        await File.WriteAllTextAsync(file, "tracked", ct);
        Require(ProjectFiles.VerifyTextFile(repo, file) == file, "Project text file accepted");
        Denied(() => ProjectFiles.VerifyTextFile(repo, Path.Combine(directory, "outside.txt")), "Outside-project path blocked");
        var privateFile = Path.Combine(repo, ".env");
        await File.WriteAllTextAsync(privateFile, "password=example-secret", ct);
        Denied(() => ProjectFiles.VerifyTextFile(repo, privateFile), "Private project file blocked");

        var skill = Path.Combine(repo, ".agents", "skills", "sample");
        Directory.CreateDirectory(skill);
        await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: sample\ndescription: Example portable skill.\n---\nUse a compact answer.\n", ct);
        Directory.CreateDirectory(Path.Combine(repo, ".claude", "skills", "invalid"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".claude", "skills", "invalid", "SKILL.md"), "Invalid", ct);
        var longSkill = Path.Combine(repo, ".claude", "skills", "long-form");
        Directory.CreateDirectory(Path.Combine(longSkill, "references"));
        var longPath = Path.Combine(longSkill, "SKILL.md");
        var header = "---\nname: long-form\ndescription: Full instructions\n---\n";
        await File.WriteAllTextAsync(longPath, header + new string('x', 18000) + "END_OF_SKILL", ct);
        var adapted = CapabilityRegistry.VaultSkills(repo).Single(s => s.Name == "long-form");
        Require(adapted.Compatibility == "Instructions only" && CapabilityRegistry.Instructions(adapted).EndsWith("END_OF_SKILL"), "Long vault instructions keep their last line without granting scripts");
        await File.WriteAllTextAsync(longPath, header + new string('x', CapabilityRegistry.InstructionChars + 1), ct);
        Require(!CapabilityRegistry.VaultSkills(repo).Single(s => s.Name == "long-form").Portable, "Over-budget skills are reported, not truncated");
        var skills = CapabilityRegistry.Discover(repo);
        Require(skills.Any(s => s.Ecosystem.EndsWith(" user") && s.Kind == "Skill"), "Installed skills discovered");
        Require(skills.Any(s => s.Name == "invalid" && s.Compatibility == "Unsupported"), "Invalid skill identified");
        Require(CapabilityRegistry.Instructions(skills.Single(s => s.Name == "sample" && s.Ecosystem == "Shared project")).Contains("Use a compact answer."),
            "Portable project skill loaded");
        Require(skills.Where(s => s.Kind == "Plugin").All(s => !s.Portable), "Provider plugin records are discovery-only");
        Console.WriteLine($"Discovered {skills.Length} capabilities ({skills.Count(s => s.Kind == "Plugin")} plugin entries).");

        var available = new Roster(true, true, [new LocalModel("smoke-local", ["completion"])]);
        var both = new Settings(ClaudePaused: false, ClaudeCreditsOff: true);
        var now = DateTimeOffset.Now;
        Require(Coordinator.Route(both, available, [], false, true, false, now).Agent == Agent.Ollama, "Simple request routes locally");
        Require(Coordinator.Route(both, available, [new Assignment(now, Agent.Codex, 2, true, null, null)], false, false, false, now).Agent
            == Agent.Claude, "Balanced routing gives Claude the next eligible assignment");
        Require(Coordinator.Route(both, available, [], true, false, false, now).Agent == Agent.Codex, "Vision route selects a compatible provider");

        await Git(repo, ct, "init", "-b", "main");
        await Git(repo, ct, "add", "test.txt");
        await Git(repo, ct, "-c", "user.name=AgentDeck Smoke", "-c", "user.email=smoke@example.invalid", "-c", "commit.gpgSign=false",
            "commit", "-m", "fixture");
        var meshPeer = Path.Combine(directory, "mesh-peer-checkout");
        var meshOwner = Path.Combine(directory, "mesh-owner-checkout");
        await Git(directory, ct, "clone", repo, meshPeer);
        await Git(directory, ct, "clone", repo, meshOwner);
        await CheckMesh(directory, meshOwner, meshPeer, args.Contains("--mesh-local"), ct);
        Require(Coordinator.Route(both with { ClaudeCreditsOff = false }, available,
                [new Assignment(now, Agent.Codex, 2, true, null, null)], false, false, false, now).Agent == Agent.Codex,
            "Credits gate applies even when a stale roster reports Claude ready");
        var localOnly = new Roster(false, false, [new LocalModel("qwen3.5:9b", ["completion", "tools"])]);
        Require(Coordinator.RouteWorktree(new Settings(), localOnly, [], false, now).Agent == Agent.Ollama,
            "Build routes to a tool-capable local planner when cloud providers are unavailable");

        var worktree = await GitWorkspace.CreateAsync(repo, "main", Path.Combine(directory, "worktrees"), ct);
        await File.WriteAllTextAsync(Path.Combine(worktree, "test.txt"), "isolated", ct);
        Require(await File.ReadAllTextAsync(file, ct) == "tracked", "Worktree changes leave main checkout untouched");
        Require((await GitWorkspace.ReviewAsync(worktree, ct)).Contains("+isolated"), "Git review includes worktree diff");

        var storage = Path.Combine(directory, "worktrees");
        var box = new WorkerSandbox(worktree, storage, null);
        Denied(() => new WorkerSandbox(repo, storage, null), "Sandbox refuses an unmanaged root such as the main checkout");
        Require(box.Read("test.txt") == "isolated" && box.List("").Contains("test.txt"), "Sandbox reads and lists worktree files");
        foreach (var path in new[] { "../outside.txt", Path.Combine(directory, "outside.txt"), ".git/config", "src/.env", "C:secret.txt",
            "test.txt:stream", "my-credentials.json", "sub\\..\\..\\x.txt", "GIT~1/config", "notes.txt.", "id_rsa.",
            "app.csproj", "Directory.Build.props", "package.json", "tests/conftest.py" })
            Denied(() => box.Write(path, "x"), $"Sandbox denies write to '{path}'");
        Denied(() => box.Write("tool.exe", "x"), "Sandbox denies executable file types");
        Denied(() => box.Write("notes.txt", "token: ghp_abcdefghijklmnopqrstuvwxyz0123"), "Sandbox denies credential-like content");
        box.Write("src/new.txt", "hello");
        Require(box.Changed.SequenceEqual(["src/new.txt"]) && !File.Exists(Path.Combine(repo, "src", "new.txt")), "Sandbox write stays in worktree");
        var validating = new WorkerSandbox(worktree, storage, "git status --short --untracked-files=all");
        Require((await validating.ValidateAsync(ct)) is (0, var status) && status.Contains("new.txt"), "Approved validation command runs in worktree");
        Require((await GitWorkspace.ReviewAsync(worktree, ct)).ReplaceLineEndings("\n").Contains("src/new.txt\nhello"), "Git review includes new text file contents");
        await File.WriteAllTextAsync(Path.Combine(worktree, "unrelated.txt"), "outside review", ct);
        await Git(worktree, ct, "add", "unrelated.txt");
        Require((await GitWorkspace.CommitAsync(worktree, storage, "smoke: keep", box.Changed, ct)).Contains("smoke: keep"), "Reviewed changes commit to worktree branch");
        using (var inspect = new ProviderProcess("git", worktree, ["diff", "--cached", "--name-only"]))
        {
            var staged = await inspect.ReadAllAsync(ct);
            Require(await inspect.ExitAsync(ct) == 0 && staged.Trim() == "unrelated.txt", "Review commit preserved unrelated staged edits");
        }

        var peers = await Task.WhenAll(GitWorkspace.CreateAsync(repo, "main", storage, ct),
            GitWorkspace.CreateAsync(repo, "main", storage, ct));
        await Task.WhenAll(peers.Select((peer, index) => Task.Run(() =>
            new WorkerSandbox(peer, storage, null).Write("test.txt", $"peer-{index}"), ct)));
        Require(File.ReadAllText(Path.Combine(peers[0], "test.txt")) == "peer-0" &&
            File.ReadAllText(Path.Combine(peers[1], "test.txt")) == "peer-1" && File.ReadAllText(file) == "tracked",
            "Concurrent worktrees isolated overlapping file edits from each other and main");
        box.Write("discard.txt", "drop");
        await GitWorkspace.DiscardAsync(worktree, storage, ct);
        Require(!File.Exists(Path.Combine(worktree, "discard.txt")) && File.Exists(Path.Combine(worktree, "src", "new.txt")), "Discard drops only uncommitted changes");
        try { await GitWorkspace.DiscardAsync(repo, storage, ct); Require(false, "Discard refuses the main checkout"); }
        catch (UnauthorizedAccessException) { Require(true, "Discard refuses the main checkout"); }

        WorkTask T(string id, params string[] deps) => new(id, id, "objective", "acceptance", deps);
        var graph = new[] { T("a"), T("b", "a"), T("c", "b"), T("d") };
        TaskGraph.Validate(graph);
        Require(TaskGraph.Next(graph)!.Id == "a", "Queue picks first ready task");
        var failed = TaskGraph.Set(graph, "a", "Failed");
        Require(failed.Single(t => t.Id == "c").Status == "Blocked" && TaskGraph.Next(failed)!.Id == "d", "Failure blocks dependents only");
        Require(TaskGraph.Next(TaskGraph.Set(graph, "a", "Done"))!.Id == "b", "Dependency release after completion");
        var cycleRejected = false;
        try { TaskGraph.Validate([T("a", "b"), T("b", "a")]); }
        catch (InvalidOperationException) { cycleRejected = true; }
        Require(cycleRejected, "Cycle rejected");
        var recovered = TaskGraph.Recover(new WorkPlan("r", "p", worktree, null, TaskGraph.Set(graph, "a", "Running"), DateTimeOffset.Now));
        Require(recovered.Tasks[0].Status == "Interrupted" && recovered.Tasks[1].Status == "Blocked" && TaskGraph.Next(recovered.Tasks) is { Id: "d" },
            "Restart marks running task interrupted and blocks its dependents");
        Require(TaskGraph.BlockRemaining(failed).All(t => t.Status is "Failed" or "Blocked"), "Executor can block all remaining tasks after a failure");
        using (var store = new DeckStore(db))
        {
            store.Save("plans", new List<WorkPlan> { recovered });
            Require(store.Load<List<WorkPlan>>("plans", [])[0].Tasks[2].DependsOn[0] == "b", "Plan persists in SQLite");
            for (var i = 0; i < 3; i++) store.Append("mcp-delegation", new Assignment(now.AddMinutes(i), Agent.Ollama, 1, true, i, 7));
            var journal = store.Journal<Assignment>("mcp-delegation", 2);
            Require(journal.Count == 2 && journal[0].Input == 1 && journal[1].Input == 2, "Journal returns the latest rows oldest first");
        }

        var noTools = new LocalModel("smoke-no-tools", ["completion"]);
        var starts = new List<string>();
        var retried = await Coordinator.ExecutePlanAsync(new WorkPlan("retry", "p", worktree, null, [T("a"), T("b", "a"), T("c")], DateTimeOffset.Now),
            new WorkerSandbox(worktree, storage, null), noTools, _ => { }, e => { if (e.Output is null) starts.Add(e.Stage); }, _ => { }, ct, () => null, directory);
        Require(starts.Count == 2 && retried.Tasks[0].Status == "Failed" && retried.Tasks.Skip(1).All(t => t.Status == "Blocked"),
            "Failed worker task retries once, then fails and blocks the rest when no senior is available");

        await ObjectiveChecks.RunAsync(db, Require, ct);
        await SchedulerChecks.RunAsync(ct);
        await OrchestrationChecks.RunAsync(ct);
        // Phase II groups (each also runs alone with its flag).
        await LeadershipChecks.RunAsync(ct);
        OrchestrationIntentChecks.Run();
        RuntimePlanChecks.Run();
        AttestationChecks.Run();
        LifecycleChecks.Run();
        BuildInfoChecks.Run();
        await ArenaChecks.RunAsync();
        if (args.Contains("--objective-local"))
            await ObjectiveChecks.RunLocalAsync(directory, Require, ct);

        using (var blockedReply = System.Text.Json.JsonDocument.Parse("""
            {"tool_calls":[{"function":{"name":"write_file","arguments":{"path":"../escaped.txt","content":"x"}}}]}
            """))
        {
            try
            {
                await LocalWorker.RunAsync(new LocalModel("scripted", ["tools", "completion"]), box,
                    T("denied"), [], _ => { }, ct, (_, _, _, _) =>
                        Task.FromResult<(System.Text.Json.JsonElement, int?, int?)>((blockedReply.RootElement, 1, 1)));
                Require(false, "Denied write must abort worker execution");
            }
            catch (UnauthorizedAccessException) { Require(true, "Denied write aborted the worker before any completion summary"); }
        }

        if (args.Contains("--execute"))
        {
            var worker = (await OllamaClient.DiscoverAsync(ct)).First(m => m.Name == "qwen3.5:9b");
            var planned = await Coordinator.PlanAsync(directory, Agent.Ollama,
                "Create a single task to write docs/hello.md containing exactly one line with the literal token QWEN_LOCAL_672 and no other content. Run the configured validation and make no other edits.",
                [], box.List(""), _ => { }, _ => { }, ct, worker);
            Require(planned.Length == 1, "Live Qwen generated the worktree edit plan");
            var plan = new WorkPlan("live", "smoke", worktree, "git status --short --untracked-files=all", planned, DateTimeOffset.Now);
            var saved = 0;
            var plannedBox = new WorkerSandbox(worktree, storage, plan.Validation);
            plan = await Coordinator.ExecutePlanAsync(plan, plannedBox, worker, _ => saved++,
                e => { if (e.Final) Console.WriteLine($"  [{e.Stage}] {new string((e.Output ?? "").ReplaceLineEndings(" ").Take(300).ToArray())}"); }, _ => { }, ct);
            Require(plan.Tasks[0].Status == "Done" && File.ReadAllText(Path.Combine(worktree, "docs", "hello.md")).TrimEnd('\r', '\n') == "QWEN_LOCAL_672",
                "Local worker edited a real file in the worktree");
            var (exit, evidence) = await plannedBox.ValidateAsync(ct);
            Require(exit == 0 && evidence.Contains("docs/hello.md") && plannedBox.Changed.SequenceEqual(["docs/hello.md"]),
                "Host validation verified the planned worktree edit and its file scope");
            Require(!File.Exists(Path.Combine(repo, "docs", "hello.md")), "Live worker did not modify the base checkout");
            Require(saved == 2, "Live worker task transitions were saved");
        }

        var runLocal = args.Contains("--local");
        var workflow = args.Contains("--workflow");
        var models = runLocal || workflow ? await OllamaClient.DiscoverAsync(ct) : [];
        if (models.Length > 0)
            Console.WriteLine($"{models.Length} local models with metadata; {models.Count(m => m.Vision)} advertise vision.");
        if (runLocal)
        {
            var model = models.FirstOrDefault(m => m.Name == "qwen3.5:9b") ?? models.First(m => m.Completion);
            var result = await OllamaClient.RunAsync(model, "Reply with only the word MINT.", [], _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Ollama response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        if (args.Contains("--codex"))
        {
            using var codex = new CodexClient(directory);
            var plan = await codex.InitializeAsync(ct);
            Console.WriteLine($"Codex account type: ChatGPT ({plan}).");
            var limits = await codex.GetLimitsAsync(ct);
            Console.WriteLine($"Codex limits: {limits.Display}.");
            var result = await codex.RunAsync("Reply with only the word MINT.", [], null, _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Codex response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        if (args.Contains("--claude"))
        {
            await ClaudeClient.VerifyAsync(directory, ct);
            var result = await ClaudeClient.RunAsync(directory, "Reply with only the word MINT.", _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Claude response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        foreach (var senior in new[] { (Flag: "--plan-codex", Agent: Agent.Codex), (Flag: "--plan-claude", Agent: Agent.Claude) }.Where(s => args.Contains(s.Flag)))
        {
            var tasks = await Coordinator.PlanAsync(directory, senior.Agent,
                "Add a docs/usage.md file that explains how to run the project's tests, then link to it from README.md.", [],
                new WorkerSandbox(worktree, storage, null).List(""), _ => { }, _ => { }, ct);
            Console.WriteLine(string.Join("\n", tasks.Select(t => $"  {t.Id} <- [{string.Join(",", t.DependsOn)}] {t.Title}")));
            Require(tasks.Length is > 0 and <= TaskGraph.MaxTasks, $"{senior.Agent} produced a valid task graph");
        }
        foreach (var senior in new[] { (Flag: "--escalate-codex", Agent: Agent.Codex), (Flag: "--escalate-claude", Agent: Agent.Claude) }.Where(s => args.Contains(s.Flag)))
        {
            var failedTask = new WorkTask("add-usage-doc", "Add usage doc", "Document how to run tests in docs/usage.md.", "docs/usage.md explains how to run tests.", []);
            var revised = await Coordinator.ReviseAsync(directory, senior.Agent, failedTask,
                "write_file docs/usage.md denied: content contains credential-like text (the worker pasted 'password=hunter2' as an example).", _ => { }, _ => { }, ct);
            Console.WriteLine($"  {revised.Objective.ReplaceLineEndings(" ")[..Math.Min(200, revised.Objective.Length)]}");
            Require(revised.Id == failedTask.Id && revised.Objective != failedTask.Objective, $"{senior.Agent} rewrote a failed worker task");
        }
        if (workflow)
        {
            var local = models.First(m => m.Name == "qwen3.5:9b" && m.Vision);
            var events = new List<RunEvent>();
            var assignments = new List<Assignment>();
            var reviewSkill = CapabilityRegistry.Instructions(skills.Single(s => s.Name == "concise-review"));
            await Coordinator.RunAsync(directory, (Agent.Codex, local),
                "Write a concise review of a build with one unused variable warning. Use the selected skill.\n\n" + reviewSkill,
                [], true, item => { if (item.Final) events.Add(item); }, assignments.Add, ct);
            var worker = events.FirstOrDefault(e => e.Agent == Agent.Ollama && e.Output is not null);
            Require(assignments.Any(a => a.Agent == Agent.Codex && a.Succeeded) && worker is not null, "Codex handoff executed by Ollama");
            Require(worker!.Output!.Contains("Finding", StringComparison.OrdinalIgnoreCase) &&
                worker.Output.Contains("Next step", StringComparison.OrdinalIgnoreCase), "Selected portable skill shaped the delegated answer");

            var imagePath = Path.Combine(directory, "vision.png");
            CreateImage(imagePath);
            var attachment = Media.Import(imagePath, directory);
            Require(attachment is { IsImage: true, Width: 96, Height: 96 }, "PNG attachment imported with dimensions");
            var vision = await OllamaClient.RunAsync(local, "What color fills most of the image? Answer in one word.", [attachment], _ => { }, ct);
            Require(vision.Text.Contains("red", StringComparison.OrdinalIgnoreCase), "Local vision model inspected the actual attached PNG");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(TextSafety.Clean(ex.ToString())); // with the stack: a bare message does not say which check failed
        return 1;
    }
}

static async Task CheckMesh(string directory, string requesterRoot, string workerRoot, bool live, CancellationToken ct)
{
    var reviewConfig = CodexClient.McpConfig([DeckTools.Server, "personal.browser"], useTools: false);
    Require(reviewConfig == "mcp_servers={ \"" + DeckTools.Server + "\" = { enabled = false }, \"personal.browser\" = { enabled = false } }",
        "Mesh review disables configured Codex tools while preserving the normal connector settings path");
    const string requester = "01020304";
    const string worker = "02030405";
    const string reviewer = "03040506";
    var origin = Path.Combine(directory, "mesh-origin");
    var peer = Path.Combine(directory, "mesh-peer");
    var baseCommit = await GitWorkspace.HeadCommitAsync(requesterRoot, ct);
    await File.WriteAllTextAsync(Path.Combine(requesterRoot, "test.txt"), "uncommitted requester edit", ct);
    var now = DateTimeOffset.UtcNow;
    TeamWorkers.Advertise(origin, new MeshWorkerOffer(worker, "Worker", "qwen3.5:9b", now, baseCommit));
    TeamWorkers.Advertise(origin, new MeshWorkerOffer(reviewer, "Reviewer", "Cloud review only", now,
        ReviewProvider: Agent.Codex, TextReady: false));
    TeamWorkers.Advertise(origin, new MeshWorkerOffer("11111111", "Stale", "qwen3.5:9b", now.AddMinutes(-4), baseCommit));
    Require(TeamWorkers.Offers(origin, now).Length == 2 &&
        TeamWorkers.ChooseWorker(origin, requester, MeshJobKind.Code, baseCommit, now)?.Machine == worker &&
        TeamWorkers.ChooseWorker(origin, requester, MeshJobKind.Review, null, now)?.Machine == reviewer &&
        TeamWorkers.ChooseWorker(origin, requester, MeshJobKind.Code, new string('a', 40), now) is null,
        "Mesh routes coding jobs by exact Git base and cloud reviews by provider while excluding stale offers");
    TeamWorkers.Advertise(origin, new MeshWorkerOffer("40404040", "Other worker", "qwen3.5:4b", now));
    var first = TeamWorkers.Send(origin, requester, worker, "Answer this routine question.");
    Require(TeamWorkers.ChooseWorker(origin, requester, MeshJobKind.Text, null, now)?.Machine == "40404040",
        "Mesh sends text to the compatible worker with fewer pending jobs");
    TeamWorkers.Cancel(origin, first, requester);
    Require(TeamWorkers.Status(origin, first, now).State == MeshJobState.Cancelled, "Mesh sender can cancel a queued request");

    var code = TeamWorkers.Send(origin, requester, worker,
        "Create a file named mesh-note.txt in the project root containing exactly MESH_OK. Use the write_file tool. Do not change any other file.",
        MeshJobKind.Code, baseCommit);
    var originFiles = Path.Combine(origin, "agentdeck-workers");
    var peerFiles = Path.Combine(peer, "agentdeck-workers");
    Directory.CreateDirectory(peerFiles);
    File.Copy(Path.Combine(originFiles, $"code-{code.Id:N}.json"), Path.Combine(peerFiles, $"code-{code.Id:N}.json"));
    var wrongWorkerRejected = false;
    try { TeamWorkers.Start(peer, code, reviewer); }
    catch (InvalidOperationException) { wrongWorkerRejected = true; }
    Require(wrongWorkerRejected, "Only the assigned mesh worker can start a job");
    TeamWorkers.Start(peer, code, worker);
    Require(TeamWorkers.Status(peer, code, now).State == MeshJobState.Running, "Mesh records an approved job as running");

    var workerStorage = Path.Combine(directory, "mesh-worker-trees");
    if (live)
    {
        var model = (await OllamaClient.DiscoverAsync(ct)).Where(LocalWorker.Supports)
            .OrderByDescending(m => m.Name == "qwen36-coding-q3:latest").ThenBy(m => m.Parameters).FirstOrDefault()
            ?? throw new InvalidOperationException("The live mesh test needs a locally installed model with a tool-call template.");
        await MeshCode.RunAsync(peer, code, worker, workerRoot, workerStorage, null, model, _ => { }, ct);
    }
    else
    {
        var fixture = await GitWorkspace.CreateAtHeadAsync(workerRoot, baseCommit, workerStorage, ct);
        var sandbox = new WorkerSandbox(fixture, workerStorage, null);
        sandbox.Write("mesh-note.txt", "MESH_OK");
        TeamWorkers.Complete(peer, code, worker, "Added the note.", model: "fixture", edits: await MeshCode.ExportAsync(sandbox, ct));
    }
    var scratch = await GitWorkspace.CreateAtHeadAsync(workerRoot, baseCommit, workerStorage, ct);
    await GitWorkspace.RemoveAsync(workerRoot, scratch, workerStorage, ct);
    Require(!Directory.Exists(scratch) && !(await GitWorkspace.BranchesAsync(workerRoot, ct)).Contains("agentdeck/" + Path.GetFileName(scratch)), "A finished scratch worktree and its branch are removed");
    File.Copy(Path.Combine(peerFiles, $"result-{code.Id:N}.json"), Path.Combine(originFiles, $"result-{code.Id:N}.json"));
    var completed = TeamWorkers.Status(origin, code, now);
    Require(completed is { State: MeshJobState.Completed, Result.Edits: { Length: 1 } }, "Mesh receives the worker's code result through the second synced folder");
    var imported = await MeshCode.ImportAsync(requesterRoot, Path.Combine(directory, "mesh-review-trees"), baseCommit, completed.Result!.Edits!, ct);
    Require((await File.ReadAllTextAsync(Path.Combine(imported.Root, "mesh-note.txt"), ct)).Trim() == "MESH_OK" &&
        !File.Exists(Path.Combine(requesterRoot, "mesh-note.txt")) && !File.Exists(Path.Combine(workerRoot, "mesh-note.txt")),
        "Mesh imports proposed work into a review worktree without changing either checkout");
    var review = TeamWorkers.Send(origin, requester, reviewer, "Review the note.", MeshJobKind.Review, reviewOf: code.Id);
    Require(TeamWorkers.Queue(origin, reviewer).Any(j => j.Request.ReviewOf == code.Id && j.State == MeshJobState.Queued),
        "Mesh connects the cloud review job to its original coding result");
    var reviewStorage = Path.Combine(directory, "mesh-review-trees");
    await GitWorkspace.CommitAsync(imported.Root, reviewStorage, "mesh: review the note", imported.Changed, ct);
    var kept = await GitWorkspace.HeadCommitAsync(imported.Root, ct);
    var dirtyBlocked = false;
    try { await GitWorkspace.MergeReviewedMeshAsync(requesterRoot, "main", imported.Root, reviewStorage, baseCommit, kept, ct); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("Commit or stash")) { dirtyBlocked = true; }
    Require(dirtyBlocked && !File.Exists(Path.Combine(requesterRoot, "mesh-note.txt")), "Mesh merge preserves a dirty target checkout");
    await Git(requesterRoot, ct, "restore", "test.txt");
    await GitWorkspace.MergeReviewedMeshAsync(requesterRoot, "main", imported.Root, reviewStorage, baseCommit, kept, ct);
    Require(await GitWorkspace.HeadCommitAsync(requesterRoot, ct) == kept &&
        (await File.ReadAllTextAsync(Path.Combine(requesterRoot, "mesh-note.txt"), ct)).Trim() == "MESH_OK",
        "Mesh fast-forwards a clean target to the explicitly reviewed commit");
    if (live) Require(true, "A real local model produced the mesh code changes");
}

static void CreateImage(string path)
{
    var pixels = Enumerable.Range(0, 96 * 96).SelectMany(_ => new byte[] { 0, 0, 255, 255 }).ToArray();
    var image = System.Windows.Media.Imaging.BitmapSource.Create(96, 96, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 96 * 4);
    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
    using var stream = File.Create(path);
    encoder.Save(stream);
}

static async Task Git(string cwd, CancellationToken ct, params string[] args)
{
    using var process = new ProviderProcess("git", cwd, args);
    await process.ReadAllAsync(ct);
    if (await process.ExitAsync(ct) != 0)
        throw await process.FailureAsync("Git smoke fixture", ct);
}

static void Denied(Action operation, string check)
{
    try { operation(); }
    catch (UnauthorizedAccessException) { Require(true, check); return; }
    Require(false, check);
}

static void Require(bool condition, string check)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {check}");
    Console.WriteLine($"PASS: {check}");
}

static void RunUltron()
{
    Exception? fail = null;
    var thread = new Thread(() =>
    {
        try
        {
            if (System.Windows.Application.Current is null) { var app = new App { IsTestHost = true, ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown }; app.InitializeComponent(); }
            UltronChecks.Run();
        }
        catch (Exception e) { fail = e; }
    });
    thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    if (fail is not null) throw fail;
}
