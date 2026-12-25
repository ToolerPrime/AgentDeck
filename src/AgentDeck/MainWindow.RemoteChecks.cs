using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

public partial class MainWindow
{
    private sealed class CheckWatch
    {
        public CheckRead? Read;
        public string? Commit, Problem;
        public DateTimeOffset Since, Fetched, NotBefore;
        public CancellationTokenSource Wake = new();
        public bool Running, Fixing;
    }

    private readonly Dictionary<string, CheckWatch> checkWatches = [];
    // No handler in the test host, so no suite can reach GitHub by accident; checks set a fake one.
    internal HttpMessageHandler? RemoteHandler = Application.Current is App { IsTestHost: true } ? null : new HttpClientHandler { AllowAutoRedirect = false };
    internal Func<string, CancellationToken, Task<GitHubAccount?>> RenewGitAccount = async (login, ct) =>
        (await GitHubSync.Import(ct)).FirstOrDefault(a => a.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
    private RemoteChecks? remoteChecks;

    private CheckMemory ChecksMemory(string link) => store.Load("github-checks:" + link, new CheckMemory());
    private void SaveChecksMemory(string link, CheckMemory memory) => store.Save("github-checks:" + link, memory);
    internal static bool PushNeedsCard(string action, string permission, bool afterFix) => action != "fetch" && (permission != "Full" || afterFix);

    /// <summary>What the checks say for a chat's pushed commit, when they have been read.</summary>
    internal CheckReport? ChecksFor(string chatId) =>
        projects.FirstOrDefault(p => p.Id == chatId)?.Repository is { } id && checkWatches.TryGetValue(id, out var watch) ? watch.Read?.Report : null;

    /// <summary>Runs one read with the link's account, renewing an expired sign-in once.</summary>
    private async Task<T> WithToken<T>(GitHubLink link, Func<RemoteChecks, string, Task<T>> read)
    {
        var account = GitAccounts.FirstOrDefault(a => a.Login == link.Account) ?? throw new GitHubSignInExpired();
        var checks = remoteChecks ??= new(RemoteHandler!);
        try { return await read(checks, Connectors.Unprotect(account.Secret)); }
        // Only a GitHub CLI sign-in is renewed: a pasted token was limited on purpose, and the CLI's login may reach far more.
        catch (GitHubSignInExpired) when (Connectors.Unprotect(account.Secret).StartsWith("gho_", StringComparison.Ordinal))
        {
            GitHubAccount? fresh = null;
            try { fresh = await RenewGitAccount(link.Account, CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException) { }
            if (fresh is null) throw new GitHubSignInExpired();
            SaveGitAccount(fresh);
            return await read(checks, Connectors.Unprotect(fresh.Secret));
        }
    }

    /// <summary>Watches a linked repository's pushed commit until its checks finish. A second call wakes the watch, for example after a push.</summary>
    internal async Task WatchChecksAsync(GitHubLink? link)
    {
        if (link is null || RemoteHandler is null || settings.GoingDark || GitAccounts.All(a => a.Login != link.Account)) return;
        if (!checkWatches.TryGetValue(link.Id, out var watch)) checkWatches[link.Id] = watch = new();
        if (watch.Running) { watch.Wake.Cancel(); return; }
        watch.Running = true;
        var failures = 0;
        try
        {
            while (!settings.GoingDark && !Dispatcher.HasShutdownStarted && GitLinks.Contains(link))
            {
                watch.Wake = new();
                if (await GitHubSync.PushedCommit(link, CancellationToken.None) is not var (branch, commit)) { watch.Read = null; break; }
                if (commit != watch.Commit) { (watch.Commit, watch.Read, watch.Since, failures) = (commit, null, DateTimeOffset.UtcNow, 0); RefreshOverview(); }
                else if (watch.Read is { Done: true } && DateTimeOffset.UtcNow - watch.Fetched < TimeSpan.FromMinutes(2)) break;
                if (watch.NotBefore <= DateTimeOffset.UtcNow)
                {
                    try
                    {
                        var read = await WithToken(link, (checks, token) => checks.Read(token, link.Repo, branch, commit, CancellationToken.None));
                        (watch.Read, watch.Problem, watch.Fetched, failures) = (read, null, DateTimeOffset.UtcNow, 0);
                        Judged(link, read);
                    }
                    catch (GitHubSignInExpired) { watch.Problem = "Sign in to GitHub again to see checks"; RefreshOverview(); break; }
                    catch (GitHubRateLimited limited) { watch.NotBefore = DateTimeOffset.UtcNow + limited.Wait; }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException) { failures++; }
                    RefreshOverview();
                }
                if (RemoteChecks.NextPoll(DateTimeOffset.UtcNow - watch.Since, watch.Read, watch.NotBefore - DateTimeOffset.UtcNow, failures) is not { } wait) break;
                try { await Task.Delay(wait, watch.Wake.Token); } catch (OperationCanceledException) { }
            }
        }
        catch (InvalidOperationException ex) { Log("Watching GitHub checks stopped: " + ex.Message); }
        finally { watch.Running = false; }
    }

    internal void Judged(GitHubLink link, CheckRead read)
    {
        var report = read.Report;
        var memory = ChecksMemory(link.Id);
        // Once every check has finished, one that is not failing starts again with two tries.
        if (read.Done && report.State is CheckState.Passed or CheckState.Failed)
        {
            var tries = memory.Tries?.Where(t => !t.Key.StartsWith(report.Branch + "\n", StringComparison.Ordinal) || report.Failed.Contains(t.Key[(report.Branch.Length + 1)..])).ToDictionary();
            var from = report.State == CheckState.Passed && memory.FixFrom != report.Commit ? null : memory.FixFrom;
            if (tries?.Count != memory.Tries?.Count || from != memory.FixFrom) SaveChecksMemory(link.Id, memory = memory with { Tries = tries, FixFrom = from });
        }
        if (report.State == CheckState.Failed && memory.Notified?.Contains(report.Commit) != true)
        {
            SaveChecksMemory(link.Id, memory with { Notified = [.. (memory.Notified ?? []).TakeLast(19), report.Commit] });
            Notify(NotifyEvent.Notification, $"A GitHub check failed in {link.Repo}: {report.Failed[0]}");
            // Put up once per commit, so a card the person opened stays in Done.
            if (ChatUsing(link) is { } chat)
                board.Set("checks:" + link.Id, new BoardItem(BoardColumn.NeedsYou, link.Repo, "GitHub check failed: " + string.Join(", ", report.Failed), ChatId: chat, Tool: "Activity"));
        }
        else if (report.State != CheckState.Failed) board.Set("checks:" + link.Id, null); // a newer result takes the card down
    }

    /// <summary>The chat a repository's card opens: the open one, else the one used last. Never a hidden or archived one.</summary>
    private string? ChatUsing(GitHubLink link) => projects.Where(p => p.Repository == link.Id && !p.Hidden && !p.Archived)
        .MaxBy(p => p.Id == project?.Id ? DateTimeOffset.MaxValue : runs.Where(r => r.Project == p.Id).Select(r => r.Updated).DefaultIfEmpty().Max())?.Id;

    private void AddCheckRows(Panel body)
    {
        if (ChatRepository is not { } link || settings.GoingDark || !checkWatches.TryGetValue(link.Id, out var watch)) return;
        const string glyph = "\uE9D5";
        if (watch.Problem is { } problem) { body.Children.Add(Line(glyph, problem, null, () => ShowGitHub(this, new RoutedEventArgs()))); return; }
        if (watch.Read is not { Report: var report } read || report.State == CheckState.None && report.Note is null) return;
        var tries = read.Items.FirstOrDefault(f => f.JobId is not null) is { } first ? ChecksMemory(link.Id).Tries?.GetValueOrDefault(report.Branch + "\n" + first.Name) ?? 0 : 0;
        var title = report.State switch
        {
            CheckState.Running => "Checks are running",
            CheckState.Passed => "Checks passed",
            CheckState.Failed => "Failed: " + string.Join(", ", report.Failed),
            _ => "Checks not confirmed",
        };
        var detail = report.State == CheckState.Failed && tries >= RemoteChecks.MaxTries ? "Tried twice. Open it on GitHub to look." : report.Note;
        var row = Line(glyph, title, detail);
        row.ToolTip = report.Note is null ? title : title + "\n" + report.Note;
        body.Children.Add(row);
        if (report.State != CheckState.Failed) return;
        var buttons = new WrapPanel { Margin = new Thickness(30, 0, 0, 4) };
        void Add(string label, Action click)
        {
            var button = new Button { Content = label, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => click();
            buttons.Children.Add(button);
        }
        if (read.Items.Any(f => f.JobId is not null) && tries < RemoteChecks.MaxTries && !watch.Fixing) Add("Fix it", () => _ = FixCheckAsync(link));
        var url = read.Items.Select(f => f.Url).FirstOrDefault(u => u is not null) ?? $"https://github.com/{link.Repo}/commit/{report.Commit}/checks";
        Add("Open on GitHub", () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }));
        body.Children.Add(buttons);
    }

    /// <summary>Only ever from the Fix it button: attaches the failed log and sends one Build message to this chat.</summary>
    internal async Task FixCheckAsync(GitHubLink link)
    {
        if (settings.GoingDark || RemoteHandler is null || project is not { } chat || chat.Repository != link.Id) return;
        if (!checkWatches.TryGetValue(link.Id, out var watch) || watch.Fixing || watch.Read is not { Report.State: CheckState.Failed } read) return;
        if (read.Items.FirstOrDefault(f => f.JobId is not null) is not { } item) return;
        var (branch, commit) = (read.Report.Branch, read.Report.Commit);
        var key = branch + "\n" + item.Name;
        if ((ChecksMemory(link.Id).Tries?.GetValueOrDefault(key) ?? 0) >= RemoteChecks.MaxTries) return;
        watch.Fixing = true; // until its run ends, or it is dropped
        var queued = false;
        RefreshOverview();
        try
        {
            ComposerStatus.Text = "Getting the failed check's log from GitHub.";
            var log = await WithToken(link, (checks, token) => checks.Log(token, link.Repo, item.JobId!.Value, CancellationToken.None));
            if (log is null) { ComposerStatus.Text = "GitHub has no log this account can read for that check. Use Open on GitHub."; return; }
            // A newer push makes this result old. Asked now, and again when the message leaves the queue.
            async Task<bool> Current()
            {
                if (await GitHubSync.PushedCommit(link, CancellationToken.None) is var (_, now) && now == commit) return true;
                ComposerStatus.Text = "A newer commit was pushed, so Fix it was not sent. Wait for its checks.";
                _ = WatchChecksAsync(link);
                return false;
            }
            if (!await Current()) return;
            var secrets = Vault.Secrets(store).ToList();
            if (GitAccounts.FirstOrDefault(a => a.Login == link.Account) is { } account) secrets.Add(Connectors.Unprotect(account.Secret));
            var folder = Directory.CreateDirectory(Path.Combine(data, "attachments")).FullName;
            var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".log");
            await File.WriteAllTextAsync(path, RemoteChecks.LogFile(link.Repo, commit, item.Name, log, secrets));
            var before = ChecksMemory(link.Id).FixFrom;
            var started = false;
            ComposerStatus.Text = "";
            queued = true;
            SendToChat(chat.Id, RemoteChecks.FixMessage, [new Attachment("failed-check.log", path, new FileInfo(path).Length, 0, 0)], new ButtonSend("Build",
                Wanted: async () =>
                {
                    if (!await Current()) return false;
                    SaveChecksMemory(link.Id, ChecksMemory(link.Id) with { FixFrom = commit }); // before the run, so none of its pushes goes unasked
                    return true;
                },
                Started: () =>
                {
                    // A try counts once the message is in the chat: a declined or stopped send is not one.
                    started = true;
                    var memory = ChecksMemory(link.Id);
                    var tries = memory.Tries ?? [];
                    tries[key] = tries.GetValueOrDefault(key) + 1;
                    SaveChecksMemory(link.Id, memory with { Tries = tries });
                },
                Ended: () =>
                {
                    if (!started) SaveChecksMemory(link.Id, ChecksMemory(link.Id) with { FixFrom = before });
                    watch.Fixing = false;
                    RefreshOverview();
                }));
        }
        catch (GitHubSignInExpired) { ComposerStatus.Text = "Sign in to GitHub again, then press Fix it."; }
        catch (GitHubRateLimited) { ComposerStatus.Text = "GitHub asks to wait before the next request. Try Fix it again later."; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { ComposerStatus.Text = "Could not get the log from GitHub. Check your connection and try again."; }
        finally { if (!queued) { watch.Fixing = false; RefreshOverview(); } }
    }
}
