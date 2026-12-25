using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Missing keys are asked for in the chat: a card with a key box, Save and Not now. The task waits on it and carries on once the key is saved.
public partial class MainWindow
{
    internal static string CommunicationName(string service) => service == "email" ? "AgentMail" : "AgentPhone";
    private static string CommunicationKeyUrl(string service) => service == "email" ? "https://console.agentmail.to" : "https://agentphone.ai/settings";

    // Verify a key and give every agent the one shared inbox or number. Returns whether agents can use it now, and what to tell the person.
    private async Task<(bool Ready, string Message)> ConnectCommunicationAsync(string service, string secret, CancellationToken ct)
    {
        var (account, identities) = await Communications.Connect(service, secret, Communication(service), ct);
        store.Save("communication:" + service, account);
        RefreshOverview();
        var chosen = identities.FirstOrDefault(i => i.Id == account.Identity);
        if (chosen is null) return (false, "Connected, but this AgentPhone account has no phone number yet.");
        var smsNote = service == "phone" && !chosen.Detail.StartsWith("SMS: enabled", StringComparison.Ordinal)
            ? " Texts in work now; texts out need SMS registration in AgentPhone." : "";
        return (true, $"Connected. All agents use {chosen.Address}.{smsNote}");
    }

    // Two clicks, never an approval card: Bypass permissions must not be able to buy a number.
    private Button BuyNumberButton(TextBox areaCode, TextBlock status, Action bought)
    {
        var buy = new Button { Content = "Get a phone number", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 4, 6, 4), HorizontalAlignment = HorizontalAlignment.Left , MaxWidth = 320 };
        var armed = false;
        buy.Click += async (_, _) =>
        {
            if (!armed) { armed = true; buy.Content = "Confirm: buy for about $3 first month"; status.Text = "AgentPhone charges about $3 for the first month from your AgentPhone balance, then monthly until you release the number."; return; }
            buy.IsEnabled = false; status.Text = "Getting a number…";
            try
            {
                var account = Communication("phone");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                var number = await Communications.GetPhoneNumber(account.Secret ?? throw new InvalidOperationException("Connect AgentPhone first."), areaCode.Text, timeout.Token);
                store.Save("communication:phone", account with { Identity = number.Id });
                status.Text = $"Done. All agents use {number.Address}." + (number.Detail.StartsWith("SMS: enabled", StringComparison.Ordinal) ? "" : " Texts out need SMS registration in AgentPhone.");
                RefreshOverview(); bought();
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            { status.Text = ShortError(ex); armed = false; buy.Content = "Get a phone number"; }
            finally { buy.IsEnabled = true; }
        };
        return buy;
    }

    // The key card. save gets the pasted key and returns null when done, or what to show and an optional next step (for a phone with no number).
    private async Task<bool> KeyCardAsync(string title, string why, string? url, Func<string, CancellationToken, Task<(bool Done, string Message, UIElement? Next)>> save, CancellationToken ct)
    {
        using var over = WorkspaceSession.UntilOver(ct); ct = over.Token;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new Border { Background = Res("Control"), CornerRadius = new CornerRadius(16), Padding = new Thickness(16, 14, 16, 14), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) };
        var stack = new StackPanel();
        var head = new DockPanel();
        var logo = Brand.Badge(title, 36); logo.Margin = new Thickness(0, 0, 12, 0); DockPanel.SetDock(logo, Dock.Left); head.Children.Add(logo);
        head.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = {
            new TextBlock { Text = title + " needs a key", FontWeight = FontWeights.SemiBold, FontSize = 15 },
            new TextBlock { Text = why, Foreground = Res("Muted"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) } } });
        stack.Children.Add(head);
        var key = new PasswordBox { MinHeight = 34, Margin = new Thickness(0, 12, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(key, title + " API key");
        stack.Children.Add(key);
        var status = new TextBlock { Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Text = "Saved encrypted for your Windows account. Agents never see the key itself." };
        stack.Children.Add(status);
        var actions = new WrapPanel();
        var saveButton = Pill("Save and continue", true); var later = Pill("Not now", false); later.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(saveButton); actions.Children.Add(later);
        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps)
        {
            var get = new Button { Content = "Get a key at " + link.Host, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4) };
            get.Click += (_, _) => Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            actions.Children.Add(get);
        }
        stack.Children.Add(actions);
        card.Child = stack;
        void Settle(bool ok, string text) { key.IsEnabled = false; actions.Children.Clear(); actions.Children.Add(new TextBlock { Text = text, Foreground = Res(ok ? "Mint" : "Muted") }); done.TrySetResult(ok); }
        later.Click += (_, _) => Settle(false, "Not now");
        saveButton.Click += async (_, _) =>
        {
            if (key.Password.Trim().Length == 0) { status.Text = "Paste the key first."; key.Focus(); return; }
            saveButton.IsEnabled = later.IsEnabled = false; status.Text = "Checking the key…";
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                var (ok, message, next) = await save(key.Password.Trim(), timeout.Token);
                key.Clear(); status.Text = message;
                if (ok) { Settle(true, "\u2713 Saved"); return; }
                if (next is not null) { stack.Children.Insert(stack.Children.IndexOf(actions), next); actions.Children.Remove(saveButton); }
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
            { status.Text = ShortError(ex); }
            finally { saveButton.IsEnabled = later.IsEnabled = true; }
        };
        ct.ThrowIfCancellationRequested();
        var owner = WorkspaceSession.Current.Value?.ProjectId ?? project?.Id;
        var asking = WorkspaceSession.Current.Value;
        if (asking is not null) asking.NotAllowed.Value++; // until the key is saved
        var detach = AttachPendingCard(card, owner);
        var resume = HoldRunClock(owner, "An agent needs a key from you") + OpenAsk(owner, "An agent needs a key from you");
        if (owner == project?.Id && !unattended.Value) key.Focus(); // the person may be typing when a background run asks
        try
        {
            using var stop = ct.Register(() => done.TrySetCanceled());
            var saved = await done.Task.WaitAsync(unattended.Value ? CardWait(asking) : TimeSpan.FromMinutes(9));
            if (saved && asking is not null) asking.NotAllowed.Value--;
            return saved;
        }
        catch (TimeoutException) { Settle(false, "Timed out"); return false; }
        catch (OperationCanceledException) { Settle(false, "Stopped"); throw; }
        finally { key.Clear(); detach(); resume(); }
    }

    // AgentMail or AgentPhone asked for in chat; a phone account with no number offers to get one right there.
    private Task<bool> CommunicationCardAsync(string service, string why, CancellationToken ct)
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = KeyCardAsync(CommunicationName(service), why, CommunicationKeyUrl(service), async (key, token) =>
        {
            var (ready, message) = await ConnectCommunicationAsync(service, Connectors.Protect(key), token);
            if (ready || service != "phone") return (ready, message, null);
            var areaCode = new TextBox { Tag = "Area code (optional)", Width = 160, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(areaCode, "Area code");
            var note = new TextBlock { Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
            return (false, message, new StackPanel { Children = { areaCode, BuyNumberButton(areaCode, note, () => finished.TrySetResult(true)), note } });
        }, ct);
        return Task.WhenAny(card, finished.Task).ContinueWith(t => t.Result.Result || Communication(service).Identity is not null, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // key_request: an agent asks for any key AgentDeck does not have yet.
    internal static bool LocalRendererKey(string name, string why) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"(?i)^COMFY[_-]?(?:UI)?[_-]?(?:API[_-]?)?(?:KEY|TOKEN|URL|ENDPOINT)$") ||
        (why.Contains("comfy", StringComparison.OrdinalIgnoreCase) &&
         System.Text.RegularExpressions.Regex.IsMatch(why, @"(?i)\b(?:localhost|127\.0\.0\.1|local|self-hosted)\b"));

    private async Task<string> KeyRequestToolAsync(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        var name = args["name"]?.GetValue<string>()?.Trim() ?? "";
        var why = args["reason"]?.GetValue<string>() is { Length: > 0 } reason ? TextSafety.Clean(reason) : "Needed for the task you asked for.";
        if (LocalRendererKey(name, why))
            return "Error: Local ComfyUI needs a running renderer endpoint, not a GitHub or Vast key. No credential was requested. Report the missing renderer connection and do not repeat the key request.";
        if (name.Contains("OBSIDIAN", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("QMD_API_KEY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SECOND_BRAIN_API_KEY", StringComparison.OrdinalIgnoreCase) ||
            (name.Equals("LOCAL_REST_API_KEY", StringComparison.OrdinalIgnoreCase) && why.Contains("Obsidian", StringComparison.OrdinalIgnoreCase)))
            return "Local Second Brain notes and qmd search require no key. Use the permitted vault folder or brain search. If unavailable, report the access gap. Do not request credentials. Live Obsidian plugin operations require separate opt-in under Connectors.";
        if (name.Contains("AGENTPHONE", StringComparison.OrdinalIgnoreCase) || name.Contains("AGENTMAIL", StringComparison.OrdinalIgnoreCase))
        {
            var service = name.Contains("AGENTPHONE", StringComparison.OrdinalIgnoreCase) ? "phone" : "email";
            if (!await CommunicationCardAsync(service, why, ct)) return $"The person chose not to set up {CommunicationName(service)} now. Continue without it.";
            var agent = agentProfiles.FirstOrDefault(a => a.Id == session.AgentId);
            session.Communications[service] = Communication(service, agent);
            return $"{CommunicationName(service)} is connected. Use the communications tool now.";
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]{0,63}$")) return "Error: name the key like OPENAI_API_KEY.";
        if (Vault.Key(name) is not null) return $"{name} is already saved. AgentDeck's integrations use it.";
        var saved = await KeyCardAsync(name, why, args["url"]?.GetValue<string>(), (key, _) =>
        {
            if (name.Equals("COMPOSIO_API_KEY", StringComparison.OrdinalIgnoreCase)) SaveComposioKey(key);
            else { Vault.SaveKey(store, name, key); Vault.ReloadKeys(store); }
            return Task.FromResult<(bool, string, UIElement?)>((true, name + " saved.", null));
        }, ct);
        return saved ? $"{name} is saved in AgentDeck's key vault and AgentDeck's integrations use it now. It is not put into terminal commands; never print or echo it."
            : $"The person chose not to add {name} now. Continue without it, and do not ask again unless they bring it up.";
    }
}
