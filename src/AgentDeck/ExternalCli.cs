using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentDeck;

internal sealed record CliSession(string Title, string Folder, DateTime When);
internal sealed record CliState(string Name, bool Installed, int Running, bool SignedIn, bool Active, CliSession[] Recent)
{
    public CliSession? Latest => Recent.FirstOrDefault();
    public string Status => !Installed ? $"{Name} not installed"
        : $"{Name} {(Running > 0 ? (Active ? "open and active" : "open") : "installed")} · {(SignedIn ? "signed in" : "not signed in")}" + (Latest is { } s ? $" · last in {Path.GetFileName(s.Folder.TrimEnd('\\', '/'))}" : "");
}

// Finds Codex and Claude Code on this PC: installed, running (not our own children), signed in, and where they last worked.
// Reads only file existence and the first lines of session logs (folder and first prompt). Never reads credentials or starts a process.
internal static class ExternalCli
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static CliState[] Scan() =>
    [
        Inspect("Codex", "codex", Path.Combine(Home, ".codex"), Path.Combine(Home, ".codex", "auth.json"), CodexSessions),
        Inspect("Claude Code", "claude", Path.Combine(Home, ".claude"), Path.Combine(Home, ".claude", ".credentials.json"), ClaudeSessions)
    ];

    private static CliState Inspect(string name, string command, string state, string authFile, Func<string, CliSession[]> sessions)
    {
        var recent = Directory.Exists(state) ? sessions(state) : [];
        var running = RunningOutsideDeck(command);
        var signedIn = File.Exists(authFile) || (command == "claude" && File.Exists(Path.Combine(Home, ".claude.json")));
        return new CliState(name, ToolPath.Find(command) is not null || Directory.Exists(state), running, signedIn,
            recent.Length > 0 && DateTime.Now - recent[0].When < TimeSpan.FromMinutes(3), recent);
    }

    private static int RunningOutsideDeck(string name)
    {
        var me = Environment.ProcessId;
        var count = 0;
        foreach (var p in Process.GetProcessesByName(name))
            using (p) if (ParentOf(p) != me) count++;
        return count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation { public nint Exit, Peb, Affinity, Priority, Id, ParentId; }
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint handle, int cls, ref ProcessBasicInformation info, int size, out int returned);

    internal static int ParentOf(Process p)
    {
        try
        {
            var info = new ProcessBasicInformation();
            return NtQueryInformationProcess(p.Handle, 0, ref info, Marshal.SizeOf(info), out _) == 0 ? (int)info.ParentId : -1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return -1; }
    }

    private static IEnumerable<string> Newest(string folder, int take) => !Directory.Exists(folder) ? []
        : new DirectoryInfo(folder).EnumerateFiles("*.jsonl", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(take).Select(f => f.FullName);

    private static CliSession[] CodexSessions(string state) => Newest(Path.Combine(state, "sessions"), 8).Select(file => Read(file, "cwd", doc =>
        doc.Str("type") == "response_item" && doc.Get("payload").Str("role") == "user"
            ? doc.Get("payload").Get("content").Items().Select(c => c.Str("text")).FirstOrDefault(t => t is not null && !t.StartsWith('<')) : null)).OfType<CliSession>().ToArray();

    private static CliSession[] ClaudeSessions(string state) => Newest(Path.Combine(state, "projects"), 8).Where(f => !f.Contains("subagents")).Select(file => Read(file, "cwd", doc =>
        doc.Str("type") == "user" && !doc.True("isSidechain")
            ? doc.Get("message").Get("content") is { ValueKind: JsonValueKind.String } text ? text.GetString() : doc.Get("message").Get("content").Items().Select(c => c.Str("text")).FirstOrDefault(t => t is not null)
            : null)).OfType<CliSession>().ToArray();

    // Folder comes from the first line that names one (Codex nests it in payload); the title is the first real prompt in the first 60 lines.
    private static CliSession? Read(string file, string folderKey, Func<JsonElement, string?> prompt)
    {
        string? folder = null, title = null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var i = 0; i < 60 && (folder is null || title is null) && reader.ReadLine() is string line; i++)
            {
                if (line.Length > 200_000) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                folder ??= root.Str(folderKey) ?? root.Get("payload").Str(folderKey);
                title ??= prompt(root);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
        if (folder is null) return null;
        title = TextSafety.Clean((title ?? "Untitled session").ReplaceLineEndings(" ").Trim());
        return new CliSession(title.Length > 80 ? title[..80] + "..." : title, folder, File.GetLastWriteTime(file));
    }
}
