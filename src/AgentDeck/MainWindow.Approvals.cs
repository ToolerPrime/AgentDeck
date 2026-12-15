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

    /// <summary>What "Always allow" remembers: the exact command or file, but browser control as a whole (its detail is the chat goal, which changes every message).</summary>
    public static string AlwaysKey(string title, string detail) =>
        title is "Control pages in AgentDeck's browser?" or "Sign in with a saved login?" ? title : title + "\n" + detail;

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

    public static string ReviewPrompt(string goal, string action, string detail) =>
        "You review one action an AI agent wants to take on the user's Windows PC. Allow it only if it clearly serves the user's request and cannot " +
        "delete data, leak secrets or credentials, spend money, send messages, or change system settings. When unsure, do not allow.\n\n" +
        $"User's request:\n{goal}\n\nAction: {action}\n{detail}\n\nAnswer with JSON only: {{\"allow\": true or false, \"reason\": \"one short sentence\"}}";
}

public partial class MainWindow
{
    /// <summary>The one gate for agent actions. wouldAsk is whether the chat's run mode asks for this action at all.</summary>
    private async Task<(bool Ok, string Why)> ApproveAsync(string title, string detail, bool wouldAsk)
    {
        var session = WorkspaceSession.Current.Value;
        var mode = Approvals.Of(agentProfiles.FirstOrDefault(a => a.Id == session?.AgentId));
        if (mode == Approvals.ReadOnly) return (false, "Error: this agent is read only, so it cannot run commands, downloads or page scripts. Tell the user what you would do instead.");
        if (!wouldAsk || mode == Approvals.RunEverything) return (true, "");
        var key = Approvals.AlwaysKey(title, detail);
        if (session is not null && alwaysAllowed.TryGetValue(session.ProjectId, out var allowed) && allowed.Contains(key)) return (true, "");
        string? note = null;
        if (mode == Approvals.AutoReview)
        {
            var (allow, reason) = await AutoReviewAsync(session?.Goal ?? "", title, detail, session?.Stop ?? default);
            if (allow) { Log($"Auto review allowed {title}: {reason}"); return (true, ""); }
            note = "Auto review didn't allow this: " + reason;
        }
        else if (mode == Approvals.JevReview)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(session?.Stop ?? default);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            var secrets = Vault.Secrets(store);
            var (allow, verdict) = await Jev.ReviewActionAsync(Vault.Scrub(session?.Goal ?? "", secrets), title, Vault.Scrub(detail, secrets), limit.Token);
            if (allow) { Log($"Jev review allowed {title}: {verdict}"); return (true, ""); }
            note = verdict;
        }
        return await AskInChatAsync(title, detail, note, key) ? (true, "") : (false, "Error: the user declined. Do not retry the same action.");
    }

    // "Always allow" answers, per chat, until AgentDeck closes. shortcut: in memory only; persist per chat if people want it to survive restarts.
    private readonly Dictionary<string, HashSet<string>> alwaysAllowed = [];

    private async Task<(bool Allow, string Reason)> AutoReviewAsync(string goal, string title, string detail, CancellationToken stop)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            // ponytail: a model already in memory, else the smallest; AgentDeck's own long-context Hermes copies are skipped (slow to load).
            // A dedicated reviewer pick in Settings if this judges badly.
            var model = (await LocalInference.DiscoverAsync(limit.Token)).Where(m => m.Completion && !m.Name.StartsWith("agentdeck-", StringComparison.Ordinal))
                .OrderByDescending(m => m.Loaded).ThenBy(m => m.Bytes > 0 ? m.Bytes : long.MaxValue).FirstOrDefault();
            if (model is null) return (false, "no local model is running to review it.");
            var schema = new { type = "object", properties = new { allow = new { type = "boolean" }, reason = new { type = "string" } }, required = new[] { "allow", "reason" } };
            var reply = await LocalInference.RunAsync(model, Approvals.ReviewPrompt(goal, title, detail), [], _ => { }, limit.Token, schema);
            return Approvals.Verdict(reply.Text);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Http.HttpRequestException or InvalidOperationException or System.IO.IOException)
        {
            return (false, "the local reviewer didn't answer (" + ShortError(ex) + ").");
        }
    }

    /// <summary>Allow / Deny card inside the chat that asked, like Grok Bot's inline approvals. It stays with the chat when you switch away and back.</summary>
    internal Task<bool> AskInChatAsync(string title, string detail, string? note = null, string? alwaysKey = null)
    {
        var session = WorkspaceSession.Current.Value;
        if (session is null || !live.TryGetValue(session.ProjectId, out var chat))
            return Task.FromResult(DeckBox.Show(this, detail, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);
        Notify(NotifyEvent.Question, title);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var card = new Border
        {
            Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Mint"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, "Approval needed: " + title);
        void Answer(bool allow, string word)
        {
            if (!done.TrySetResult(allow)) return;
            if (chat.Pending == card) chat.Pending = null;
            buttons.Children.Clear();
            buttons.Children.Add(new TextBlock { Text = word, Foreground = (Brush)FindResource(allow ? "Mint" : "Muted"), FontSize = 13 });
            card.BorderBrush = (Brush)FindResource("Line");
            System.Windows.Automation.AutomationProperties.SetName(card, $"{word}: {title}");
        }
        var allow = new Button { Content = "Allow", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0) };
        var deny = new Button { Content = "Deny", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(18, 6, 18, 6) };
        allow.Click += (_, _) => Answer(true, "Allowed");
        deny.Click += (_, _) => Answer(false, "Denied");
        buttons.Children.Add(allow);
        if (alwaysKey is not null)
        {
            var always = new Button { Content = "Always allow", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Allow this every time in this chat until AgentDeck closes" };
            always.Click += (_, _) =>
            {
                if (!alwaysAllowed.TryGetValue(session.ProjectId, out var set)) alwaysAllowed[session.ProjectId] = set = [];
                set.Add(alwaysKey);
                Answer(true, "Always allowed in this chat");
            };
            buttons.Children.Add(always);
        }
        buttons.Children.Add(deny);
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        words.Children.Add(new TextBox
        {
            Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = (Brush)FindResource("Text"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(0),
        });
        if (note is not null) words.Children.Add(new TextBlock { Text = note, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        words.Children.Add(buttons);
        card.Child = words;
        chat.Pending = card;
        session.Stop.Register(() => Dispatcher.BeginInvoke(() => Answer(false, "Stopped")));
        if (project?.Id == session.ProjectId)
        {
            Conversation.Children.Add(card);
            WelcomePanel.Visibility = Visibility.Collapsed;
            Motion.Enter(card);
            ConversationScroll.ScrollToEnd();
            allow.Focus();
        }
        return done.Task;
    }
}
