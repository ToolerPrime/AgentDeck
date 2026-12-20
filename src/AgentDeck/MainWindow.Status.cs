using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

// Connection state, said the same way everywhere: providers, keys, connectors, the side panel card and setup.
public partial class MainWindow
{
    /// <summary>Repaints the open Settings page's sign-in pills when a health check finishes.</summary>
    private Action? healthPainted;

    /// <summary>Why a connector's last sign-in or save failed, shown on its row and in the side panel until the next try.</summary>
    private readonly Dictionary<string, string> connectorProblems = [];

    /// <summary>A named key: OpenRouter and Venice are checked live, any other saved key is Saved (not checked).</summary>
    private static Task<ConnStatus> KeyCheck(string name)
    {
        if (Vault.Key(name) is not { } key) return Task.FromResult(new ConnStatus(ConnState.NotConnected, "Not connected"));
        var id = name.ToUpperInvariant() + ":" + key.GetHashCode();
        return name.ToUpperInvariant() switch
        {
            OpenRouter.KeyName => LiveCheck.Run(id, () => LiveCheck.OpenRouterKey(key)),
            Venice.KeyName => LiveCheck.Run(id, () => LiveCheck.VeniceKey(key)),
            _ => Task.FromResult(new ConnStatus(ConnState.Saved, "Saved")),
        };
    }

    /// <summary>Codex and Claude Code as the last health check left them; the sidebar rows hold its words.</summary>
    private ConnStatus CliState(bool claude)
    {
        var (command, paused, ready, words) = claude ? ("claude", settings.ClaudePaused, roster.Claude, ClaudeHealth.Text) : ("codex", settings.CodexPaused, roster.Codex, CodexHealth.Text);
        if (ToolPath.Find(command) is null) return new(ConnState.NotConnected, "Not installed");
        if (paused) return new(ConnState.NotConnected, "Paused");
        if (ready) return new(ConnState.Connected, "Signed in");
        if (words.Length == 0 || words.EndsWith(StatusPill.Checking, StringComparison.Ordinal)) return new(ConnState.Checking, StatusPill.Checking);
        if (words.Contains("sign in", StringComparison.OrdinalIgnoreCase)) return new(ConnState.NotConnected, "Not signed in");
        if (words.Contains("usage credits", StringComparison.Ordinal)) return new(ConnState.Saved, "Confirm usage credits are off");
        if (!claude && words.Contains('\n')) return new(ConnState.Failed, "Signed in, out of usage for now"); // the plan answered, its limits did not allow a run
        var reason = words.Contains(" · ") ? words[(words.IndexOf(" · ", StringComparison.Ordinal) + 3)..] : words;
        return new(ConnState.Failed, reason.Split('\n')[0]);
    }

    private static ConnStatus CliAgentState(CliAgent agent) =>
        agent.Ready ? new(ConnState.Connected, "Signed in") : ToolPath.Find(agent.Command) is null ? new(ConnState.NotConnected, "Not installed") : new(ConnState.NotConnected, "Not signed in");

    /// <summary>Installs the CLI if needed and runs its own browser sign-in in a console window. True once installed and the window closed cleanly.</summary>
    private async Task<bool> SetUpCliAgentAsync(CliAgent agent)
    {
        var exit = -1;
        try
        {
            var script = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes($"$Host.UI.RawUI.WindowTitle = 'Set up {agent.Label}'; {agent.SetupScript}"));
            using var setup = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {script}") { UseShellExecute = true });
            if (setup is not null) { await setup.WaitForExitAsync(); exit = setup.ExitCode; }
        }
        catch (System.ComponentModel.Win32Exception) { }
        RefreshPath();
        return exit == 0 && ToolPath.Find(agent.Command) is not null;
    }

    /// <summary>Codex, Claude Code, Gemini CLI and Grok Build on the Providers page: each one's state and the button that fits it.</summary>
    private UIElement[] AgentSignInRows()
    {
        healthPainted = null; // Settings builds its pages afresh each time it opens
        var rows = new List<UIElement>();
        foreach (var claude in new[] { false, true })
        {
            var (name, command, url) = claude ? ("Claude Code", "claude", "https://claude.com/claude-code") : ("Codex", "codex", "https://developers.openai.com/codex/cli");
            var pill = StatusPill.Make(CliState(claude), name);
            var action = new Button();
            var busy = false;
            void Paint()
            {
                if (busy) return;
                var now = CliState(claude);
                StatusPill.Set(pill, now, name);
                action.Content = now.Text switch { "Not installed" => "Install", "Not signed in" => "Sign in", _ => "Sign in again" };
                action.Visibility = now.State == ConnState.Checking || now.Text == "Paused" ? Visibility.Collapsed : Visibility.Visible;
            }
            action.Click += async (_, _) =>
            {
                RefreshPath();
                if (ToolPath.Find(command) is null) { OpenPage(url); return; }
                busy = true; action.IsEnabled = false;
                StatusPill.Set(pill, ConnState.Checking, "Finish signing in in the window that opened", name);
                var signedIn = await SignInCliAsync(claude);
                busy = false; action.IsEnabled = true;
                if (!signedIn) { StatusPill.Set(pill, ConnState.Failed, "Sign-in did not finish", name); action.Content = "Sign in"; return; }
                StatusPill.Set(pill, ConnState.Checking, StatusPill.Checking, name);
                UpdateHealth();
            };
            Paint();
            healthPainted += Paint;
            rows.Add(StatusRow(name, pill, action));
        }
        foreach (var agent in new[] { CliAgent.Gemini, CliAgent.Grok })
        {
            var pill = StatusPill.Make(CliAgentState(agent), agent.Label);
            var action = new Button();
            void Paint()
            {
                var now = CliAgentState(agent);
                StatusPill.Set(pill, now, agent.Label);
                action.Content = now.Text == "Not installed" ? "Set up" : now.State == ConnState.Connected ? "Sign in again" : "Sign in";
            }
            action.Click += async (_, _) =>
            {
                action.IsEnabled = false;
                StatusPill.Set(pill, ConnState.Checking, "Finish in the window that opened", agent.Label);
                var done = await SetUpCliAgentAsync(agent);
                action.IsEnabled = true;
                Paint();
                if (!done && !agent.Ready) StatusPill.Set(pill, ConnState.Failed, "Sign-in did not finish", agent.Label);
                UpdateHealth();
            };
            Paint();
            rows.Add(StatusRow(agent.Label, pill, action));
        }
        return [.. rows];
    }

    /// <summary>OpenRouter on the Providers page: its live key state, Sign in when there is none, Sign in again and Disconnect when there is.</summary>
    private UIElement OpenRouterRow(TextBlock note, Action refreshKeys)
    {
        var pill = StatusPill.Make(ConnState.Checking, StatusPill.Checking, "OpenRouter");
        var disconnect = new Button { Content = "Disconnect", Style = (Style)FindResource("QuietButton") };
        Button? signIn = null;
        void Paint()
        {
            signIn!.Content = Vault.Key(OpenRouter.KeyName) is null ? "Sign in" : "Sign in again";
            // An environment variable can't be removed from here; only a key saved in AgentDeck can.
            disconnect.Visibility = Vault.LoadKeys(store).Any(k => k.Name.Equals(OpenRouter.KeyName, StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed;
            StatusPill.Watch(pill, "OpenRouter", KeyCheck(OpenRouter.KeyName));
        }
        signIn = OpenRouterSignIn(note, () => { refreshKeys(); Paint(); });
        disconnect.Click += (_, _) =>
        {
            Vault.RemoveKey(store, OpenRouter.KeyName);
            LiveCheck.Forget(OpenRouter.KeyName + ":");
            note.Text = "OpenRouter disconnected. Its models leave the model list.";
            refreshKeys(); Paint(); UpdateHealth();
        };
        Paint();
        return StatusRow("OpenRouter", pill, signIn, disconnect);
    }

    /// <summary>The listed LM Studio, Lemonade or llama.cpp servers: off when none, else whether they answer now.</summary>
    private Task<ConnStatus> LocalServersCheck()
    {
        var urls = (settings.LocalServers ?? []).Select(LocalServers.Parse).OfType<Uri>().DistinctBy(u => u.AbsoluteUri).ToArray();
        if (urls.Length == 0) return Task.FromResult(new ConnStatus(ConnState.NotConnected, "Off"));
        return LiveCheck.Run("servers:" + string.Join(",", urls.Select(u => u.AbsoluteUri)), async () =>
        {
            var up = (await Task.WhenAll(urls.Select(u => LiveCheck.Answers(new Uri(u, "models"))))).Count(a => a);
            return up == urls.Length ? new(ConnState.Connected, up == 1 ? "Running" : $"{up} running")
                : new(ConnState.Failed, up == 0 ? "Not answering" : $"{up} of {urls.Length} answering");
        });
    }

    private static Task<ConnStatus> OllamaCheck() => LiveCheck.Run("ollama", async () =>
        await LiveCheck.Answers(new Uri(OllamaClient.Address, "api/version")) ? new(ConnState.Connected, "Running")
        : ToolPath.Find("ollama") is null ? new(ConnState.NotConnected, "Not installed") : new(ConnState.Failed, "Installed, not running"));

    private StackPanel OllamaGet()
    {
        var get = new Button { Content = "Get Ollama", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
        get.Click += (_, _) => OpenPage("https://ollama.com/download");
        return new StackPanel { Children = { new TextBlock { Text = "If it is installed but not running, start Ollama from the Start menu, then reopen Settings.", TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 8) }, get } };
    }

    /// <summary>Tor for Going Dark: off, answering on its port (confirmed once check.torproject.org agreed), or not answering.</summary>
    private Task<ConnStatus> TorCheck()
    {
        if (!settings.GoingDarkTor) return Task.FromResult(new ConnStatus(ConnState.NotConnected, "Off"));
        var (port, verified) = (GoingDark.TorPort(settings), torVerified);
        return Task.Run(async () => verified == false ? new ConnStatus(ConnState.Failed, "Check says this is not Tor")
            : await LiveCheck.Listening(port) ? new(ConnState.Connected, verified == true ? "Connected, confirmed" : $"Running on port {port}")
            : new(ConnState.Failed, $"Not answering on port {port}"));
    }

    private ConnStatus VpnState() => GoingDark.VpnUp() ? new(ConnState.Connected, "Tunnel up")
        : new(ConnState.NotConnected, settings.VpnClient.Length == 0 ? "Not chosen" : "Tunnel down");

    /// <summary>The Tor and VPN pills on the Going Dark page, with Start VPN while a chosen VPN is down. Returns the repaint.</summary>
    private (UIElement Tor, UIElement Vpn, Action Paint) DarkRows()
    {
        var tor = StatusPill.Make(ConnState.Checking, StatusPill.Checking, "Tor");
        var vpn = StatusPill.Make(ConnState.Checking, StatusPill.Checking, "VPN");
        var start = new Button { Content = "Start VPN", Style = (Style)FindResource("QuietButton"), Visibility = Visibility.Collapsed };
        void Paint()
        {
            StatusPill.Watch(tor, "Tor", TorCheck());
            StatusPill.Watch(vpn, "VPN", Task.Run(VpnState), now => start.Visibility = now.Text == "Tunnel down" ? Visibility.Visible : Visibility.Collapsed);
        }
        start.Click += async (_, _) =>
        {
            StartVpn(settings.VpnClient);
            StatusPill.Set(vpn, ConnState.Checking, StatusPill.Checking, "VPN");
            await Task.Delay(TimeSpan.FromSeconds(8)); // the adapter takes a moment to come up
            Paint();
        };
        return (StatusRow("Tor", tor), StatusRow("VPN", vpn, start), Paint);
    }

    /// <summary>The Jarvis voice engine: built in, installed on this PC, a voice server that answers or not, or not installed yet.</summary>
    private static Task<ConnStatus> VoiceEngineCheck(string id, bool installed, string server)
    {
        if (id == "kokoro") return Task.FromResult(new ConnStatus(ConnState.Connected, "Built in"));
        if (server.Length > 0)
            return Uri.TryCreate(server.Contains("://") ? server : "http://" + server, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
                ? LiveCheck.Run("voice:" + url.AbsoluteUri, async () => await LiveCheck.Answers(url) ? new(ConnState.Connected, "Voice server answering") : new(ConnState.Failed, "Could not reach the voice server"))
                : Task.FromResult(new ConnStatus(ConnState.Failed, "Server address is not valid"));
        return Task.FromResult(installed ? new ConnStatus(ConnState.Connected, "Installed on this PC") : new ConnStatus(ConnState.NotConnected, "Not installed"));
    }

    /// <summary>The phone the last phone-harness doctor run found connected and ready, else null.</summary>
    private volatile string? harnessPhone;

    /// <summary>Agents get phone-harness when the owner turned it on, or, until they choose, whenever a phone is connected and ready.</summary>
    private bool PhoneHarnessOn => store.Load<bool?>("phone-harness", null) ?? harnessPhone is not null;

    /// <summary>What `phone-harness doctor android` printed: the ready phone's name, or the one next step.</summary>
    internal static (ConnStatus Status, string? Phone) PhoneDoctor(int exit, string output)
    {
        var phone = Regex.Match(output, @"\[PASS\] talking to (.+?) \(") is { Success: true } m ? m.Groups[1].Value.Trim() : null;
        if (exit == 0 && phone is not null) return (new(ConnState.Connected, "Connected: " + phone), phone);
        if (output.Contains("[FAIL] adb found", StringComparison.Ordinal)) return (new(ConnState.Failed, "Install adb (Android platform tools)"), null);
        return (Regex.Match(output, @"state: ([\w-]+)\)").Groups[1].Value switch
        {
            "no-device" or "" => new(ConnState.NotConnected, "No phone connected. Plug it in with USB debugging on"),
            "unauthorized" => new(ConnState.Failed, "Tap Allow on the phone's USB debugging prompt"),
            "offline" => new(ConnState.Failed, "Phone offline. Unplug it and plug it back in"),
            "locked" => new(ConnState.Failed, "Unlock the phone"),
            var other => new(ConnState.Failed, "Phone not ready (" + other + ")"),
        }, null);
    }

    private Task<ConnStatus> PhoneHarnessCheck() => !Connectors.OnPath(Connectors.PhoneHarness)
        ? Task.FromResult(new ConnStatus(ConnState.NotConnected, "Not installed"))
        : LiveCheck.Run("phone-harness", async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                using var doctor = new ProviderProcess(Connectors.PhoneHarness, data, ["doctor", "android"], new Dictionary<string, string> { ["PHONE_HARNESS_NO_UPDATE_CHECK"] = "1" });
                var output = await doctor.ReadAllAsync(timeout.Token);
                var (status, phone) = PhoneDoctor(await doctor.ExitAsync(timeout.Token), output);
                harnessPhone = phone;
                return status;
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                harnessPhone = null;
                return new ConnStatus(ConnState.Failed, ex is OperationCanceledException ? "phone-harness doctor did not answer" : "phone-harness did not run");
            }
        });

    /// <summary>Name and pill on one line, the buttons that fit the state under them, so it fits the narrow drawer.</summary>
    private static StackPanel StatusRow(string name, Border pill, params Button[] actions)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 8), Children = {
            new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, pill } } } };
        if (actions.Length == 0) return row;
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var action in actions) { action.Margin = new Thickness(0, 0, 8, 4); buttons.Children.Add(action); }
        row.Children.Add(buttons);
        return row;
    }

    /// <summary>One connector's state for its Connectors row and the side panel card. A failed sign-in or save shows until the next try;
    /// a saved key is checked live where the service has a cheap check.</summary>
    private Task<ConnStatus> ConnectorCheck(ConnectorDef def)
    {
        static Task<ConnStatus> Now(ConnState state, string text) => Task.FromResult(new ConnStatus(state, text));
        if (def.Id == "obsidian" && !connectors.Any(c => c.Id == def.Id && c.On && c.Secret is not null))
            return Now(ConnState.NotConnected, "Optional plugin off");
        if (connectorProblems.TryGetValue(def.Id, out var problem)) return Now(ConnState.Failed, problem);
        if (def.Keyless) return !settings.BrainSearch ? Now(ConnState.NotConnected, "Off") : Connectors.BrainUp ? Now(ConnState.Connected, "Running")
            : Connectors.BrainChecked ? Now(ConnState.Failed, "Search is not running") : Now(ConnState.Checking, StatusPill.Checking);
        var saved = connectors.FirstOrDefault(c => c.Id == def.Id);
        if (saved is null || saved.Secret is null && !saved.SignedIn) return Now(ConnState.NotConnected, def.SignIn is null ? "Needs key" : "Not connected");
        if (!saved.On) return Now(ConnState.NotConnected, "Off");
        if (saved.Secret is null)
            return Now(ConnState.Connected, "Connected for " + string.Join(" and ", (saved.OAuthProviders ?? ["Codex", "Claude"]).Select(p => p.Split(' ')[0]).Distinct()));
        string key;
        try { key = Connectors.Unprotect(saved.Secret); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException) { return Now(ConnState.Failed, "Saved key unreadable. Paste it again"); }
        var id = "connector:" + def.Id + ":" + key.GetHashCode();
        return def.Id switch
        {
            "obsidian" => LiveCheck.Run(id, () => LiveCheck.ObsidianAsync(key)),
            // Connectors' app list is shared with the UI, so the check runs its steps on the UI thread.
            "composio" when key.StartsWith("ck_", StringComparison.Ordinal) => LiveCheck.Run(id, () => Dispatcher.InvokeAsync(ComposioCheckAsync).Task.Unwrap()),
            _ => Now(ConnState.Saved, "Key saved"),
        };
    }

    // Composio's own connected-apps list doubles as the key check.
    private static async Task<ConnStatus> ComposioCheckAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var apps = await Connectors.RefreshConnectedAsync(timeout.Token);
            return new(ConnState.Connected, apps.Count == 0 ? "Connected, no apps yet" : $"Connected, {apps.Count} app{(apps.Count == 1 ? "" : "s")}");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Composio did not accept", StringComparison.Ordinal)) { return new(ConnState.Failed, "Key not accepted"); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return new(ConnState.Failed, "Could not reach Composio"); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException) { return new(ConnState.Failed, ShortError(ex)); }
    }
}
