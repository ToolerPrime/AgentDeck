using System.Diagnostics;
using System.IO;
using System.Text.Json;

/// <summary>
/// One command for every deterministic suite: `AgentDeck.Smoke --all [--kind unit|windows] [--only a,b] [--report file.json]`.
/// Each suite runs in its own child process (fresh static state, its own STA thread and WebView2 folder), so one failure never
/// hides another and a passing exit code means every listed suite exited 0. Live model, account and network runs are never listed
/// here; they have their own flags and their own strict mode (see LiveBench).
/// </summary>
internal static class SuiteRunner
{
    /// <param name="Flag">Command-line flag, or "" for the default run.</param>
    /// <param name="Kind">"unit" runs in process without a window; "windows" needs a real WPF window or WebView2.</param>
    /// <param name="Covers">The *Checks classes this suite runs, used to prove no checks file is left out of the manifest.</param>
    internal sealed record Suite(string Flag, string Kind, string[] Covers);

    internal static readonly Suite[] Manifest =
    [
        new("", "windows", ["WorkspaceUiChecks", "FeatureChecks", "ChatCopyChecks", "DraftCardChecks", "JarvisChecks", "UltronChecks", "VoicesChecks", "GitHubChecks",
            "CommunicationChecks", "EmailCampaignChecks", "ModelInstallChecks", "ComfyChecks", "ConnectorChecks", "LocalSkillChecks", "SmartChecks", "JevChecks", "GovernorChecks",
            "MemoryChecks", "ContinuityChecks", "DocumentChecks", "CapabilityChecks", "RoutingIntentChecks", "DelegationChecks", "AdaptiveRoutingChecks", "LocalServerChecks", "GeneralWorkspaceChecks",
            "HermesChecks", "ComputeChecks", "VaultChecks", "KeyChecks", "BrowserControlChecks", "ObjectiveChecks", "SchedulerChecks", "OrchestrationChecks",
            "LeadershipChecks", "OrchestrationIntentChecks", "RuntimePlanChecks", "AttestationChecks", "LifecycleChecks", "BuildInfoChecks", "ArenaChecks"]),
        new("--routing", "unit", ["GgufRuntimeChecks", "PrivateRoutingChecks"]),
        new("--builder", "windows", ["BuilderChecks"]),
        new("--tray", "windows", ["TrayChecks"]),
        new("--agent-chats", "windows", ["AgentChatChecks"]),
        new("--background", "windows", ["BackgroundChecks"]),
        new("--agent-brain", "windows", ["AgentBrainChecks"]),
        new("--browser-live", "windows", ["ReleaseBrowserChecks"]),
        new("--browser-find", "windows", ["BrowserFindChecks"]),
        new("--assets", "windows", ["AssetChecks"]),
        new("--change-comments", "windows", ["ChangeCommentChecks"]),
        new("--team", "unit", ["TeamRoutingChecks"]),
        new("--teamwork", "windows", ["ModelFitChecks", "OwnBrowserChecks", "ManagedBrowserChecks", "PlanCardChecks", "AskUserChecks", "PhoneChecks", "ContrastChecks", "AgentToolsChecks", "SubAgentChecks"]),
        new("--project-team", "windows", ["ProjectWorkerChecks", "ProjectTeamChecks"]),
        new("--reference", "unit", ["ReferenceChecks"]),
        new("--recovery", "unit", ["RecoveryChecks"]),
        new("--providers", "unit", ["ProviderChecks"]),
        new("--mission", "windows", []),
        new("--board", "windows", ["BoardChecks"]),
        new("--remote-checks", "windows", ["RemoteCheckChecks"]),
        new("--suites", "unit", ["SuiteRunnerChecks", "LiveBenchChecks"]),
        new("--probe-checks", "unit", ["ProbeChecks"]),
        new("--config", "unit", ["ConfigEditChecks"]),
        new("--lessons", "windows", ["LessonChecks"]),
        new("--websearch", "unit", ["WebSearchChecks"]),
        new("--actions", "windows", ["ActionLedgerChecks"]),
        new("--claude-approval", "windows", ["ClaudeApprovalChecks"]),
        new("--native", "windows", ["NativeAgentChecks"]),
        new("--acp", "windows", ["AcpChecks"]),
        new("--scope", "windows", ["ScopeChecks"]),
        new("--phone", "windows", ["PhoneChecks"]),
        new("--contrast", "windows", ["ContrastChecks"]),
        new("--phone-approvals", "windows", ["PhoneApprovalChecks"]),
        new("--artifacts", "windows", ["ArtifactChecks"]),
        new("--voicecontrol", "windows", ["VoiceControlChecks"]),
        new("--desktopguard", "unit", ["DesktopGuardChecks"]),
        new("--desktopworkflows", "windows", ["DesktopWorkflowChecks"]),
        new("--desktopvision", "windows", ["DesktopVisionChecks"]),
        new("--desktopexecutor", "windows", ["DesktopExecutorChecks"]),
        new("--surfaces", "unit", ["SurfaceChecks"]),
        new("--proof", "windows", ["ProofChecks"]),
        new("--finder", "windows", ["FinderChecks"]),
        new("--watts", "windows", ["WattsChecks"]),
        new("--grok", "unit", ["GrokToolChecks"]),
        new("--video", "unit", ["VideoChecks"]),
        new("--seo", "unit", ["SeoHarvestChecks"]),
        new("--dark", "unit", ["GoingDarkChecks"]),
        new("--venice", "unit", ["VeniceChecks", "StatusChecks"]),
        new("--openrouter", "unit", ["OpenRouterChecks"]),
    ];

    /// <summary>Classes that hold no checks of their own.</summary>
    private static readonly string[] Helpers = ["TestWindow", "ReleaseFixture", "RenderAudit"];

    /// <summary>*Checks classes in this assembly that no manifest suite claims. Empty means the manifest is complete.</summary>
    internal static string[] Unlisted() =>
        typeof(SuiteRunner).Assembly.GetTypes().Where(t => t.Name.EndsWith("Checks", StringComparison.Ordinal) && t.DeclaringType is null)
            .Where(t => t != typeof(LiveToolChecks)) // --live-tools needs an explicit engine, model and test case.
            .Select(t => t.Name).Except(Manifest.SelectMany(s => s.Covers)).Except(Helpers).Order().ToArray();

    internal sealed record SuiteResult(string Suite, string Kind, int ExitCode, int Passed, double Seconds, string? FirstFailure);

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var kind = Arg("--kind");
        var only = Arg("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var suites = Manifest.Where(s => (kind is null || s.Kind == kind) && (only is null || only.Contains(s.Flag.Length == 0 ? "default" : s.Flag.TrimStart('-')))).ToArray();
        var unlisted = Unlisted();
        Console.WriteLine($"SUITES: {suites.Length} selected of {Manifest.Length} in the manifest; {unlisted.Length} checks classes unlisted{(unlisted.Length > 0 ? ": " + string.Join(", ", unlisted) : "")}");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the smoke executable.");
        var results = new List<SuiteResult>();
        foreach (var suite in suites)
        {
            var name = suite.Flag.Length == 0 ? "default" : suite.Flag;
            var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            if (suite.Flag.Length > 0) start.ArgumentList.Add(suite.Flag);
            var clock = Stopwatch.StartNew();
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            int passed = 0; string? failure = null;
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("PASS", StringComparison.Ordinal)) passed++;
                else if (failure is null && (line.StartsWith("FAIL", StringComparison.Ordinal) || line.Contains("FAILED", StringComparison.Ordinal))) failure = line;
            }
            await process.WaitForExitAsync();
            var stderr = (await errors).Trim();
            if (process.ExitCode != 0 && failure is null && stderr.Length > 0) failure = stderr.Split('\n')[0].Trim();
            var result = new SuiteResult(name, suite.Kind, process.ExitCode, passed, Math.Round(clock.Elapsed.TotalSeconds, 1), failure);
            results.Add(result);
            Console.WriteLine($"SUITE {name,-15} {suite.Kind,-8} exit={result.ExitCode} pass={passed,4} {result.Seconds,7:0.0}s{(failure is null ? "" : "  " + failure)}");
        }
        var failed = results.Count(r => r.ExitCode != 0);
        Console.WriteLine($"TOTAL: {results.Sum(r => r.Passed)} checks passed in {results.Count - failed} of {results.Count} suites; {failed} suites failed.");
        if (Arg("--report") is { } report)
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { at = DateTimeOffset.Now, machine = Environment.MachineName, unlisted, suites = results }, new JsonSerializerOptions { WriteIndented = true }));
        return failed == 0 && unlisted.Length == 0 && results.Count > 0 ? 0 : 1;
    }
}

internal static class SuiteRunnerChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    public static void Run()
    {
        Check(SuiteRunner.Unlisted().Length == 0, "Every *Checks class belongs to a suite in the --all manifest (" + string.Join(", ", SuiteRunner.Unlisted()) + ")");
        Check(SuiteRunner.Manifest.Select(s => s.Flag).Distinct().Count() == SuiteRunner.Manifest.Length, "Manifest flags are unique");
        Check(SuiteRunner.Manifest.All(s => s.Kind is "unit" or "windows"), "Manifest kinds are unit or windows");
        Check(!SuiteRunner.Manifest.Any(s => s.Flag.Contains("live", StringComparison.Ordinal) && s.Flag != "--browser-live"),
            "No live model or account suite is in the deterministic manifest (--browser-live is a scripted model on a local fixture)");
    }
}
