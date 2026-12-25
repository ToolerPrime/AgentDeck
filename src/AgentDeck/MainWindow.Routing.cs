using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

// Adaptive routing: the built-in download route, the per-PC track record, and the inspector that explains each decision.
public partial class MainWindow
{
    private RouteTrace? routeTrace;

    private void InitializeRouting()
    {
        ModelLessons.Folder = () => Library;
        try { RouteStats.Current = new(store.Journal<RouteOutcome>("route-outcome", 2000)); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException) { RouteStats.Current = new([]); }
        RouteStats.Current.Policy = SavedPolicy(RoutePolicy.StoreKey) ?? RoutePolicy.Default;
        // One row per tool call (name, decision, result flag, duration), never its arguments or output. Written on the UI thread like the rest of the store.
        ToolAudit.Sink = item => Dispatcher.BeginInvoke(() => { try { store.Append("tool-audit", item); } catch (InvalidOperationException) { } });
        var (active, history) = (RouteStats.Current.Policy, RouteStats.Current.Items.ToArray());
        _ = Task.Run(() => PolicyGate.Evaluate(active, history, DateTimeOffset.Now))
            .ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.InvokeAsync(() => Judge(active, t.Result)); }, TaskScheduler.Default);
        foreach (var chat in store.Load(LocalOnlyKey, Array.Empty<string>())) localOnlyChats.Add(chat); // chats kept on local models stay so after a restart
        LocalInference.ExtraFolders = store.Load("model-folders", Array.Empty<string>());
        LocalServers.Urls = settings.LocalServers ?? [];
        ComposerStatus.Cursor = Cursors.Hand;
        ComposerStatus.ToolTip = "Click to see why this route was chosen";
        ComposerStatus.MouseLeftButtonUp += (_, _) => ShowRouting();
    }

    internal RoutePolicy? SavedPolicy(string key)
    {
        try { return store.Load<RoutePolicy?>(key, null); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Records what the gate decided and promotes only a candidate that beat the active policy on held-out results.</summary>
    private void Judge(RoutePolicy active, PolicyGate.Verdict verdict)
    {
        if (!verdict.Promote && verdict.Candidate.Same(active) || !RouteStats.Current.Policy.Same(active)) return; // nothing new, or rolled back meanwhile
        try
        {
            store.Append(RoutePolicy.GateJournal, verdict);
            if (!verdict.Promote) return;
            store.Save(RoutePolicy.PreviousKey, active);
            store.Save(RoutePolicy.StoreKey, verdict.Candidate);
            RouteStats.Current.Policy = verdict.Candidate;
        }
        catch (InvalidOperationException) { } // a busy database leaves the active policy as it was
    }

    private void RecordOutcome(string executor, string capability, bool completed, bool verified, FailureKind failure, double seconds, int? tokens, string? work = null)
    {
        var outcome = new RouteOutcome(DateTimeOffset.Now, executor, capability, completed, verified, failure, seconds, tokens, work);
        RouteStats.Current.Add(outcome);
        try { store.Append("route-outcome", outcome); }
        catch (InvalidOperationException) { } // the record is a nicety; a busy database must not fail the run
    }

    /// <summary>A direct link needs no model. True when the request is finished here (saved, or a blocker reported);
    /// false when the link turned out to be a web page, so an agent with a browser should find the real file.</summary>
    private async Task<bool> TryNativeDownloadAsync(string prompt, Uri url)
    {
        var folder = NativeTools.DownloadFolder(project!.Root);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromHours(3));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var owner = project!;
        BeginRun(owner, entries, cancellation, true);
        ProjectsList.IsEnabled = false;
        ThinkingLabel.Text = "Downloading";
        routeLine = "AgentDeck built-in download · no model needed";
        ComposerStatus.Text = routeLine;
        routeTrace!.Skip("Models not needed: a direct link is fetched by AgentDeck itself");
        routeTrace.Ok("Built-in download selected · saving to " + folder);
        string? reply = null;
        var status = "Failed";
        try
        {
            // The same gate as the download tool: read-only agents are refused and the card is shown. ChatMode turns Full into Ask for a task
            // without edits, so the agent's download tool asks here too.
            if (await ApproveAsync($"Download from {url.Host}?", $"{Path.GetFileName(url.LocalPath)} to {folder}. It is saved only, never opened or run.", true, ActiveAgent, phone: true, shown: NativeTools.DownloadCard(url, null, folder)) is { Ok: false } no)
            {
                routeTrace.Fail("Download not approved: " + no.Why);
                routeTrace.Finish("NOT COMPLETED: " + RouteFailure.Label(FailureKind.PermissionDenied));
                status = "Not approved";
                reply = "Nothing was downloaded. " + TextSafety.Clean(no.Why.Replace("Error: ", "", StringComparison.Ordinal));
                return true;
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var saved = await NativeTools.DownloadAsync(url, folder, line => Dispatcher.InvokeAsync(() => ExecutionStatus.Text = line), cancellation.Token);
                    routeTrace.Ok("File downloaded: " + Path.GetFileName(saved.Path) + " · " + NativeTools.Size(saved.Bytes));
                    routeTrace.Ok("Verified: transfer complete, real file content, SHA-256 recorded");
                    RecordOutcome(RouteStats.Native, "download", true, true, FailureKind.None, clock.Elapsed.TotalSeconds, 0);
                    routeTrace.Finish("COMPLETED and verified", 0);
                    status = "Completed";
                    reply = saved.Describe() + "\n\nAgentDeck downloaded this itself, so no model tokens were used.";
                    return true;
                }
                catch (Exception ex) when (ex is DownloadVerificationException or HttpRequestException or IOException or InvalidOperationException)
                {
                    var kind = RouteFailure.Classify(ex);
                    routeTrace.Fail($"Built-in download failed ({RouteFailure.Label(kind)}): {ex.Message}");
                    if (RouteFailure.Next(kind, attempt) == NextStep.RetrySame && ex is not DownloadVerificationException)
                    {
                        routeTrace.Ok("Retrying once after a short wait");
                        await Task.Delay(2000, cancellation.Token);
                        continue;
                    }
                    RecordOutcome(RouteStats.Native, "download", false, false, kind, clock.Elapsed.TotalSeconds, 0);
                    if (ex is DownloadVerificationException && ex.Message.Contains("web page", StringComparison.Ordinal))
                    {
                        routeTrace.Ok("Handing over to an agent with a browser to find the real file link");
                        return false;
                    }
                    routeTrace.Finish("NOT COMPLETED: " + RouteFailure.Label(kind));
                    reply = "The download did not complete, and nothing was kept.\n\n" + TextSafety.Clean(ex.Message);
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            routeTrace.Finish("CANCELLED");
            status = "Stopped";
            reply = "The download was cancelled. A partly downloaded file is not kept.";
            return true;
        }
        finally
        {
            if (reply is not null) // otherwise an agent takes over and saves its own run
            {
                try
                {
                    UpdateRun(new RunRecord(Guid.NewGuid().ToString("N"), owner.Id, prompt[..Math.Min(180, prompt.Length)], status, DateTimeOffset.Now));
                    MarkUnread(owner.Id, null);
                }
                catch (InvalidOperationException ex) { Log(ShortError(ex)); } // a failed save must not keep the run open or lose the reply
            }
            EndRun(owner.Id);
            ProjectsList.IsEnabled = !ChatListLocked;
            if (reply is not null)
            {
                AddEntry(new Entry("You", prompt, []));
                Prompt.Clear();
                AddEntry(new Entry("AgentDeck", reply, []));
                ExecutionStatus.Text = routeTrace.Result ?? "";
                Log(routeLine + " · " + routeTrace.Result);
                RefreshSidebar();
            }
        }
    }

    internal void ShowRouting()
    {
        SettingsTitle.Text = "Routing inspector";
        var body = SettingsBody;
        body.Children.Clear();
        SettingsSave.Visibility = Visibility.Collapsed;
        TextBlock Muted(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        var trace = new TextBox
        {
            Text = routeTrace?.ToString() ?? "No run yet in this session. Send a message, then open this again.", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = (Brush)FindResource("Text")
        };
        System.Windows.Automation.AutomationProperties.SetName(trace, "Routing trace for the last run");
        Section(body, "Last run", Muted("Why the last message went where it did: what it needed, who was left out and why, any switch, and whether the result was checked."), trace);

        var now = DateTimeOffset.Now;
        var record = new StackPanel();
        var days = RouteStats.Current.Policy.Days;
        var groups = RouteStats.Current.Items.Where(o => o.At >= now.AddDays(-days)).GroupBy(o => (o.Executor, o.Capability))
            .OrderBy(g => g.Key.Capability).ThenByDescending(g => RouteStats.Current.Score(g.Key.Executor, g.Key.Capability, now)).ToArray();
        if (groups.Length == 0) record.Children.Add(Muted("Nothing recorded yet. This fills in as you use AgentDeck."));
        foreach (var group in groups)
        {
            var (completed, failed) = RouteStats.Current.Count(group.Key.Executor, group.Key.Capability, now);
            var verified = group.Count(o => o.Verified);
            var rested = RouteStats.Current.Rested(group.Key.Executor, group.Key.Capability, now);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var score = new TextBlock { Text = completed + failed == 0 ? "no result yet" : $"{completed} of {completed + failed} done" + (verified > 0 ? $" · {verified} verified" : "") + (rested ? " · resting" : ""),
                Foreground = (Brush)FindResource(rested ? "Muted" : "Mint"), FontSize = 12, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(score, Dock.Right);
            row.Children.Add(score);
            row.Children.Add(new TextBlock { Text = $"{Watts.Shown(group.Key.Executor)} · {group.Key.Capability}", TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = Watts.Shown(group.Key.Executor) });
            record.Children.Add(row);
        }
        Section(body, $"Track record on this PC, last {days} days", record,
            Muted("Routing prefers what has actually worked here. Outages, declined approvals, usage limits and cancelled runs are not held against a model. A model that fails the same kind of task 3 times in a week rests for that kind of task while another can take it."),
            Muted($"Learned policy: {RouteStats.Current.Policy}. It changes only when a candidate predicts newer results it never saw better than this one; /routing policy shows the last check, /routing policy rollback undoes a change."));
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
    }

    private const string ThumbUp = "M7,11 V21 H4 V11 Z M7,11 L11,3 A2,2 0 0 1 14,5 L13,9 H19 A2,2 0 0 1 21,11.5 L19,19 A2,2 0 0 1 17,21 H7";
    private const string ThumbDown = "M17,13 V3 H20 V13 Z M17,13 L13,21 A2,2 0 0 1 10,19 L11,15 H5 A2,2 0 0 1 3,12.5 L5,5 A2,2 0 0 1 7,3 H17";

    /// <summary>A thumbs up counts as a verified success for that model and kind of task; a thumbs down as a failure it is blamed for.
    /// Local and API model picks read both from the track record; the Codex or Claude choice for a chat does not.</summary>
    private void RateRoute(string route, int rating, string? why)
    {
        var parts = route.Split('|');
        if (parts.Length != 2 || rating == 0) return;
        RecordOutcome(parts[0], parts[1], rating > 0, rating > 0, rating > 0 ? FailureKind.None : FailureKind.Unknown, 0, null);
        try { store.Append("route-feedback", new { At = DateTimeOffset.Now, Executor = parts[0], Capability = parts[1], Rating = rating, Why = why }); }
        catch (InvalidOperationException) { }
        if (!string.IsNullOrWhiteSpace(why)) Learn("```field-guide\n- User feedback on a " + parts[1] + " answer: " + why.Trim() + "\n```", fromUser: true);
        ComposerStatus.Text = Enum.TryParse<Agent>(parts[0], out _) // a plan agent: chat routing balances usage, not ratings
            ? (rating > 0 ? "Thanks." : "Noted.") + " Rating saved for " + parts[1] + " tasks. To switch models, pick one in the composer."
            : rating > 0 ? "Thanks. Smart routing will lean toward this model for " + parts[1] + " tasks." : "Noted. Smart routing will try another model for " + parts[1] + " tasks.";
    }

    /// <summary>Null when the box is closed; empty when sent with no reason.</summary>
    private string? AskWhy()
    {
        var box = new TextBox { AcceptsReturn = false, MinHeight = 32, Margin = new Thickness(0, 8, 0, 12) };
        var send = new Button { Content = "Send", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 6, 16, 6) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "What was wrong? (optional)", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box); panel.Children.Add(send);
        var dialog = Dialog("Bad answer", panel, 460);
        send.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
