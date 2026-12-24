using System.IO;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal static class ProjectFiles
{
    internal static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".log", ".json", ".xml", ".cs", ".cpp", ".h", ".psc", ".ini", ".yaml", ".yml", ".toml", ".csv",
          ".csproj", ".sln", ".xaml", ".py", ".js", ".ts", ".css", ".html" };

    public static string VerifyTextFile(string root, string file)
    {
        var project = Path.GetFullPath(root);
        var full = Path.GetFullPath(file);
        var relative = Path.GetRelativePath(project, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) || relative.Contains(':') || !CapabilityRegistry.SafePath(full))
            throw new UnauthorizedAccessException("The file must be inside the selected project and use a direct path.");
        var names = relative.Split(Path.DirectorySeparatorChar);
        if (names.Any(name => name.StartsWith('.') || name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("secret", StringComparison.OrdinalIgnoreCase)) || !TextExtensions.Contains(Path.GetExtension(full)))
            throw new UnauthorizedAccessException("Choose a supported source or text file outside private configuration directories.");
        var info = new FileInfo(full);
        if (!info.Exists || info.Length > 20000)
            throw new InvalidOperationException("Choose an existing text file under 20 KB.");
        var text = File.ReadAllText(full);
        if (text.Contains('\0') || TextSafety.Clean(text) != text)
            throw new UnauthorizedAccessException("This file appears to contain binary data or credentials.");
        return full;
    }
}

internal static partial class GitWorkspace
{
    public static async Task<string[]> BranchesAsync(string project, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        var lines = await RunAsync(project, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], ct);
        return lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static async Task<string> CreateAsync(string project, string branch, string storage, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        if (!(await BranchesAsync(project, ct)).Contains(branch, StringComparer.Ordinal))
            throw new InvalidOperationException("Select an existing local branch.");
        var reference = (await RunAsync(project, ["rev-parse", "--verify", "refs/heads/" + branch + "^{commit}"], ct)).Trim();
        return await CreateResolvedAsync(project, reference, storage, ct);
    }

    internal static async Task<string> HeadCommitAsync(string project, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        return (await RunAsync(project, ["rev-parse", "--verify", "HEAD^{commit}"], ct)).Trim();
    }

    internal static async Task<string> CreateAtHeadAsync(string project, string expected, string storage, CancellationToken ct)
    {
        if (!ObjectId().IsMatch(expected) || await HeadCommitAsync(project, ct) != expected)
            throw new InvalidOperationException("Sync and check out the job's Git base before running or importing it.");
        return await CreateResolvedAsync(project, expected, storage, ct);
    }

    private static async Task<string> CreateResolvedAsync(string project, string reference, string storage, CancellationToken ct)
    {
        if (!ObjectId().IsMatch(reference))
            throw new InvalidOperationException("Git did not resolve a valid commit.");
        var id = Guid.NewGuid().ToString("N");
        var worktree = Path.Combine(storage, id);
        Directory.CreateDirectory(storage);
        if (!CapabilityRegistry.SafePath(storage))
            throw new UnauthorizedAccessException("The worktree storage directory must use a direct path.");
        // An empty hooks directory suppresses repo and user hooks for this operation.
        var noHooks = Path.Combine(storage, "disabled-hooks");
        Directory.CreateDirectory(noHooks);
        if (!CapabilityRegistry.SafePath(noHooks) || Directory.EnumerateFileSystemEntries(noHooks).Any())
            throw new UnauthorizedAccessException("The Git hooks override directory must be empty and use a direct path.");
        // Serialize Git metadata changes. Work inside completed checkouts can still run concurrently.
        using var lease = await LocalLease.AcquireAsync(Path.Combine(storage, "git-worktree.lock"), ct);
        await RunAsync(project, ["-c", "core.hooksPath=" + noHooks, "worktree", "add", "-b", $"agentdeck/{id}", worktree, reference], ct);
        return worktree;
    }

    public static async Task<string> ReviewAsync(string project, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        var status = await RunAsync(project, ["--no-optional-locks", "status", "--short", "--branch"], ct);
        var commit = await RunAsync(project, ["log", "-1", "--format=%h %s"], ct);
        var staged = await RunAsync(project, ["--no-pager", "diff", "--cached", "--no-ext-diff", "--no-textconv"], ct);
        var diff = await RunAsync(project, ["--no-pager", "diff", "--no-ext-diff", "--no-textconv"], ct);
        var untracked = await PreviewUntrackedAsync(project, ct);
        var report = $"Status\n{status}\nLatest commit\n{commit}\nStaged diff\n{staged}\nWorking diff\n{diff}";
        return untracked.Length == 0 ? report : report + "\nUntracked text files\n" + untracked;
    }

    private static async Task<string> PreviewUntrackedAsync(string project, CancellationToken ct)
    {
        var paths = await RunAsync(project, ["ls-files", "--others", "--exclude-standard", "-z"], ct);
        var preview = new System.Text.StringBuilder();
        foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            if (preview.Length >= 8000) break;
            try
            {
                var full = ProjectFiles.VerifyTextFile(project, Path.Combine(project, path));
                var text = TextSafety.Clean(await File.ReadAllTextAsync(full, ct));
                preview.AppendLine(path);
                preview.AppendLine(text.Length > 1800 ? text[..1800] + "\n[preview truncated]" : text);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or ArgumentException)
            {
                // Only bounded project text is eligible for a preview.
            }
        }
        return preview.ToString();
    }

    /// <summary>Tracked file names for planning context, without reading contents.</summary>
    public static async Task<string> ListFilesAsync(string project, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        var files = (await RunAsync(project, ["ls-files"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('\n', files.Take(300)) + (files.Length > 300 ? "\n[listing truncated]" : "");
    }

    public static async Task<string> CurrentBranchAsync(string project, CancellationToken ct)
    {
        await VerifyRoot(project, ct);
        var branch = (await RunAsync(project, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct)).Trim();
        return branch.Length > 0 ? branch : throw new InvalidOperationException("Check out a local branch before starting a worktree run.");
    }

    /// <summary>Keeps reviewed worker changes as a commit on the worktree's own agentdeck branch.</summary>
    public static async Task<string> CommitAsync(string worktree, string storage, string message, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var hooks = await Managed(worktree, storage, ct);
        if (paths.Count == 0) throw new InvalidOperationException("The workers did not change any files.");
        // Stage only what the sandbox wrote, never build output or files dropped by validation commands.
        await WithPathsAsync(paths, async list =>
        {
            await RunAsync(worktree, ["--literal-pathspecs", "add", "--intent-to-add", ..list], ct);
            await RunAsync(worktree, ["--literal-pathspecs", "-c", "core.hooksPath=" + hooks, "-c", "user.name=AgentDeck",
                "-c", "user.email=agentdeck@localhost", "commit", "--only", "--no-gpg-sign", "-m", message, ..list], ct);
        }, ct);
        return (await RunAsync(worktree, ["log", "-1", "--format=%h %s"], ct)).Trim();
    }

    /// <summary>The paths as a file Git reads: a run that touched hundreds of files does not fit on a Windows command line.</summary>
    private static async Task WithPathsAsync(IReadOnlyList<string> paths, Func<string[], Task> use, CancellationToken ct)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, string.Join('\0', paths), ct);
            await use(["--pathspec-from-file=" + file, "--pathspec-file-nul"]);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Whether a chat can go on in this copy: it is still there, belongs to this project, and holds everything the project's checkout has.</summary>
    internal static async Task<bool> ContinuesAsync(string project, string worktree, string storage, CancellationToken ct)
    {
        try
        {
            await Managed(worktree, storage, ct);
            var common = await RunAsync(project, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
            if (!string.Equals(common.Trim(), (await RunAsync(worktree, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct)).Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            await RunAsync(worktree, ["merge-base", "--is-ancestor", await HeadCommitAsync(project, ct), "HEAD"], ct);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>Removes a copy nobody needs: no uncommitted change, and no commit that is not already on one of the person's branches.</summary>
    internal static async Task RemoveUnusedAsync(string project, string worktree, string storage)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Managed(worktree, storage, timeout.Token);
            if ((await RunAsync(worktree, ["status", "--porcelain"], timeout.Token)).Trim().Length > 0) return;
            var own = "refs/heads/agentdeck/" + Path.GetFileName(Path.TrimEndingDirectorySeparator(worktree));
            if ((await RunAsync(worktree, ["for-each-ref", "--contains", "HEAD", "--format=%(refname)", "refs/heads"], timeout.Token))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(r => r == own)) return;
            await RemoveAsync(project, worktree, storage, timeout.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or OperationCanceledException) { }
    }

    private static readonly string[] BuildOutput = ["bin", "obj", "node_modules", "__pycache__"];

    /// <summary>The files a program with its own tools changed in a copy, relative to it. Commits it made itself are turned back into changes, so all of it is
    /// reviewed. New files in build output folders are left out, also when the project has no ignore rule for them.</summary>
    internal static async Task<string[]> CollectAsync(string worktree, string storage, string from, CancellationToken ct)
    {
        await Managed(worktree, storage, ct);
        await RunAsync(worktree, ["reset", "--mixed", "--quiet", from], ct); // also what it staged itself: a deletion it staged could not be kept by name
        var rows = (await RunAsync(worktree, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var kept = rows.Where(r => r.Length > 3 && !(r.StartsWith("??", StringComparison.Ordinal) && r[3..].Split('/').SkipLast(1).Any(d => BuildOutput.Contains(d, StringComparer.OrdinalIgnoreCase)))).ToArray();
        var added = kept.Where(r => r.StartsWith("??", StringComparison.Ordinal)).Select(r => r[3..]).ToArray();
        if (added.Length > 0) await WithPathsAsync(added, list => RunAsync(worktree, ["--literal-pathspecs", "add", "--intent-to-add", ..list], ct), ct); // so the review shows what is in new files
        return kept.Select(r => r[3..]).ToArray();
    }

    /// <param name="several">The branch may hold more than one reviewed commit: the person kept changes, went on in the same copy, and kept more.</param>
    internal static async Task<string> MergeReviewedMeshAsync(string root, string branch, string worktree, string storage,
        string baseCommit, string reviewedCommit, CancellationToken ct, bool several = false)
    {
        var hooks = await Managed(worktree, storage, ct);
        using var lease = await LocalLease.AcquireAsync(Path.Combine(storage, "git-worktree.lock"), ct);
        if (!ObjectId().IsMatch(baseCommit) || !ObjectId().IsMatch(reviewedCommit) ||
            await HeadCommitAsync(worktree, ct) != reviewedCommit)
            throw new InvalidOperationException("The review worktree has changed. Reopen it to review the current commit.");
        if (await CurrentBranchAsync(root, ct) != branch || await HeadCommitAsync(root, ct) != baseCommit)
            throw new InvalidOperationException("The target branch no longer points at the job's Git base.");
        var rootGit = (await RunAsync(root, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct)).Trim();
        var worktreeGit = (await RunAsync(worktree, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct)).Trim();
        if (!string.Equals(rootGit, worktreeGit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The review worktree belongs to a different Git project.");
        var parent = (await RunAsync(worktree, ["show", "-s", "--format=%P", reviewedCommit], ct)).Trim();
        if (several) await RunAsync(worktree, ["merge-base", "--is-ancestor", baseCommit, reviewedCommit], ct);
        else if (parent != baseCommit)
            throw new InvalidOperationException("The reviewed commit must be a direct child of the job's Git base.");
        if (!string.IsNullOrWhiteSpace(await RunAsync(root, ["status", "--porcelain"], ct)))
            throw new InvalidOperationException("Commit or stash your working changes before merging.");
        if (await CurrentBranchAsync(root, ct) != branch || await HeadCommitAsync(root, ct) != baseCommit)
            throw new InvalidOperationException("The target checkout changed. Review the branch and retry.");
        await RunAsync(root, ["-c", "core.hooksPath=" + hooks, "merge", "--ff-only", "--no-edit", reviewedCommit], ct);
        return reviewedCommit;
    }

    /// <summary>Applies one swarm task's commit on top of the integration worktree. A conflict is undone and reported, never left half-applied.
    /// A commit whose change is already there (a resumed run, after the person merged its first review) is not a conflict: it applies as an empty commit.</summary>
    internal static async Task CherryPickAsync(string worktree, string storage, string commit, CancellationToken ct)
    {
        var hooks = await Managed(worktree, storage, ct);
        if (!ObjectId().IsMatch(commit)) throw new InvalidOperationException("That is not a commit id.");
        try
        {
            await RunAsync(worktree, ["-c", "core.hooksPath=" + hooks, "-c", "user.name=AgentDeck", "-c", "user.email=agentdeck@localhost",
                "cherry-pick", "--no-gpg-sign", "--keep-redundant-commits", commit], ct);
        }
        catch (InvalidOperationException)
        {
            try { await RunAsync(worktree, ["cherry-pick", "--abort"], ct); } catch (InvalidOperationException) { }
            throw;
        }
    }

    /// <summary>Turns the integrated task commits back into staged changes on the base, so the normal review card keeps them as one commit.</summary>
    internal static async Task UnstageCommitsAsync(string worktree, string storage, string baseCommit, CancellationToken ct)
    {
        await Managed(worktree, storage, ct);
        if (!ObjectId().IsMatch(baseCommit)) throw new InvalidOperationException("That is not a commit id.");
        await RunAsync(worktree, ["reset", "--soft", baseCommit], ct);
    }

    /// <summary>Drops uncommitted worker changes. Only valid inside app-managed worktree storage.</summary>
    public static async Task DiscardAsync(string worktree, string storage, CancellationToken ct)
    {
        await Managed(worktree, storage, ct);
        await RunAsync(worktree, ["reset", "--hard", "--quiet", "HEAD"], ct);
        await RunAsync(worktree, ["clean", "-fd", "--quiet"], ct);
    }

    /// <summary>Deletes an app-managed worktree and its agentdeck branch. Only for trees whose work was exported, discarded or never kept.</summary>
    internal static async Task RemoveAsync(string project, string worktree, string storage, CancellationToken ct)
    {
        await Managed(worktree, storage, ct);
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree)));
        using var lease = await LocalLease.AcquireAsync(Path.Combine(storage, "git-worktree.lock"), ct);
        await RunAsync(project, ["worktree", "remove", "--force", worktree], ct);
        await RunAsync(project, ["branch", "-D", "--quiet", $"agentdeck/{id}"], ct);
    }

    /// <summary>Best-effort cleanup on a failure path: the original error matters more than a leftover folder.</summary>
    internal static async Task TryRemoveAsync(string project, string worktree, string storage)
    {
        try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); await RemoveAsync(project, worktree, storage, timeout.Token); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or OperationCanceledException) { }
    }

    private static async Task<string> Managed(string worktree, string storage, CancellationToken ct)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        var hooks = Path.Combine(storage, "disabled-hooks");
        if (!string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(Path.GetFullPath(storage)), StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(full) == "disabled-hooks" || !CapabilityRegistry.SafePath(full) || !Directory.Exists(full))
            throw new UnauthorizedAccessException("Only AgentDeck-managed worktrees can be committed or discarded here.");
        // A worktree whose .git file was removed would let Git walk up to an ancestor repository.
        var top = (await RunAsync(full, ["rev-parse", "--show-toplevel"], ct)).Trim();
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(top)), full, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The folder is not the root of its own Git worktree.");
        Directory.CreateDirectory(hooks);
        if (!CapabilityRegistry.SafePath(hooks) || Directory.EnumerateFileSystemEntries(hooks).Any())
            throw new UnauthorizedAccessException("The Git hooks override directory must be empty and use a direct path.");
        return hooks;
    }

    private static async Task VerifyRoot(string project, CancellationToken ct)
    {
        if (!Directory.Exists(project) || !CapabilityRegistry.SafePath(project))
            throw new UnauthorizedAccessException(!Directory.Exists(project) ? "The selected project folder no longer exists."
                : "This folder is reached through a link or a synced folder (OneDrive moves Desktop, Documents and Downloads this way), which Git workspace controls do not follow. Choose a folder outside it, such as C:\\Projects.");
        var root = (await RunAsync(project, ["rev-parse", "--show-toplevel"], ct)).Trim();
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"This folder is inside a Git repository whose top folder is {root}. Choose that folder to use Git workspace controls, or run git init here to make this one its own repository.");
    }

    private static async Task<string> RunAsync(string cwd, string[] args, CancellationToken ct)
    {
        using var process = new ProviderProcess("git", cwd, ["-c", "core.fsmonitor=false", "-c", "gc.auto=0", ..args]);
        var output = await process.ReadAllAsync(ct);
        if (await process.ExitAsync(ct) != 0)
            throw await process.FailureAsync("Git", ct);
        const int maximum = 150000;
        return TextSafety.Clean(output.Length <= maximum ? output : output[..maximum] + "\n[output truncated]");
    }

    [GeneratedRegex("^[a-f0-9]{40}([a-f0-9]{24})?$")]
    private static partial Regex ObjectId();
}
