using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record WorkTask(string Id, string Title, string Objective, string Acceptance, string[] DependsOn,
    string Status = "Pending", string? Result = null);
internal sealed record WorkPlan(string RunId, string Project, string Worktree, string? Validation, WorkTask[] Tasks, DateTimeOffset Updated);

/// <summary>Dependency ordering for a persisted plan. Tasks run in order; a failure blocks its dependents.</summary>
internal static partial class TaskGraph
{
    public const int MaxTasks = 8;

    public static void Validate(IReadOnlyList<WorkTask> tasks)
    {
        if (tasks.Count is 0 or > MaxTasks)
            throw new InvalidOperationException($"A plan needs between 1 and {MaxTasks} tasks.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            if (!TaskId().IsMatch(task.Id) || !ids.Add(task.Id))
                throw new InvalidOperationException($"Task id '{task.Id}' is invalid or repeated.");
            if (string.IsNullOrWhiteSpace(task.Objective) || task.Objective.Length > 6000 ||
                string.IsNullOrWhiteSpace(task.Acceptance) || task.Acceptance.Length > 2000 || task.Title.Length > 120)
                throw new InvalidOperationException($"Task '{task.Id}' needs a bounded objective and acceptance criteria.");
        }
        foreach (var task in tasks)
            if (task.DependsOn.Any(d => d == task.Id || !ids.Contains(d)))
                throw new InvalidOperationException($"Task '{task.Id}' depends on an unknown task or itself.");
        var done = new HashSet<string>();
        while (done.Count < tasks.Count)
        {
            var ready = tasks.Where(t => !done.Contains(t.Id) && t.DependsOn.All(done.Contains)).ToArray();
            if (ready.Length == 0)
                throw new InvalidOperationException("The plan's task dependencies contain a cycle.");
            done.UnionWith(ready.Select(t => t.Id));
        }
    }

    public static WorkTask? Next(IReadOnlyList<WorkTask> tasks) =>
        tasks.FirstOrDefault(t => t.Status == "Pending" &&
            t.DependsOn.All(d => tasks.Any(x => x.Id == d && x.Status == "Done")));

    public static WorkTask[] Set(WorkTask[] tasks, string id, string status, string? result = null)
    {
        var updated = tasks.Select(t => t.Id == id ? t with { Status = status, Result = result ?? t.Result } : t).ToArray();
        if (status is not ("Failed" or "Interrupted" or "Cancelled")) return updated;
        // Block every task that transitively depends on the failed one.
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < updated.Length; i++)
                if (updated[i].Status == "Pending" && updated[i].DependsOn.Any(d => updated.Any(x => x.Id == d && x.Status is "Failed" or "Blocked" or "Interrupted" or "Cancelled")))
                {
                    updated[i] = updated[i] with { Status = "Blocked" };
                    changed = true;
                }
        }
        return updated;
    }

    public static WorkPlan Recover(WorkPlan plan) =>
        plan with { Tasks = plan.Tasks.Where(t => t.Status == "Running").Aggregate(plan.Tasks, (tasks, t) => Set(tasks, t.Id, "Interrupted")) };

    /// <summary>After a failure later tasks would build on half-finished writes, so every remaining task is blocked.</summary>
    public static WorkTask[] BlockRemaining(WorkTask[] tasks) =>
        tasks.Select(t => t.Status == "Pending" ? t with { Status = "Blocked" } : t).ToArray();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex TaskId();
}

/// <summary>File and command access for a local worker, confined to one app-managed worktree.</summary>
internal sealed partial class WorkerSandbox
{
    private const int MaxWrites = 40;
    private static readonly string[] Skipped = ["bin", "obj", "node_modules", "packages"];
    // Files that build or test tools execute. A worker must not author them, because validation would run that code.
    private static readonly string[] BuildDefinitions = [".csproj", ".sln", ".props", ".targets", ".vbproj", ".fsproj"];
    private static readonly string[] BuildFiles = ["package.json", "global.json", "nuget.config", "conftest.py", "setup.py",
        "pyproject.toml", "dotnet-tools.json", "launchsettings.json", "tasks.json"];
    private readonly string? validation;
    private int writes;

    public WorkerSandbox(string root, string storage, string? validation)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(Root) || !CapabilityRegistry.SafePath(Root) || Path.GetFileName(Root) == "disabled-hooks" ||
            !string.Equals(Path.GetDirectoryName(Root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(storage)), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Workers can only use an AgentDeck-managed worktree.");
        this.validation = string.IsNullOrWhiteSpace(validation) ? null : validation.Trim();
    }

    public string Root { get; }
    public List<string> Changed { get; } = [];

    public string Resolve(string relative)
    {
        relative = (relative ?? "").Trim().Replace('/', Path.DirectorySeparatorChar);
        if (relative is "" or ".") return Root;
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.StartsWith('\\'))
            throw new UnauthorizedAccessException("Use a path relative to the project root.");
        var full = Path.GetFullPath(Path.Combine(Root, relative));
        var inside = Path.GetRelativePath(Root, full);
        if (inside == ".." || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(inside) ||
            !CapabilityRegistry.SafePath(full))
            throw new UnauthorizedAccessException($"'{relative}' is outside the project worktree.");
        // Check both spellings: Windows drops trailing dots and spaces, and 8.3 short names (GIT~1) alias hidden folders.
        var names = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Concat(inside.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
        if (names.Any(n => n == ".." || n.StartsWith('.') || n.EndsWith('.') || n.EndsWith(' ') || ShortName().IsMatch(n) || Private(n)))
            throw new UnauthorizedAccessException($"Access to '{relative}' is not allowed. Hidden, parent, short-name, and credential paths are blocked.");
        return full;
    }

    public string List(string relative)
    {
        var start = Resolve(relative);
        if (!Directory.Exists(start)) throw new InvalidOperationException($"Directory '{relative}' does not exist.");
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden, IgnoreInaccessible = true };
        var result = new List<string>();
        var pending = new Queue<string>([start]);
        while (pending.Count > 0 && result.Count < 300)
        {
            var directory = pending.Dequeue();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(entry);
                if (name.StartsWith('.') || Private(name) || Skipped.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                var shown = Path.GetRelativePath(Root, entry).Replace('\\', '/');
                if (Directory.Exists(entry)) { pending.Enqueue(entry); result.Add(shown + "/"); }
                else result.Add(shown);
                if (result.Count >= 300) { result.Add("[listing truncated]"); break; }
            }
        }
        return result.Count == 0 ? "(empty)" : string.Join('\n', result);
    }

    public string Read(string relative)
    {
        var full = Resolve(relative);
        var info = new FileInfo(full);
        if (!info.Exists) throw new InvalidOperationException($"File '{relative}' does not exist.");
        // Matches the tool-result cap so a worker never rewrites a file it only saw part of.
        if (info.Length > 20000) throw new InvalidOperationException($"File '{relative}' exceeds the 20 KB read limit. Ask for a smaller task.");
        var text = File.ReadAllText(full);
        if (text.Contains('\0')) throw new InvalidOperationException($"File '{relative}' is binary.");
        return TextSafety.Clean(text);
    }

    public string Write(string relative, string content)
    {
        var full = Resolve(relative);
        if (full == Root) throw new UnauthorizedAccessException("Choose a file path.");
        if (!ProjectFiles.TextExtensions.Contains(Path.GetExtension(full)))
            throw new UnauthorizedAccessException($"Writing '{Path.GetExtension(full)}' files is not allowed. Use a supported source or text type.");
        var file = Path.GetFileName(full);
        if (IsBuildDefinition(file))
            throw new UnauthorizedAccessException($"'{file}' is a build definition. Workers cannot change files that build or test tools execute.");
        if (content.Length > 100000) throw new InvalidOperationException("File content exceeds the 100 KB write limit.");
        if (content.Contains('\0') || TextSafety.Clean(content) != content)
            throw new UnauthorizedAccessException("The content contains binary data or credential-like text.");
        if (++writes > MaxWrites) throw new InvalidOperationException($"The run reached its limit of {MaxWrites} file writes.");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!CapabilityRegistry.SafePath(full)) throw new UnauthorizedAccessException("The target uses a link or junction.");
        File.WriteAllText(full, content, new UTF8Encoding(false));
        var shown = Path.GetRelativePath(Root, full).Replace('\\', '/');
        if (!Changed.Contains(shown)) Changed.Add(shown);
        return $"Wrote {content.Length} characters to {shown}.";
    }

    /// <summary>A file that build or test tools execute.</summary>
    internal static bool IsBuildDefinition(string path) => Path.GetFileName(path) is var file &&
        (BuildDefinitions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) || BuildFiles.Contains(file, StringComparer.OrdinalIgnoreCase) ||
        file.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase) || file.StartsWith("Directory.Packages.", StringComparison.OrdinalIgnoreCase));

    public string? Validation => validation;

    /// <summary>Runs the single user-approved validation command in the worktree.</summary>
    public async Task<(int Exit, string Output)> ValidateAsync(CancellationToken ct)
    {
        if (validation is null) return (0, "No validation command is configured for this project.");
        // shortcut: whitespace split without quoting, upgrade when a project needs quoted arguments.
        var argv = validation.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        // The command runs code a model just wrote (for a team job, from a teammate's prompt), so it gets no connector keys.
        using var process = new ProviderProcess(argv[0], Root, argv[1..], withoutConnectorSecrets: true);
        try
        {
            await process.WriteAndCloseAsync("", timeout.Token);
            // shortcut: output is buffered before trimming, upgrade to a bounded stream reader if floods become a problem.
            var output = await process.ReadAllAsync(timeout.Token);
            var exit = await process.ExitAsync(timeout.Token);
            var combined = TextSafety.Clean((output + "\n" + await process.Errors.WaitAsync(timeout.Token)).Trim());
            return (exit, combined.Length <= 6000 ? combined : "[earlier output truncated]\n" + combined[^6000..]);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (-1, "Validation timed out after 5 minutes.");
        }
    }

    [GeneratedRegex(@"~\d")]
    private static partial Regex ShortName();

    private static bool Private(string name) =>
        name.Contains("credential", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("id_rsa", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Tool loop that lets a local Ollama model edit files in a <see cref="WorkerSandbox"/>.</summary>
internal static class LocalWorker
{
    private const int MaxSteps = 16, MaxCallsPerStep = 8, MaxValidations = 3, MaxConversation = 160000;

    private static readonly object[] Tools =
    [
        Tool("list_files", "List files under a directory of the project, relative to the project root. Use \"\" for the root.",
            new { path = new { type = "string" } }, "path"),
        Tool("read_file", "Read a UTF-8 text file, path relative to the project root.", new { path = new { type = "string" } }, "path"),
        Tool("write_file", "Create or replace a text file with the complete new content. Path is relative to the project root.",
            new { path = new { type = "string" }, content = new { type = "string" } }, "path", "content"),
        Tool("run_validation", "Run the project's approved validation command and return its exit code and output.", new { }),
    ];

    // Offered only when the owner turned on settings-file editing for the project (WorkerSandbox.ConfigEditing).
    private static readonly object EditSettingTool = Tool("edit_setting", "Change the value of one existing setting in a .cfg or .ini file. Leaves every other line, comment and the file's encoding as they are.",
        new { path = new { type = "string" }, section = new { type = "string", description = "The [section] the key is in; omit when the file has none." }, key = new { type = "string" }, value = new { type = "string" } }, "path", "key", "value");

    public static bool Supports(LocalModel model) => model.Completion && model.Capabilities.Contains("tools");

    public static async Task<AgentResult> RunAsync(LocalModel model, WorkerSandbox box, WorkTask task, IEnumerable<WorkTask> finished,
        Action<string> log, CancellationToken ct,
        Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>>? chat = null)
    {
        chat ??= LocalInference.ChatFor(model);
        if (!Supports(model))
            throw new InvalidOperationException($"{model.Name} does not report tool support. Choose a local model with the tools capability.");
        var skillNames = LocalSkills.Select($"{task.Title}\n{task.Objective}\n{task.Acceptance}").Select(x => x.Name).ToArray();
        if (skillNames.Length > 0) log("Local skills: " + string.Join(", ", skillNames));
        var earlier = string.Join("\n", finished.Select(t => $"- {t.Title}: {Short(t.Result ?? "", 400)}"));
        var messages = new List<object>
        {
            new { role = "system", content = """
                You are a careful coding worker inside a Git worktree. Use the tools to inspect files before you edit them.
                write_file replaces the whole file, so always send complete content. Make only the changes the task needs.
                When the acceptance criteria are met, stop calling tools and reply with a short summary of what you changed.
                """ },
            new { role = "user", content = LocalSkills.Augment($"Task: {task.Title}\n\nObjective:\n{task.Objective}\n\nAcceptance criteria:\n{task.Acceptance}") +
                (earlier.Length > 0 ? $"\n\nCompleted earlier tasks:\n{earlier}" : "") +
                (box.Validation is null ? "\n\nNo validation command is configured." : $"\n\nrun_validation runs: {box.Validation}") }
        };
        int input = 0, output = 0, validations = 0, size = 0;
        for (var step = 0; step < MaxSteps; step++)
        {
            var (message, inTokens, outTokens) = await chat(model, messages, box.ConfigEditing ? [.. Tools, EditSettingTool] : Tools, ct);
            input += inTokens ?? 0;
            output += outTokens ?? 0;
            var calls = message.Get("tool_calls").Items().ToArray();
            if (calls.Length == 0)
            {
                var text = message.Str("content")?.Trim();
                if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("The local worker stopped without a summary.");
                return new AgentResult(TextSafety.Clean(text), input, output);
            }
            if (calls.Length > MaxCallsPerStep)
                throw new InvalidOperationException($"The local worker requested {calls.Length} tools at once. The limit is {MaxCallsPerStep}.");
            messages.Add(new { role = "assistant", content = message.Str("content") ?? "", tool_calls = message.Get("tool_calls") });
            foreach (var call in calls)
            {
                var name = call.Get("function").Str("name") ?? "";
                var args = call.Get("function").Get("arguments");
                string result;
                try
                {
                    // Small models sometimes send arguments as broken JSON text; tell the model instead of ending the run.
                    if (args.ValueKind == JsonValueKind.String)
                        args = JsonDocument.Parse(args.GetString()!).RootElement;
                    result = name switch
                    {
                        "list_files" => box.List(args.Str("path") ?? ""),
                        "read_file" => box.Read(args.Str("path") ?? ""),
                        "write_file" => box.Write(args.Str("path") ?? "", args.Str("content") ?? throw new InvalidOperationException("content is required.")),
                        "edit_setting" when box.ConfigEditing => box.EditSetting(args.Str("path") ?? "", args.Str("section"), args.Str("key") ?? "", args.Str("value") ?? throw new InvalidOperationException("value is required.")),
                        "run_validation" => ++validations > MaxValidations
                            ? throw new InvalidOperationException($"Validation already ran {MaxValidations} times for this task.")
                            : await Validation(box, ct),
                        _ => throw new InvalidOperationException($"Unknown tool '{name}'.")
                    };
                    log($"{name} {args.Str("path")}".Trim());
                }
                catch (UnauthorizedAccessException ex) when (name == "write_file")
                {
                    log($"write_file {args.Str("path")} denied: {Short(ex.Message, 160)}".Trim());
                    throw;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or JsonException)
                {
                    result = "Error: " + TextSafety.Clean(ex.Message);
                    log($"{name} {args.Str("path")} denied · {Short(ex.Message, 160)}".Trim());
                }
                result = Short(result, 20000);
                if ((size += result.Length) > MaxConversation)
                    throw new InvalidOperationException("The local worker's tool results exceeded the conversation budget. Split the task.");
                messages.Add(new { role = "tool", tool_name = name, content = result });
            }
        }
        throw new InvalidOperationException($"The local worker used all {MaxSteps} tool steps without finishing.");
    }

    private static async Task<string> Validation(WorkerSandbox box, CancellationToken ct)
    {
        var (exit, text) = await box.ValidateAsync(ct);
        return $"Exit code {exit}\n{text}";
    }

    private static string Short(string text, int limit) => text.Length <= limit ? text : text[..limit] + " [truncated]";

    private static object Tool(string name, string description, object properties, params string[] required) => new
    {
        type = "function",
        function = new { name, description, parameters = new { type = "object", properties, required } }
    };
}
