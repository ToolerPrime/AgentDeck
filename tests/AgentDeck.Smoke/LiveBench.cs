using System.IO;
using System.Text.Json;
using AgentDeck;

/// <summary>
/// Repeated live runs of a real local model with machine-readable results. `--browser-model NAME [--repeat N] [--strict] [--report file.jsonl]`.
/// Exploratory mode (no --strict) always exits 0 and is not a pass. Strict mode exits 1 when any repeat did not save the right, verified file,
/// saved a wrong one, or asked the server for a wrong file. Results are appended per case as they finish, so a long run that is stopped keeps
/// what it measured.
/// </summary>
internal static class LiveBench
{
    internal sealed record Case(string Task, string Model, string Runtime, string Quant, long Bytes, int Context, string Outcome, double Seconds,
        int ToolCalls, int OkCalls, int? InputTokens, int? OutputTokens, string? Sha256, int RightRequests, int WrongRequests, string? FirstFailure, string End)
    {
        public int Repeat { get; init; }
        public bool Warm { get; init; }
        public long HarnessPeakMb { get; init; }
    }

    internal sealed record Summary(string Task, string Model, int Right, int Total, int WrongFiles, int WrongRequests, double P50, double P95);

    internal static string Runtime(LocalModel m) => m.GgufPath is not null ? "llama.cpp (managed GGUF)" : m.Server is not null ? "local OpenAI-compatible server" : "Ollama";

    /// <summary>The quantisation named in the model's tag or file name (Q4_K_M, Q8_0, ...), or "unknown". Never guessed from size.</summary>
    internal static string Quant(LocalModel m) =>
        System.Text.RegularExpressions.Regex.Match(m.GgufPath ?? m.Name, @"(?i)\b(I?Q\d(?:_[A-Z0-9]+)*|F16|BF16|F32)\b") is { Success: true } q ? q.Value.ToUpperInvariant() : "unknown";

    /// <summary>Nearest-rank percentile; NaN for no samples.</summary>
    internal static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = values.Order().ToArray();
        return sorted[Math.Clamp((int)Math.Ceiling(p / 100 * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    internal static Summary Summarize(IReadOnlyList<Case> cases)
    {
        var times = cases.Select(c => c.Seconds).ToArray();
        return new Summary(cases.FirstOrDefault()?.Task ?? "", cases.FirstOrDefault()?.Model ?? "", cases.Count(c => c.Outcome == "right"), cases.Count,
            cases.Count(c => c.Outcome == "wrong"), cases.Sum(c => c.WrongRequests), Math.Round(Percentile(times, 50), 1), Math.Round(Percentile(times, 95), 1));
    }

    /// <summary>Strict pass: every repeat right, no wrong file saved, no wrong file requested, and at least one repeat ran.</summary>
    internal static bool StrictPass(Summary s) => s.Total > 0 && s.Right == s.Total && s.WrongFiles == 0 && s.WrongRequests == 0;

    public static async Task<int> BrowserModelAsync(string[] args, string model)
    {
        string? Arg(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var repeats = int.TryParse(Arg("--repeat"), out var n) && n > 0 ? n : 1;
        var strict = args.Contains("--strict");
        var report = Arg("--report");
        var cases = new List<Case>();
        for (var i = 1; i <= repeats; i++)
        {
            var peak = 0L;
            using var sampler = new Timer(_ => peak = Math.Max(peak, Environment.WorkingSet / 1048576), null, 0, 500);
            var run = await ReleaseBrowserChecks.LiveModelAsync(model);
            if (run is null) break; // no such model: nothing measured
            run = run with { Repeat = i, Warm = i > 1, HarnessPeakMb = peak };
            cases.Add(run);
            if (report is not null) await File.AppendAllTextAsync(report, JsonSerializer.Serialize(run) + Environment.NewLine);
        }
        var summary = Summarize(cases);
        Console.WriteLine($"BENCH {summary.Task} {summary.Model}: {summary.Right}/{summary.Total} right, {summary.WrongFiles} wrong files, {summary.WrongRequests} wrong file requests, p50 {summary.P50} s, p95 {summary.P95} s");
        if (report is not null) await File.AppendAllTextAsync(report, JsonSerializer.Serialize(new { summary }) + Environment.NewLine);
        if (!strict) { Console.WriteLine("BENCH mode: exploratory (exit 0 is not a pass; add --strict to gate)"); return 0; }
        Console.WriteLine(StrictPass(summary) ? "BENCH STRICT: PASS" : "BENCH STRICT: FAIL");
        return StrictPass(summary) ? 0 : 1;
    }
}

internal static class LiveBenchChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        LiveBench.Case C(string outcome, double s, int wrong = 0) => new("t", "m", "Ollama", "Q4_K_M", 1, 1, outcome, s, 1, 1, 1, 1, null, 1, wrong, null, "");
        var mixed = LiveBench.Summarize([C("right", 40), C("right", 50), C("none", 99), C("wrong", 60, 1)]);
        Check(mixed is { Right: 2, Total: 4, WrongFiles: 1, WrongRequests: 1 }, "Bench summary counts right, total, wrong files and wrong requests");
        Check(mixed.P50 == 50 && mixed.P95 == 99, "Bench p50/p95 use nearest rank over all repeats, failures included");
        Check(!LiveBench.StrictPass(mixed), "Strict mode fails a run with any miss or wrong file");
        Check(LiveBench.StrictPass(LiveBench.Summarize([C("right", 1), C("right", 2)])), "Strict mode passes only when every repeat is right");
        Check(!LiveBench.StrictPass(LiveBench.Summarize([])), "Strict mode fails when nothing ran (missing model is not a pass)");
        Check(!LiveBench.StrictPass(LiveBench.Summarize([C("right", 1, wrong: 1)])), "Strict mode fails when a wrong file was requested even if the right one was saved");
        Check(LiveBench.Quant(new LocalModel("qwen3.5:9b-q4_K_M", [])) == "Q4_K_M" && LiveBench.Quant(new LocalModel("qwen3.5:9b", [])) == "unknown",
            "Quantisation is read from the tag, else reported unknown");
    }
}
