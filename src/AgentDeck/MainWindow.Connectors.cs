using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Connectors panel: Composio, Obsidian, AgentPhone and Orgo as MCP servers for every agent (AgentMail's key lives in Email and phone);
// phone-harness as a CLI agents can run in the Terminal.
public partial class MainWindow
{
    private List<ConnectorState> connectors = [];

    private void LoadConnectors()
    {
        connectors = store.Load<List<ConnectorState>>("connectors", []);
        foreach (var legacy in connectors.Where(c => c.Id is "agentmail" or "agentphone" && c.Secret is not null))
        {
            var service = legacy.Id == "agentmail" ? "email" : "phone";
            if (store.Load<CommunicationAccount?>("communication:" + service, null) is null) store.Save("communication:" + service, new CommunicationAccount(legacy.On, legacy.Secret));
        }
        FollowBrainSwitch();
        if (Cloud.Session is not null || Connectors.Personal) _ = RefreshAppsAsync();
        remoteOwner = store.Load<string?>("remote-owner", null);
        if (store.Load("remote", false))
        {
            try { StartRemote(); }
            catch (System.Net.HttpListenerException ex) { Log("Phone access could not start: " + ex.Message); }
            if (RemoteOwner is null) // turned on before owner checks existed: learn the account, and refuse everyone until then
                _ = Task.Run(async () => { try { var owner = (await TailscaleServeAsync(null)).Owner; await Dispatcher.InvokeAsync(() => RemoteOwner = owner); } catch (Exception ex) { Log("Phone access could not read your Tailscale account: " + ex.Message); } });
        }
    }

    // Second brain search has one switch, the BrainSearch setting; the "brain" connector follows it. It reaches agents only once qmd runs (Connectors.BrainUp).
    private void FollowBrainSwitch()
    {
        connectors = connectors.Where(c => c.Id != "brain").Append(new ConnectorState("brain", settings.BrainSearch, null)).ToList();
        Connectors.Apply(Connectors.ForAgents(connectors));
    }

    internal string ConnectorHint()
    {
        var on = Connectors.Active.Where(a => ActiveAgent?.Connections is not { } ids || ids.Contains(a.Id)).Select(a => Connectors.NameOf(a.Id)).ToList();
        var hint = on.Count == 0 ? "" : $"Configured MCP services for Codex and Claude: {string.Join(", ", on)}. Use available tools when the task needs them.\n";
        if (Cloud.Session is not null || Connectors.Personal)
            hint += (Connectors.Connected.Count > 0 ? $"Connected apps (use them through the {Connectors.AppsServer} server's tools): {string.Join(", ", Connectors.ConnectedNames)}. " : "")
                + "When a task needs an app that is not connected, call app_connect with its name; it shows the person a Connect card and waits. Never paste connect links.\n";
        if (store.Load("phone-harness", false) && (ActiveAgent?.Connections is not { } ids || ids.Contains(Connectors.PhoneHarness)))
            hint += "The user's Android phone is reachable with the phone-harness CLI (run it with terminal_run; start with `phone-harness doctor`). Ask before sending messages or calls from the phone.\n";
        return hint;
    }

    private async Task SignInConnector(string id, string url, Button button, TextBlock status, CheckBox? on, string provider = "Codex")
    {
        button.IsEnabled = false;
        status.Text = $"Finish signing in for {provider} in your browser…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var who = await Connectors.SignInAsync(id, url, data, timeout.Token, provider);
            var providers = SaveConnectorLogin(id, url, who);
            if (on is not null) on.IsChecked = true;
            status.Text = $"Connected for {string.Join(" and ", providers)}. Saved automatically.";
            button.Content = $"Reconnect {who}";
            RefreshOverview();
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            status.Text = ex is OperationCanceledException ? "Sign-in timed out. Retry for this agent; other saved connections are unchanged." : ShortError(ex);
        }
        finally { button.IsEnabled = true; }
    }

    internal string[] SaveConnectorLogin(string id, string url, string provider)
    {
        var saved = connectors.FirstOrDefault(c => c.Id == id);
        var providers = (saved?.OAuthProviders ?? (saved?.SignedIn == true ? new[] { "Codex", "Claude" } : [])).Append(provider).Distinct().ToArray();
        connectors = connectors.Where(c => c.Id != id).Append((saved ?? new ConnectorState(id, true, null, url)) with { On = true, SignedIn = true, OAuthProviders = providers }).ToList();
        store.Save("connectors", connectors);
        Connectors.Apply(Connectors.ForAgents(connectors));
        RefreshOverview();
        return providers;
    }

    // Any other MCP server by URL: no key (sign in with MCP or open servers) or a header key.
    private FrameworkElement CustomServers()
    {
        var section = new StackPanel();
        var list = new StackPanel();
        foreach (var server in connectors.Where(c => c.Name is not null))
        {
            var remove = new Button { Content = "Remove", Style = (Style)FindResource("QuietButton"), Padding = new Thickness(8, 4, 8, 4) };
            var id = server.Id;
            remove.Click += (_, _) =>
            {
                connectors = connectors.Where(c => c.Id != id).ToList();
                store.Save("connectors", connectors);
                Connectors.Apply(Connectors.ForAgents(connectors));
                RefreshOverview();
                ShowConnectors(this, new RoutedEventArgs());
            };
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(new TextBlock { Text = $"{server.Name}  ·  {server.Url}", TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            list.Children.Add(row);
        }
        TextBox Field(string name) { var t = new TextBox { MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 6) }; System.Windows.Automation.AutomationProperties.SetName(t, name); return t; }
        var name = Field("Server name");
        var url = Field("Server URL");
        var header = Field("Header name (optional)");
        var key = new PasswordBox { MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(key, "Header value (optional)");
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted") };
        var add = new Button { Content = "Add server", Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        add.Click += async (_, _) =>
        {
            var label = name.Text.Trim();
            var id = new string(label.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
            if (id.Length == 0 || !Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            {
                status.Text = "Give it a name and an http(s) MCP URL.";
                return;
            }
            if (Connectors.All.Any(d => d.Id == id) || id == DeckTools.Server || id == BrowserTool.Server || connectors.Any(c => c.Id == id))
            {
                status.Text = "That server name is already in use. Choose a different name.";
                return;
            }
            if ((header.Text.Trim().Length > 0) != (key.Password.Length > 0))
            {
                status.Text = "Enter both the header name and its value, or leave both empty.";
                return;
            }
            var headers = header.Text.Trim().Length > 0 && key.Password.Length > 0 ? new Dictionary<string, string> { [header.Text.Trim()] = Connectors.Protect(key.Password) } : null;
            connectors = connectors.Where(c => c.Id != id).Append(new ConnectorState(id, true, null, uri.ToString(), headers, false, label)).ToList();
            store.Save("connectors", connectors);
            Connectors.Apply(Connectors.ForAgents(connectors));
            if (headers is null) await SignInConnector(id, uri.ToString(), add, status, null); // OAuth servers ask in the browser; open servers just work
            else status.Text = "Added. Saved automatically.";
            RefreshOverview();
        };
        Section(section, "Custom MCP servers", list, new TextBlock { Text = "Name", FontSize = 12 }, name, new TextBlock { Text = "MCP URL", FontSize = 12 }, url,
            new TextBlock { Text = "Key header and value, only if the server wants a key", FontSize = 12 }, header, key, add, status);
        return section;
    }

    private void ShowConnectors(object sender, RoutedEventArgs e)
    {
        SettingsTitle.Text = "Connectors";
        var body = SettingsBody;
        body.Children.Clear();
        TextBlock Muted(string text) => new() { Text = text, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
        Button Link(string text, string url)
        {
            var b = new Button { Content = text, Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
            b.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return b;
        }
        body.Children.Add(Muted("Codex and Claude receive the services you turn on. Sign in separately for each (no key) or paste an API key. Local models do not use these hosted MCP servers. Keys stay encrypted for your Windows account."));
        var rows = new List<(ConnectorDef Def, CheckBox On, PasswordBox Key)>();
        var native = new WrapPanel();
        var emailPhone = new Button { Content = "Email and phone setup", Margin = new Thickness(0, 0, 6, 8) }; emailPhone.Click += ShowCommunications; native.Children.Add(emailPhone);
        body.Children.Add(native);
        foreach (var def in Connectors.All)
        {
            if (def.Id is "agentmail") continue; // its key and inboxes live in Email and phone, which works across all task adapters
            var saved = connectors.FirstOrDefault(c => c.Id == def.Id);
            if (def.Keyless)
            {
                var brain = new Button { Content = "Second brain settings", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
                brain.Click += (_, _) => EditSettings("Second brain");
                Section(body, def.Name, Muted(def.What), Muted(def.Cost),
                    Muted(!settings.BrainSearch ? "Off. Turn it on in Settings, Second brain." : Connectors.BrainUp ? "On. Running on this PC." : "On. Starts with your second brain. Needs Node.js 22; AgentDeck installs it the first time."), brain);
                continue;
            }
            var on = new CheckBox { Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { Brand.Badge(def.Name, 22), new TextBlock { Text = def.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } }, IsChecked = saved?.On == true };
            var key = new PasswordBox { Margin = new Thickness(0, 4, 0, 4), MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = def.KeyLabel };
            System.Windows.Automation.AutomationProperties.SetName(key, def.KeyLabel);
            rows.Add((def, on, key));
            var items = new List<UIElement> { on, Muted(def.What), Muted(def.Cost) };
            if (def.SignIn is { } signInUrl)
            {
                var status = Muted(saved?.SignedIn == true ? $"Connected for {string.Join(" and ", saved.OAuthProviders ?? ["Codex", "Claude"])}." : "Sign in separately for each agent. Each login is saved immediately.");
                var buttons = new WrapPanel();
                foreach (var provider in new[] { "Codex", "Claude" })
                {
                    var signIn = new Button { Content = $"Connect {provider}", IsEnabled = Connectors.OnPath(provider.ToLowerInvariant()), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 2, 6, 4) };
                    signIn.Click += async (_, _) => await SignInConnector(def.Id, signInUrl, signIn, status, on, provider);
                    buttons.Children.Add(signIn);
                }
                items.Add(buttons);
                if (saved?.Secret is null)
                {
                    var refresh = new Button { Content = "Refresh saved Codex login", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
                    refresh.Click += async (_, _) =>
                    {
                        refresh.IsEnabled = false;
                        status.Text = "Checking the saved login…";
                        try
                        {
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                            var count = await Connectors.VerifyCodexAsync(def.Id, signInUrl, Workspace, timeout.Token);
                            SaveConnectorLogin(def.Id, signInUrl, "Codex");
                            on.IsChecked = true;
                            status.Text = $"Connected for Codex. {count} tools available. Saved automatically.";
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
                        { status.Text = ShortError(ex); }
                        finally { refresh.IsEnabled = true; }
                    };
                    items.Add(refresh);
                }
                items.Add(status);
            }
            if (def.Id == "agentphone")
            {
                // An AgentPhone key powers the built-in phone tool instead; it is entered in Email and phone.
                items.Add(Muted("Or use an AgentPhone key: Email and phone setup above."));
                Section(body, def.Name, items.ToArray());
                continue;
            }
            items.Add(new TextBlock { Text = (def.SignIn is null ? "" : "Or paste an API key: ") + (saved?.Secret is null ? def.KeyLabel : def.KeyLabel + " (saved; leave empty to keep it)"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
            items.Add(key);
            items.Add(Link("Get a key", def.Signup));
            Section(body, def.Name, items.ToArray());
        }
        var remoteOn = store.Load("remote", false);
        var remoteState = Muted(remoteOn ? "On. Open the address below on any device signed in to your tailnet." : "Off.");
        var remoteButton = new Button { Content = remoteOn ? "Turn off phone access" : "Turn on phone access", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
        remoteButton.Click += async (_, _) =>
        {
            remoteButton.IsEnabled = false;
            try
            {
                var turnOn = !store.Load("remote", false);
                if (turnOn) StartRemote(); else StopRemote();
                var (address, owner) = await TailscaleServeAsync(turnOn);
                if (turnOn && owner is null) throw new InvalidOperationException("Tailscale did not say which account it is signed in with. Sign in to Tailscale and try again.");
                RemoteOwner = owner;
                store.Save("remote", turnOn);
                remoteState.Text = turnOn ? $"On: {address} (only {owner} can open it)" : "Off.";
                remoteButton.Content = turnOn ? "Turn off phone access" : "Turn on phone access";
                Log(turnOn ? $"Phone access on at {address}" : "Phone access off");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Net.HttpListenerException or System.Text.Json.JsonException or KeyNotFoundException)
            {
                remoteState.Text = ShortError(ex);
                StopRemote();
            }
            finally { remoteButton.IsEnabled = true; }
        };
        Section(body, "Phone access (Tailscale)", Muted("Chat with your agents from your phone over Tailscale serve: private to your tailnet, never public."), remoteState, remoteButton);
        body.Children.Add(CustomServers());
        var phone = new CheckBox { Content = new TextBlock { Text = "Let agents use phone-harness", FontWeight = FontWeights.SemiBold }, IsChecked = store.Load("phone-harness", false) };
        Section(body, "Phone (phone-harness)", phone,
            Muted("Agents drive your own Android phone over adb (iPhone needs a Mac). Install it once, then run `phone-harness doctor` in the Terminal tab."),
            Muted(Connectors.OnPath(Connectors.PhoneHarness) ? "phone-harness is installed." : "phone-harness is not on PATH yet."),
            Link("Install guide", "https://github.com/phone-harness/phone-harness"));
        var error = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0) };
        var save = new Button { Content = "Save connectors", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            error.Text = "";
            try
            {
                var next = new List<ConnectorState>();
                foreach (var (def, on, key) in rows)
                {
                    var saved = connectors.FirstOrDefault(c => c.Id == def.Id);
                    var typed = key.Password.Trim();
                    var state = typed.Length > 0 ? new ConnectorState(def.Id, on.IsChecked == true, Connectors.Protect(typed))
                        : saved is null ? new ConnectorState(def.Id, false, null) : saved with { On = on.IsChecked == true };
                    if (state.On && state.Secret is null && !state.SignedIn && !def.Keyless) throw new InvalidOperationException($"{def.Name}: sign in with MCP or paste its key.");
                    if (def.Id == "composio" && state.On && !state.SignedIn && (typed.Length > 0 || state.Url is null) && !Connectors.Unprotect(state.Secret!).StartsWith("ck_", StringComparison.Ordinal))
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        var (url, headers) = await Connectors.ComposioSessionAsync(Connectors.Unprotect(state.Secret!), timeout.Token);
                        state = state with { Url = url, Headers = headers.ToDictionary(h => h.Key, h => Connectors.Protect(h.Value)) };
                    }
                    next.Add(state);
                }
                // Custom servers, AgentMail (kept for Email and phone) and the second brain switch are not rows here: keep them as saved.
                connectors = next.Concat(connectors.Where(c => c.Name is not null || c.Id is "agentmail" or "brain")).ToList();
                store.Save("connectors", connectors);
                store.Save("phone-harness", phone.IsChecked == true);
                Connectors.Apply(Connectors.ForAgents(connectors));
                RefreshOverview();
                Log($"Connectors: {(Connectors.Active.Count == 0 ? "none" : string.Join(", ", Connectors.Active.Select(a => a.Id)))}");
                CloseSettings(this, new RoutedEventArgs());
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or OperationCanceledException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or FormatException)
            {
                error.Text = ShortError(ex);
            }
            finally { save.IsEnabled = true; }
        };
        body.Children.Add(save);
        body.Children.Add(error);
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
    }
}
