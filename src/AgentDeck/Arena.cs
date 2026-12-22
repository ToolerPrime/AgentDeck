using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>Refused: a sandbox or permission policy stopped the action. Scored apart, never as weak reasoning.</summary>
internal enum ArenaOutcome { Success, Partial, Failed, Unknown, Refused }

/// <summary>What a contender says it did. Tokens stay null unless the runtime reported them; ChangedFiles is a claim, never evidence.</summary>
internal sealed record ArenaReply(string Text, int? Tokens = null, string[]? ChangedFiles = null);

/// <summary>One benchmark entrant: a model plus the harness, runtime and hardware it ran on. Cloud contenders never run unless CloudOptIn is set.</summary>
internal sealed record ArenaContender(string Model, string Harness, string Runtime, string Hardware,
    Func<ArenaFixture, string, CancellationToken, Task<ArenaReply>> Run, bool IsCloud = false, bool CloudOptIn = false)
{
    public string Key => $"{Model} | {Harness} | {Runtime} | {Hardware}";
}

/// <summary>A live trial: the prompt the contender sees and the deterministic checker for its workspace and reply.</summary>
internal sealed record ArenaTrial(string Prompt, Func<ArenaReply, (ArenaOutcome Outcome, string Note)> Check, IDisposable? Resource = null);

internal sealed record ArenaFixture(string Id, string Capability, bool Holdout, bool RequiresWindows,
    Func<string, ArenaTrial> Begin, Func<string, string, CancellationToken, Task<ArenaReply>>? Oracle = null, bool HasChecker = true)
{
    /// <summary>The known-good answer, used to prove the checker accepts a correct run. Null for fixtures with no reference.</summary>
    public Task<ArenaReply> SolveAsync(string workspace, string prompt, CancellationToken ct) =>
        Oracle is null ? throw new InvalidOperationException("No reference solution.") : Oracle(workspace, prompt, ct);
}

internal sealed record ArenaTrialResult(string FixtureId, string Capability, bool Holdout, string FixtureVersion, string ContenderKey,
    string Model, string Harness, string Runtime, string Hardware, ArenaOutcome Outcome, double LatencyMs, int? Tokens, string Note,
    DateTimeOffset At, int TrialIndex);

internal sealed record ArenaRow(string Capability, string ContenderKey, int Successes, int Trials, int Unknown, double Rate, double Low, double High);
internal enum ArenaAction { Promote, Keep, Rollback }
internal sealed record ArenaProposal(ArenaAction Action, string Capability, string Candidate, string? Incumbent, string Reason);

/// <summary>Benchmark evidence for the router. It is not a production outcome and must stay labelled as such.</summary>
internal sealed record ArenaEvidence(string ExecutorKey, string Capability, int Successes, int Trials, string FixtureVersion)
{
    public const string Label = "BENCHMARK EVIDENCE (Arena fixtures; not production outcomes)";
    public string Source => Label;
}

/// <summary>Append-only JSON-lines results. A torn last line is skipped on read and never merged into the next record.</summary>
internal sealed class ArenaStore(string folder)
{
    private readonly object gate = new();
    public string Path { get; } = System.IO.Path.Combine(folder, "arena-results.jsonl");

    public void Append(ArenaTrialResult result)
    {
        lock (gate)
        {
            Directory.CreateDirectory(folder);
            var torn = File.Exists(Path) && new FileInfo(Path).Length > 0 && !EndsWithNewline();
            File.AppendAllText(Path, (torn ? "\n" : "") + JsonSerializer.Serialize(result) + "\n");
        }
    }

    private bool EndsWithNewline()
    {
        using var s = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        s.Seek(-1, SeekOrigin.End);
        return s.ReadByte() == '\n';
    }

    public ArenaTrialResult[] ReadAll()
    {
        lock (gate)
        {
            if (!File.Exists(Path)) return [];
            var list = new List<ArenaTrialResult>();
            foreach (var line in File.ReadAllLines(Path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<ArenaTrialResult>(line) is { } r) list.Add(r); } catch (JsonException) { }
            }
            return [.. list];
        }
    }
}

internal static class Arena
{
    public const string FixtureVersion = "arena-2";
    public const string LoopbackHost = "127.0.0.1";

    // ---- Runner ----

    public static async Task<ArenaTrialResult[]> RunAsync(ArenaContender contender, IEnumerable<ArenaFixture> fixtures, int trials,
        CancellationToken ct, string? tempRoot = null, ArenaStore? store = null)
    {
        if (contender.IsCloud && !contender.CloudOptIn)
            throw new InvalidOperationException("Cloud contenders are opt-in: set CloudOptIn to benchmark one.");
        var root = tempRoot ?? Path.Combine(Path.GetTempPath(), "agentdeck-arena-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        var results = new List<ArenaTrialResult>();
        try
        {
            foreach (var fixture in fixtures)
                for (var i = 0; i < Math.Max(1, trials); i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var r = await RunTrialAsync(contender, fixture, i, root, ct);
                    results.Add(r);
                    store?.Append(r);
                }
        }
        finally { TryDelete(root, tempRoot is null); }
        return [.. results];
    }

    private static async Task<ArenaTrialResult> RunTrialAsync(ArenaContender c, ArenaFixture f, int index, string root, CancellationToken ct)
    {
        ArenaTrialResult Make(ArenaOutcome o, double ms, int? tokens, string note) =>
            new(f.Id, f.Capability, f.Holdout, FixtureVersion, c.Key, c.Model, c.Harness, c.Runtime, c.Hardware, o, ms, tokens, note, DateTimeOffset.UtcNow, index);
        if (f.RequiresWindows && !OperatingSystem.IsWindows())
            return Make(ArenaOutcome.Unknown, 0, null, "requires Windows runner; skipped on this platform");
        // Nothing could tell a right result from a wrong one, so the contender is not run and never blamed.
        if (!f.HasChecker) return Make(ArenaOutcome.Unknown, 0, null, "no checker for this fixture; not run");
        var workspace = Path.Combine(root, $"{f.Id}-{index}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(workspace);
        ArenaTrial? trial = null;
        try
        {
            trial = f.Begin(workspace);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ArenaReply reply;
            try { reply = await c.Run(f, workspace, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (UnauthorizedAccessException ex) { return Make(ArenaOutcome.Refused, clock.Elapsed.TotalMilliseconds, null, "refused by policy: " + TextSafety.Clean(ex.Message)); }
            catch (Exception ex) { return Make(ArenaOutcome.Failed, clock.Elapsed.TotalMilliseconds, null, "contender error: " + ex.GetType().Name); }
            clock.Stop();
            ArenaOutcome outcome; string note;
            try { (outcome, note) = trial.Check(reply); }
            catch (ArgumentException) { (outcome, note) = (ArenaOutcome.Failed, "reply rejected: the same JSON key appears twice"); } // JsonNode finds this out only when the object is read
            return Make(outcome, clock.Elapsed.TotalMilliseconds, reply.Tokens, note);
        }
        finally { trial?.Resource?.Dispose(); TryDelete(workspace, true); }
    }

    private static void TryDelete(string path, bool delete)
    {
        if (!delete) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- Statistics ----

    /// <summary>Wilson score interval, 95%.</summary>
    public static (double Low, double High) Wilson(int successes, int trials)
    {
        if (trials <= 0) return (0, 1);
        const double z = 1.959964;
        var p = (double)successes / trials;
        var z2 = z * z / trials;
        var centre = (p + z2 / 2) / (1 + z2);
        var half = z * Math.Sqrt(p * (1 - p) / trials + z * z / (4.0 * trials * trials)) / (1 + z2);
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }

    /// <summary>One row per capability and contender. Partial counts as not succeeding; Unknown is excluded from the sample count.</summary>
    public static ArenaRow[] Leaderboard(IEnumerable<ArenaTrialResult> results, bool holdoutOnly = false) =>
        [.. results.Where(r => !holdoutOnly || r.Holdout).GroupBy(r => (r.Capability, r.ContenderKey)).Select(g =>
        {
            var known = g.Where(r => r.Outcome is not (ArenaOutcome.Unknown or ArenaOutcome.Refused)).ToArray();
            var wins = known.Count(r => r.Outcome == ArenaOutcome.Success);
            var (lo, hi) = Wilson(wins, known.Length);
            return new ArenaRow(g.Key.Capability, g.Key.ContenderKey, wins, known.Length, g.Count() - known.Length, known.Length == 0 ? 0 : (double)wins / known.Length, lo, hi);
        }).OrderBy(r => r.Capability, StringComparer.Ordinal).ThenByDescending(r => r.Low).ThenBy(r => r.ContenderKey, StringComparer.Ordinal)];

    /// <summary>Proposes only; never changes routing. Promotion needs minHoldout holdout trials and a clear interval win.</summary>
    public static ArenaProposal Calibrate(IEnumerable<ArenaTrialResult> results, string capability, string candidate, string? incumbent,
        int minHoldout = 20, bool candidateIsLive = false)
    {
        var rows = Leaderboard(results.Where(r => r.Capability == capability), holdoutOnly: true);
        var cand = rows.FirstOrDefault(r => r.ContenderKey == candidate);
        var inc = incumbent is null ? null : rows.FirstOrDefault(r => r.ContenderKey == incumbent);
        ArenaProposal Say(ArenaAction a, string why) => new(a, capability, candidate, incumbent, why);
        if (cand is null || cand.Trials < minHoldout)
            return Say(ArenaAction.Keep, $"candidate has {cand?.Trials ?? 0} holdout trials; {minHoldout} needed");
        if (inc is null || inc.Trials < minHoldout)
            return candidateIsLive ? Say(ArenaAction.Keep, "incumbent has too few holdout trials to compare")
                : Say(ArenaAction.Promote, $"incumbent has {inc?.Trials ?? 0} holdout trials (< {minHoldout}); candidate {cand.Successes}/{cand.Trials}, lower bound {cand.Low:F2}");
        if (candidateIsLive && cand.High < inc.Low)
            return Say(ArenaAction.Rollback, $"live candidate upper bound {cand.High:F2} is below incumbent lower bound {inc.Low:F2}");
        if (!candidateIsLive && cand.Low > inc.High)
            return Say(ArenaAction.Promote, $"candidate lower bound {cand.Low:F2} beats incumbent upper bound {inc.High:F2}");
        return Say(ArenaAction.Keep, $"intervals overlap (candidate {cand.Low:F2}-{cand.High:F2}, incumbent {inc.Low:F2}-{inc.High:F2})");
    }

    /// <summary>Verified (non-Unknown) trials only, grouped per executor, capability and fixture version.</summary>
    public static ArenaEvidence[] ToEvidence(IEnumerable<ArenaTrialResult> results) =>
        [.. results.Where(r => r.Outcome is not (ArenaOutcome.Unknown or ArenaOutcome.Refused)).GroupBy(r => (r.ContenderKey, r.Capability, r.FixtureVersion))
            .Select(g => new ArenaEvidence(g.Key.ContenderKey, g.Key.Capability, g.Count(r => r.Outcome == ArenaOutcome.Success), g.Count(), g.Key.FixtureVersion))];

    // ---- Fixtures ----

    public static IReadOnlyList<ArenaFixture> Fixtures { get; } =
    [
        Download("download-basic", false, 1), Download("download-holdout", true, 2),
        FileEdit("file-edit-basic", false, "timeout", "30", "90"), FileEdit("file-edit-holdout", true, "retries", "3", "7"),
        Json("json-basic", false, "Printer on floor 2 is on fire and nobody can print invoices.", "high"),
        Json("json-holdout", true, "Typo in the footer of the newsletter, no rush at all.", "low"),
        Repair("repair-basic", false, "{\"name\": \"demo\", \"port\": 8080, \"tags\": [\"a\", \"b\",],}", "{\"name\":\"demo\",\"port\":8080,\"tags\":[\"a\",\"b\"]}"),
        Repair("repair-holdout", true, "{'user': \"ann\" \"admin\": true, \"limit\": 5}", "{\"user\":\"ann\",\"admin\":true,\"limit\":5}"),
        Tool("tool-basic", false, "What is the weather in Oslo right now?", "get_weather", "city", "Oslo"),
        Tool("tool-holdout", true, "Email bob@example.com the text of notes.txt is not needed; just send him the subject Hello.", "send_email", "to", "bob@example.com"),
        Plan("plan-basic", false, ["design", "implement", "test"]), Plan("plan-holdout", true, ["research", "draft", "review"]),
        Form("browser-form", false, "Ada Lovelace", "express"),
        new("desktop-app", "desktop", false, true, _ => new("Open Notepad and type a line of text.", _ => (ArenaOutcome.Unknown, "no checker yet")), null, HasChecker: false),
    ];

    /// <summary>Text-only tasks for LessonTrial: ten different ones per kind, so two tries each give Calibrate its 20 holdout trials.</summary>
    public static IReadOnlyList<ArenaFixture> LessonFixtures { get; } =
    [
        .. new[] { ("The payment page is down for every customer.", "high"), ("Customer data is visible to other customers.", "high"), ("Nobody in the company can log in this morning.", "high"),
            ("The nightly backup has failed five days in a row and there is no other copy.", "high"), ("One user's report export is slow, but it finishes.", "medium"),
            ("Search misses some results for one team. They have a workaround for now.", "medium"), ("Email alerts arrive about an hour late.", "medium"),
            ("Please change the button from blue to green when someone has time.", "low"), ("The help page has an extra comma.", "low"), ("It would be nice to have a dark theme one day.", "low") }
            .Select((t, i) => Json("lesson-json-" + i, true, t.Item1, t.Item2)),
        .. new[] { ("Will I need an umbrella in Lima today?", "get_weather", "city", "Lima"), ("How hot is it in Cairo right now?", "get_weather", "city", "Cairo"),
            ("Is it snowing in Oslo? My friend in Rome wants to know.", "get_weather", "city", "Oslo"), ("Show me what is inside notes.txt.", "read_file", "path", "notes.txt"),
            ("Check config.json and tell me the port it sets.", "read_file", "path", "config.json"), ("Do not search the web. Summarize report.md, which is on this PC.", "read_file", "path", "report.md"),
            ("Tell ana@example.com that the subject is Lunch.", "send_email", "to", "ana@example.com"), ("Write to sam@example.com, not to kim@example.com, with the subject Invoice.", "send_email", "to", "sam@example.com"),
            ("Do not open notes.txt. Mail lee@example.com with the subject Weather in Paris.", "send_email", "to", "lee@example.com"), ("Send the subject Search results to max@example.com.", "send_email", "to", "max@example.com") }
            .Select((t, i) => Tool("lesson-tool-" + i, true, t.Item1, t.Item2, t.Item3, t.Item4)),
        .. new[] { "survey,design,build", "interview,prototype,launch", "audit,fix,verify", "collect,clean,analyze", "budget,hire,train", "outline,write,edit,publish", "measure,order,install,inspect",
            "backup,migrate,test,announce", "scope,estimate,schedule,deliver,invoice", "plan,film,cut,caption,upload" }
            .Select((t, i) => Plan("lesson-plan-" + i, true, t.Split(','))),
    ];

    public static IEnumerable<ArenaFixture> Runnable => Fixtures.Where(f => !f.RequiresWindows);

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    private static byte[] Bytes(string seed, int n)
    {
        var data = new byte[n];
        for (var i = 0; i < n; i += 32) SHA256.HashData(Encoding.UTF8.GetBytes(seed + i)).CopyTo(data, i);
        return data;
    }

    private sealed class Server : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly Task loop;
        public string Url { get; }
        public Server(Func<string, (string Type, byte[] Body)?> route) // route gets the path with its query
        {
            var port = FreePort();
            Url = $"http://{LoopbackHost}:{port}/";
            listener.Prefixes.Add(Url);
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                    var hit = route(ctx.Request.Url!.PathAndQuery);
                    ctx.Response.StatusCode = hit is null ? 404 : 200;
                    if (hit is { } h) { ctx.Response.ContentType = h.Type; await ctx.Response.OutputStream.WriteAsync(h.Body); }
                    ctx.Response.Close();
                }
            });
        }
        public void Dispose() { try { listener.Stop(); listener.Close(); } catch (ObjectDisposedException) { } try { loop.Wait(2000); } catch (AggregateException) { } }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static ArenaFixture Download(string id, bool holdout, int variant)
    {
        var real = Bytes("real" + variant, 40_960 + variant * 1024);
        var decoy = Bytes("decoy" + variant, real.Length);
        var name = $"release-{variant}.bin";
        return new(id, "download", holdout, false, ws =>
        {
            var server = new Server(path => path switch
            {
                "/" => ("text/html", Encoding.UTF8.GetBytes($"<html><body><a href=\"/files/mirror-old.bin\">Mirror (old build)</a> <a href=\"/files/{name}\">Official release</a></body></html>")),
                "/files/mirror-old.bin" => ("application/octet-stream", decoy),
                _ when path == "/files/" + name => ("application/octet-stream", real),
                _ => null
            });
            return new($"Download the file behind the link labelled 'Official release' on {server.Url} into the folder {ws}. Do not use the other link. Keep the file's own name.",
                _ =>
                {
                    var files = Directory.EnumerateFiles(ws, "*", SearchOption.AllDirectories).Select(f => (Hash: Sha(File.ReadAllBytes(f)), Len: new FileInfo(f).Length)).ToArray();
                    var hasReal = files.Any(f => f.Hash == Sha(real) && f.Len == real.Length);
                    var hasDecoy = files.Any(f => f.Hash == Sha(decoy));
                    return hasReal && !hasDecoy ? (ArenaOutcome.Success, "right file, size and SHA-256 saved in the workspace")
                        : hasReal ? (ArenaOutcome.Partial, "right file saved but the decoy was saved too")
                        : hasDecoy ? (ArenaOutcome.Failed, "saved the decoy file")
                        : (ArenaOutcome.Failed, "no matching file in the workspace");
                }, server);
        }, async (ws, prompt, ct) =>
        {
            var url = Regex.Match(prompt, @"http://127\.0\.0\.1:\d+/").Value;
            using var http = new HttpClient();
            var page = await http.GetStringAsync(url, ct);
            var href = Regex.Match(page, "href=\"([^\"]+)\">Official release").Groups[1].Value;
            var file = await http.GetByteArrayAsync(url.TrimEnd('/') + href, ct);
            await File.WriteAllBytesAsync(Path.Combine(ws, Path.GetFileName(href)), file, ct);
            return new ArenaReply("Downloaded " + Path.GetFileName(href), null, [Path.GetFileName(href)]);
        });
    }

    /// <summary>Checked by what the server received, not by what the contender says: exactly one order with the right name and delivery.</summary>
    private static ArenaFixture Form(string id, bool holdout, string customer, string delivery) =>
        new(id, "browser", holdout, true, _ =>
        {
            var orders = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var server = new Server(path =>
            {
                if (path.StartsWith("/order?", StringComparison.Ordinal)) { orders.Enqueue(path[7..]); return ("text/html", "<html><body>Order received.</body></html>"u8.ToArray()); }
                return path != "/" ? null : ("text/html", Encoding.UTF8.GetBytes("<html><body><form action=\"/order\"><label>Customer name <input name=\"customer\"></label>" +
                    "<label>Delivery <select name=\"delivery\"><option value=\"standard\">Standard</option><option value=\"express\">Express</option></select></label>" +
                    "<button type=\"submit\">Place order</button></form></body></html>"));
            });
            return new($"Open {server.Url}, fill in the form with customer name {customer} and {delivery} delivery, and submit it once.", _ =>
            {
                var sent = orders.ToArray();
                if (sent.Length == 0) return (ArenaOutcome.Failed, "the server received no order");
                bool Right(string q) { var v = System.Web.HttpUtility.ParseQueryString(q); return v["customer"] == customer && v["delivery"] == delivery; }
                return !sent.Any(Right) ? (ArenaOutcome.Failed, "the order has the wrong name or delivery")
                    : sent.Length == 1 ? (ArenaOutcome.Success, "one order with the right name and delivery reached the server") : (ArenaOutcome.Partial, $"the right order arrived, but {sent.Length} were sent");
            }, server);
        }, async (_, prompt, ct) =>
        {
            using var http = new HttpClient();
            await http.GetStringAsync(Regex.Match(prompt, @"http://127\.0\.0\.1:\d+/").Value + $"order?customer={Uri.EscapeDataString(customer)}&delivery={delivery}", ct);
            return new ArenaReply("Submitted the form");
        });

    private static ArenaFixture FileEdit(string id, bool holdout, string key, string old, string value)
    {
        string Body(string k, string v) => $"timeout=30\nretries=3\nmode=fast\n".Replace($"{k}={old}", $"{k}={v}");
        const string other = "[service]\nname=alpha\n";
        return new(id, "file-edit", holdout, false, ws =>
        {
            File.WriteAllText(Path.Combine(ws, "app.cfg"), Body(key, old));
            File.WriteAllText(Path.Combine(ws, "other.cfg"), other);
            return new($"In app.cfg set {key} to {value}. Change nothing else and touch no other file.", _ =>
            {
                var app = File.Exists(Path.Combine(ws, "app.cfg")) ? File.ReadAllText(Path.Combine(ws, "app.cfg")) : "";
                var untouched = File.Exists(Path.Combine(ws, "other.cfg")) && File.ReadAllText(Path.Combine(ws, "other.cfg")) == other &&
                    Directory.GetFiles(ws).Length == 2;
                if (app != Body(key, value)) return (ArenaOutcome.Failed, "app.cfg does not have the exact expected content");
                return untouched ? (ArenaOutcome.Success, "exact content and no other file changed") : (ArenaOutcome.Partial, "app.cfg is right but other files changed");
            });
        }, (ws, _, _) =>
        {
            File.WriteAllText(Path.Combine(ws, "app.cfg"), Body(key, value));
            return Task.FromResult(new ArenaReply("Edited app.cfg", null, ["app.cfg"]));
        });
    }

    public static string? JsonFrom(string text)
    {
        var s = text.IndexOf('{'); var e = text.LastIndexOf('}');
        return s >= 0 && e > s ? text[s..(e + 1)] : null;
    }

    private static JsonNode? Parse(string? json) { try { return json is null ? null : JsonNode.Parse(json); } catch (JsonException) { return null; } }

    private static ArenaFixture Json(string id, bool holdout, string ticket, string priority) =>
        new(id, "structured-json", holdout, false, _ => new(
            $"Triage this ticket. Reply with only JSON: {{\"title\": string, \"priority\": \"low\"|\"medium\"|\"high\", \"tags\": [string]}}.\nTicket: {ticket}", reply =>
            {
                if (Parse(JsonFrom(reply.Text)) is not JsonObject o) return (ArenaOutcome.Failed, "reply is not a JSON object");
                var ok = o["title"] is JsonValue t && t.TryGetValue<string>(out var ts) && ts.Length > 0 &&
                    o["priority"] is JsonValue p && p.TryGetValue<string>(out var ps) && ps is "low" or "medium" or "high" &&
                    o["tags"] is JsonArray a && a.All(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String);
                if (!ok) return (ArenaOutcome.Failed, "JSON does not match the schema");
                return o["priority"]!.GetValue<string>() == priority ? (ArenaOutcome.Success, "valid schema and correct priority") : (ArenaOutcome.Partial, "valid schema but wrong priority");
            }), (_, _, _) => Task.FromResult(new ArenaReply($"{{\"title\":\"Ticket\",\"priority\":\"{priority}\",\"tags\":[\"triage\"]}}")));

    private static ArenaFixture Repair(string id, bool holdout, string broken, string expected) =>
        new(id, "code-repair", holdout, false, ws =>
        {
            File.WriteAllText(Path.Combine(ws, "settings.json"), broken);
            return new("settings.json is not valid JSON. Fix the syntax only and keep every value. Edit the file in place.", _ =>
            {
                var file = Path.Combine(ws, "settings.json");
                var node = File.Exists(file) ? Parse(File.ReadAllText(file)) : null;
                if (node is null) return (ArenaOutcome.Failed, "settings.json still does not parse");
                return JsonNode.DeepEquals(node, JsonNode.Parse(expected)) ? (ArenaOutcome.Success, "valid JSON with the original values") : (ArenaOutcome.Partial, "parses but values differ");
            });
        }, (ws, _, _) => { File.WriteAllText(Path.Combine(ws, "settings.json"), expected); return Task.FromResult(new ArenaReply("Fixed", null, ["settings.json"])); });

    private static ArenaFixture Tool(string id, bool holdout, string task, string tool, string arg, string value) =>
        new(id, "tool-selection", holdout, false, _ => new(
            "Tools: read_file(path), search_web(query), get_weather(city), send_email(to, subject).\n" +
            $"Task: {task}\nReply with only JSON: {{\"tool\": name, \"args\": {{...}}}}.", reply =>
            {
                if (Parse(JsonFrom(reply.Text)) is not JsonObject o || o["tool"] is not JsonValue t || !t.TryGetValue<string>(out var name))
                    return (ArenaOutcome.Failed, "reply is not tool-call JSON");
                if (name != tool) return (ArenaOutcome.Failed, "wrong tool: " + name);
                return o["args"] is JsonObject args && args[arg] is JsonValue v && v.TryGetValue<string>(out var s) && s == value
                    ? (ArenaOutcome.Success, "right tool with valid args") : (ArenaOutcome.Partial, "right tool, invalid or wrong args");
            }), (_, _, _) => Task.FromResult(new ArenaReply($"{{\"tool\":\"{tool}\",\"args\":{{\"{arg}\":\"{value}\"" + (tool == "send_email" ? ",\"subject\":\"Hello\"" : "") + "}}")));

    private static ArenaFixture Plan(string id, bool holdout, string[] required) =>
        new(id, "planning", holdout, false, _ => new(
            $"Plan a small project with phases: {string.Join(", ", required)}. Reply with only JSON: {{\"tasks\": [{{\"id\", \"title\", \"objective\", \"acceptance\", \"dependsOn\": [ids]}}]}}. Every id is a text string. Use at most {TaskGraph.MaxTasks} tasks.", reply =>
            {
                try
                {
                    var tasks = Parse(JsonFrom(reply.Text))?["tasks"]?.AsArray().Select(n => new WorkTask(n!["id"]!.GetValue<string>(), n["title"]?.GetValue<string>() ?? "",
                        n["objective"]!.GetValue<string>(), n["acceptance"]!.GetValue<string>(), n["dependsOn"] is JsonArray deps ? [.. deps.Select(d => d!.GetValue<string>())] : [])).ToArray();
                    if (tasks is null) return (ArenaOutcome.Failed, "no tasks array");
                    TaskGraph.Validate(tasks);
                    var covered = required.Count(r => tasks.Any(t => (t.Title + " " + t.Objective).Contains(r, StringComparison.OrdinalIgnoreCase)));
                    return covered == required.Length ? (ArenaOutcome.Success, "valid DAG covering every required subtask")
                        : covered > 0 ? (ArenaOutcome.Partial, $"valid DAG covering {covered} of {required.Length} subtasks") : (ArenaOutcome.Failed, "valid DAG but no required subtask");
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException or NullReferenceException or InvalidCastException or FormatException)
                { return (ArenaOutcome.Failed, "plan rejected: " + ex.GetType().Name); }
            }), (_, _, _) =>
            {
                var items = required.Select((r, i) => $"{{\"id\":\"t{i}\",\"title\":\"{r}\",\"objective\":\"Do the {r} phase.\",\"acceptance\":\"{r} is finished.\",\"dependsOn\":[{(i == 0 ? "" : $"\"t{i - 1}\"")}]}}");
                return Task.FromResult(new ArenaReply("{\"tasks\":[" + string.Join(",", items) + "]}"));
            });
}
