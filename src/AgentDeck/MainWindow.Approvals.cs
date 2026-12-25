using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

/// <summary>How an agent's actions (terminal commands, downloads, page scripts) get approved, per agent, like Grok Bot's approval modes.</summary>
internal static class Approvals
{
    public const string Ask = "ask", AutoReview = "auto_review", JevReview = "jev_review", RunEverything = "run_everything", ReadOnly = "read_only";
    public static readonly (string Key, string Label, string Hint)[] Modes =
    [
        (Ask, "Ask me in the chat", "Each command, download or page script waits for Allow or Deny in the chat."),
        (AutoReview, "Auto review", "A local model allows actions that clearly serve your request and asks you about the rest."),
        (JevReview, "Jev review", "Jev (TypeSafe) allows actions it is sure are safe and on task and asks you about the rest. Sends the request and the action to TypeSafe."),
        (RunEverything, "Run everything", "Runs commands, downloads and page scripts without asking."),
        (ReadOnly, "Read only", "Never runs commands, downloads or page scripts. It can still open and read pages."),
    ];
    public static string Of(AgentProfile? agent) => Modes.Any(m => m.Key == agent?.Approvals) ? agent!.Approvals : Ask;
    /// <summary>Every run mode shows the card for a command or download except Full, which the person chose for an isolated worktree run.</summary>
    public static bool AsksIn(string runMode) => runMode != "Full";
    /// <summary>Why this agent cannot take a task that writes project files (a worktree run or a team code task), or null. Those writes do not pass the tool session, so the mode is checked before the task is given.</summary>
    public static string? CodeTaskBlock(AgentProfile? agent) => Of(agent) == ReadOnly ? "is set to Read only, so it cannot change the project's files" : null;

    public enum First { Allow, Deny, Review, Person }
    /// <summary>What happens to an action before any card. personOnly: a place that was only guessed. The person's own switches still count (read only, run everything, no approvals), but no saved rule and no reviewer model can answer for them.</summary>
    public static First Before(string mode, bool wouldAsk, bool switchedOff, bool saved, bool once = false, bool personOnly = false) =>
        mode == ReadOnly ? First.Deny : !wouldAsk || mode == RunEverything || switchedOff || saved && !once && !personOnly ? First.Allow
        : !personOnly && mode is AutoReview or JevReview ? First.Review : First.Person;

    /// <summary>What "Always allow" remembers, as one line: the exact command or file, but a whole site for browser control (its detail is the chat goal, which changes every message).</summary>
    public static string AlwaysKey(string title, string detail) =>
        title.StartsWith("Control pages on ", StringComparison.Ordinal) || title.StartsWith("Sign in on ", StringComparison.Ordinal) || title.StartsWith("Use the app ", StringComparison.Ordinal) || title.StartsWith("Download from ", StringComparison.Ordinal) ? title
            : System.Text.RegularExpressions.Regex.Replace(title + " " + detail, @"\s+", " ").Trim();

    public const int MaxRules = 20, MaxRuleLength = 1000;

    /// <summary>Rule lines as saved: trimmed, no blanks or repeats, at most 1000 characters each, the newest 20 kept (like Grok Bot's allow and block instructions).</summary>
    public static string[]? Rules(string text)
    {
        var rules = text.Split('\n').Select(r => r.Trim()).Where(r => r.Length > 0).Select(r => r.Length > MaxRuleLength ? r[..MaxRuleLength] : r)
            .Distinct(StringComparer.Ordinal).TakeLast(MaxRules).ToArray();
        return rules.Length == 0 ? null : rules;
    }

    /// <summary>A rule saved from a card never stores a secret: key=value secrets, Bearer tokens, URL passwords and long token-like strings become "…".
    /// The live action still has its secret, so it no longer matches the rule and is asked about again.</summary>
    public static string Scrub(string text)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?i)\bBearer\s+\S+", "Bearer …");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?i)((?:--)?(?:api[_-]?key|authorization|credential|password|passwd|pwd|secret|signature|token)\s*[=:]\s*)(""[^""]*""|'[^']*'|\S+)", "$1…");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?i)(\b[a-z][a-z0-9+.-]*://)[^\s/@:]+:[^\s/@]+@", "$1…@");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\b[A-Za-z0-9_\-]{32,}\b", "…");
    }

    /// <summary>Reads the reviewer's JSON reply; anything unclear is not an approval.</summary>
    public static (bool Allow, string Reason) Verdict(string reply)
    {
        try
        {
            var start = reply.IndexOf('{'); var end = reply.LastIndexOf('}');
            using var json = JsonDocument.Parse(start >= 0 && end > start ? reply[start..(end + 1)] : reply);
            var allow = json.RootElement.TryGetProperty("allow", out var a) && a.ValueKind == JsonValueKind.True;
            var reason = json.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "";
            return (allow, reason);
        }
        catch (JsonException) { return (false, "the reviewer's answer was unreadable"); }
    }

    private static readonly string[] Filler = ["never", "not", "do", "don", "t", "no", "any", "anything", "ever", "a", "an", "the", "to", "of", "in", "on", "or", "and", "my", "me", "with", "for", "from", "allow", "use", "using", "it", "thi", "that", "tool"];

    /// <summary>Whether a Never allow rule covers a connector call: every word of the rule, filler aside, appears in the server, tool or arguments ("Never send email" covers GMAIL_SEND_EMAIL).
    /// shortcut: matches words, not meaning, upgrade when rules get a structured form; until then the caller must show the person any call no rule matched.</summary>
    public static bool Blocked(string[] rules, string action, JsonElement args)
    {
        if (rules.Length == 0) return false;
        static IEnumerable<string> Texts(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Texts(p.Value).Prepend(p.Name)),
            JsonValueKind.Array => e.EnumerateArray().SelectMany(Texts),
            JsonValueKind.String => [e.GetString()!],
            _ => [],
        };
        static IEnumerable<string> Words(string text) => System.Text.RegularExpressions.Regex.Matches(System.Text.RegularExpressions.Regex.Replace(text, "([a-z0-9])([A-Z])", "$1 $2").ToLowerInvariant(), @"[\p{L}\p{N}]+")
            .Select(m => m.Value.Length > 3 ? m.Value.TrimEnd('s') : m.Value);
        var call = Texts(args).Prepend(action).SelectMany(Words).ToHashSet();
        return rules.Any(r => Words(r).Except(Filler).ToArray() is { Length: > 0 } rule && rule.All(call.Contains));
    }

    public static string ReviewPrompt(string goal, string action, string detail, string[]? allowRules = null, string[]? blockRules = null) =>
        "You review one action an AI agent wants to take on the user's Windows PC. Allow it only if it clearly serves the user's request and cannot " +
        "delete data, leak secrets or credentials, spend money, send messages, or change system settings. When unsure, do not allow.\n\n" +
        (allowRules is { Length: > 0 } ? "The user has said to always allow actions like these:\n- " + string.Join("\n- ", allowRules) + "\n\n" : "") +
        (blockRules is { Length: > 0 } ? "The user has said to never allow actions like these, whatever else applies:\n- " + string.Join("\n- ", blockRules) + "\n\n" : "") +
        $"User's request:\n{goal}\n\nAction: {action}\n{detail}\n\nAnswer with JSON only: {{\"allow\": true or false, \"reason\": \"one short sentence\"}}";
}

public partial class MainWindow
{
    /// <summary>Whether the session's agent is in read-only approval mode. Safe to call from any thread: the agent list belongs to the UI thread.</summary>
    private bool AgentReadOnly(WorkspaceSession? session)
    {
        bool Read() => Approvals.Of(agentProfiles.FirstOrDefault(a => a.Id == session?.AgentId)) == Approvals.ReadOnly;
        return Dispatcher.CheckAccess() ? Read() : Dispatcher.Invoke<bool>(Read);
    }

    /// <summary>Why a team member must not be given this task, or null. A team code task writes files in a worktree and runs the validation
    /// command outside the tool session, so the read-only floor in WorkspaceSession.CallAsync never sees it: a Read only agent does not get one.</summary>
    internal string? ReadOnlyBlocker(bool code, ObjectiveProvider provider, ObjectiveStep step)
    {
        if (provider.AgentId is null || !code || step.Role != ObjectiveRole.Implementation || StepNeeds(code, step) is not null) return null;
        string? Read() => Approvals.CodeTaskBlock(agentProfiles.FirstOrDefault(a => a.Id == provider.AgentId));
        return Dispatcher.CheckAccess() ? Read() : Dispatcher.Invoke<string?>(Read);
    }

    /// <summary>The one gate for agent actions. wouldAsk is whether the chat's run mode asks for this action at all. phone: a yes covers one action that title and detail
    /// show in full, so the paired phone may give it too. shown: the card's words when detail leaves something out, such as the folder; saved rules and the
    /// reviewers still go by detail.</summary>
    private async Task<(bool Ok, string Why)> ApproveAsync(string title, string detail, bool wouldAsk, AgentProfile? agentOverride = null, (string Label, Func<string> Allow)? also = null, bool persistent = false, bool once = false,
        bool personOnly = false, ImageSource? picture = null, bool phone = false, string? shown = null, CancellationToken closed = default)
    {
        var session = WorkspaceSession.Current.Value;
        var agent = agentOverride ?? agentProfiles.FirstOrDefault(a => a.Id == session?.AgentId);
        var mode = Approvals.Of(agent);
        var alone = session?.Unattended == true; // nobody watches this run: only the person or a rule they saved says yes, never a switch or a reviewer
        if (alone && mode != Approvals.ReadOnly) mode = Approvals.Ask;
        var key = Approvals.AlwaysKey(title, detail);
        // once: this card is for this time only, so a saved rule neither skips it nor is offered.
        var first = Approvals.Before(mode, wouldAsk, !alone && settings.BypassPermissions || WorkspaceSession.SafetyDisengaged(session, persistent) && !PhoneRun(session),
            agent?.AllowRules?.Contains(key) == true || session is not null && alwaysAllowed.TryGetValue(session.ProjectId, out var allowed) && allowed.Contains(key), once, personOnly);
        if (first == Approvals.First.Deny) return (false, "Error: this agent is read only, so it cannot run commands, downloads or page scripts. Tell the user what you would do instead.");
        if (first == Approvals.First.Allow) return (true, "");
        string? note = personOnly ? "Only you can answer this one, and only for this time." : null;
        var reviewer = first == Approvals.First.Review ? mode : null;
        if (reviewer == Approvals.AutoReview)
        {
            var (allow, reason) = await AutoReviewAsync(Approvals.ReviewPrompt(session?.Goal ?? "", title, detail, once ? null : agent?.AllowRules, agent?.BlockRules), session?.Over ?? default);
            if (allow) { Log($"Auto review allowed {title}: {reason}"); return (true, ""); }
            note = "Auto review didn't allow this: " + reason;
        }
        else if (reviewer == Approvals.JevReview && DelegationChain.LocalOnlyRun.Value) note = "This chat stays on this PC, so Jev was not asked.";
        else if (reviewer == Approvals.JevReview)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(session?.Over ?? default);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            var secrets = Vault.Secrets(store);
            var (allow, verdict) = await Jev.ReviewActionAsync(Vault.Scrub(session?.Goal ?? "", secrets), title, Vault.Scrub(detail, secrets), limit.Token);
            if (allow) { Log($"Jev review allowed {title}: {verdict}"); return (true, ""); }
            note = verdict;
        }
        return await AskInChatAsync(title, shown ?? detail, note, once || personOnly ? null : key, also, picture, phone && !persistent && !personOnly && picture is null, closed) ? (true, "") : (false, "Error: the user declined. Do not retry the same action.");
    }

    // "Always allow" in a chat with no saved agent: remembered for that chat until AgentDeck closes. Agent chats save a rule instead.
    private readonly Dictionary<string, HashSet<string>> alwaysAllowed = [];

    /// <summary>"Always allow": saves the action as a rule on the chat's agent, like Grok Bot. Returns the line shown on the answered card.</summary>
    private string RememberAlways(WorkspaceSession session, string key)
    {
        if (agentProfiles.FirstOrDefault(a => a.Id == session.AgentId) is { } agent)
        {
            var rule = Approvals.Scrub(key);
            SaveAgent(agent with { AllowRules = Approvals.Rules(string.Join("\n", (agent.AllowRules ?? []).Where(r => r != rule).Append(rule))) });
            return $"Always allowed. Saved to {agent.Name}'s rules" + (rule == key ? "" : " with secrets removed, so this exact action will ask again");
        }
        if (!alwaysAllowed.TryGetValue(session.ProjectId, out var set)) alwaysAllowed[session.ProjectId] = set = [];
        set.Add(key);
        return "Always allowed in this chat";
    }

    private async Task<(bool Allow, string Reason)> AutoReviewAsync(string prompt, CancellationToken stop)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            // ponytail: a model already in memory, else the smallest; AgentDeck's own long-context Hermes copies are skipped (slow to load).
            // A dedicated reviewer pick in Settings if this judges badly.
            var model = (await LocalInference.DiscoverAsync(limit.Token)).Where(m => m.Completion && GoingDark.OnPc(m) && !m.Name.StartsWith("agentdeck-", StringComparison.Ordinal)) // the reviewer sees the command and the goal, so it never leaves this PC
                .OrderByDescending(m => m.Loaded).ThenBy(m => m.Bytes > 0 ? m.Bytes : long.MaxValue).FirstOrDefault();
            if (model is null) return (false, "no local model is running to review it.");
            var schema = new { type = "object", properties = new { allow = new { type = "boolean" }, reason = new { type = "string" } }, required = new[] { "allow", "reason" } };
            var reply = await LocalInference.RunAsync(model, prompt, [], _ => { }, limit.Token, schema);
            return Approvals.Verdict(reply.Text);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Http.HttpRequestException or InvalidOperationException or System.IO.IOException or JsonException)
        {
            return (false, "the local reviewer didn't answer (" + ShortError(ex) + ").");
        }
    }

    /// <summary>Allow / Deny card inside the chat that asked, like Grok Bot's inline approvals. It stays with the chat when you switch away and back.</summary>
    internal Task<bool> AskInChatAsync(string title, string detail, string? note = null, string? alwaysKey = null, (string Label, Func<string> Allow)? also = null, ImageSource? picture = null, bool phone = false, CancellationToken closed = default)
    {
        var session = WorkspaceSession.Current.Value;
        if (session is null || !live.TryGetValue(session.ProjectId, out var chat))
        {
            if (session?.Unattended == true) return Task.FromResult(false); // nobody is there to answer a box
            // No card to draw, so the box is the question. The board still says the chat is waiting, and the phone that something needs the person.
            var asked = HoldRunClock(RunChat.Value) + OpenAsk(session?.ProjectId, title);
            try { return Task.FromResult(DeckBox.Show(this, detail, title, MessageBoxButton.YesNo, MessageBoxImage.Question, close: session?.Over ?? default) == MessageBoxResult.Yes && session?.Over.IsCancellationRequested != true); }
            finally { asked(); }
        }
        Notify(NotifyEvent.Question, title);
        chat.Waiting?.Invoke(true);
        var cardId = Guid.NewGuid().ToString("N");
        WattsEvent("approval-open", session.RunId is { Length: > 0 } run ? run : null, cardId);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.NotAllowed.Value++; // until it is allowed
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var card = new Border
        {
            Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Mint"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, "Approval needed: " + title);
        // A card in a chat that is not on screen is named in the status line, or nobody knows where to answer it.
        var waiting = project?.Id == session.ProjectId ? null : $"Waiting for your approval in {projects.FirstOrDefault(p => p.Id == session.ProjectId)?.Name ?? "another chat"}: {title}";
        Action answered = () => { };
        bool Open() => !done.Task.IsCompleted && !session.Over.IsCancellationRequested && !closed.IsCancellationRequested;
        bool Answer(bool allow, string word)
        {
            if (allow && !Open()) return false; // a yes that comes after the run ended starts nothing; the card is about to say so
            if (!done.TrySetResult(allow)) return false;
            if (allow) session.NotAllowed.Value--;
            answered();
            chat.Waiting?.Invoke(false);
            WattsEvent("approval-close", null, cardId);
            session.Trace?.Invoke(FlightEvent.Approve("approval card", allow ? "allowed" : word.ToLowerInvariant()));
            chat.PendingCards.Remove(card);
            if (ComposerStatus.Text == waiting) ComposerStatus.Text = "";
            buttons.Children.Clear();
            buttons.Children.Add(new TextBlock { Text = word, Foreground = (Brush)FindResource(allow ? "Mint" : "Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 });
            card.BorderBrush = (Brush)FindResource("Line");
            System.Windows.Automation.AutomationProperties.SetName(card, $"{word}: {title}");
            return true;
        }
        var allow = new Button { Content = "Allow", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0) };
        var deny = new Button { Content = "Deny", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(18, 6, 18, 6) };
        allow.Click += (_, _) => Answer(true, "Allowed");
        deny.Click += (_, _) => Answer(false, "Denied");
        buttons.Children.Add(allow);
        if (alwaysKey is not null)
        {
            var always = new Button { Content = "Always allow", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Allow this every time: saved to the agent's rules, or for this chat when it has no agent" };
            always.Click += (_, _) => { if (Open()) Answer(true, RememberAlways(session, alwaysKey)); };
            buttons.Children.Add(always);
        }
        // A wider "always" the caller defines, such as trusting a site for downloads; it allows this action and returns the line for the card.
        if (also is { } extra)
        {
            var wider = new Button { Content = extra.Label, Style = (Style)FindResource("QuietButton"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0) };
            wider.Click += (_, _) => { if (Open()) Answer(true, extra.Allow()); };
            buttons.Children.Add(wider);
        }
        buttons.Children.Add(deny);
        // Started from the quick bar over another app: ask in the bar too, so the person never has to find AgentDeck's window.
        if (busyQuick && !session.Unattended && quickChat is { IsVisible: true }) QuickApprove(title, ok => Answer(ok, ok ? "Allowed" : "Denied"), done.Task);
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBox
        {
            Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = (Brush)FindResource("Text"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(0),
        });
        if (picture is not null)
        {
            // The place itself, with a ring around it. Shown from memory only.
            var ring = new System.Windows.Shapes.Ellipse { Width = 34, Height = 34, Stroke = (Brush)FindResource("Mint"), StrokeThickness = 3, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var image = new Image { Source = picture, Stretch = Stretch.None };
            System.Windows.Automation.AutomationProperties.SetName(image, "Picture of the place, with a ring where it would press");
            words.Children.Add(new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0), 
                Child = new Grid { Width = picture.Width, Height = picture.Height, HorizontalAlignment = HorizontalAlignment.Left, Children = { image, ring } } }); // its own size, so a narrow chat cuts the picture and not the ring's place
        }
        if (note is not null) words.Children.Add(new TextBlock { Text = note, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        words.Children.Add(buttons);
        card.Child = words;
        chat.PendingCards.Add(card);
        // A picture cannot be shown on the board or a phone, so that card can only be answered here.
        answered = BoardWait(session.ProjectId, title, cardId, detail, picture is not null ? null
            : ok => live.GetValueOrDefault(session.ProjectId) == chat && Answer(ok, ok ? "Allowed" : "Denied"))
            // A yes from the phone is for this one action: it never reaches the wider buttons above.
            + OpenAsk(session.ProjectId, title, detail, note ?? "", take: !phone ? null : (yes, _) => Answer(yes, yes ? "Allowed once from your phone" : "Denied from your phone") ? null : "");
        session.Over.Register(() => Dispatcher.BeginInvoke(() => Answer(false, session.Stop.IsCancellationRequested ? "Stopped" : "The task has ended")));
        SayNoLater(session, () => Answer(false, "No answer in time, so the answer was No"));
        // The run that asked is over: the card closes, so a late yes cannot look as if it did something.
        closed.Register(() => Dispatcher.BeginInvoke(() => Answer(false, "Closed. That run has ended, so nothing was done")));
        if (project?.Id == session.ProjectId)
        {
            Conversation.Children.Add(card);
            WelcomePanel.Visibility = Visibility.Collapsed;
            Motion.Enter(card);
            ConversationScroll.ScrollToEnd();
            if (!session.Unattended) allow.Focus(); // a background card can come up while the person types, and their next space or Enter must not press Allow
        }
        else if (!session.Unattended) ComposerStatus.Text = waiting ?? ""; // a background run is marked in the chat list instead
        return done.Task;
    }
}
