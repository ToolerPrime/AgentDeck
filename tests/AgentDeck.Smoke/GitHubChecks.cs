using AgentDeck;
using System.IO;

internal static class GitHubChecks
{
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    internal static async Task Git(string folder, params string[] args)
    {
        using var process = new ProviderProcess("git", folder, args); await process.ReadAllAsync(CancellationToken.None);
        if (await process.ExitAsync(CancellationToken.None) != 0) throw await process.FailureAsync("GitHub fixture", CancellationToken.None);
    }
    private static async Task Denied(Func<Task> run, string text)
    {
        try { await run(); } catch (InvalidOperationException) { Check(true, text); return; }
        throw new InvalidOperationException(text);
    }
    internal static async Task RunAsync()
    {
        var ct = CancellationToken.None;
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-github", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        await Git(folder, "init", "-b", "main"); await Git(folder, "config", "user.name", "AgentDeck Fixture"); await Git(folder, "config", "user.email", "fixture@example.invalid"); await Git(folder, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "initial\n"); await Git(folder, "add", "notes.md"); await Git(folder, "commit", "-m", "fixture");
        await Git(folder, "remote", "add", "origin", "https://github.com/example/fixture.git");
        var link = new GitHubLink("fixture", "account-one", "example/fixture", folder);
        var state = await GitHubSync.State(link, ct);
        Check(state.Branch == "main" && state.Dirty.Length == 0 && !state.Fetched, "GitHub repository state is readable without contacting GitHub or changing the active account");
        Check(GitHubSync.Matches("git@github.com:example/fixture.git", link.Repo) && !GitHubSync.Matches("https://github.com.evil.invalid/example/fixture.git", link.Repo) && !GitHubSync.Matches("https://user:password@github.com/example/fixture.git", link.Repo), "GitHub repository matching rejects lookalike hosts and credential URLs");
        await Denied(() => GitHubSync.State(link with { Repo = "example/wrong" }, ct), "A checkout cannot be bound to a different GitHub repository");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "review this\n");
        Check((await GitHubSync.State(link, ct)).Dirty.Single().StartsWith(" M ", StringComparison.Ordinal), "GitHub status preserves the leading index/worktree columns");
        var review = await GitHubSync.Review(folder, ["notes.md"], ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "changed after review\n");
        await Denied(() => GitHubSync.Commit(folder, ["notes.md"], review, "reviewed", ct), "A stale file review cannot create a commit");
        await File.WriteAllTextAsync(Path.Combine(folder, "other.md"), "unrelated staged file\n"); await Git(folder, "add", "other.md");
        review = await GitHubSync.Review(folder, ["notes.md"], ct);
        var commit = await GitHubSync.Commit(folder, ["notes.md"], review, "reviewed selection", ct);
        var snapshot = await GitChanges.ReadAsync(folder, false, ct);
        Check(commit.Length >= 7 && snapshot.Files is [{ Path: "other.md", Status: "A " }], "Committing reviewed files leaves unrelated staged changes out of the commit");
        await File.WriteAllTextAsync(Path.Combine(folder, ".env"), "test=private\n");
        await Denied(() => GitHubSync.Review(folder, [".env"], ct), "GitHub commit review blocks private environment files");
        await File.WriteAllTextAsync(Path.Combine(folder, "leaked.md"), "password=example-secret-value\n");
        await Denied(() => GitHubSync.Review(folder, ["leaked.md"], ct), "GitHub commit review rejects credentials before staging");
        await Denied(() => GitHubSync.Sync(link, new GitHubAccount("account-two", "not-a-token"), "fetch", ct), "Sync rejects an account mismatch before reading credentials or using the network");
        await Denied(() => GitHubSync.Sync(link, new GitHubAccount("account-one", Connectors.Protect("disposable-fixture-value")), "push", ct), "Push stops on uncommitted changes before contacting GitHub");
        await Denied(() => GitHubSync.FastForward(folder, "HEAD", ct), "Pull preserves dirty work without stashing or overwriting");
        // Separate clean history fixture for true fast-forward and divergence behavior.
        var clean = Path.Combine(folder, "clean"); Directory.CreateDirectory(clean);
        await Git(clean, "init", "-b", "main"); await Git(clean, "config", "user.name", "Fixture"); await Git(clean, "config", "user.email", "fixture@example.invalid"); await Git(clean, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(clean, "base.md"), "base\n"); await Git(clean, "add", "."); await Git(clean, "commit", "-m", "base");
        await Git(clean, "checkout", "-b", "incoming"); await File.WriteAllTextAsync(Path.Combine(clean, "remote.md"), "incoming\n"); await Git(clean, "add", "."); await Git(clean, "commit", "-m", "incoming"); await Git(clean, "checkout", "main");
        await GitHubSync.FastForward(clean, "incoming", ct);
        Check(File.Exists(Path.Combine(clean, "remote.md")), "A clean repository accepts a real fast-forward update");
        await Git(clean, "checkout", "incoming"); await File.WriteAllTextAsync(Path.Combine(clean, "incoming-two.md"), "incoming two\n"); await Git(clean, "add", "."); await Git(clean, "commit", "-m", "incoming two"); await Git(clean, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(clean, "local.md"), "local\n"); await Git(clean, "add", "."); await Git(clean, "commit", "-m", "local");
        await Denied(() => GitHubSync.FastForward(clean, "incoming", ct), "Diverged history cannot be auto-merged or force-pulled");
        Check(File.Exists(Path.Combine(clean, "local.md")) && !File.Exists(Path.Combine(clean, "incoming-two.md")), "A rejected pull preserves the local branch and files");
        Check(TaskNeeds.Analyze("push my commits to GitHub", null, false).GitHub && WorkspaceSession.Names(TaskNeeds.Analyze("git status", null, false), folder).Contains("github_status"), "GitHub chat requests receive actual scoped sync tools");
        var agentFolder = Path.Combine(folder, "agent"); var baseline = AgentKit.Seed(agentFolder); var first = baseline[0]; await File.AppendAllTextAsync(first, "\nOwner customization\n"); AgentKit.Seed(agentFolder);
        Check(baseline.Length == 4 && File.ReadAllText(first).Contains("Owner customization"), "Baseline skill provisioning preserves owner edits");
        Check(AgentKit.NameFrom("Be Searchlight, my SEO and AEO agent") == "Searchlight", "Conversational setup recognizes the requested agent name");
        var markdown = Path.Combine(folder, "role.md"); await File.WriteAllTextAsync(markdown, "Use evidence and cite primary sources.\n");
        var imported = AgentKit.Import(agentFolder, markdown, true);
        Check(File.Exists(imported) && CapabilityRegistry.ReadSkill(imported, "Fixture")?.Portable == true, "Markdown agent import creates an actual usable portable skill");
    }
}
