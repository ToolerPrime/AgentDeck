using System.IO;

namespace AgentDeck;

internal static class ToolPath
{
    public static string? Find(string command)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Concat([Path.Combine(user, ".local", "bin"), Path.Combine(local, "Programs", "Ollama"), Path.Combine(local, "Microsoft", "WinGet", "Links"), Path.Combine(local, "hermes", "bin"), Path.Combine(user, ".grok", "bin")]).ToArray();
        foreach (var folder in folders)
        {
            var path = Path.Combine(folder.Trim('"'), command + ".exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path))
                return path;
        }
        // An npm install (npm i -g @anthropic-ai/claude-code) leaves only a .cmd shim on PATH. Starting a .cmd with arguments goes
        // through cmd.exe and its quoting rules, so use the real .exe the shim points at instead.
        foreach (var folder in folders)
        {
            var root = folder.Trim('"');
            var shim = Path.Combine(root, command + ".cmd");
            if (!Path.IsPathFullyQualified(shim) || !File.Exists(shim)) continue;
            var target = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(shim), @"""%dp0%\\([^""%]+\.exe)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!target.Success) continue;
            var path = Path.GetFullPath(Path.Combine(root, target.Groups[1].Value));
            if (path.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
        }
        // Gemini CLI's npm package has no .exe for the shim to point at. Callers must pass prompts on stdin, never as arguments: cmd.exe re-parses < and >.
        if (command is "gemini" or "grok")
            foreach (var folder in folders)
                if (Path.Combine(folder.Trim('"'), command + ".cmd") is var shim && Path.IsPathFullyQualified(shim) && File.Exists(shim)) return shim;
        var openAi = Path.Combine(local, "OpenAI", "Codex", "bin");
        if (command == "codex")
            return (Directory.Exists(openAi) ? Directory.EnumerateDirectories(openAi).OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Select(x => Path.Combine(x, "codex.exe")).FirstOrDefault(File.Exists) : null) ?? NpmCodex(folders);
        return null;
    }

    /// <summary>The exact file a program name means on this PC, for a program AgentDeck does not know. Null: not found.</summary>
    internal static string? Resolve(string program)
    {
        program = program.Trim().Trim('"');
        if (program.Length == 0 || program.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        if (Path.IsPathFullyQualified(program)) return Starts(program) && File.Exists(program) ? Path.GetFullPath(program) : null;
        if (program.IndexOfAny(['\\', '/', ':']) >= 0) return null; // a path that depends on the folder AgentDeck runs in could mean another file tomorrow
        var name = Starts(program) ? Path.GetFileNameWithoutExtension(program) : program;
        return Find(name) ?? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(f => Path.Combine(f.Trim('"'), name + ".cmd"))
            .FirstOrDefault(p => Path.IsPathFullyQualified(p) && File.Exists(p));
    }
    private static bool Starts(string file) => Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".cmd" or ".bat";

    /// <summary>Whether these arguments reach the program as written. cmd.exe runs a .cmd or .bat file and reads its arguments again, so there a few characters would start something else.</summary>
    internal static bool Carries(string file, IEnumerable<string> args) =>
        args.All(a => a.IndexOfAny(['\0', '\r', '\n']) < 0) && (Path.GetExtension(file).ToLowerInvariant() is not (".cmd" or ".bat") || args.All(a => a.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!', '(', ')']) < 0));

    // npm i -g @openai/codex: the shim runs codex.js, which starts the native codex.exe shipped in the package's vendor folder.
    private static string? NpmCodex(string[] folders)
    {
        foreach (var folder in folders)
        {
            var package = Path.Combine(folder.Trim('"'), "node_modules", "@openai");
            if (!Path.IsPathFullyQualified(package) || !Directory.Exists(package)) continue;
            var exe = Directory.EnumerateFiles(package, "codex.exe", SearchOption.AllDirectories).FirstOrDefault(p => p.Contains(Path.DirectorySeparatorChar + "vendor" + Path.DirectorySeparatorChar));
            if (exe is not null) return exe;
        }
        return null;
    }
}
