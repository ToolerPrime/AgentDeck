using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record GitHubAccount(string Login, string Secret)
{
    public override string ToString() => Login;
}
internal sealed record GitHubRepo(string FullName, bool Private)
{
    public override string ToString() => FullName + (Private ? " (private)" : "");
}
internal sealed record GitHubLink(string Id, string Account, string Repo, string Folder)
{
    public string Url => "https://github.com/" + Repo + ".git";
    public override string ToString() => Repo + " · " + Account;
}
internal sealed record GitSyncState(string Branch, string[] Dirty, int Ahead, int Behind, bool Fetched)
{
    public string Summary => $"{Branch} · {Dirty.Length} changed files · " + (Fetched ? $"{Ahead} to push · {Behind} to pull" : "Fetch to compare with GitHub");
}
internal sealed record GitCommitReview(string Head, string[] Paths, string Diff, string Fingerprint);

internal static class GitHubSync
{
    private static readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    // ponytail: one Git operation at a time; use per-repository locks if parallel sync becomes necessary.
    private static readonly SemaphoreSlim gate = new(1);
    internal static async Task<JsonElement> Api(string token, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + path);
        request.Headers.UserAgent.ParseAdd("AgentDeck/0.6");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GitHub returned {(int)response.StatusCode}. Check this account's token, repository access and organization SSO authorization.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.Clone();
    }
    internal static async Task<GitHubAccount> Account(string token, CancellationToken ct)
    {
        token = token.Trim();
        if (token.Length < 10 || token.Any(char.IsWhiteSpace)) throw new InvalidOperationException("Enter a valid GitHub access token.");
        var user = await Api(token, "user", ct);
        return new(user.Str("login") ?? throw new InvalidOperationException("GitHub did not return an account name."), Connectors.Protect(token));
    }
    /// <summary>Every saved gh login that still works. The ones that do not are added to <paramref name="failed"/>; if none works, the last error is thrown.</summary>
    internal static async Task<GitHubAccount[]> Import(CancellationToken ct, List<string>? failed = null)
    {
        var status = await Cli(["auth", "status", "--json", "hosts"], ct);
        using var json = JsonDocument.Parse(status);
        var accounts = new List<GitHubAccount>();
        Exception? error = null;
        foreach (var node in json.RootElement.Get("hosts").Get("github.com").Items())
        {
            if (node.Str("login") is not { Length: > 0 } login) continue;
            // Read a named account without changing gh's active account. Never log this output.
            try { accounts.Add(await Account(await Cli(["auth", "token", "--hostname", "github.com", "--user", login], ct), ct)); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { error = ex; failed?.Add(login); }
        }
        if (accounts.Count == 0 && error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return accounts.DistinctBy(a => a.Login, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static async Task<string> Cli(string[] args, CancellationToken ct)
    {
        using var cli = new ProviderProcess("gh", Path.GetTempPath(), args, new Dictionary<string, string> { ["GH_PROMPT_DISABLED"] = "1", ["GH_TOKEN"] = "", ["GITHUB_TOKEN"] = "" });
        var text = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0) throw new InvalidOperationException("GitHub CLI could not read the saved login. Sign in with gh auth login or add a token here.");
        return text.Trim();
    }
    internal static async Task<GitHubRepo[]> Repos(GitHubAccount account, CancellationToken ct)
    {
        var repos = new List<GitHubRepo>();
        for (var page = 1; page <= 20; page++)
        {
            var result = await Api(Connectors.Unprotect(account.Secret), $"user/repos?per_page=100&page={page}&sort=updated&affiliation=owner,collaborator,organization_member", ct);
            var rows = result.Items().ToArray();
            repos.AddRange(rows.Where(r => !r.True("archived")).Select(r => new GitHubRepo(r.Str("full_name")!, r.True("private"))).Where(r => r.FullName is not null));
            if (rows.Length < 100) break;
        }
        return repos.DistinctBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    internal static bool Matches(string url, string repo) => Regex.IsMatch(repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z") && !repo.Split('/').Any(p => p is "." or "..") &&
        (url.Trim().Equals("https://github.com/" + repo + ".git", StringComparison.OrdinalIgnoreCase) || url.Trim().Equals("https://github.com/" + repo, StringComparison.OrdinalIgnoreCase) || url.Trim().Equals("git@github.com:" + repo + ".git", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> Git(string root, CancellationToken ct, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        using var cli = new ProviderProcess("git", root, ["--no-pager", "-c", "core.hooksPath=NUL", "-c", "credential.helper=", "-c", "http.followRedirects=false", .. args], env);
        var text = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0)
        {
            var error = await cli.Errors;
            if (env is not null && env.TryGetValue("GIT_CONFIG_VALUE_0", out var header)) error = error.Replace(header, "[redacted]").Replace(header["Authorization: Basic ".Length..], "[redacted]");
            error = TextSafety.Clean(error.Trim());
            throw new InvalidOperationException(error.Length > 0 ? error[..Math.Min(700, error.Length)] : "Git operation failed.");
        }
        return text.TrimEnd('\r', '\n');
    }
    private static Dictionary<string, string> Auth(GitHubAccount account) => new()
    {
        ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["GIT_CONFIG_COUNT"] = "1",
        ["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraHeader",
        ["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Login + ":" + Connectors.Unprotect(account.Secret)))
    };
    private static async Task Validate(GitHubLink link, CancellationToken ct)
    {
        if (!Matches(link.Url, link.Repo)) throw new InvalidOperationException("Invalid GitHub repository name.");
        if (!CapabilityRegistry.SafePath(link.Folder) || !Regex.IsMatch(link.Id, @"\A[A-Za-z0-9-]{1,64}\z")) throw new InvalidOperationException("Choose a direct repository folder and a valid connection.");
        var top = await Git(link.Folder, ct, null, "rev-parse", "--show-toplevel");
        if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(top)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(link.Folder)), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Choose the repository root folder, not a subfolder.");
        var remotes = (await Git(link.Folder, ct, null, "remote")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var matches = false;
        foreach (var remote in remotes)
        {
            var url = await Git(link.Folder, ct, null, "remote", "get-url", remote.Trim());
            matches |= Matches(url, link.Repo);
        }
        if (!matches) throw new InvalidOperationException("This folder's Git remote does not match the selected repository. Select the correct repository or clone a new copy.");
        if (!(await Git(link.Folder, ct, null, "ls-remote", "--get-url", link.Url)).Equals(link.Url, StringComparison.Ordinal)) throw new InvalidOperationException("A Git URL rewrite changes this connection. Remove the rewrite before syncing through AgentDeck.");
    }
    private static string Ref(GitHubLink link, string branch) => "refs/remotes/agentdeck/" + link.Id + "/" + branch;
    /// <summary>The checked-out branch's commit as GitHub last had it, from local records only.</summary>
    internal static async Task<(string Branch, string Commit)?> PushedCommit(GitHubLink link, CancellationToken ct)
    {
        if (!Directory.Exists(link.Folder)) return null;
        try
        {
            var branch = await Git(link.Folder, ct, null, "symbolic-ref", "--quiet", "--short", "HEAD");
            var found = new List<string>();
            foreach (var name in new[] { Ref(link, branch), "refs/remotes/origin/" + branch })
                try { found.Add(await Git(link.Folder, ct, null, "rev-parse", "--verify", "--quiet", name + "^{commit}")); }
                catch (InvalidOperationException) { }
            if (found.Count == 0) return null;
            // shortcut: newest by commit date, so a forced push back to an older commit is missed until the next fetch.
            var newest = found.Distinct().Count() == 1 ? found[0] : (await Git(link.Folder, ct, null, ["log", "--no-walk=sorted", "--format=%H", .. found])).Split('\n')[0].Trim();
            return (branch, newest);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return null; }
    }
    /// <summary>Git's push error, with the one refusal people cannot act on said plainly.</summary>
    internal static string PushRefusal(string error) => error.Contains("refusing to allow", StringComparison.Ordinal) && error.Contains("workflow", StringComparison.Ordinal)
        ? "GitHub refused the push because it changes a workflow file, and this sign-in is not allowed to change those. Push it with your own Git program, or use a token with Workflows write access. GitHub said: " + error
        : error;
    // owner/repo of a folder's github.com origin, or null when it is not a GitHub checkout.
    internal static async Task<string?> OriginRepo(string folder, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(folder, ".git")) && !File.Exists(Path.Combine(folder, ".git"))) return null;
        try
        {
            var url = (await Git(folder, ct, null, "remote", "get-url", "origin")).Trim();
            var match = Regex.Match(url, @"github\.com[:/]([^/\s]+/[^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (InvalidOperationException) { return null; }
    }
    internal static async Task<GitSyncState> State(GitHubLink link, CancellationToken ct)
    {
        await Validate(link, ct);
        var branch = await Git(link.Folder, ct, null, "symbolic-ref", "--quiet", "--short", "HEAD");
        await Git(link.Folder, ct, null, "check-ref-format", "--branch", branch);
        var dirty = GitChanges.ParseStatus(await Git(link.Folder, ct, null, "status", "--porcelain=v1", "-z", "-uall")).Select(f => f.Status + " " + f.Path).ToArray();
        try
        {
            var counts = (await Git(link.Folder, ct, null, "rev-list", "--left-right", "--count", "HEAD..." + Ref(link, branch))).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return new(branch, dirty, int.Parse(counts[0]), int.Parse(counts[1]), true);
        }
        catch (InvalidOperationException) { return new(branch, dirty, 0, 0, false); }
    }
    internal static async Task<GitSyncState> Sync(GitHubLink link, GitHubAccount account, string action, CancellationToken ct)
    {
        if (!account.Login.Equals(link.Account, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Select this repository's linked GitHub account.");
        await gate.WaitAsync(ct);
        try
        {
            var state = await State(link, ct);
            var env = Auth(account);
            if (action == "push")
            {
                if (state.Dirty.Length > 0) throw new InvalidOperationException("Local files have changes. Review and commit them first. Push publishes commits only.");
                try { await Git(link.Folder, ct, env, "-c", "protocol.allow=never", "-c", "protocol.https.allow=always", "push", "--", link.Url, "HEAD:refs/heads/" + state.Branch); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException(PushRefusal(ex.Message)); }
            }
            else if (action is not ("fetch" or "pull")) throw new InvalidOperationException("Choose fetch, pull or push.");
            await Git(link.Folder, ct, env, "-c", "protocol.allow=never", "-c", "protocol.https.allow=always", "fetch", "--no-tags", "--", link.Url, "+refs/heads/" + state.Branch + ":" + Ref(link, state.Branch));
            if (action == "pull")
                await FastForward(link.Folder, Ref(link, state.Branch), ct);
            return await State(link, ct);
        }
        finally { gate.Release(); }
    }
    internal static async Task FastForward(string folder, string reference, CancellationToken ct)
    {
        if ((await Git(folder, ct, null, "status", "--porcelain=v1", "-uall")).Length > 0) throw new InvalidOperationException("Pull paused: review and commit local changes first. Nothing was overwritten or stashed.");
        await Git(folder, ct, null, "merge", "--ff-only", "--no-edit", reference);
    }
    internal static async Task<GitCommitReview> Review(string folder, string[] selected, CancellationToken ct)
    {
        if (selected.Length is 0 or > 100) throw new InvalidOperationException("Choose between 1 and 100 changed files to review.");
        var snapshot = await GitChanges.ReadAsync(folder, false, ct);
        var chosen = snapshot.Files.Where(f => selected.Contains(f.Path, StringComparer.Ordinal)).ToArray();
        if (chosen.Length != selected.Length || chosen.Any(f => f.Status.Contains('U') || f.Status is "AA" or "DD")) throw new InvalidOperationException("Changed files or conflicts need a fresh review.");
        var paths = chosen.SelectMany(f => f.Previous is { } old ? new[] { f.Path, old } : [f.Path]).Distinct(StringComparer.Ordinal).ToArray();
        var fingerprints = new StringBuilder(); var diff = new StringBuilder();
        foreach (var path in paths)
        {
            var full = Path.GetFullPath(Path.Combine(folder, path));
            var relative = Path.GetRelativePath(folder, full);
            if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal) || relative.Contains(':') || !CapabilityRegistry.SafePath(full) ||
                relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || p.Contains("credential", StringComparison.OrdinalIgnoreCase) || p.Contains("secret", StringComparison.OrdinalIgnoreCase)) || new[] { ".pem", ".key", ".pfx", ".p12" }.Contains(Path.GetExtension(full).ToLowerInvariant()))
                throw new InvalidOperationException("Private configuration or indirect paths cannot be committed through AgentDeck. Review them in your Git client.");
            if (File.Exists(full) && new FileInfo(full).Length > 5_000_000) throw new InvalidOperationException("A selected file exceeds the 5 MB review limit. Commit it in your Git client.");
            byte[] bytes = File.Exists(full) ? await File.ReadAllBytesAsync(full, ct) : [];
            if (!bytes.Contains((byte)0) && Encoding.UTF8.GetString(bytes) is var contents && TextSafety.Clean(contents) != contents) throw new InvalidOperationException("A selected file appears to contain credentials. Remove them before committing.");
            fingerprints.Append(path).Append(':').Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))).Append(';');
        }
        foreach (var file in chosen)
        {
            var text = await GitChanges.DiffAsync(snapshot, file, ct);
            if (TextSafety.Clean(text) != text) throw new InvalidOperationException("The selected diff contains credentials. Review and remove them in your Git client.");
            diff.AppendLine(file.Path + " · " + file.Counts).AppendLine(text);
            if (diff.Length > 300_000) throw new InvalidOperationException("This selection is too large to review. Choose fewer files.");
        }
        string head;
        try { head = await Git(folder, ct, null, "rev-parse", "--verify", "HEAD"); }
        catch (InvalidOperationException) { head = "unborn"; }
        return new(head, paths, diff.ToString(), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(fingerprints + diff.ToString()))));
    }
    internal static async Task<string> Commit(string folder, string[] selected, GitCommitReview review, string message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 300 || TextSafety.Clean(message) != message) throw new InvalidOperationException("Enter a commit message under 300 characters without credentials.");
        await gate.WaitAsync(ct);
        try
        {
            var fresh = await Review(folder, selected, ct);
            if (fresh.Head != review.Head || fresh.Fingerprint != review.Fingerprint || !fresh.Paths.SequenceEqual(review.Paths)) throw new InvalidOperationException("Files changed after your review. Review again before committing.");
            // A path already staged as deleted (git rm, the old side of git mv) is in neither the index nor the folder, and
            // "git add" refuses it. "commit --only" below still picks it up.
            var addable = fresh.Paths.Where(p => File.Exists(Path.Combine(folder, p)) || Directory.Exists(Path.Combine(folder, p))).ToArray();
            if (addable.Length > 0) await Git(folder, ct, null, ["--literal-pathspecs", "add", "--", .. addable]);
            await Git(folder, ct, null, ["--literal-pathspecs", "commit", "--only", "-m", message.Trim(), "--", .. fresh.Paths]);
            return await Git(folder, ct, null, "rev-parse", "--short", "HEAD");
        }
        finally { gate.Release(); }
    }
    internal static async Task Clone(GitHubLink link, GitHubAccount account, CancellationToken ct)
    {
        if (!Matches(link.Url, link.Repo) || !account.Login.Equals(link.Account, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid GitHub connection.");
        var full = Path.GetFullPath(link.Folder);
        if (Directory.Exists(full) || File.Exists(full)) throw new InvalidOperationException("Choose a new folder name for the clone. Existing folders are preserved.");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!(await Git(Path.GetDirectoryName(full)!, ct, null, "ls-remote", "--get-url", link.Url)).Equals(link.Url, StringComparison.Ordinal)) throw new InvalidOperationException("A Git URL rewrite changes this connection.");
        await Git(Path.GetDirectoryName(full)!, ct, Auth(account), "-c", "protocol.allow=never", "-c", "protocol.https.allow=always", "clone", "--", link.Url, full);
    }
}
