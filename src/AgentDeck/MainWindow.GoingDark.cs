using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;

namespace AgentDeck;

// Going Dark: applies the switch (local-only routing and the uncensored model come from IsLocalOnly and Runtime's Explicit check).
public partial class MainWindow
{
    private (bool On, bool Tor, string Vpn) darkApplied;
    private Process? torProcess;
    private bool? torVerified;

    // The top-bar moon: one click turns Going Dark on or off; the theme follows in ApplyGoingDark.
    private void ToggleGoingDark(object sender, RoutedEventArgs e)
    {
        settings = settings with { GoingDark = !settings.GoingDark };
        store.Save("settings", settings);
        ApplyGoingDark();
        RefreshChips();
        // Swapping to or from the Tor profile closes the browser tabs; a closing WebView takes focus with it and Windows hands it to another app.
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Dispatcher.BeginInvoke(() => Activate(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        ComposerStatus.Text = settings.GoingDark ? GoingDark.Summary + " Cloud requests need approval each turn." : "Going Dark is off. Your theme, cloud agents and connectors are back.";
    }

    private void DarkRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        EditSettings("Going Dark");
    }

    private void ShowDarkButton()
    {
        var on = settings.GoingDark;
        DarkGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, on ? "Mint" : "Text");
        DarkButton.ToolTip = (on ? "Going Dark is on: local uncensored models, Tor and the dark theme. Click to turn it off." : "Going Dark is off. Click for local uncensored models, Tor and the dark theme.") + " Right-click for its settings.";
        AutomationProperties.SetItemStatus(DarkButton, on ? "On" : "Off");
    }

    // Callbacks originating outside the request ExecutionContext inherit only
    // this deny guard, never the approval. A toggle mid-run cannot unseal them.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> darkRuns = new();

    private void UpdateDarkCloudPick()
    {
        if (settings.GoingDark && ActiveAgent is { } agent && Thinker.Parse(agent.Thinker) is { Cloud: true })
            ComposerStatus.Text = $"{agent.Name} uses a cloud model. Going Dark will ask before each off-PC request.";
    }

    private bool ConfirmDarkTurn(GoingDark.Turn turn, Project chat, string? thinker, bool apps)
    {
        if (!GoingDark.Turn.Dark(settings.GoingDark) || GoingDark.Turn.Cloud(chat.Id)) return true;
        var selected = Thinker.Parse(thinker);
        var remote = selected?.Cloud == true || thinker == "Hermes" && !HermesClient.OnThisPc(HermesSettings)
            || thinker == "Ultron" && !UltronClient.OnThisPc(UltronSettings);
        var named = selected?.Model is { } model ? roster.Models.FirstOrDefault(m => m.Name == model || m.Label == model || m.Id == model) : null;
        var device = named is { Source: not "local" } && !remote ? named.Source : PreferredDevice();
        if (named is { Source: "local" } && !GoingDark.OnPc(named)) remote = true;
        var rental = !remote && !apps && settings.GoingDarkAllowRental && device.Length > 0 && device != "local" &&
            device != OpenRouter.Source && roster.Models.Any(m => m.Source == device) ? device : null;
        if (!remote && !apps && (rental is null || GoingDark.Turn.Device(chat.Id) == rental)) return true;
        if (ChatLocalOnly(chat.Id) || LeadershipFor(chat.Id).Local == LocalPolicy.Strict || DelegationChain.Current.LocalOnly ||
            routineRunning || silentPrompt || jarvisWorking || project?.Id != chat.Id || GoingDark.Turn.Owner != chat.Id)
        {
            ComposerStatus.Text = "This request must stay on this PC. Choose a local model without connected apps.";
            return false;
        }
        var target = rental is not null ? roster.Models.First(m => m.Source == rental).Device :
            apps ? "a connected app and a cloud model" : thinker;
        var detail = $"This request would use {target}. The prompt, relevant conversation history, instructions, attachments and tool results may leave this PC. " +
            (rental is null ? "Routing may use another eligible cloud provider if the first is unavailable. " : "Only this selected remote device is allowed. ") +
            "Provider charges may apply. Allow this one request? The next message starts local again.";
        if (DeckBox.Show(this, detail, "Going Dark · allow once?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
            project?.Id != chat.Id || !settings.GoingDark)
        {
            ComposerStatus.Text = "Cloud access declined. No request was sent.";
            return false;
        }
        turn.Approve(chat.Id, ChatLocalOnly(chat.Id) || LeadershipFor(chat.Id).Local == LocalPolicy.Strict, rental);
        return GoingDark.Turn.Cloud(chat.Id) || rental is not null && GoingDark.Turn.Device(chat.Id) == rental;
    }

    internal void ApplyGoingDark()
    {
        ShowDarkButton();
        UpdateDarkCloudPick();
        FlightRecorder.Off = settings.TelemetryOff;
        BrowserTool.Enabled = settings.BrowserAccess && !settings.GoingDark; // the person's own Chrome stays out of Going Dark
        (bool On, bool Tor, string Vpn) now = (settings.GoingDark, GoingDark.BrowserTor(settings), settings.GoingDark ? settings.VpnClient : "");
        var was = darkApplied;
        darkApplied = now;
        if (was.Tor != now.Tor) SwitchBrowserTor(now.Tor);
        if (now.Vpn.Length > 0 && now.Vpn != was.Vpn && !GoingDark.VpnUp()) StartVpn(now.Vpn);
        if (was.On != now.On)
        {
            RefreshSidebar(); // hidden chats come and go
            ApplyAppearance();
            if (was.On || now.On) Log(now.On ? GoingDark.Summary : "Going Dark is off.");
        }
    }

    /// <summary>Daemon mode: installs the pinned Tor Expert Bundle into AgentDeck's own tor folder the first time, then starts tor.exe.
    /// A custom TorDir is the user's: nothing is downloaded into it.</summary>
    private async Task StartTorDaemonAsync()
    {
        var dir = settings.TorDir.Length > 0 ? settings.TorDir : GoingDark.DefaultTorDir;
        try
        {
            if (settings.TorDir.Length == 0 && await GoingDark.InstallTorAsync(dir, text => Dispatcher.Invoke(() => ComposerStatus.Text = "Going Dark: " + text), CancellationToken.None))
                Log("Going Dark: installed the Tor Expert Bundle 16.0.4 (SHA-256 checked) in " + dir);
            torProcess = GoingDark.StartTor(dir);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or System.Net.Http.HttpRequestException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        { Log("Going Dark: Tor did not start: " + ex.Message); }
        finally { ComposerStatus.Text = ""; }
        if (torProcess is null) Log($"Going Dark: no tor.exe in {dir}. Put the Tor Expert Bundle there, or switch Tor to browser and run Tor Browser.");
        await CheckTorAsync();
    }

    // The browser profile cannot switch proxies in place: close every tab, and new tabs open in the matching profile.
    private void SwitchBrowserTor(bool on)
    {
        while (BrowserTabCount > 0) CloseBrowserTab(0);
        torVerified = null;
        if (on)
        {
            if (GoingDark.TorPort(settings) == GoingDark.TorDaemonPort && torProcess is not { HasExited: false }) { _ = StartTorDaemonAsync(); return; }
            _ = CheckTorAsync();
            return;
        }
        try { if (torProcess is { HasExited: false }) torProcess.Kill(); }
        catch (InvalidOperationException) { }
        torProcess = null;
        torEnvironment = null;
        _ = ClearTorProfileAsync();
    }

    // Never claim Tor without checking: ask check.torproject.org through the same SOCKS port the browser uses.
    private async Task CheckTorAsync()
    {
        var port = GoingDark.TorPort(settings);
        if (port == GoingDark.TorDaemonPort) await Task.Delay(TimeSpan.FromSeconds(8)); // tor.exe needs a moment to build its first circuit
        torVerified = await GoingDark.VerifyTorAsync(port, CancellationToken.None);
        var line = torVerified switch
        {
            true => "Going Dark: check.torproject.org confirms the browser's traffic leaves through Tor.",
            false => "Going Dark: check.torproject.org says this is NOT Tor. Do not rely on the browser for privacy.",
            _ => $"Going Dark: Tor is not answering on port {port}. Start Tor Browser (or tor.exe in daemon mode); until then the browser loads nothing.",
        };
        await Dispatcher.InvokeAsync(() => { Log(line); ComposerStatus.Text = line; });
    }

    private async Task ClearTorProfileAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(3)); // the browser process lets go of its files after the last tab closes
        try { Directory.Delete(Path.Combine(data, "webview-tor"), true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Going Dark: the Tor browser profile is still in use; it is cleared next time: " + ex.Message); }
    }

    private void StartVpn(string client)
    {
        if (GoingDark.VpnLaunch(client, settings.WireguardConf) is not { } launch)
        {
            Log($"Going Dark: {client} is not installed where AgentDeck looks" + (client == "wireguard" && settings.WireguardConf.Length == 0 ? ", or no tunnel file is set." : "."));
            return;
        }
        var start = new ProcessStartInfo(launch.File) { UseShellExecute = false };
        foreach (var arg in launch.Args) start.ArgumentList.Add(arg);
        try { Process.Start(start)?.Dispose(); Log($"Going Dark: started {client}. AgentDeck's network tools wait for the VPN adapter."); }
        catch (System.ComponentModel.Win32Exception ex) { Log($"Going Dark: {client} did not start ({ex.Message}). Connect it yourself; network tools stay blocked until it is up."); }
    }

    private string GoingDarkStatus() => !settings.GoingDark ? "Going Dark is off." :
        $"VPN {(GoingDark.VpnUp() ? "connected" : settings.VpnClient.Length == 0 ? "not chosen" : "not connected, network tools blocked")}. " +
        (!settings.GoingDarkTor ? "Tor browser off." : torVerified switch { true => "Tor confirmed by check.torproject.org.", false => "Tor check failed.", _ => "Tor not checked yet." });
}
