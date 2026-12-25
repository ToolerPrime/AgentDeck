using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>An added agent's copy of the project as AgentDeck serves it: read a file, write a file, run a command. It has a tool session of its own with exactly those three,
/// so file_write exists nowhere else. The session is in no list, so no tool call from outside can reach it.</summary>
internal sealed partial class AcpCopy : IDisposable
{
    private const int FileCap = 2_000_000, OutputCap = 1_000_000, LineCap = 20_000;
    private readonly string name, root;
    private readonly WorkspaceSession chat;
    private readonly Func<NativeAsk, Task<bool>> ask;
    private readonly Action heard;
    private readonly HashSet<string> written = new(StringComparer.OrdinalIgnoreCase), known = [];
    private readonly Dictionary<string, Terminal> terminals = [];
    private readonly List<string> ran = [];
    private bool over; // the run has ended: a yes that comes later starts nothing
    public WorkspaceSession Session { get; }

    public AcpCopy(string name, string root, WorkspaceSession chat, Func<NativeAsk, Task<bool>> ask, Action heard)
    {
        (this.name, this.root, this.chat, this.ask, this.heard) = (name, Path.GetFullPath(root), chat, ask, heard);
        Session = new WorkspaceSession
        {
            OwnTools = ["file_read", "file_write", "terminal_run"], Root = this.root, ProjectId = chat.ProjectId, AgentId = chat.AgentId, RunId = chat.RunId, Trace = chat.Trace, Goal = chat.Goal,
            Permission = chat.Permission, Stop = chat.Stop, IsReadOnly = chat.IsReadOnly, SafetyOff = chat.SafetyOff, Needs = chat.Needs, Invoke = InvokeAsync,
        };
    }

    [GeneratedRegex(@"^(?:\.git|git~\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex GitFolder();

    /// <summary>The full path of something in this folder that may be read or changed, or null. Git's own files never are: a hook or a setting in there starts programs. A link is not followed.</summary>
    internal static string? Full(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !NativeAgent.Inside(root, path)) return null;
        var full = Path.GetFullPath(path, Path.GetFullPath(root));
        if (Path.GetRelativePath(Path.GetFullPath(root), full).Split('\\', '/').Any(part => part.Contains(':') || GitFolder().IsMatch(part.TrimEnd('.', ' ')))) return null;
        return CapabilityRegistry.SafePath(full) ? full : null;
    }

    /// <summary>A command as one line, the way the person reads it. A command without arguments is a whole line already.</summary>
    internal static string Line(string command, string[] args)
    {
        static string Word(string a) => a.Length == 0 || a.Any(char.IsWhiteSpace) ? $"\"{a}\"" : a;
        return args.Length == 0 ? command : string.Join(' ', args.Prepend(command).Select(Word));
    }

    [GeneratedRegex(@"^(?:""[^""]*?|\S*?)\b(?:bash|sh|zsh|cmd|powershell|pwsh)(?:\.exe)?""?(?:\s+[-/]\S+)+\s+(?<line>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Shell();
    /// <summary>Whether a remembered "Always allow" line would take this for a text with other spacing or line ends.</summary>
    internal static bool Folds(string text) => Spacing().IsMatch(text);
    [GeneratedRegex(@"\s\s|[^\S ]")]
    private static partial Regex Spacing();

    /// <summary>Whether two lines are the same command. An agent may report it without the shell around it.</summary>
    internal static bool Same(string one, string other)
    {
        static string Bare(string line) => (Shell().Match(line.Trim()) is { Success: true } m ? m.Groups["line"].Value : line).Trim().Trim('"', '\'');
        return Bare(one) == Bare(other);
    }

    private async Task<string> InvokeAsync(string tool, JsonObject args, CancellationToken ct)
    {
        string Text(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        switch (tool)
        {
            case "file_read":
            {
                var file = Place(Text("path"));
                var info = new FileInfo(file);
                if (!info.Exists) throw new InvalidOperationException("That file does not exist.");
                if (info.Length > FileCap) throw new InvalidOperationException("That file is too big to read here.");
                var bytes = await File.ReadAllBytesAsync(file, ct);
                try
                {
                    var text = new UTF8Encoding(false, true).GetString(bytes, Marked(bytes) ? 3 : 0, bytes.Length - (Marked(bytes) ? 3 : 0));
                    return text.Contains('\0') ? throw new InvalidOperationException("That is not a text file.") : text;
                }
                catch (DecoderFallbackException) { throw new InvalidOperationException("That is not a UTF-8 text file. Writing it back would damage it."); }
            }
            case "file_write":
            {
                var file = Place(Text("path"));
                if (args["content"] is not JsonValue given || !given.TryGetValue<string>(out var content)) throw new InvalidOperationException("Send the whole new text of the file as content.");
                if (content.Length > FileCap) throw new InvalidOperationException("That text is too long for one file here.");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                if (file == root || Directory.Exists(file) || !CapabilityRegistry.SafePath(file)) throw new UnauthorizedAccessException("Choose a file path, not a folder or a link.");
                var mark = false; // a file that starts with a byte order mark keeps it
                if (File.Exists(file))
                    using (var old = File.OpenRead(file)) { var first = new byte[3]; mark = old.Read(first, 0, 3) == 3 && Marked(first); }
                await File.WriteAllTextAsync(file, content, new UTF8Encoding(mark), ct);
                lock (written) written.Add(file);
                return "Written.";
            }
            case "terminal_run": return await StartAsync(args, Text("command"), Text("cwd"), ct);
            default: throw new UnauthorizedAccessException("This copy of the project has no such tool.");
        }
    }

    private static bool Marked(byte[] bytes) => bytes is [0xEF, 0xBB, 0xBF, ..];
    private string Place(string path) => Full(root, path) ?? throw new UnauthorizedAccessException("Stay inside your copy of the project, and leave Git's own files and links alone.");

    // ---- Commands ----

    private async Task<string> StartAsync(JsonObject given, string command, string folder, CancellationToken ct)
    {
        if (command.Trim().Length == 0) throw new InvalidOperationException("Send a command.");
        var args = (given["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? "").ToArray();
        var settings = (given["env"] as JsonArray ?? []).OfType<JsonObject>().Select(e => (Name: e["name"]?.ToString() ?? "", Value: e["value"]?.ToString() ?? "")).Where(e => e.Name.Length > 0).ToArray();
        folder = folder.Length == 0 ? root : Place(folder);
        var start = StartOf(command, args, folder);
        // Everything that decides what this does is on the card, so nothing in it can be cut off.
        var line = Line(command, args);
        var shown = line + (folder == root ? "" : "\nIn " + folder) + (settings.Length == 0 ? "" : "\nWith " + string.Join(", ", settings.Select(e => e.Name + "=" + e.Value)));
        if (shown.Length > LineCap) throw new InvalidOperationException("That command is too long.");
        if (!await ask(new NativeAsk($"{name} wants to run a command", shown, Once: Folds(line) || Folds(folder) || settings.Any(e => Folds(e.Value))))) throw new UnauthorizedAccessException("The person did not allow this command. Do not retry it. Go on without it, or say what you would do instead.");
        ct.ThrowIfCancellationRequested();
        foreach (var (key, value) in settings) start.Environment[key] = value;
        var cap = given["outputByteLimit"] is JsonValue v && v.TryGetValue<long>(out var bytes) ? (int)Math.Clamp(bytes, 0, OutputCap) : OutputCap;
        var id = Guid.NewGuid().ToString("N");
        lock (terminals)
        {
            if (over) throw new InvalidOperationException("That message has ended.");
            terminals[id] = new Terminal(start, cap, heard);
            known.Add(id);
            ran.Add(line);
        }
        return id;
    }

    /// <summary>A program with its arguments starts directly. A whole line, which is what most agents send, goes to PowerShell.
    /// shortcut: a line written for another shell can fail there, upgrade when agents say which shell they write for.</summary>
    private static ProcessStartInfo StartOf(string command, string[] args, string folder)
    {
        string file;
        if (args.Length == 0)
        {
            file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            args = ["-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + command + "\nif (-not $?) { if ($LASTEXITCODE) { exit $LASTEXITCODE }; exit 1 }"];
        }
        else
        {
            file = ToolPath.Resolve(command.IndexOfAny(['\\', '/']) >= 0 ? Path.GetFullPath(command, folder) : command)
                ?? throw new InvalidOperationException("That program is not on this PC. To use PowerShell, send the whole line as the command and leave args out.");
            if (!ToolPath.Carries(file, args)) throw new InvalidOperationException("Windows would read these arguments as something else. Send the whole line as the command and leave args out.");
        }
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("AGENTDECK_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
        ProviderProcess.WithoutSecrets(start.Environment);
        DelegationChain.Current.Stamp(start.Environment, Path.GetFileNameWithoutExtension(file).ToLowerInvariant());
        return start;
    }

    private Terminal Find(string? id)
    {
        lock (terminals) return id is not null && terminals.TryGetValue(id, out var terminal) ? terminal : throw new InvalidOperationException("There is no such command running here.");
    }

    public object Output(string? id)
    {
        var terminal = Find(id);
        var exit = terminal.Exit.IsCompletedSuccessfully ? new { exitCode = (int?)terminal.Exit.Result, signal = (string?)null } : null;
        var (output, truncated) = terminal.Read();
        return exit is null ? new { output, truncated } : new { output, truncated, exitStatus = exit };
    }
    public async Task<object> ExitAsync(string? id, CancellationToken ct) => new { exitCode = (int?)await Find(id).Exit.WaitAsync(ct), signal = (string?)null };
    public object Kill(string? id) { Find(id).Kill(); return new { }; }
    public object Release(string? id)
    {
        Find(id).Kill();
        lock (terminals) terminals.Remove(id!);
        return new { };
    }
    /// <summary>The end of the run: its commands stop, and no new one starts.</summary>
    public void StopCommands()
    {
        Terminal[] open;
        lock (terminals) (over, open) = (true, terminals.Values.ToArray());
        foreach (var terminal in open) terminal.Kill();
    }

    /// <summary>Whether a command the agent reports is one that was started here, after the person's yes.</summary>
    public bool Ran(string? command, IEnumerable<string> reported)
    {
        lock (terminals) return reported.Any(known.Contains) || command is { Length: > 0 } && ran.Any(line => Same(line, command));
    }
    /// <summary>Whether every file of a reported change was written here.</summary>
    public bool Wrote(IReadOnlyCollection<string> paths)
    {
        lock (written) return paths.Count > 0 && paths.All(p => Full(root, p) is { } file && written.Contains(file));
    }

    public void Dispose()
    {
        StopCommands();
        chat.Absorb(Session);
        Session.Dispose();
    }

    private sealed class Terminal
    {
        private readonly Process process;
        private readonly int cap;
        private readonly StringBuilder text = new();
        private bool cut;
        public Task<int> Exit { get; }

        public Terminal(ProcessStartInfo start, int cap, Action heard)
        {
            this.cap = cap;
            process = Process.Start(start) ?? throw new InvalidOperationException("That command could not be started.");
            ProcessJob.Assign(process);
            process.StandardInput.Close(); // nobody can type here, so a command that asks something gets no answer
            Exit = EndAsync(Task.WhenAll(PumpAsync(process.StandardOutput, heard), PumpAsync(process.StandardError, heard)));
        }

        private async Task PumpAsync(StreamReader from, Action heard)
        {
            var buffer = new char[4096];
            try
            {
                while (await from.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) is > 0 and var read)
                {
                    lock (text)
                    {
                        text.Append(buffer, 0, read);
                        if (text.Length > cap * 2L + 4096) { text.Remove(0, text.Length - cap); cut = true; }
                    }
                    heard();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        private async Task<int> EndAsync(Task output)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAny(output, Task.Delay(1000)).ConfigureAwait(false); // something it left running can hold the output open
            var code = process.ExitCode;
            process.Dispose();
            return code;
        }

        public void Kill()
        {
            try { if (!Exit.IsCompleted) process.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        /// <summary>The last part that fits the limit the agent gave.</summary>
        public (string Text, bool Cut) Read()
        {
            lock (text)
            {
                var all = text.ToString();
                var over = Encoding.UTF8.GetByteCount(all) - cap;
                if (over > 0) all = all[Math.Min(all.Length, over)..];
                if (all.Length > 0 && char.IsLowSurrogate(all[0])) all = all[1..];
                return (TextSafety.Clean(all), cut || over > 0);
            }
        }
    }
}
