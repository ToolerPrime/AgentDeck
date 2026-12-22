using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

/// <summary>What the person typed into the secure sign-in form. Never shown to a model.</summary>
internal sealed record LoginForm(string Username, string Password, string Totp, string Code);

public partial class MainWindow
{
    // browser_ask_login: the agent hit a sign-in with nothing saved, or a texted code. AgentDeck asks the person in its own window (never in chat),
    // saves the login to the vault for the page's site, types it into the page, and tells the agent only that it is done.
    private async Task<string> AskLoginAsync(JsonObject args, WorkspaceSession session, CancellationToken ct)
    {
        var kind = args["kind"]?.GetValue<string>() == "code" ? "code" : "login";
        BrowserTab? tab = null;
        string? host;
        if (session.Needs.Target == ToolTarget.PersonalBrowser) host = Vault.NormalizeSite(args["site"]?.GetValue<string>() ?? "");
        else { tab = await AgentTabAsync(show: true); host = tab.Web.Source is { Scheme: "http" or "https" } page ? page.IdnHost : null; }
        var web = tab?.Web;
        if (string.IsNullOrEmpty(host)) return "Error: open the sign-in page first" + (web is null ? ", and pass its site." : ".");
        if (kind == "code" && web is null) return "Error: ask the person to type the code in their browser, then continue when they say they are done.";
        var saved = Vault.Load(store).FirstOrDefault(e => Vault.HostMatches(e.Site, host));
        if (kind == "login" && saved is not null && args["saved_login_failed"]?.GetValue<bool>() != true)
            return $"A login for {host} is already saved as '{saved.Label}'. " + (web is null ? $"Type {{{{vault:{saved.Label}.password}}}} in {BrowserTool.Own.Name}." : "Call browser_sign_in with that label.") +
                " If the site rejected it, call browser_ask_login again with saved_login_failed.";
        if (tab is not null && FillRefusal(tab) is { } unsafePage) return unsafePage;
        var typed = tab?.SecretTyped == true;
        if (tab is not null) tab.SecretTyped = tab.EverSecret = true; // before the form, so no script runs on the page while the person types
        var resume = HoldRunClock(session.ProjectId); // the form waits on the person, so its time is not the agent's
        LoginForm? form;
        try { form = ShowLoginForm(kind, host, TextSafety.Clean(args["reason"]?.GetValue<string>() ?? ""), saved?.Username ?? "", ct); }
        finally { resume(); }
        if (form is null && tab is not null) tab.SecretTyped = typed;
        if (form is null) return "Error: the person closed the sign-in form. Ask them how to continue; do not open the form again right away.";
        var proxied = session.ManagedBrowser || BrowserTool.VaultEntries > 0 || BrowserTool.Own.Folder is not null; // Chrome goes through the vault proxy only when the task started with saved logins; Brave, Edge and the managed tools always do
        if (tab is not null)
        {
            if (FillRefusal(tab) is not null) return "Error: the page changed and a script ran on it while the form was open, so nothing was typed or saved. Load the sign-in page again with browser_open and call browser_ask_login again.";
            tab.SecretTyped = true; // the page may have changed while the form was open
            if (kind == "code") RememberCode(tab, session, form.Code); // before it is typed, so no reply can carry it
        }
        var told = await CompleteLoginAsync(web, host, kind, form, store, a => { try { store.Append("vault-audit", a); } catch (Exception) { } });
        if (tab is not null) tab.SecretTyped = true;
        BrowserTool.VaultEntries = Vault.Load(store).Count;
        // ponytail: a first login saved mid-task in Chrome fills from the next task; always proxying Chrome would lift this.
        return web is null && !proxied && !told.StartsWith("Error", StringComparison.Ordinal)
            ? told + $" This task's {BrowserTool.Own.Name} connection started before any login was saved, so placeholders work from the next task: for now ask the person to finish signing in in {BrowserTool.Own.Name}, then continue."
            : told;
    }

    /// <summary>Saves what the person typed and fills it into the page. Returns what the agent is told, which never holds a value.</summary>
    internal static async Task<string> CompleteLoginAsync(WebView2? web, string host, string kind, LoginForm form, DeckStore store, Action<VaultAudit> audit)
    {
        if (kind == "code")
        {
            audit(new(DateTimeOffset.Now, "one-time code", host, "code", true, "typed by the person"));
            var typed = JsonSerializer.Deserialize<string>(await web!.CoreWebView2.ExecuteScriptAsync(Vault.FillScript(null, "code", form.Code, host)));
            return typed == "ok" ? $"Typed the code the person entered into {host}. Click the page's verify or continue button."
                : $"Error: {typed}. Ask the person to type the code in the Browser tab, then continue when they say they are done.";
        }
        var existing = Vault.Load(store);
        var label = existing.FirstOrDefault(e => Vault.HostMatches(e.Site, host))?.Label ?? Vault.LabelFor(host, existing);
        Vault.Add(store, label, host, form.Username, form.Password, form.Totp);
        var code = form.Totp.Length > 0;
        if (web is null)
            return $"Saved the person's login for {host} as '{label}'. In {BrowserTool.Own.Name} type {{{{vault:{label}.username}}}} and {{{{vault:{label}.password}}}}" +
                (code ? $", and {{{{vault:{label}.code}}}} for the 2FA code." : ".");
        var entries = Vault.Load(store);
        var filled = new List<string>();
        foreach (var field in new[] { "username", "password" })
            if ((await SignInAsync(web, label, field, null, entries, audit)).StartsWith("Filled", StringComparison.Ordinal)) filled.Add(field);
        return $"The person entered a login for {host}; it is saved as '{label}'. " +
            (filled.Count > 0 ? $"Filled the {string.Join(" and ", filled)}. Click the page's sign-in button. " : "") +
            $"For any later username, password{(code ? " or 2FA code" : "")} box on this site, call browser_sign_in with label '{label}'.";
    }

    // The form itself: AgentDeck's own window, so the values go straight to the vault and never through a model or the chat.
    private LoginForm? ShowLoginForm(string kind, string host, string reason, string username, CancellationToken ct)
    {
        LoginForm? result = null;
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(new TextBlock { Text = kind == "code" ? $"Enter the code {host} sent you" : $"Sign in to {host}", FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock
        {
            Text = (reason.Length > 0 ? "The agent asks: " + reason[..Math.Min(300, reason.Length)] + "\n\n" : "") +
                (kind == "code" ? "AgentDeck types it into the page. The agent never sees it."
                    : $"Saved to your vault, encrypted for this Windows user. AgentDeck types it on {host} only; the agent never sees it."),
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 6, 0, 12),
        });
        var user = new TextBox { Text = username, Margin = new Thickness(0, 4, 0, 8) };
        var pass = new PasswordBox { Margin = new Thickness(0, 4, 0, 8) };
        var totp = new PasswordBox { Margin = new Thickness(0, 4, 0, 8) };
        var code = new PasswordBox { Margin = new Thickness(0, 4, 0, 8) };
        var error = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
        if (kind == "code") { body.Children.Add(new TextBlock { Text = "Code" }); body.Children.Add(code); }
        else
        {
            body.Children.Add(new TextBlock { Text = "Username or email" }); body.Children.Add(user);
            body.Children.Add(new TextBlock { Text = "Password" }); body.Children.Add(pass);
            body.Children.Add(new TextBlock { Text = "2FA setup key (optional, so AgentDeck can make the codes)" }); body.Children.Add(totp);
        }
        body.Children.Add(error);
        var submit = new Button { Content = kind == "code" ? "Enter code" : "Save and sign in", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(8, 0, 0, 0) };
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), Children = { submit, cancel } });
        var dialog = new Window
        {
            Owner = LiveOwner(this), Title = "AgentDeck · Vault · Secure form", Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("Panel"), Content = body,
        };
        submit.Click += (_, _) =>
        {
            if (kind == "code" && code.Password.Trim().Length < 4) { error.Text = "Enter the whole code."; return; } // shorter text could not be scrubbed from replies
            if (kind == "login" && pass.Password.Length == 0) { error.Text = "Enter the password."; return; }
            if (kind == "login" && totp.Password.Trim().Length > 0)
                try { Vault.Totp(totp.Password, DateTimeOffset.UtcNow); } catch (InvalidOperationException ex) { error.Text = ex.Message; return; }
            result = new(user.Text.Trim(), pass.Password, totp.Password.Trim(), code.Password.Trim());
            dialog.Close();
        };
        dialog.Loaded += (_, _) => (kind == "code" ? (Control)code : username.Length > 0 ? pass : user).Focus();
        using var cancelled = ct.Register(() => Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }));
        Notify(NotifyEvent.Calling, kind == "code" ? "Agent needs a sign-in code" : "Agent needs you to sign in to " + host);
        dialog.ShowDialog();
        return result;
    }

    // Added to browser_open and browser_read replies, so every model notices a sign-in page and knows which tool to call.
    private async Task<string> SignInHint(WebView2 web)
    {
        if (web.Source is not { Scheme: "http" or "https" } page) return "";
        var kind = JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync(Vault.SignInProbe)) ?? "";
        if (kind.Length == 0) return "";
        var saved = Vault.Load(store).FirstOrDefault(e => Vault.HostMatches(e.Site, page.IdnHost));
        return "\n\n[AgentDeck: " + (kind == "code"
            ? saved?.Totp is not null ? $"this page asks for a 2FA code. Call browser_sign_in with label '{saved.Label}' and field code.]"
                : "this page asks for a code. Call browser_ask_login with kind code; the person types it in a secure form.]"
            : saved is not null ? $"this page asks you to sign in. A login is saved as '{saved.Label}': call browser_sign_in.]"
                : $"this page asks you to sign in and nothing is saved for {page.IdnHost}. Call browser_ask_login; the person signs in through a secure form.]");
    }
}
