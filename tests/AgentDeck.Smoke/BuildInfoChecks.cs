using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using AgentDeck;

// The build stamp: an installed AgentDeck must be able to say which commit it came from.
internal static class BuildInfoChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {message}");
        Console.WriteLine($"PASS: {message}");
    }

    static string SourceDir([System.Runtime.CompilerServices.CallerFilePath] string file = "") => Path.GetDirectoryName(file) ?? ".";

    static string? Git(params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Directory.Exists(SourceDir()) ? SourceDir() : AppContext.BaseDirectory };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return p.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    public static void Run()
    {
        var commit = BuildInfo.Commit;
        Require(Regex.IsMatch(commit, "^[0-9a-f]{40}$") || commit == "unknown", "BuildInfo.Commit is a 40-hex SHA or \"unknown\"");
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(BuildInfo).Assembly.Location).ProductVersion ?? "";
        Console.WriteLine("INFO: informational version " + info + " | " + BuildInfo.Describe());
        Require(info.Count(c => c == '+') <= 1, "Informational version has no double +sha suffix");
        Require(commit == "unknown" || info.EndsWith("+" + commit), "Informational version carries the stamped commit exactly once");
        Require(BuildInfo.Describe().Contains(BuildInfo.ShortCommit) && BuildInfo.ShortCommit == (commit == "unknown" ? "unknown" : commit[..7]), "Describe contains the short SHA");
        Require(info.StartsWith(BuildInfo.Version) && !BuildInfo.Version.Contains('+') && BuildInfo.Version.Length > 0, "BuildInfo.Version has no commit suffix");
        Require(BuildInfo.BuiltAt is { } at && Math.Abs((DateTime.UtcNow - at).TotalDays) < 3650 && at.Kind == DateTimeKind.Utc, "BuiltAt is a UTC timestamp");
        var head = Git("rev-parse", "HEAD");
        if (head is null) { Console.WriteLine("SKIP: git is not on PATH or this is not a checkout; HEAD comparison not run"); return; }
                Require(commit == head, "BuildInfo.Commit equals git rev-parse HEAD of the build");
    }
}
