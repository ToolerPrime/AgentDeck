using System.IO;

namespace AgentDeck;

internal sealed record ChangedFile(string Path, string? Previous, string Status, int Added, int Removed, bool Binary = false)
{
    public string Counts => Binary ? "Binary" : $"+{Added:N0} −{Removed:N0}";
}
internal sealed record ChangeSnapshot(string Root, string Branch, string? Upstream, string? Base, ChangedFile[] Files)
{
    public string Summary => $"{Files.Length} files · +{Files.Sum(f => f.Added):N0} −{Files.Sum(f => f.Removed):N0}";
}

internal static class GitChanges
{
    private static async Task<(int Exit, string Text)> Run(string root, CancellationToken ct, params string[] args)
    {
        using var cli = new ProviderProcess("git", root, ["--no-pager", "--no-optional-locks", "--literal-pathspecs", .. args]);
        var text = await cli.ReadAllAsync(ct);
        var exit = await cli.ExitAsync(ct);
        return (exit, exit == 0 ? text : await cli.Errors);
    }
    private static async Task<string> Required(string root, CancellationToken ct, params string[] args)
    {
        var result = await Run(root, ct, args);
        if (result.Exit != 0) throw new InvalidOperationException(TextSafety.Clean(result.Text.Trim()));
        return result.Text;
    }

    internal static async Task<ChangeSnapshot> ReadAsync(string root, bool upstream, CancellationToken ct, string? against = null)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath((await Required(root, ct, "rev-parse", "--show-toplevel")).Trim()));
        var branchResult = await Run(top, ct, "symbolic-ref", "--quiet", "--short", "HEAD");
        var branch = branchResult.Exit == 0 ? branchResult.Text.Trim() : "Detached " + (await Required(top, ct, "rev-parse", "--short", "HEAD")).Trim();
        var remote = await Run(top, ct, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        var tracking = remote.Exit == 0 ? remote.Text.Trim() : null;
        var head = await Run(top, ct, "rev-parse", "--verify", "HEAD");
        string? baseline = head.Exit == 0 ? "HEAD" : null;
        if (against is not null) baseline = (await Required(top, ct, "merge-base", "HEAD", against)).Trim(); // the agent's copy against the project's commit
        else if (upstream)
        {
            if (tracking is null) throw new InvalidOperationException("No upstream branch is configured. Choose Working changes.");
            baseline = (await Required(top, ct, "merge-base", "HEAD", "@{u}")).Trim();
        }
        var status = ParseStatus(await Required(top, ct, "status", "--porcelain=v1", "-z", "-uall"));
        var stats = new Dictionary<string, (int Add, int Remove, bool Binary)>(StringComparer.Ordinal);
        if (baseline is not null)
        {
            var raw = await Required(top, ct, "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--numstat", "-z", baseline, "--");
            foreach (var item in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split('\t', 3);
                if (parts.Length == 3) stats[parts[2]] = (int.TryParse(parts[0], out var add) ? add : 0, int.TryParse(parts[1], out var remove) ? remove : 0, parts[0] == "-");
            }
        }
        if (upstream || against is not null)
        {
            var names = (await Required(top, ct, "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-status", "-z", baseline!, "--")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            status = Enumerable.Range(0, names.Length / 2).Select(i => new ChangedFile(names[i * 2 + 1], null, names[i * 2], 0, 0)).Concat(status.Where(f => f.Status == "??")).ToArray();
        }
        var files = status.Take(1000).Select(file =>
        {
            if (baseline is null || file.Status == "??")
            {
                var preview = NewFile(top, file.Path);
                return file with { Added = preview.Lines, Binary = preview.Binary };
            }
            var count = stats.GetValueOrDefault(file.Path);
            if (file.Previous is { } previous)
            {
                var before = stats.GetValueOrDefault(previous);
                count = (count.Add + before.Add, count.Remove + before.Remove, count.Binary || before.Binary);
            }
            return file with { Added = count.Add, Removed = count.Remove, Binary = count.Binary };
        }).ToArray();
        return new(top, branch, tracking, baseline, files);
    }

    internal static ChangedFile[] ParseStatus(string text)
    {
        var result = new List<ChangedFile>();
        var items = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item.Length < 4) continue;
            var state = item[..2];
            var previous = (state.Contains('R') || state.Contains('C')) && i + 1 < items.Length ? items[++i] : null;
            result.Add(new(item[3..], previous, state, 0, 0));
        }
        return result.ToArray();
    }

    private static (string Text, int Lines, bool Binary) NewFile(string root, string path)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path));
        if (!full.StartsWith(root.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("File is outside the repository.");
        if (!File.Exists(full)) return ("File is no longer present.", 0, false);
        if (new FileInfo(full).Length > 1_000_000) return ("File exceeds the 1 MB preview limit.", 0, true);
        var text = File.ReadAllText(full);
        if (text.Contains('\0')) return ("Binary file. Open it in its native viewer.", 0, true);
        return (text, text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1), false);
    }

    internal static async Task<string> DiffAsync(ChangeSnapshot snapshot, ChangedFile file, CancellationToken ct, int context = 100000)
    {
        if (snapshot.Base is null || file.Status == "??")
        {
            var preview = NewFile(snapshot.Root, file.Path);
            return preview.Binary ? preview.Text : "--- /dev/null\n+++ " + file.Path + "\n@@ -0,0 +1," + preview.Lines + " @@\n" + string.Join('\n', preview.Text.TrimEnd('\n').Split('\n').Select(line => "+" + line));
        }
        return await Required(snapshot.Root, ct, ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--unified=" + context, snapshot.Base, "--", .. (file.Previous is { } previous ? new[] { previous, file.Path } : [file.Path])]);
    }
}
