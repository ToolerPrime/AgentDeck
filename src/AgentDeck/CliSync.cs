using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record CliSession(string Agent, string Folder, DateTime When);
internal sealed record CliPresence(string Agent, bool Running, bool SignedIn, CliSession[] Recent);

// Notices Codex and Claude Code running beside AgentDeck and where they last worked.
// Reads only file names, timestamps and the cwd recorded at the top of session logs, never credentials.
internal static partial class CliSync
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static CliPresence[] Scan(string? codexHome = null, string? claudeHome = null)
    {
        codexHome ??= Path.Combine(Home, ".codex");
        claudeHome ??= Path.Combine(Home, ".claude");
        return
        [
            new("Codex", Running("codex"), File.Exists(Path.Combine(codexHome, "auth.json")),
                Recent("Codex", Path.Combine(codexHome, "sessions"), CodexCwd())),
            new("Claude Code", Running("claude"), File.Exists(Path.Combine(claudeHome, ".credentials.json")),
                Recent("Claude Code", Path.Combine(claudeHome, "projects"), ClaudeCwd())),
        ];
    }

    internal static string Status(CliPresence[] found) => "Sync: " + string.Join(" · ", found.Select(p =>
        $"{p.Agent} {(p.Running ? "open" : "closed")}{(p.SignedIn ? "" : ", signed out")}" +
        (p.Recent.Length > 0 ? $", last in {Path.GetFileName(Path.TrimEndingDirectorySeparator(p.Recent[0].Folder))}" : "")));

    private static CliSession[] Recent(string agent, string root, Regex cwd)
    {
        if (!Directory.Exists(root)) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessions = new List<CliSession>();
        // shortcut: newest 40 logs only; enough for a "recent" menu, raise if folders go missing.
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                     .OrderByDescending(f => f.LastWriteTimeUtc).Take(40))
        {
            var folder = FirstCwd(file.FullName, cwd);
            if (folder is not null && Directory.Exists(folder) && seen.Add(folder))
                sessions.Add(new CliSession(agent, folder, file.LastWriteTime));
            if (sessions.Count == 8) break;
        }
        return [.. sessions];
    }

    private static string? FirstCwd(string path, Regex cwd)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            for (var i = 0; i < 25 && reader.ReadLine() is { } line; i++)
                if (cwd.Match(line) is { Success: true } m)
                    return System.Text.Json.JsonSerializer.Deserialize<string>($"\"{m.Groups[1].Value}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return null;
    }

    // A CLI AgentDeck started itself is a worker, not the user's own session.
    private static bool Running(string name)
    {
        var self = Environment.ProcessId;
        foreach (var process in Process.GetProcessesByName(name))
            using (process)
                if (!DescendsFrom(process.Id, self)) return true;
        return false;
    }

    private static bool DescendsFrom(int pid, int ancestor)
    {
        for (var hops = 0; hops < 8 && pid > 4; hops++)
        {
            pid = ParentOf(pid);
            if (pid == ancestor) return true;
        }
        return false;
    }

    private static int ParentOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var info = new BasicInfo();
            return NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<BasicInfo>(), out _) == 0 ? (int)info.InheritedFromUniqueProcessId : 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref BasicInfo info, int size, out int returned);

    [GeneratedRegex(@"""type"":""session_meta"".*?""cwd"":""((?:[^""\\]|\\.)*)""")] private static partial Regex CodexCwd();
    [GeneratedRegex(@"""cwd"":""((?:[^""\\]|\\.)*)""")] private static partial Regex ClaudeCwd();
}
