using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDeck;

// Task lifecycle states, postcondition verification, the irreversible-action guard and the flight recorder.
internal static class LifecycleChecks
{
    private static int _passed;
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); _passed++; Console.WriteLine("PASS: " + message); }

    private static bool Throws(Action action) { try { action(); return false; } catch (InvalidOperationException) { return true; } }

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "agentdeck-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { States(); Verify(root); Guard(); Recorder(root); }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine($"Lifecycle checks passed: {_passed}");
    }

    private static void States()
    {
        Check(TaskLifecycle.Move(TaskState.Queued, TaskState.Planning) == TaskState.Planning, "Queued moves to Planning");
        Check(TaskLifecycle.CanMove(TaskState.Planning, TaskState.AwaitingApproval) && TaskLifecycle.CanMove(TaskState.AwaitingApproval, TaskState.Running), "Approval sits between Planning and Running");
        Check(TaskLifecycle.CanMove(TaskState.Running, TaskState.Verifying) && TaskLifecycle.CanMove(TaskState.Verifying, TaskState.Succeeded), "Success goes through Verifying");
        Check(Throws(() => TaskLifecycle.Move(TaskState.Running, TaskState.Succeeded)), "Running cannot jump straight to Succeeded");
        Check(Throws(() => TaskLifecycle.Move(TaskState.Succeeded, TaskState.Running)) && Throws(() => TaskLifecycle.Move(TaskState.Succeeded, TaskState.Retrying)), "Succeeded is final");
        Check(Throws(() => TaskLifecycle.Move(TaskState.Failed, TaskState.Succeeded)) && Throws(() => TaskLifecycle.Move(TaskState.Cancelled, TaskState.Running)), "Failed and Cancelled cannot silently resume");
        Check(TaskLifecycle.Move(TaskState.Failed, TaskState.Retrying) == TaskState.Retrying && TaskLifecycle.Move(TaskState.Retrying, TaskState.Queued) == TaskState.Queued, "Explicit retry goes Failed, Retrying, Queued");
        Check(TaskLifecycle.CanMove(TaskState.Cancelled, TaskState.Retrying) && TaskLifecycle.CanMove(TaskState.Blocked, TaskState.Retrying), "Cancelled and Blocked can be retried");
        Check(!TaskLifecycle.CanMove(TaskState.Running, TaskState.Cancelled) && Throws(() => TaskLifecycle.Move(TaskState.Running, TaskState.Cancelled)), "Cancelling running work needs a confirmed stop");
        Check(TaskLifecycle.Move(TaskState.Running, TaskState.Cancelled, stopConfirmed: true) == TaskState.Cancelled && TaskLifecycle.CanMove(TaskState.Queued, TaskState.Cancelled), "Confirmed stop cancels; queued work cancels freely");
        Check(new[] { TaskState.Succeeded, TaskState.Partial, TaskState.Failed, TaskState.Cancelled }.All(TaskLifecycle.IsTerminal) && !TaskLifecycle.IsTerminal(TaskState.Blocked) && !TaskLifecycle.IsTerminal(TaskState.Running), "Terminal states are Succeeded, Partial, Failed, Cancelled");
        Check(Enum.GetValues<TaskState>().Where(s => !TaskLifecycle.IsTerminal(s) && s != TaskState.Blocked).All(s => TaskLifecycle.Recover(s) == TaskState.Queued), "Restart maps every in-flight state to Queued");
        Check(TaskLifecycle.Recover(TaskLifecycle.FromLegacy("Running")) == TaskState.Queued && TaskLifecycle.Recover(TaskState.Succeeded) == TaskState.Succeeded, "A checkpoint's Running task is requeued, never Succeeded");
        var legacy = new[] { "Pending", "Running", "Done", "Failed", "Cancelled", "Blocked", "Interrupted" };
        Check(legacy.All(l => TaskLifecycle.FromLegacy(TaskLifecycle.ToLegacy(TaskLifecycle.FromLegacy(l))) == TaskLifecycle.FromLegacy(l)), "Every legacy status survives a round trip");
        Check(new[] { "Pending", "Running", "Done", "Failed", "Cancelled", "Blocked" }.All(l => TaskLifecycle.ToLegacy(TaskLifecycle.FromLegacy(l)) == l), "Exact legacy strings round trip");
        Check(TaskLifecycle.FromLegacy("Interrupted") == TaskState.Queued && TaskLifecycle.FromLegacy("???") == TaskState.Queued && TaskLifecycle.FromLegacy(null) == TaskState.Queued, "Unknown legacy strings load as Queued");
        Check(Enum.GetValues<TaskState>().Where(s => s != TaskState.Succeeded).All(s => TaskLifecycle.ToLegacy(s) != "Done"), "Only Succeeded is written as Done");
    }

    private static void Verify(string root)
    {
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "out.txt"), "hello world");
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("hello world"))).ToLowerInvariant();
        var fs = new FileSystemObserver(work, new Dictionary<string, int> { ["build"] = 0, ["test"] = 1 }, ["out.txt"]);

        Check(Verifier.Check([], fs).Result == Verification.Completed, "A claim with no postcondition is Completed, not Verified");
        var ok = Verifier.Check([new FileExists("out.txt"), new FileContains("out.txt", "hello"), new FileHash("out.txt", sha), new ChangedFiles(["out.txt"]), new CommandSucceeded("build")], fs);
        Check(ok.Result == Verification.Verified && ok.Evidence.Length == 5, "All observed postconditions passing gives Verified with evidence");
        Check(Verifier.Check([new FileContains("out.txt", "goodbye")], fs).Result == Verification.Failed, "Wrong artifact content is Failed");
        Check(Verifier.Check([new CommandSucceeded("build"), new FileExists("missing.txt")], fs).Result == Verification.Failed, "Exit 0 with the file missing is Failed");
        Check(Verifier.Check([new CommandSucceeded("test")], fs).Result == Verification.Failed, "A wrong exit code is Failed");
        Check(Verifier.Check([new CommandSucceeded("lint")], fs).Result == Verification.Unknown, "No observed exit code is Unknown");
        Check(Verifier.Check([new FileExists("../escape.txt")], fs).Result == Verification.Unknown, "A file outside the observer root is unobservable");
        Check(Verifier.Check([new FileExists("out.txt"), new CommandSucceeded("lint")], fs).Result == Verification.Unknown, "One unobservable postcondition blocks Verified");
        Check(Verifier.Check([new FileExists("missing.txt"), new CommandSucceeded("lint")], fs).Result == Verification.Failed, "Failed outranks Unknown");
        Check(Verifier.Check([new FileHash("out.txt", new string('0', 64))], fs).Result == Verification.Failed, "Hash mismatch is Failed");
        Check(Verifier.Check([new DownloadMatches("out.txt", 11, sha, work)], fs).Result == Verification.Verified, "Download with matching size and hash is Verified");
        Check(Verifier.Check([new DownloadMatches("out.txt", 12, null, work)], fs).Result == Verification.Failed, "Download with wrong size is Failed");
        var outside = Path.Combine(root, "other.txt");
        File.WriteAllText(outside, "x");
        var refused = Verifier.Check([new DownloadMatches(outside, null, null, work)], new FileSystemObserver(root));
        Check(refused.Result == Verification.Failed && refused.Evidence[0].Summary.Contains("refused"), "Download outside the allowed root is refused");
        Check(Verifier.Check([new ChangedFiles(["out.txt", "b.txt"])], fs).Result == Verification.Failed, "A missing expected changed file is Failed");
        var leak = Verifier.Check([new FileExists("password=example-secret-value.txt")], fs);
        Check(!leak.Evidence[0].Summary.Contains("example-secret-value") && leak.Evidence[0].Summary.Length <= 300, "Evidence summaries are bounded and redacted");
    }

    private static void Guard()
    {
        var guard = new IrreversibleGuard();
        var key = IrreversibleGuard.Key("send-email", "a@example.com", "hello");
        Check(guard.TryBegin(key) && guard.WasStarted(key), "First attempt at an irreversible action is allowed and recorded");
        Check(!guard.TryBegin(key), "An automatic retry of the same action is refused");
        Check(guard.TryBegin(key, checkedWhatAlreadyHappened: true), "A retry is allowed after the caller checked what already happened");
        Check(guard.TryBegin(IrreversibleGuard.Key("send-email", "b@example.com", "hello")), "A different action key is independent");
    }

    private static void Recorder(string root)
    {
        var folder = Path.Combine(root, "flight");
        var rec = new FlightRecorder(folder);
        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            for (var i = 0; i < 200; i++) rec.Record("run-1", FlightEvent.ToolCall("read_file", true, i % 2 == 0, i));
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        var path = Path.Combine(folder, "run-1.jsonl");
        var lines = File.ReadAllLines(path);
        Check(lines.Length == 1600 && lines.All(l => { try { JsonDocument.Parse(l).Dispose(); return true; } catch (JsonException) { return false; } }) && rec.Read("run-1").Count == 1600, "8 threads x 200 events give 1600 parseable lines");

        File.AppendAllText(path, "{\"Kind\":\"Tool\",\"Tool\":\"tor");
        Check(rec.Read("run-1").Count == 1600, "A torn last line is skipped on read");

        rec.Record("run-2", FlightEvent.Result("done password=example-secret and key sk-abcdefghijklmnopqrstuvwxyz123456 and ghp_abcdefghijklmnopqrstuvwxyz123456", ["ref-1"]));
        rec.Record("run-2", FlightEvent.Fail(FlightEvent.ClassOf(FailureKind.UsageLimit), "token ghp_abcdefghijklmnopqrstuvwxyz123456 hit", FailureKind.UsageLimit));
        rec.Record("run-2", FlightEvent.Decide("coder", "local-a", ["local-a", "cloud-b"], ["cloud-c: over budget"]));
        var disk = File.ReadAllText(Path.Combine(folder, "run-2.jsonl"));
        Check(!disk.Contains("example-secret") && !disk.Contains("sk-abcdef") && !disk.Contains("ghp_abcdef") && disk.Contains("[redacted]"), "Secrets never reach disk");
        var events = rec.Read("run-2");
        Check(events.Count == 3 && events[1].Class == FailureClass.Quota && events[2].Chosen == "local-a" && events[2].Rejected![0].Contains("over budget"), "Events round trip with their kind-specific fields");
        rec.Record("run-2", FlightEvent.Result(new string('x', 5000)));
        Check(rec.Read("run-2")[3].Summary!.Length <= 500, "Free text is length bounded on write");
        rec.Record("run-2", FlightEvent.PolicyChange("Use local models only"));
        Check(rec.Read("run-2")[4].Who == "user message", "Policy changes are attributed to the user message");

        Check(new[] { "../x", "a/b", "a\\b", "", "a.b", new string('a', 65) }.All(id => { try { rec.Record(id, FlightEvent.Result("x")); return false; } catch (ArgumentException) { return true; } }), "Bad run ids are rejected");

        var export = rec.Export("run-2");
        using var doc = JsonDocument.Parse(export);
        var toolOnly = new FlightRecorder(Path.Combine(root, "flight2"));
        toolOnly.Record("t", FlightEvent.ToolCall("run_command", true, true, 5));
        var toolExport = toolOnly.Export("t");
        var names = typeof(FlightEvent).GetProperties().Select(p => p.Name).ToArray();
        Check(doc.RootElement.GetArrayLength() == 5 && !export.Contains("example-secret") && !names.Any(n => n.Contains("Argument", StringComparison.OrdinalIgnoreCase) || n.Contains("Reasoning", StringComparison.OrdinalIgnoreCase) || n.Contains("Prompt", StringComparison.OrdinalIgnoreCase)), "Export is redacted JSON and the event has no argument, prompt or reasoning field");
        using var toolDoc = JsonDocument.Parse(toolExport);
        var keys = toolDoc.RootElement[0].EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Check(keys.SequenceEqual(new[] { "Allowed", "At", "Kind", "Ms", "Ok", "Tool" }), "A Tool event exports only name, allowed, ok and duration");

        var oldFile = Path.Combine(folder, "run-1.jsonl");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-40));
        Check(rec.Prune(TimeSpan.FromDays(30), 100) == 1 && !File.Exists(oldFile) && File.Exists(Path.Combine(folder, "run-2.jsonl")), "Prune removes old runs only");
        for (var i = 0; i < 4; i++) { rec.Record("extra-" + i, FlightEvent.Result("x")); File.SetLastWriteTimeUtc(Path.Combine(folder, $"extra-{i}.jsonl"), DateTime.UtcNow.AddMinutes(-i)); }
        Check(rec.Prune(TimeSpan.FromDays(30), 3) == 2 && Directory.GetFiles(folder).Length == 3, "Prune keeps only the newest maxRuns");
    }
}
