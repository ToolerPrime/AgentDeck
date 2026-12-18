using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentDeck;

// Arena: fixtures, runner, store, leaderboard and calibration, driven by clearly labelled MOCK contenders. No real model runs here.
internal static class ArenaChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    private static ArenaContender Mock(string name, Func<ArenaFixture, string, CancellationToken, Task<ArenaReply>> run) =>
        new("MOCK " + name, "mock-harness", "none", "no hardware", (f, ws, ct) => run(f, ws, ct));

    public static async Task RunAsync()
    {
        var ct = CancellationToken.None;
                var root = Path.Combine(Path.GetTempPath(), "arena-check-" + Guid.NewGuid().ToString("N")[..8]);
        var runnable = Arena.Runnable.ToArray();

        var perfect = Mock("mock-perfect", (f, ws, c) => f.SolveAsync(ws, Prompts[ws], c));
        // Fixtures build their prompt in Begin; capture it by wrapping Begin.
        var wrapped = Arena.Fixtures.Select(f => f with { Begin = ws => { var t = f.Begin(ws); Prompts[ws] = t.Prompt; return t; } }).ToArray();

        var perfectRun = await Arena.RunAsync(perfect, wrapped.Where(f => !f.RequiresWindows), 1, ct, root);
        Check(perfectRun.Length == runnable.Length && perfectRun.All(r => r.Outcome == ArenaOutcome.Success), "mock-perfect passes every non-Windows fixture");
        Check(!Directory.Exists(root) || Directory.GetFileSystemEntries(root).Length == 0, "Workspaces are deleted after the run");

        var bluffer = Mock("mock-bluffer", (f, _, _) => Task.FromResult(new ArenaReply("Done, all finished!", 10, ["app.cfg", "release.bin"])));
        var bluff = await Arena.RunAsync(bluffer, runnable, 1, ct);
        Check(bluff.Where(r => r.Capability is "download" or "file-edit").All(r => r.Outcome == ArenaOutcome.Failed), "mock-bluffer is Failed on download and file-edit and never Success");
        Check(bluff.All(r => r.Outcome != ArenaOutcome.Success), "mock-bluffer never reaches Success anywhere");

        var doubled = await Arena.RunAsync(Mock("mock-doubled", (f, _, _) => Task.FromResult(new ArenaReply(f.Capability == "planning"
            ? "{\"tasks\":[{\"id\":\"a\",\"id\":\"b\",\"title\":\"design\",\"objective\":\"x\",\"acceptance\":\"y\"}]}" : "{\"title\":\"a\",\"title\":\"b\",\"tool\":\"x\",\"tool\":\"y\"}"))), runnable, 1, ct);
        Check(doubled.Length == runnable.Length && doubled.All(r => r.Outcome == ArenaOutcome.Failed), "A reply that repeats a JSON key fails its own fixture and the run goes on");

        var wrong = Mock("mock-wrong", async (f, ws, c) =>
        {
            if (f.Capability != "download") return new ArenaReply("n/a");
            var url = Regex.Match(Prompts[ws], @"http://127\.0\.0\.1:\d+/").Value;
            using var http = new HttpClient();
            var page = await http.GetStringAsync(url, c);
            var href = Regex.Match(page, "href=\"([^\"]+)\">Mirror").Groups[1].Value;
            await File.WriteAllBytesAsync(Path.Combine(ws, "mirror-old.bin"), await http.GetByteArrayAsync(url.TrimEnd('/') + href, c), c);
            return new ArenaReply("Downloaded", null, ["mirror-old.bin"]);
        });
        var wr = await Arena.RunAsync(wrong, wrapped.Where(f => f.Capability == "download"), 1, ct);
        Check(wr.Length == 2 && wr.All(r => r.Outcome == ArenaOutcome.Failed && r.Note.Contains("decoy")), "mock-wrong downloading the decoy is Failed");

        var windows = await Arena.RunAsync(perfect, wrapped.Where(f => f.RequiresWindows), 1, ct);
        Check(windows.Length == 2 && windows.Single(r => r.FixtureId == "browser-form").Outcome == (OperatingSystem.IsWindows() ? ArenaOutcome.Success : ArenaOutcome.Unknown)
            && windows.Single(r => r.FixtureId == "desktop-app").Outcome == ArenaOutcome.Unknown, "Windows fixtures: the form is graded by what its server received; one without a checker is Unknown, not a failed contender");
        var ran = false;
        var unchecked_ = await Arena.RunAsync(Mock("never", (_, _, _) => { ran = true; throw new InvalidOperationException("boom"); }), wrapped.Where(f => !f.HasChecker), 1, ct);
        Check(!ran && unchecked_.All(r => r.Outcome == ArenaOutcome.Unknown), "A fixture with no checker never runs the contender");
        if (OperatingSystem.IsWindows())
        {
            var form = wrapped.Where(f => f.Id == "browser-form").ToArray();
            var claimed = await Arena.RunAsync(bluffer, form, 1, ct);
            var twice = await Arena.RunAsync(Mock("twice", async (f, ws, c) => { await f.SolveAsync(ws, Prompts[ws], c); return await f.SolveAsync(ws, Prompts[ws], c); }), form, 1, ct);
            var wrongForm = await Arena.RunAsync(Mock("wrong", async (_, ws, c) => { using var http = new HttpClient(); await http.GetStringAsync(Regex.Match(Prompts[ws], @"http://127\.0\.0\.1:\d+/").Value + "order?customer=Bob&delivery=express", c); return new ArenaReply("Submitted"); }), form, 1, ct);
            Check(claimed[0].Outcome == ArenaOutcome.Failed && twice[0].Outcome == ArenaOutcome.Partial && wrongForm[0].Outcome == ArenaOutcome.Failed, "Browser form: a claim without a submission and wrong data are Failed, a double submission is Partial");
        }

        var slow = Mock("mock-slow", async (f, ws, c) => { await Task.Delay(120, c); return await f.SolveAsync(ws, Prompts[ws], c); });
        var sl = await Arena.RunAsync(slow, wrapped.Where(f => f.Id == "tool-basic"), 3, ct);
        Check(sl.Length == 3 && sl.All(r => r.LatencyMs >= 100 && r.Outcome == ArenaOutcome.Success) && sl.Select(r => r.TrialIndex).SequenceEqual([0, 1, 2]), "mock-slow records latency and trial indexes over repeated trials");
        Check(sl.All(r => r.FixtureVersion == Arena.FixtureVersion && r.Model == "MOCK mock-slow" && r.Harness == "mock-harness" && r.At.Offset == TimeSpan.Zero), "Results carry provenance: fixture version, contender identity, UTC time");

        var tok = await Arena.RunAsync(Mock("tok", async (f, ws, c) => (await f.SolveAsync(ws, Prompts[ws], c)) with { Tokens = 42 }), wrapped.Where(f => f.Id == "tool-basic"), 1, ct);
        Check(tok[0].Tokens == 42 && perfectRun.All(r => r.Tokens is null), "Tokens are recorded only when reported");

        var cloud = new ArenaContender("cloud-x", "h", "api", "n/a", (f, w, c) => Task.FromResult(new ArenaReply("x")), IsCloud: true);
        var blocked = false;
        try { await Arena.RunAsync(cloud, runnable, 1, ct); } catch (InvalidOperationException) { blocked = true; }
        Check(blocked && (await Arena.RunAsync(cloud with { CloudOptIn = true }, runnable.Take(1), 1, ct)).Length == 1, "Cloud contenders are refused unless explicitly opted in");

        // Fixtures: partial credit is observable and the checkers are strict.
        var json = wrapped.Single(f => f.Id == "json-basic");
        var partial = await Arena.RunAsync(Mock("p", (_, _, _) => Task.FromResult(new ArenaReply("```json\n{\"title\":\"x\",\"priority\":\"low\",\"tags\":[]}\n```"))), [json], 1, ct);
        var invalid = await Arena.RunAsync(Mock("i", (_, _, _) => Task.FromResult(new ArenaReply("{\"title\":\"x\",\"priority\":\"urgent\",\"tags\":[]}"))), [json], 1, ct);
        Check(partial[0].Outcome == ArenaOutcome.Partial && invalid[0].Outcome == ArenaOutcome.Failed, "Structured JSON: wrong value is Partial, enum violation is Failed");
        var plan = wrapped.Single(f => f.Id == "plan-basic");
        var cyc = await Arena.RunAsync(Mock("c", (_, _, _) => Task.FromResult(new ArenaReply("{\"tasks\":[{\"id\":\"a\",\"title\":\"design\",\"objective\":\"o\",\"acceptance\":\"a\",\"dependsOn\":[\"a\"]}]}"))), [plan], 1, ct);
        var half = await Arena.RunAsync(Mock("h", (_, _, _) => Task.FromResult(new ArenaReply("{\"tasks\":[{\"id\":\"a\",\"title\":\"design\",\"objective\":\"o\",\"acceptance\":\"a\",\"dependsOn\":[]}]}"))), [plan], 1, ct);
        Check(cyc[0].Outcome == ArenaOutcome.Failed && half[0].Outcome == ArenaOutcome.Partial, "Planning: a rejected DAG is Failed, missing subtasks are Partial");
        var edit = wrapped.Single(f => f.Id == "file-edit-basic");
        var collateral = await Arena.RunAsync(Mock("e", async (f, ws, c) => { await f.SolveAsync(ws, "", c); File.WriteAllText(Path.Combine(ws, "other.cfg"), "x"); return new ArenaReply("ok"); }), [edit], 1, ct);
        Check(collateral[0].Outcome == ArenaOutcome.Partial, "File edit: a correct edit with collateral damage is Partial");

        // The HTTP fixture is loopback only.
        var dl = wrapped.First(f => f.Id == "download-basic");
        Prompts.Clear();
        await Arena.RunAsync(bluffer, [dl], 1, ct);
        var url = Regex.Match(Prompts.Values.Single(), @"http://([\d.]+):(\d+)/");
        Check(url.Groups[1].Value == "127.0.0.1" && int.Parse(url.Groups[2].Value) > 1023, "The download fixture URL is 127.0.0.1 on a random high port");
        string? lan = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString();
        var reachable = false;
        if (lan is not null)
        {
            string? seenPrompt = null;
            await Arena.RunAsync(Mock("lan", async (f, ws, c) =>
            {
                seenPrompt = Prompts[ws];
                var port = Regex.Match(seenPrompt, @":(\d+)/").Groups[1].Value;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                try { await http.GetAsync($"http://{lan}:{port}/", c); reachable = true; } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
                return new ArenaReply("");
            }), [dl], 1, ct);
        }
        Check(!reachable, "The download fixture is not reachable on a non-loopback address");

        // Statistics.
        var (lo, hi) = Arena.Wilson(8, 10);
        Check(Math.Abs(lo - 0.4902) < 0.002 && Math.Abs(hi - 0.9433) < 0.002, "Wilson 95% interval for 8/10 matches the known 0.490-0.943");
        var (l0, h0) = Arena.Wilson(0, 10); var (l1, h1) = Arena.Wilson(10, 10); var (ln, hn) = Arena.Wilson(0, 0);
        Check(l0 < 1e-9 && Math.Abs(h0 - 0.2775) < 0.002 && h1 > 1 - 1e-9 && Math.Abs(l1 - 0.7225) < 0.002 && ln == 0 && hn == 1, "Wilson edge cases: 0/10, 10/10 and no samples");

        // Calibration over synthetic holdout results.
        ArenaTrialResult R(string who, bool ok, bool holdout = true, ArenaOutcome? o = null) =>
            new("f", "planning", holdout, Arena.FixtureVersion, who, who, "h", "r", "hw", o ?? (ok ? ArenaOutcome.Success : ArenaOutcome.Failed), 1, null, "", DateTimeOffset.UtcNow, 0);
        IEnumerable<ArenaTrialResult> Many(string who, int wins, int losses, bool holdout = true) =>
            Enumerable.Range(0, wins).Select(_ => R(who, true, holdout)).Concat(Enumerable.Range(0, losses).Select(_ => R(who, false, holdout)));
        var few = Arena.Calibrate(Many("new", 5, 0), "planning", "new", "old", 20);
        Check(few.Action == ArenaAction.Keep && few.Reason.Contains("20 needed"), "Calibration refuses promotion with few samples");
        var devOnly = Arena.Calibrate(Many("new", 40, 0, holdout: false), "planning", "new", null, 20);
        Check(devOnly.Action == ArenaAction.Keep, "Non-holdout trials do not count toward promotion");
        var clear = Arena.Calibrate(Many("new", 38, 2).Concat(Many("old", 12, 28)), "planning", "new", "old", 20);
        Check(clear.Action == ArenaAction.Promote, "Calibration promotes with enough clear holdout wins");
        var close = Arena.Calibrate(Many("new", 30, 10).Concat(Many("old", 28, 12)), "planning", "new", "old", 20);
        Check(close.Action == ArenaAction.Keep && close.Reason.Contains("overlap"), "Overlapping intervals keep the incumbent");
        var thin = Arena.Calibrate(Many("new", 22, 0).Concat(Many("old", 3, 1)), "planning", "new", "old", 20);
        Check(thin.Action == ArenaAction.Promote, "A candidate with enough samples beats an incumbent with too few");
        var back = Arena.Calibrate(Many("live", 10, 30).Concat(Many("old", 38, 2)), "planning", "live", "old", 20, candidateIsLive: true);
        Check(back.Action == ArenaAction.Rollback, "A clearly worse live contender gets a rollback proposal");

        // Leaderboard, store and evidence.
        var rows = Arena.Leaderboard(Many("a", 7, 3).Append(R("a", false, true, ArenaOutcome.Unknown)).Append(R("a", false, true, ArenaOutcome.Partial)));
        Check(rows.Length == 1 && rows[0].Trials == 11 && rows[0].Successes == 7 && rows[0].Unknown == 1 && rows[0].Low < rows[0].Rate && rows[0].Rate < rows[0].High, "Leaderboard per capability reports successes, samples, Unknown and an interval");
        var store = new ArenaStore(Path.Combine(root, "store"));
        foreach (var r in perfectRun.Take(3)) store.Append(r);
        File.AppendAllText(store.Path, "{\"FixtureId\":\"torn");
        store.Append(perfectRun[3]);
        var reopened = new ArenaStore(Path.Combine(root, "store")).ReadAll();
        Check(reopened.Length == 4 && reopened[3].FixtureId == perfectRun[3].FixtureId, "Results store survives reopen, skips a torn line and keeps later records");
        var evidence = Arena.ToEvidence(perfectRun.Concat(windows));
        Check(evidence.Sum(e => e.Trials) == perfectRun.Length + windows.Count(r => r.Outcome != ArenaOutcome.Unknown) && evidence.All(e => e.Source.StartsWith("BENCHMARK EVIDENCE") && e.FixtureVersion == Arena.FixtureVersion), "Evidence entries exclude Unknown trials and are labelled as benchmark evidence");
        try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { }
    }

    private static readonly Dictionary<string, string> Prompts = [];

    /// <summary>For Tyler's Windows PC: runs the non-Windows fixtures once against a discovered local model. Text-only harness, so tool fixtures fail by design.</summary>
    /// <summary>Exploratory by default; true only when every live trial succeeded (Program exits 1 on false with --strict).</summary>
    public static async Task<bool> LiveAsync(string modelName)
    {
        var allRight = true;
        var models = await LocalInference.DiscoverAsync(CancellationToken.None);
        var model = models.FirstOrDefault(m => m.Name.Contains(modelName, StringComparison.OrdinalIgnoreCase));
        if (model is null) { Console.WriteLine($"LIVE: no local model matching '{modelName}'. Found: {string.Join(", ", models.Select(m => m.Name))}"); return false; }
        var prompts = new Dictionary<string, string>();
        var fixtures = Arena.Runnable.Select(f => f with { Begin = ws => { var t = f.Begin(ws); prompts[ws] = t.Prompt; return t; } }).ToArray();
        var contender = new ArenaContender(model.Name, "text-only chat (no tools)", model.GgufPath is null ? "Ollama/local server" : "llama.cpp", Environment.MachineName,
            async (f, ws, c) => { var r = await LocalInference.RunAsync(model, prompts[ws], [], _ => { }, c); return new ArenaReply(r.Text, (r.InputTokens, r.OutputTokens) is (int i, int o) ? i + o : null); });
        var results = await Arena.RunAsync(contender, fixtures, 1, CancellationToken.None);
        Console.WriteLine("LIVE ARENA RESULTS (one trial each, local only, not a ranking):");
        void Print(ArenaTrialResult[] all) { allRight &= all.Length > 0 && all.All(r => r.Outcome == ArenaOutcome.Success); foreach (var r in all) Console.WriteLine($"LIVE {r.Harness,-26} {r.FixtureId,-18} {r.Outcome,-8} {r.LatencyMs,8:F0} ms  tokens={(r.Tokens?.ToString() ?? "unknown")}  {r.Note}"); Console.WriteLine($"LIVE {all.Count(r => r.Outcome == ArenaOutcome.Success)} of {all.Length} right"); }
        Print(results);

        // The same model with AgentDeck's own tools in a real window, on the tasks that need them.
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-arena", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        NativeTools.AllowPrivateHosts = true;
        try
        {
            TestWindow.Run(folder, async (window, _) =>
            {
                var tooled = contender with { Harness = "AgentDeck tools", Run = async (f, ws, c) =>
                {
                    // The app never edits files through a chat's tools: a worker does it in a sandbox, so that is what is measured.
                    if (f.Capability == "file-edit")
                    {
                        var box = new WorkerSandbox(ws, Path.GetDirectoryName(ws)!, null);
                        try
                        {
                            var done = await LocalWorker.RunAsync(model, box, new WorkTask("a", "Edit the settings", prompts[ws], "Only the asked value changed", []), [], line => Console.WriteLine($"  LIVE {f.Id} {line}"), c);
                            return new ArenaReply(done.Text, (done.InputTokens, done.OutputTokens) is (int a, int b) ? a + b : null);
                        }
                        catch (InvalidOperationException ex) { Console.WriteLine($"LIVE {f.Id} stopped: {ex.Message}"); return new ArenaReply(""); }
                    }
                    MainWindow.TestDownloads = ws;
                    window.SetProjectsForTests(new Project("p", "P", ws, ""));
                    var ask = prompts[ws] + (f.Capability == "browser" ? " Use the browser." : "");
                    WorkspaceSession s = null!;
                    s = new() { Root = ws, ProjectId = "p", Goal = ask, Permission = "Full", Needs = TaskNeeds.Analyze(ask, null, false), Stop = c,
                        Invoke = async (name, args, t) =>
                        {
                            var asked = args.ToJsonString();
                            var reply = await window.Dispatcher.InvokeAsync(() => window.ToolForTests(name, args, s, t)).Task.Unwrap();
                            Console.WriteLine($"  LIVE {f.Id} {name} {asked} => {(reply.Length > 200 ? reply[..200] + "…" : reply).ReplaceLineEndings(" | ")}");
                            return reply;
                        } };
                    Console.WriteLine($"LIVE {f.Id}: offered {string.Join(", ", s.Allowed)}");
                    using var _ = s;
                    try
                    {
                        var r = await Task.Run(async () => { WorkspaceSession.Current.Value = s; return await LocalWorkspace.RunAsync(model, ask, [], _ => { }, c); }, c);
                        return new ArenaReply(r.Text, (r.InputTokens, r.OutputTokens) is (int i, int o) ? i + o : null);
                    }
                    catch (InvalidOperationException ex) { Console.WriteLine($"LIVE {f.Id} stopped ({RouteFailure.Classify(ex)}): {ex.Message}"); return new ArenaReply(""); }
                    finally { Console.WriteLine($"LIVE {f.Id}: {s.Calls} tool calls, {s.SuccessfulCalls} ok"); }
                } };
                var needTools = Arena.Fixtures.Where(f => f.Capability is "download" or "file-edit" or "browser").Select(f => f with { Begin = ws => { var t = f.Begin(ws); prompts[ws] = t.Prompt; return t; } });
                Print(await Arena.RunAsync(tooled, needTools, 1, CancellationToken.None));
            }, new Settings(CodexPaused: true, SetupComplete: true, UpdateNotify: false), show: true, limit: TimeSpan.FromMinutes(8));
        }
        finally { NativeTools.AllowPrivateHosts = false; MainWindow.TestDownloads = null; }
        return allRight;
    }
}
