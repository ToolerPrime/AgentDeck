using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace AgentDeck;

// ask_user: an agent asks the person something and waits. The card is completed only by a click or Enter in this window, and passwords and
// one-time codes never travel through it: they go to the secure form, or the person types them where they are needed.
public partial class MainWindow
{
    internal const string NoAnswer = "No answer yet. Say what is left and stop.";
    internal static TimeSpan AskWait { get; set; } = TimeSpan.FromMinutes(9); // shorter in tests

    private enum AskEnd { Answered, Done, Skipped, TimedOut, SecureForm }

    private async Task<string> AskUserToolAsync(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        string Text(string key, int max) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? AskText(s, max) : "";
        var kind = Text("kind", 20);
        var question = Text("question", 1000);
        if (kind is not ("question" or "help" or "code" or "sign_in")) return "Error: kind must be question, help, code or sign_in.";
        if (question.Length == 0) return "Error: write the question the person should read.";
        var site = Text("site", 200);
        var form = await SecureFormFitsAsync(session, site, ct);
        var secret = kind is "code" or "sign_in";
        if (secret && form) return await AskSecurelyAsync(kind, question, session, ct);
        var (end, answer) = await AskCardAsync(kind, question, secret ? [] : AskOptions(args["options"]), site, form, session, ct);
        return end switch
        {
            AskEnd.Answered => "The person answered: " + TextSafety.Clean(answer),
            AskEnd.Done => "The person says it is done. Check the result before you go on.",
            AskEnd.Skipped => "The person chose not to answer. Go on without it, or say what is left and stop.",
            AskEnd.SecureForm => await AskSecurelyAsync(answer, question, session, ct),
            _ => NoAnswer,
        };
    }

    private static string AskText(string text, int max)
    {
        text = TextSafety.Clean(text).Trim();
        return text.Length > max ? text[..max] + "…" : text;
    }

    internal static string[] AskOptions(JsonNode? options) => (options as JsonArray ?? []).Select(o => o is JsonValue v && v.TryGetValue<string>(out var s) ? AskText(s, 200) : "")
        .Where(s => s.Length > 0).Distinct().Take(5).ToArray();

    /// <summary>A bare one-time code: 4 to 8 digits, however they are grouped, alone or as "my code is 123456".</summary>
    internal static bool LooksLikeCode(string answer) =>
        Regex.IsMatch(answer.Trim(), @"^(?:(?:the |my )?(?:code|otp|pin)(?: is)?:? *)?(?:[a-z]-)?\d(?:[ -]?\d){3,7}\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The form types into AgentDeck's own Browser tab, so it fits only when this task's page there is the one asking.
    private async Task<bool> SecureFormFitsAsync(WorkspaceSession session, string site, CancellationToken ct)
    {
        if (session.Needs.Target != ToolTarget.Embedded || !session.Allowed.Contains("browser_ask_login")) return false;
        if (OwnTab()?.Web is not { CoreWebView2: { } core, Source: { Scheme: "http" or "https" } page }) return false;
        if (site.Length > 0) return Vault.HostMatches(Vault.NormalizeSite(site), page.IdnHost);
        // A page that hangs or closes must not hold the question back.
        try { return JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(Vault.SignInProbe).WaitAsync(TimeSpan.FromSeconds(5), ct)) is { Length: > 0 }; }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
    }

    private async Task<string> AskSecurelyAsync(string kind, string question, WorkspaceSession session, CancellationToken ct)
    {
        if (session.Unattended) return "Error: this run works in the background, so it cannot open a sign-in form. Say what is left for the person.";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AskWait);
        // Through the same gates (remote PC, VPN, Tor) as the agent's own browser_ask_login.
        var told = await WorkspaceToolCore("browser_ask_login", new JsonObject { ["kind"] = kind == "code" ? "code" : "login", ["reason"] = question }, session, limit.Token);
        ct.ThrowIfCancellationRequested();
        return limit.IsCancellationRequested && told.StartsWith("Error:", StringComparison.Ordinal) ? NoAnswer : told;
    }

    private async Task<(AskEnd End, string Answer)> AskCardAsync(string kind, string question, string[] options, string site, bool form, WorkspaceSession session, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Over); ct = over.Token; // the run can end while the question is open
        var done = new TaskCompletionSource<(AskEnd, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secret = kind is "code" or "sign_in";
        var who = agentProfiles.FirstOrDefault(a => a.Id == session.AgentId)?.Name ?? "Your agent";
        var heading = who + kind switch { "code" => " needs a code", "sign_in" => " needs you to sign in", "help" => " needs your help", _ => " has a question" };
        const string noSecrets = "Never type a password or a one-time code here.", notSent = "That looks like a password or a one-time code, so it was not sent. ";
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = heading,
            FontWeight = FontWeights.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = question, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var status = new TextBlock { Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8),
            Text = !secret ? noSecrets
                : (site.Length > 0 ? "For " + site + ". " : "") + "Type it yourself where it is asked for, not here, then press Done." };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var box = new TextBox { MinHeight = 34, MaxLength = 2000, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetName(box, "Your answer");
        var choices = new StackPanel();
        var actions = new WrapPanel();

        void Settle(AskEnd end, string answer, string shown)
        {
            if (done.Task.IsCompleted) return;
            box.Clear(); // nothing typed stays behind in a finished card
            if (end is not (AskEnd.Skipped or AskEnd.TimedOut)) session.NotAllowed.Value--;
            stack.Children.Remove(choices); stack.Children.Remove(box); stack.Children.Remove(status);
            actions.Children.Clear();
            actions.Children.Add(new TextBlock { Text = shown, Foreground = Res(end is AskEnd.Answered or AskEnd.Done ? "Mint" : "Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            done.TrySetResult((end, answer));
        }
        // The kind of secret a typed answer looks like. Such an answer goes nowhere, from this card or from the phone.
        string? Kept(string typed) => LooksLikeCode(typed) ? "code" : Vault.Scrub(typed, [.. Vault.Secrets(store), .. session.Codes]) != typed ? "sign_in" : null;
        string? FromPhone(bool answer, string? typed)
        {
            if (done.Task.IsCompleted) return "";
            typed = typed?.Trim() ?? "";
            if (!answer) { Settle(AskEnd.Skipped, "", "Skipped from your phone"); return null; }
            if (options.Contains(typed)) { Settle(AskEnd.Answered, typed, "You chose from your phone: " + typed); return null; }
            if (typed.Length is 0 or > 2000) return "Type an answer first, up to 2,000 characters.";
            if (Kept(typed) is not null) return notSent + "Type it yourself on the PC, where it is asked for.";
            Settle(AskEnd.Answered, typed, "Answer sent from your phone");
            return null;
        }
        Button Add(string text, bool primary, Action click)
        {
            var button = Pill(text, primary);
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Click += (_, _) => click();
            actions.Children.Add(button);
            return button;
        }

        if (secret) Add("Done", true, () => Settle(AskEnd.Done, "", "Done"));
        else
        {
            foreach (var option in options)
            {
                var pick = new Button { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap }, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 8, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetName(pick, option);
                pick.Click += (_, _) => Settle(AskEnd.Answered, option, "You chose: " + option);
                choices.Children.Add(pick);
            }
            stack.Children.Add(choices);
            stack.Children.Add(box);
            var secure = "code";
            Button? open = null;
            void Send()
            {
                var typed = box.Text.Trim();
                if (typed.Length == 0) { status.Text = "Type an answer first."; box.Focus(); return; }
                if (Kept(typed) is { } kept)
                {
                    box.Clear();
                    secure = kept;
                    status.Text = notSent + (form ? "Use the secure form instead." : "Type it yourself where it is asked for.") + (kept == "code" ? " If it is just a number, add a word to it." : "");
                    if (form) open ??= Add("Open the secure form", false, () => Settle(AskEnd.SecureForm, secure, "Secure form opened"));
                    return;
                }
                Settle(AskEnd.Answered, typed, "Answer sent");
            }
            Add("Send answer", true, Send);
            if (kind == "help") Add("Done", false, () => Settle(AskEnd.Done, "", "Done"));
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Send(); } };
        }
        Add("Skip", false, () => Settle(AskEnd.Skipped, "", "Skipped"));
        stack.Children.Add(status);
        stack.Children.Add(actions);
        var card = new Border { Background = Res("Control"), CornerRadius = new CornerRadius(16), Padding = new Thickness(16, 14, 16, 14), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16), Child = stack };

        ct.ThrowIfCancellationRequested();
        // The box does not take the focus: someone typing a message must not answer the question by accident.
        session.NotAllowed.Value++; // until it is answered
        var detach = AttachPendingCard(card, session.ProjectId);
        var resume = HoldRunClock(session.ProjectId, "An agent has a question for you") + OpenAsk(session.ProjectId, heading, question, noSecrets, options, kind == "question" ? FromPhone : null);
        try
        {
            using var stop = ct.Register(() => done.TrySetCanceled());
            return await done.Task.WaitAsync(session.Unattended ? CardWait(session) : AskWait);
        }
        catch (TimeoutException) { Settle(AskEnd.TimedOut, "", "No answer in time"); return (AskEnd.TimedOut, ""); }
        catch (OperationCanceledException) { Stopped(); throw; }
        finally { detach(); resume(); }

        // Canceled already completed the wait, so Settle would leave the buttons on the card.
        void Stopped() { box.Clear(); stack.IsEnabled = false; status.Text = "Stopped"; }
    }
}
