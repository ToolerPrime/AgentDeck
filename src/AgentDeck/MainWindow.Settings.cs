using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentDeck;

// Settings drawer: six groups of pages, each opening in the same panel. Every page is built once and only shown or hidden,
// so edits on one page survive a visit to another until Save. First-run setup is its own window (MainWindow.Tour.cs).
public partial class MainWindow
{
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private void ShowSettings(object sender, RoutedEventArgs e) => EditSettings();

    // Opens the list, or one page by its title: the moon, usage window, effort chip and Jarvis menus link straight to theirs.
    private void EditSettings(string? open = null)
    {
        SettingsTitle.Text = "Settings";
        var body = SettingsBody;
        body.Children.Clear();
        var muted = (Brush)FindResource("Muted");
        var quiet = (Style)FindResource("QuietButton");
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 12, LineHeight = 18, Margin = new Thickness(0, 0, 0, 8) };
        TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
        static string OnOff(CheckBox box) => box.IsChecked == true ? "on" : "off";

        // Agents and models
        var codex = new CheckBox { Content = "Pause Codex", IsChecked = settings.CodexPaused };
        var claude = new CheckBox { Content = "Pause Claude Code", IsChecked = settings.ClaudePaused };
        var local = new CheckBox { Content = "Pause local models", IsChecked = settings.LocalPaused };
        var credits = new CheckBox { Content = Wrapped("I confirmed usage credits are off in Claude Code"), IsChecked = settings.ClaudeCreditsOff,
            ToolTip = "Check /usage in the Claude Code CLI before enabling AgentDeck runs.", Margin = new Thickness(24, 2, 0, 8) };
        var llm = LlmSettings(out var applyLlm);
        var intro = Note("Provider credentials stay with their installed CLI. Claude starts paused. Projects and conversations are stored on this PC.");
        // Local OpenAI-compatible servers (LM Studio, Lemonade, llama-server): off while the list is empty.
        var servers = new TextBox { Text = string.Join(Environment.NewLine, settings.LocalServers ?? []), AcceptsReturn = true, MinHeight = 56, Margin = new Thickness(0, 4, 0, 6),
            TextWrapping = TextWrapping.NoWrap, ToolTip = "One address per line, for example http://127.0.0.1:1234/v1. Only addresses on this PC are used." };
        AutomationProperties.SetName(servers, "Local server addresses");
        var detect = new Button { Content = "Find servers running on this PC", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left };
        var serversNote = Note("Empty means off. Ollama and AgentDeck's own GGUF runtime are unaffected.");
        detect.Click += async (_, _) =>
        {
            detect.IsEnabled = false; serversNote.Text = "Looking for LM Studio, TensorFold, Lemonade, llama.cpp and Magnitude servers…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var found = await LocalServers.DetectAsync(timeout.Token);
            var listed = servers.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            servers.Text = string.Join(Environment.NewLine, listed.Concat(found).Distinct(StringComparer.OrdinalIgnoreCase));
            serversNote.Text = found.Length == 0 ? "No server answered. Start LM Studio, TensorFold, Lemonade or llama-server, then try again." : $"Found {found.Length}. Save to use their models.";
            detect.IsEnabled = true;
        };

        // Devices and tools
        var browser = new CheckBox { Content = Wrapped("Let agents use my own browser"), IsChecked = settings.BrowserAccess, ToolTip = "Needs Node.js for npx." };
        var ownBrowser = Pick(OwnBrowser.All.Select(b => b.Name).ToArray(), OwnBrowser.Saved(settings.OwnBrowser).Name);
        AutomationProperties.SetName(ownBrowser, "My own browser");
        var ownBrowserNote = Note("");
        OwnBrowser PickedBrowser() => OwnBrowser.All[Math.Max(0, ownBrowser.SelectedIndex)];
        void ShowOwnBrowser() => ownBrowserNote.Text = $"Turn on remote debugging once in {PickedBrowser().Name}, at {PickedBrowser().InspectPage}."
            + (PickedBrowser().Folder is null ? " Chrome asks before each connection." : PickedBrowser().NotReady is null ? "" : " It is off now.");
        var browserFirst = Pick(new[] { "AgentDeck's browser", "My own browser" }, settings.OwnBrowserFirst ? "My own browser" : "AgentDeck's browser");
        AutomationProperties.SetName(browserFirst, "Default browser for tasks");
        var browserFirstNote = Note("With My own browser, a chat task that needs a web page runs there, and the agent acts as you in every account you are signed in to. " +
            "Say \"in the AgentDeck browser\" to keep one task out of it. Teams, read-only agents and local-only chats always use AgentDeck's browser, and routines use no browser.");
        ownBrowser.SelectionChanged += (_, _) => ShowOwnBrowser();
        ShowOwnBrowser();
        var control = new CheckBox { Content = Wrapped("Let agents control the browser (click, type, navigate in the Browser tab)"),
            IsChecked = settings.BrowserControl, ToolTip = "Separate from your own browser. Local models drive the Browser tab directly; Codex and Claude Code use AgentDeck's own browser tools, each task in its own tab. No debugging port is opened." };
        var grokTools = new CheckBox { Content = Wrapped("Let Grok Build use AgentDeck's tools (browser, files, terminal, documents). Off by default."), IsChecked = settings.GrokTools,
            ToolTip = "Grok's own shell and file tools stay off. It calls AgentDeck's tools instead, and each one asks here like Claude and Codex do." };
        var trustedNote = new TextBlock { Text = "Sites agents may download from without asking, one per line (a site covers its subdomains). The download card's Always allow adds to this.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Foreground = (Brush)FindResource("Muted") };
        var trusted = new TextBox { Text = string.Join(Environment.NewLine, settings.TrustedDownloadSites ?? []), AcceptsReturn = true, MinHeight = 44, Margin = new Thickness(0, 4, 0, 6), TextWrapping = TextWrapping.NoWrap };
        AutomationProperties.SetName(trusted, "Trusted download sites");
        var searxNote = new TextBlock { Text = "Your own SearXNG address, for searching without opening a browser (optional; its settings.yml must allow the json format).", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Foreground = (Brush)FindResource("Muted") };
        var searx = new TextBox { Tag = "http://127.0.0.1:8888 (blank uses the browser)", Text = settings.SearxngUrl ?? "", Margin = new Thickness(0, 4, 0, 6), ToolTip = "For example http://127.0.0.1:8888. Leave empty to search in the Browser tab." };
        AutomationProperties.SetName(searx, "SearXNG address");
        var verify = new CheckBox { Content = Wrapped("Verify tool calls on first use of each local or paired model"), IsChecked = settings.VerifyToolCalls,
            ToolTip = "Two short test messages check a simulated call and result before real tools are attached. No commands run during this check." };
        var probe = new CheckBox { Content = Wrapped("Run extended checks for multiple tool calls on first use"), IsChecked = settings.ProbeLocalModels,
            ToolTip = "Runs a short check the first time a model build is used. A model that only claims tool calling is then not given tool tasks." };
        var localFirst = new CheckBox { Content = Wrapped("When a local model fails a task, try one other proven local model before a cloud agent"), IsChecked = settings.LocalFirstRecovery };
        var computer = ComputerUsePick();
        var desktopEngine = new CheckBox { Content = Wrapped("Stricter desktop control: asks in more cases even when apps need no approval, checks that each action changed something, stops when you move the mouse or type, and adds the stop key Ctrl+Alt+Backspace." + (stopKeyNote.Length > 0 ? " " + stopKeyNote : "")), IsChecked = settings.DesktopEngine };
        var jevPress = new CheckBox { Content = Wrapped("Jev: before an agent clicks something the built-in rules do not flag, ask you unless Jev is sure it is safe (sends the task, app and control name to TypeSafe)"), IsChecked = settings.JevPressCheck,
            ToolTip = "Only adds approval cards. Needs a TYPESAFE_API_KEY. Not used in local-only chats, or when computer use is set to never ask." };

        // Appearance: the current theme by name, one row of swatches, and the rest behind "Show all".
        var userName = new TextBox { Tag = "Your name", Text = settings.UserName, Margin = new Thickness(0, 4, 0, 8), ToolTip = "Shown above every message you send, in personal and team projects." };
        var chosenTheme = Appearance.Themes.Contains(settings.Theme) ? settings.Theme : "AgentDeck";
        var themeLabel = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        var themeGrid = new WrapPanel();
        var allThemes = new Button { Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 2, 0, 4) };
        var showAllThemes = false;
        const int themeRow = 8; // swatches that fit one row of the 420 DIP drawer
        void PaintThemes()
        {
            themeLabel.Text = "Theme: " + chosenTheme;
            var chosenInRow = Array.IndexOf(Appearance.Themes, chosenTheme) < themeRow;
            for (var i = 0; i < themeGrid.Children.Count; i++)
            {
                var swatch = (Button)themeGrid.Children[i];
                var current = (string)swatch.Tag == chosenTheme;
                swatch.BorderBrush = (Brush)FindResource(current ? "Mint" : "Line");
                // Collapsed, the row is the first few themes; a pick from further down takes the last place so it stays in view.
                swatch.Visibility = showAllThemes || current || i < (chosenInRow ? themeRow : themeRow - 1) ? Visibility.Visible : Visibility.Collapsed;
            }
            allThemes.Content = showAllThemes ? "Show fewer themes" : $"Show all {themeGrid.Children.Count} themes";
        }
        foreach (var name in Appearance.Themes)
        {
            var colors = Appearance.Palette(name).Select(h => (Color)ColorConverter.ConvertFromString(h)).ToArray();
            var swatch = new Button { Tag = name, Width = 34, Height = 34, MinHeight = 0, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 6), BorderThickness = new Thickness(2),
                Background = new SolidColorBrush(colors[0]), ToolTip = name, Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(colors[6]) } };
            AutomationProperties.SetName(swatch, name + " theme");
            swatch.Click += (_, _) =>
            {
                // The drawer keeps its current look while the rest of the window previews, so its text stays readable.
                if (SettingsPanel.Background is not null && SettingsPanel.ReadLocalValue(Border.BackgroundProperty) is not Brush)
                { SettingsPanel.Background = (Brush)FindResource("Panel"); System.Windows.Documents.TextElement.SetForeground(SettingsPanel, (Brush)FindResource("Text")); SettingsClose.Foreground = (Brush)FindResource("Text"); }
                chosenTheme = name; PaintThemes(); Appearance.Apply(this, name, project?.Background, LiveViews());
            }; // live preview; Save keeps it, Close restores the saved theme
            themeGrid.Children.Add(swatch);
        }
        allThemes.Click += (_, _) => { showAllThemes = !showAllThemes; PaintThemes(); };
        PaintThemes();
        var themeHint = Note("Click a theme to preview it. Save keeps it.");
        var userBubble = new ColorChoice(settings.UserBubble, Appearance.Palette(settings.Theme)[6], "Follow theme");
        var agentBubble = new ColorChoice(settings.AgentBubble, "#2A2A2C", "Follow theme");

        var notifyUi = NotifySettingsUi(out var readNotify);

        // Routing
        ComboBox Pick(object items, object? selected) => new() { ItemsSource = (System.Collections.IEnumerable)items, SelectedItem = selected,
            Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 12) };
        var mode = Pick(Coordinator.Modes, settings.Mode);
        var manualLabel = new TextBlock { Text = "Agent for manual assignment" };
        var manual = Pick(new[] { Agent.Codex, Agent.Claude, Agent.Ollama }, settings.ManualAgent);
        var model = Pick(roster.Models.Where(m => m.Source == "local" || m.Id == settings.LocalModel || m.Name == settings.LocalModel).Select(x => x.Label).Prepend("Automatic").ToArray(), roster.Models.FirstOrDefault(m => m.Id == settings.LocalModel || m.Name == settings.LocalModel)?.Label ?? "Automatic");
        var concurrency = Pick(new[] { 1, 2, 3 }, Math.Clamp(settings.ObjectiveConcurrency, 1, 3));
        var escalate = new CheckBox { Content = Wrapped("When a model fails at a task, hand it to a better-suited model automatically"), IsChecked = settings.AutoEscalation,
            ToolTip = "Missing tools, answers without acting, errors, or code that fails the project's check move the task on, and the model that finishes leaves the other a short lesson in MODEL_LESSONS.md. Permission denials and refusals never do. An agent you named with /delegate is never swapped." };
        var perAgent = Pick(new[] { 1, 2, 3 }, Math.Clamp(settings.MaxFailedAttemptsPerAgent, 1, 3));
        var totalTries = Pick(new[] { 2, 3, 4, 5, 6 }, Math.Clamp(settings.MaxTotalAttempts, 2, 6));
        var style = Pick(Smart.OutputStyles, settings.OutputStyle);
        var jev = new CheckBox { Content = Wrapped(Smart.JevReady ? "Let Jev judge task difficulty (sends the first 4,000 characters of each prompt to TypeSafe)"
            : "Let Jev judge task difficulty (save a TYPESAFE_API_KEY under API keys first)"), IsChecked = settings.JevRouting,
            ToolTip = "Used by Smart (Jev) and Token-max modes. Without it, built-in rules judge difficulty on this PC." };
        var jevPrivacy = new CheckBox { Content = Wrapped("Jev: if a task looks like it holds private data (keys, accounts, medical or personal details), ask before sending it to a cloud model"), IsChecked = settings.JevPrivacy,
            ToolTip = "Works in Smart (Jev) and Token-max modes with Jev difficulty routing on; it saves as off without Jev routing. If Jev doesn't answer, you are asked anyway. Jev itself still sees the start of the prompt, as it does for routing. Saying yes keeps this chat on local models; /routing auto undoes it." };
        var jevScreen = new CheckBox { Content = Wrapped("Jev: warn the agent when a page, file or message it read looks like it is giving the AI instructions (sends up to 6,000 characters of that result to TypeSafe)"), IsChecked = settings.JevScreen,
            ToolTip = "Prompt-injection screen. It only adds a warning in front of the result; nothing is blocked. Needs a TYPESAFE_API_KEY." };
        var codeMode = new CheckBox { Content = Wrapped("Code mode: give agents a run_code tool that chains several workspace tools in one short sandboxed script"), IsChecked = settings.CodeMode,
            ToolTip = "Runs JavaScript in a sandbox inside AgentDeck with no file, network or process access of its own. It can only call the tools this task already has, through the same approvals. Up to 30 tool calls and 2 minutes per script." };
        var autoSkills = new CheckBox { Content = Wrapped("Use matching skills from Claude, Codex and shared folders automatically"),
            IsChecked = settings.AutoSkills, ToolTip = "Loads your default skills when a task calls for them, and adds up to two portable skills whose description fits the task (one in Token-max). Skills that need their own tools or scripts stay manual." };
        // Options only show in the modes that read them: the manual agent in Manual assignment, answer length and Jev routing in Smart and Token-max.
        var styleLabel = new TextBlock { Text = "Answer length" };
        void ShowModeOptions()
        {
            manualLabel.Visibility = manual.Visibility = mode.SelectedItem as string == "Manual assignment" ? Visibility.Visible : Visibility.Collapsed;
            var smart = mode.SelectedItem as string is Smart.SmartMode or Smart.TokenMax ? Visibility.Visible : Visibility.Collapsed;
            styleLabel.Visibility = style.Visibility = jev.Visibility = jevPrivacy.Visibility = smart;
        }
        mode.SelectionChanged += (_, _) => ShowModeOptions();
        ShowModeOptions();

        // Library
        var library = new TextBox { Text = settings.LibraryPath ?? "", Margin = new Thickness(0, 4, 0, 6), MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        var browse = new Button { Content = "Choose folder…", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left };
        browse.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Library folder (an Obsidian vault works)" };
            if (dialog.ShowDialog(this) == true) library.Text = dialog.FolderName;
        };

        // Going Dark is one switch shared with the top-bar moon: this button flips it at once, so Save never writes it (it used to undo a moon click).
        var darkToggle = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        var darkState = Note("");
        var (torRow, vpnRow, paintTunnels) = DarkRows();
        void PaintDark()
        {
            paintTunnels();
            darkToggle.Content = settings.GoingDark ? "Turn off Going Dark" : "Turn on Going Dark";
            AutomationProperties.SetItemStatus(darkToggle, settings.GoingDark ? "On" : "Off");
            darkState.Text = settings.GoingDark ? "On. " + GoingDarkStatus() : "Off. " + GoingDark.Summary;
        }
        PaintDark();
        var darkTor = new CheckBox { Content = Wrapped("Send the AgentDeck browser through Tor: .onion sites open, normal sites load through Tor too (auto uses Tor Browser if it is running, otherwise AgentDeck installs and runs tor.exe)"), IsChecked = settings.GoingDarkTor };
        var torMode = TorModePick();
        var torDir = new TextBox { Text = settings.TorDir, Tag = "tor.exe folder (blank uses the default)", Margin = new Thickness(0, 4, 0, 6), ToolTip = "Folder holding tor.exe from the Tor Expert Bundle (daemon mode). Blank uses " + GoingDark.DefaultTorDir };
        AutomationProperties.SetName(torDir, "Tor folder");
        var vpn = VpnPick();
        var wgConf = new TextBox { Text = settings.WireguardConf, Tag = "WireGuard .conf path (WireGuard only)", Margin = new Thickness(0, 4, 0, 6), ToolTip = "WireGuard tunnel .conf path (wireguard only). AgentDeck passes the path to WireGuard and never reads the file." };
        AutomationProperties.SetName(wgConf, "WireGuard config file");
        var darkRental = new CheckBox { Content = Wrapped("Offer one-turn approval for a selected rented or borrowed GPU in Going Dark. Nothing is sent automatically."), IsChecked = settings.GoingDarkAllowRental };
        var telemetryOff = new CheckBox { Content = Wrapped("Stop AgentDeck's run recorder from writing flight logs"), IsChecked = settings.TelemetryOff };
        var captureChats = new CheckBox { Content = Wrapped("Save chats to the second brain's raw/ folder (agents turn them into wiki notes when asked)"), IsChecked = settings.CaptureChats };
        var testLessons = new CheckBox { Content = Wrapped("Test each new lesson before agents share it"), IsChecked = settings.TestLessons, Margin = new Thickness(0, 12, 0, 0),
            ToolTip = "Runs short practice tasks with and without the lesson on a model on this PC, while no chat is running. Each lesson then waits below with its result, and agents share it only if you keep it." };
        var brainSearch = new CheckBox { Content = Wrapped("Second brain search: run qmd on this PC so agents can search the wiki (free, no key)"), IsChecked = settings.BrainSearch };

        // Updates
        var notify = new CheckBox { Content = "Tell me when a newer AgentDeck build is ready", IsChecked = settings.UpdateNotify, Margin = new Thickness(0, 0, 0, 8) };
        var updateFolder = new TextBox { Tag = "AgentDeck source folder (blank finds it)", Text = settings.UpdateFolder, Margin = new Thickness(0, 4, 0, 8), ToolTip = "The AgentDeck source folder to look in. Empty finds it automatically from this app's own folder." };
        var updateStatus = Note($"Running AgentDeck {BuildLabel}, built {File.GetLastWriteTime(RunningExe):MMM d, h:mm tt}.");
        var checkNow = new Button { Content = "Check now", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left };
        var restartNow = new Button { Content = "Refresh (restart AgentDeck)", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        // Setup saves each choice as it is made, so unsaved edits here would overwrite them: close first.
        var runSetup = new Button { Content = "Run setup again", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        runSetup.Click += (_, _) => { CloseSettings(this, new RoutedEventArgs()); ShowSetup(); };
        checkNow.Click += async (_, _) =>
        {
            settings = settings with { UpdateFolder = updateFolder.Text.Trim() };
            checkNow.IsEnabled = false; updateStatus.Text = "Checking…";
            await CheckOnlineAsync();
            checkNow.IsEnabled = true;
            updateStatus.Text = CheckForUpdate(true) is { } newer ? $"Newer build found: {newer}." : $"You are on the newest build (v{Running}).";
            restartNow.Content = OnlineNewer && pendingUpdate is null ? "Update (download and install)" : "Refresh (restart AgentDeck)";
        };
        restartNow.Click += (_, _) => RestartForUpdate(restartNow, new RoutedEventArgs());

        // Jarvis
        var jarvisOn = new CheckBox { Content = Wrapped("Talk to Watts: say \u201CHey Watts\u201D or \u201CJarvis\u201D (or click him), then ask for anything"), IsChecked = settings.Jarvis };
        var jarvisVoice = JarvisVoicePick();
        var jarvisNote = Note("He listens for his name with Windows speech recognition and speaks with a voice that runs on this PC. Only what you ask him goes to the agents, through smart routing, like a typed message. Say \u201CHey Watts, stop\u201D to cut him off or cancel a run.");
        var jarvisTest = HearVoiceButton(jarvisVoice);
        // Big voices: Fish Audio or Higgs Audio, run on this PC or on another of your PCs over Tailscale.
        var engineOf = VoiceEngines.ToDictionary(v => v.Name, v => v.Id);
        var jarvisEngine = Pick(VoiceEngines.Select(v => v.Name).ToArray(), VoiceEngines.FirstOrDefault(v => v.Id == settings.JarvisEngine)?.Name ?? VoiceEngines[0].Name);
        System.Windows.Automation.AutomationProperties.SetName(jarvisEngine, "Voice engine");
        var engineNote = Note("");
        var enginePill = StatusPill.Make(ConnState.Checking, StatusPill.Checking, "Voice engine");
        enginePill.Margin = new Thickness(0, 0, 0, 6);
        var voiceLabel = new TextBlock { Text = "Voice" };
        var jarvisServer = new TextBox { Tag = "Blank runs the voice on this PC", Text = settings.JarvisServer, Margin = new Thickness(0, 4, 0, 8), ToolTip = "Blank runs the voice on this PC. To use a voice running on another of your PCs, type its Tailscale address, for example http://100.87.144.23:7861" };
        System.Windows.Automation.AutomationProperties.SetName(jarvisServer, "Voice server address");
        var jarvisShare = new CheckBox { Content = Wrapped($"Let my other PCs use this PC's voice over Tailscale (port {VoicePort}, tailnet only)"), IsChecked = settings.JarvisShare };
        var godsEye = new CheckBox { Content = Wrapped($"Show the Gods Eye View globe in his dashboard (runs it on this PC, port {GodsEyePort})"), IsChecked = settings.GodsEye };
        var godsEyeDir = new TextBox { Tag = "God's Eye View folder", Text = settings.GodsEyeDir.Trim() is { Length: > 0 } gd ? gd : GodsEyeDirOrDefault(settings), Margin = new Thickness(0, 4, 0, 6), ToolTip = "The Gods Eye View checkout (the folder with package.json). Install it with Voice\\..\\GodsEye\\install.ps1; blank uses the default folder." };
        System.Windows.Automation.AutomationProperties.SetName(godsEyeDir, "Gods Eye View folder");
        var godsEyeNote = Note("A Cesium 3D globe (Bilawal Sidhu, MIT) embedded in the dashboard and drivable by Watts through its MCP. Run GodsEye\\install.ps1 once to fetch, build and register it; needs Node.js 24+. Full imagery needs your own Cesium ion or Google Maps key, entered in the globe's own POWER UP panel.");
        var worldMonitor = new CheckBox { Content = Wrapped($"Show World Monitor in his dashboard (runs it on this PC, port {WorldMonitorPort})"), IsChecked = settings.WorldMonitor };
        var worldMonitorDir = new TextBox { Tag = "World Monitor folder", Text = settings.WorldMonitorDir.Trim() is { Length: > 0 } wd ? wd : WorldMonitorDirOrDefault(settings), Margin = new Thickness(0, 4, 0, 6), ToolTip = "The World Monitor checkout (the folder with package.json). Install it with WorldMonitor\\install.ps1; blank uses the default folder." };
        System.Windows.Automation.AutomationProperties.SetName(worldMonitorDir, "World Monitor folder");
        var worldMonitorNote = Note("A live global-intelligence dashboard (Elie Habib, AGPL-3.0) shown as the dashboard's World panel; Watts reads its news, markets, conflict, hazard and risk data through its MCP. Run WorldMonitor\\install.ps1 once to fetch it and register the MCP; needs Node.js 24+. No key needed; a World Monitor Pro key (install.ps1 -ApiKey) adds country briefs, risk scores and search.");
        var engineInstall = new Button { Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        // Voice cloning: Fish Audio or Higgs Audio copy the voice in a short clip you choose; Whisper writes down what the clip says.
        var cloneClip = new TextBox { Tag = "Voice clip, 10 to 30 seconds", Text = settings.JarvisClip, Margin = new Thickness(0, 4, 0, 6), ToolTip = "A clean 10 to 30 second recording of the voice Watts should copy (wav, mp3, m4a or flac). Blank uses the voice picked above." };
        System.Windows.Automation.AutomationProperties.SetName(cloneClip, "Voice clip to clone");
        var cloneText = new TextBox { Tag = "What the clip says", Text = settings.JarvisClipText, Margin = new Thickness(0, 4, 0, 6), TextWrapping = TextWrapping.Wrap, MinHeight = 54, ToolTip = "Exactly what the clip says. Filled in for you; fix any wrong words." };
        System.Windows.Automation.AutomationProperties.SetName(cloneText, "What the voice clip says");
        var cloneNote = Note("Pick Fish Audio S1-mini (about 4 GB of graphics memory) or Higgs Audio v2 as the engine to hear the clone; Kokoro can't clone. One speaker, no music or background noise. Only clone a voice you have the right to use, like your own or one you have permission for.");
        var cloneBrowse = new Button { Content = "Choose a voice clip\u2026", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        cloneBrowse.Click += async (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Voice clip for Watts", Filter = "Audio|*.wav;*.mp3;*.m4a;*.flac;*.ogg" };
            if (dialog.ShowDialog(this) != true) return;
            cloneClip.Text = dialog.FileName;
            cloneBrowse.IsEnabled = false; cloneText.Text = "Listening to the clip\u2026";
            try { cloneText.Text = (await TranscribeAsync(await Task.Run(() => ClipPcm(dialog.FileName, 16000)))).Trim(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Runtime.InteropServices.COMException or ArgumentException) { cloneText.Text = ""; cloneNote.Text = "That clip couldn't be read: " + ex.Message; }
            cloneBrowse.IsEnabled = true;
        };
        void ShowEngine()
        {
            var picked = VoiceEngines.First(v => v.Name == (string)jarvisEngine.SelectedItem);
            var installed = picked.Id == "kokoro" || VoiceInstalled(picked.Id);
            engineNote.Text = picked.Note + (picked.Id == "kokoro" ? "" : " Free for personal, non-commercial use (the makers' license); AgentDeck downloads it from them, it is not bundled."
                + (installed ? " Installed on this PC." : jarvisServer.Text.Trim().Length > 0 ? " Using the server above." : " Not installed on this PC yet."));
            StatusPill.Watch(enginePill, "Voice engine", VoiceEngineCheck(picked.Id, installed, jarvisServer.Text.Trim()));
            engineInstall.Content = installed ? "Reinstall on this PC" : "Install on this PC";
            engineInstall.Visibility = picked.Id == "kokoro" ? Visibility.Collapsed : Visibility.Visible;
            // This list is used when the voice picked above can't speak.
            voiceLabel.Text = "Backup voice";
        }
        jarvisEngine.SelectionChanged += (_, _) => ShowEngine();
        jarvisServer.TextChanged += (_, _) => ShowEngine();
        ShowEngine();
        engineInstall.Click += async (_, _) =>
        {
            var id = engineOf[(string)jarvisEngine.SelectedItem];
            engineInstall.IsEnabled = false;
            try { await InstallVoiceAsync(id, text => Dispatcher.Invoke(() => engineNote.Text = text), CancellationToken.None); ShowEngine(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { engineNote.Text = "Install stopped: " + ex.Message; }
            engineInstall.IsEnabled = true;
        };

        void Save()
        {
            var previousLibrary = settings.LibraryPath;
            settings = settings with { CodexPaused = codex.IsChecked == true, ClaudePaused = claude.IsChecked == true, ClaudeCreditsOff = credits.IsChecked == true,
                LocalPaused = local.IsChecked == true, BrowserAccess = browser.IsChecked == true, OwnBrowser = PickedBrowser().Id, OwnBrowserFirst = browserFirst.SelectedIndex == 1, BrowserControl = control.IsChecked == true, GrokTools = grokTools.IsChecked == true,
                GoingDarkTor = darkTor.IsChecked == true, TorMode = (string)torMode.SelectedItem, TorDir = torDir.Text.Trim(),
                VpnClient = VpnOf(vpn), WireguardConf = wgConf.Text.Trim(), GoingDarkAllowRental = darkRental.IsChecked == true, TelemetryOff = telemetryOff.IsChecked == true, ComputerUse = ComputerUseOf(computer), DesktopEngine = desktopEngine.IsChecked == true, JevPressCheck = jevPress.IsChecked == true, SetupComplete = true, Mode = mode.SelectedItem as string ?? settings.Mode,
                ObjectiveConcurrency = concurrency.SelectedItem is int count ? count : settings.ObjectiveConcurrency,
                AutoEscalation = escalate.IsChecked == true,
                MaxFailedAttemptsPerAgent = perAgent.SelectedItem is int each ? each : settings.MaxFailedAttemptsPerAgent,
                MaxTotalAttempts = totalTries.SelectedItem is int total ? total : settings.MaxTotalAttempts,
                ManualAgent = manual.SelectedItem is Agent choice ? choice : settings.ManualAgent,
                OutputStyle = style.SelectedItem as string ?? settings.OutputStyle, JevRouting = jev.IsChecked == true, AutoSkills = autoSkills.IsChecked == true,
                JevPrivacy = jevPrivacy.IsChecked == true && jev.IsChecked == true, JevScreen = jevScreen.IsChecked == true, CodeMode = codeMode.IsChecked == true,
                UpdateNotify = notify.IsChecked == true, UpdateFolder = updateFolder.Text.Trim(),
                UserName = userName.Text.Trim().Length > 0 ? userName.Text.Trim() : settings.UserName, Theme = chosenTheme,
                UserBubble = userBubble.Text.Trim().Length == 0 || Appearance.Parse(userBubble.Text) is not null ? userBubble.Text.Trim() : settings.UserBubble,
                AgentBubble = agentBubble.Text.Trim().Length == 0 || Appearance.Parse(agentBubble.Text) is not null ? agentBubble.Text.Trim() : settings.AgentBubble,
                LocalModel = model.SelectedItem is string name ? name == "Automatic" ? null : roster.Models.FirstOrDefault(m => m.Label == name)?.Id ?? name : settings.LocalModel,
                LibraryPath = library.Text.Trim() is not { Length: > 0 } path ? null : Directory.Exists(path) ? path : previousLibrary,
                CaptureChats = captureChats.IsChecked == true, BrainSearch = brainSearch.IsChecked == true, TestLessons = testLessons.IsChecked == true,
                Jarvis = jarvisOn.IsChecked == true, JarvisVoice = JarvisVoices[Math.Max(0, jarvisVoice.SelectedIndex)],
                JarvisEngine = engineOf[(string)jarvisEngine.SelectedItem], JarvisServer = jarvisServer.Text.Trim(), JarvisShare = jarvisShare.IsChecked == true, JarvisClip = cloneClip.Text.Trim(), JarvisClipText = cloneText.Text.Trim(),
                GodsEye = godsEye.IsChecked == true, GodsEyeDir = godsEyeDir.Text.Trim(), WorldMonitor = worldMonitor.IsChecked == true, WorldMonitorDir = worldMonitorDir.Text.Trim(),
                SearxngUrl = WebSearch.Instance(searx.Text)?.AbsoluteUri, VerifyToolCalls = verify.IsChecked == true, ProbeLocalModels = probe.IsChecked == true, LocalFirstRecovery = localFirst.IsChecked == true,
                TrustedDownloadSites = trusted.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => DownloadSite(t.Contains("://") ? t : "https://" + t)).Where(t => t.Length > 0).Distinct().Order().ToArray() is { Length: > 0 } sites ? sites : null,
                LocalServers = servers.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(u => LocalServers.Parse(u) is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() is { Length: > 0 } urls ? urls : null };
            LocalServers.Urls = settings.LocalServers ?? [];
            settings = applyLlm(settings);
            this.notify = readNotify();
            store.Save("notify", this.notify);
            store.Save("settings", settings);
            SyncDesktopEngine();
            ApplyJarvis();
            ApplyGoingDark();
            FollowBrainSwitch();
            StartLessonTests();
            if (GoingDark.Effective(settings).BrainSearch && (!Connectors.BrainUp || previousLibrary != settings.LibraryPath)) _ = StartBrainSearch(Library);
            BrowserTool.Own = OwnBrowser.Saved(settings.OwnBrowser);
            BrowserTool.Enabled = settings.BrowserAccess && !settings.GoingDark;
            BrowserDriver.Control = BrowserTool.Control = settings.BrowserControl;
            CliAgent.GrokTools = settings.GrokTools;
            ApplyAppearance();
            if (activeRun is null) RenderAll(); // re-rendering mid-run would detach the reply that is still streaming
            CheckForUpdate(false);
            CloseSettings(this, new RoutedEventArgs());
            UpdateHealth();
            if (library.Text.Trim() is { Length: > 0 } typed && !Directory.Exists(typed))
                ComposerStatus.Text = "Second brain folder not found, so the previous setting was kept.";
        }
        settingsSave = Save;
        SettingsSave.Content = "Save"; SettingsSave.Visibility = Visibility.Visible; settingsSaveTitle = SettingsTitle.Text;
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);

        // Saved logins: encrypted for this Windows user; agents get placeholders, never the password.
        var vaultList = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        var vaultLabel = new TextBox { Tag = "Name, e.g. github", Margin = new Thickness(0, 4, 0, 8), ToolTip = "Name the agent uses, e.g. github" };
        var vaultSite = new TextBox { Tag = "Site, e.g. github.com", Margin = new Thickness(0, 4, 0, 8), ToolTip = "Site the login is for, e.g. github.com. Passwords are only filled on this site." };
        var vaultUser = new TextBox { Margin = new Thickness(0, 4, 0, 8) };
        var vaultPass = new PasswordBox { Margin = new Thickness(0, 4, 0, 8) };
        var vaultTotp = new PasswordBox { Margin = new Thickness(0, 4, 0, 8), ToolTip = "The setup key or otpauth:// link the site shows when you turn on an authenticator app. AgentDeck makes the 6-digit codes." };
        var vaultNote = Note("");
        void RefreshVault()
        {
            vaultList.Children.Clear();
            var entries = Vault.Load(store);
            BrowserTool.VaultEntries = entries.Count;
            foreach (var entry in entries)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var remove = new Button { Content = "Remove", Margin = new Thickness(8, 0, 0, 0) };
                DockPanel.SetDock(remove, Dock.Right);
                remove.Click += (_, _) => { Vault.Remove(store, entry.Label); RefreshVault(); };
                row.Children.Add(remove);
                row.Children.Add(new TextBlock { Text = $"{entry.Label} · {entry.Site} · {entry.Username}{(entry.Totp is null ? "" : " · 2FA")}", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                vaultList.Children.Add(row);
            }
            if (entries.Count == 0) vaultList.Children.Add(new TextBlock { Text = "No saved logins.", Foreground = muted, Margin = new Thickness(0, 0, 0, 4) });
        }
        var vaultAdd = new Button { Content = "Save login", HorizontalAlignment = HorizontalAlignment.Left };
        vaultAdd.Click += (_, _) =>
        {
            try
            {
                Vault.Add(store, vaultLabel.Text, vaultSite.Text, vaultUser.Text, vaultPass.Password, vaultTotp.Password);
                vaultLabel.Clear(); vaultSite.Clear(); vaultUser.Clear(); vaultPass.Clear(); vaultTotp.Clear();
                vaultNote.Text = "Saved. Agents sign in without ever seeing the password or 2FA code.";
                RefreshVault();
            }
            catch (InvalidOperationException ex) { vaultNote.Text = ex.Message; }
        };
        RefreshVault();

        // API keys: one row per key, click to edit. Encrypted for this Windows user; a stored value is never shown.
        var keyList = new StackPanel();
        var keyNote = Note("");
        var veniceKey = new StackPanel(); // the same Venice row, on the Providers page
        void RefreshKeys()
        {
            keyList.Children.Clear();
            veniceKey.Children.Clear();
            var saved = Vault.LoadKeys(store).Select(k => k.Name).ToList();
            // Keys AgentDeck reads by name are listed even before they are set: Jev, Venice (its models join the model list once saved),
            // Higgsfield (video_generate model higgsfield) and DataForSEO (seo_harvest engine dataforseo).
            string[] named = ["TYPESAFE_API_KEY", Venice.KeyName, OpenRouter.KeyName, Higgsfield.KeyIdName, Higgsfield.SecretName, DataForSeo.LoginName, DataForSeo.PasswordName];
            string Purpose(string name) => name.ToUpperInvariant() switch
            {
                "TYPESAFE_API_KEY" => "Jev task difficulty routing",
                Venice.KeyName => "Venice models (venice.ai API)",
                OpenRouter.KeyName => "Full OpenRouter catalog: chat, vision, image and speech (openrouter.ai). Sign in, no copying",
                Higgsfield.KeyIdName or Higgsfield.SecretName => "Higgsfield cloud video (paid)",
                DataForSeo.LoginName or DataForSeo.PasswordName => "DataForSEO search data (paid)",
                _ => "Custom key",
            };
            StackPanel KeyFold(string name)
            {
                var stored = saved.Contains(name, StringComparer.OrdinalIgnoreCase);
                var value = new PasswordBox { Margin = new Thickness(0, 0, 0, 8) };
                AutomationProperties.SetName(value, "New value for " + name);
                var set = new Button { Content = stored ? "Replace key" : "Save key" };
                set.Click += (_, _) =>
                {
                    try { Vault.SaveKey(store, name, value.Password); LiveCheck.Forget(name + ":"); keyNote.Text = name + " saved."; RefreshKeys(); }
                    catch (InvalidOperationException ex) { keyNote.Text = ex.Message; }
                };
                var remove = new Button { Content = "Remove", Style = quiet, Visibility = stored ? Visibility.Visible : Visibility.Collapsed };
                remove.Click += (_, _) => { Vault.RemoveKey(store, name); LiveCheck.Forget(name + ":"); keyNote.Text = name + " removed."; RefreshKeys(); };
                var openRouterSignIn = OpenRouterSignIn(keyNote, RefreshKeys);
                openRouterSignIn.Content = stored ? "Sign in again" : "Sign in with OpenRouter";
                openRouterSignIn.Margin = new Thickness(0, 0, 8, 0);
                openRouterSignIn.Visibility = name.Equals(OpenRouter.KeyName, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
                return Fold(name, Purpose(name), KeyCheck(name),
                    Note(stored ? "Enter a new value to replace the stored one." : Vault.Key(name) is null ? "Paste the key value." : "Set by an environment variable. Save a value here to use that instead."),
                    value, new StackPanel { Orientation = Orientation.Horizontal, Children = { openRouterSignIn, set, remove } });
            }
            foreach (var name in named.Where(k => !saved.Contains(k, StringComparer.OrdinalIgnoreCase)).Concat(saved))
                keyList.Children.Add(KeyFold(name));
            veniceKey.Children.Add(KeyFold(Venice.KeyName));
        }
        var keyName = new TextBox { Tag = "Name, e.g. OPENAI_API_KEY", Margin = new Thickness(0, 4, 0, 8), ToolTip = "For example OPENAI_API_KEY" };
        var keyValue = new PasswordBox { Margin = new Thickness(0, 4, 0, 8) };
        var keyBulk = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 90, MaxHeight = 160, Margin = new Thickness(0, 0, 0, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
            ToolTip = "Paste lines like NAME=value, export NAME=value, or a JSON object. Existing names are replaced." };
        AutomationProperties.SetName(keyBulk, "Pasted keys");
        var keyAdd = new Button { Content = "Save key", HorizontalAlignment = HorizontalAlignment.Left };
        keyAdd.Click += (_, _) =>
        {
            try { Vault.SaveKey(store, keyName.Text, keyValue.Password); keyNote.Text = keyName.Text.Trim() + " saved."; keyName.Clear(); keyValue.Clear(); RefreshKeys(); }
            catch (InvalidOperationException ex) { keyNote.Text = ex.Message; }
        };
        var keyImport = new Button { Content = "Import pasted keys", HorizontalAlignment = HorizontalAlignment.Left };
        keyImport.Click += (_, _) =>
        {
            try
            {
                var (saved, skipped) = Vault.ImportEnv(store, keyBulk.Text);
                keyBulk.Clear();
                keyNote.Text = $"Imported {saved} key{(saved == 1 ? "" : "s")}{(skipped > 0 ? $", skipped {skipped} invalid" : "")}.";
                RefreshKeys();
            }
            catch (System.Text.Json.JsonException) { keyNote.Text = "That is not valid JSON or .env text."; }
        };
        RefreshKeys();

        // The category list, then one hidden page per category.
        var list = new StackPanel();
        body.Children.Add(list);
        var summaries = new List<Action>();
        Button? opened = null;

        // Search: matches every label, choice, tooltip and page name; a result opens its page, unfolds the row it sits in and focuses it.
        var pages = new List<(string Title, StackPanel Page, Button Row)>();
        var search = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Search settings", Margin = new Thickness(0, 0, 0, 10), ToolTip = "Search settings (Ctrl+F)" };
        AutomationProperties.SetName(search, "Search settings");
        var results = new StackPanel { Visibility = Visibility.Collapsed };
        list.Children.Add(search);
        list.Children.Add(results);
        settingsSearch = search;
        search.TextChanged += (_, _) =>
        {
            var words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (FrameworkElement child in list.Children.OfType<FrameworkElement>().Skip(2)) child.Visibility = words.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            results.Visibility = words.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            results.Children.Clear();
            if (words.Length == 0) return;
            var hits = SettingsSearch.Find(pages.Select(p => (p.Title, (FrameworkElement)p.Page)), words).Take(40).ToArray();
            // Connections that open their own panel match on their title and description.
            foreach (var (title, _, detail, go) in ConnectionLinks().Where(l => words.All(w => (l.Title + " " + l.Detail).Contains(w, StringComparison.OrdinalIgnoreCase))))
            {
                var button = RowButton("", title, new TextBlock { Text = "Connections", Foreground = muted, FontSize = 12 }, "\uE8A7");
                AutomationProperties.SetName(button, $"{title}, in Connections");
                button.Click += (_, _) => { Save(); go(); }; // these open another panel, so keep edits made here first
                results.Children.Add(button);
            }
            if (hits.Length == 0 && results.Children.Count == 0) results.Children.Add(new TextBlock { Text = $"No setting matches \u201c{search.Text.Trim()}\u201d. Try fewer words.", Foreground = muted, Margin = new Thickness(4, 4, 0, 8) });
            // Grouped by page, best page first, so a word that hits many rows reads as one list per page.
            foreach (var group in hits.GroupBy(h => h.Page))
            {
                results.Children.Add(new TextBlock { Text = group.Key, Foreground = muted, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 10, 0, 6) });
                foreach (var hit in group)
                {
                    var (title, page, row) = pages.First(p => p.Title == hit.Page);
                    var button = RowButton("", hit.Text, new TextBlock { Text = "Settings \u203a " + title, Foreground = muted, FontSize = 12 }, "\uE76C");
                    AutomationProperties.SetName(button, $"{hit.Text}, in {title}");
                    button.Click += (_, _) =>
                    {
                        opened = row;
                        Show(page);
                        SettingsSearch.Reveal(hit.Element);
                        Dispatcher.BeginInvoke(() =>
                        {
                            hit.Element.BringIntoView();
                            SettingsSearch.Target(hit.Element)?.Focus();
                        }, System.Windows.Threading.DispatcherPriority.Loaded);
                    };
                    results.Children.Add(button);
                }
            }
        };
        search.KeyDown += (_, e) => { if (e.Key == Key.Escape && search.Text.Length > 0) { search.Clear(); e.Handled = true; } };
        void Show(StackPanel? page)
        {
            foreach (FrameworkElement child in body.Children) child.Visibility = child == (page ?? list) ? Visibility.Visible : Visibility.Collapsed;
            if (page is null) foreach (var refresh in summaries) refresh();
            (body.Parent as ScrollViewer)?.ScrollToTop();
            Motion.Enter(page ?? list);
            (page is null ? opened ?? list.Children[0] : page.Children[0]).Focus();
        }
        StackPanel Page(string title, string icon, Func<string> summary)
        {
            var page = new StackPanel { Visibility = Visibility.Collapsed };
            var back = new Button { Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 6, 12, 6), Margin = new Thickness(-8, 0, 0, 0),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = {
                    new TextBlock { Text = "", FontFamily = Icons, FontSize = 13, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 10, 0) },
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold } } } };
            AutomationProperties.SetName(back, "Back to settings");
            back.Click += (_, _) => Show(null);
            page.Children.Add(back);
            body.Children.Add(page);

            var state = new TextBlock { Foreground = muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
            var row = RowButton(icon, title, state, "");
            AutomationProperties.SetName(row, title);
            row.Click += (_, _) => { opened = row; Show(page); };
            pages.Add((title, page, row));
            summaries.Add(() => { state.Text = summary(); AutomationProperties.SetHelpText(row, state.Text); });
            list.Children.Add(row);
            return page;
        }

        void Group(string title) => list.Children.Add(new TextBlock { Text = title, Foreground = muted, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 12, 0, 6) });
        void Link(string title, string icon, string detail, Action go)
        {
            var row = RowButton(icon, title, new TextBlock { Text = detail, Foreground = muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) }, "\uE8A7");
            AutomationProperties.SetName(row, title);
            AutomationProperties.SetHelpText(row, detail);
            row.Click += (_, _) => go();
            list.Children.Add(row);
        }

        Group("Agents and models");
        var providersPage = Page("Providers", "\uE99A", () => $"Codex {(codex.IsChecked == true ? "paused" : "on")}, Claude {(claude.IsChecked == true ? "paused" : "on")}, local models {(local.IsChecked == true ? "paused" : "on")}");
        providersPage.Children.Add(intro);
        Section(providersPage, "Cloud agents", [.. AgentSignInRows(), codex, claude, credits, local, grokTools, llm[0], llm[1], llm[2]]);
        Section(providersPage, "Added agents", AddedAgentRows());
        var openRouterNote = Note("Every OpenRouter model the key can use, including vision, image and speech. Popular picks stay at the top. Sign in, no key to copy.");
        Section(providersPage, "More cloud models", OpenRouterRow(openRouterNote, RefreshKeys), openRouterNote,
            new TextBlock { Text = "Venice", Margin = new Thickness(0, 8, 0, 4) }, veniceKey);

        var findModels = new Button { Content = "Find and download models\u2026", Style = quiet, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        findModels.Click += (_, _) => ShowModelSearch(null);
        Section(Page("Local models", "\uE7F8", () => model.SelectedItem is "Automatic" or null ? "Automatic model pick" : $"{model.SelectedItem}"), "Local and connected models",
            new TextBlock { Text = "Default local model" }, model, findModels, llm[3], llm[4], verify, probe, localFirst,
            Fold("Ollama", "Free local models, served on this PC", OllamaCheck(), OllamaGet()),
            Fold("Local servers", "LM Studio, TensorFold, Lemonade, llama.cpp or Magnitude on this PC", LocalServersCheck(), servers, detect, serversNote));
        // Hermes is part of AgentDeck, not a connector. Its page saves on its own, so Save above does not apply to it.
        BuildHermesPage(Page("Hermes", "\uE99A", HermesSummary));

        Group("Routing");
        Section(Page("Routing", "\uE8AB", () => $"{mode.SelectedItem} mode"), "How work is assigned", new TextBlock { Text = "Routing mode" }, mode, manualLabel, manual,
            styleLabel, style, autoSkills, jev, jevPrivacy,
            Fold("When a model fails", "Hand off automatically, tries per model and per task", "", escalate,
                new TextBlock { Text = "Tries per model" }, perAgent, new TextBlock { Text = "Tries per task, all models together" }, totalTries),
            Fold("Advanced", "Parallel tasks, injection screen, code mode", "", new TextBlock { Text = "Orchestrate parallel tasks" }, concurrency,
                jevScreen, codeMode));

        Group("Connections");
        var keysPage = Page("Keys and logins", "\uE8D7", () => $"{Vault.LoadKeys(store).Count} key{(Vault.LoadKeys(store).Count == 1 ? "" : "s")}, {Vault.Load(store).Count} login{(Vault.Load(store).Count == 1 ? "" : "s")} saved");
        keysPage.Children.Add(Note("Stored encrypted for this Windows account. A saved value is never shown again. Environment variables of the same name still work if no key is saved."));
        Section(keysPage, "API keys", keyList,
            Fold("Add a key", "Any name, like OPENAI_API_KEY", "", new TextBlock { Text = "Name" }, keyName, new TextBlock { Text = "Value" }, keyValue, keyAdd),
            Fold("Paste a .env file", "Import many keys at once", "", keyBulk, keyImport), keyNote);
        Section(keysPage, "Saved logins", Note("Every model can sign in, in AgentDeck's Browser tab or in your own browser. AgentDeck types the password and 2FA code itself, only on the saved site, and removes them from anything the model reads. " +
            "If a site asks for something not saved (a captcha, a texted code), the agent asks you to finish it in the browser."), vaultList,
            Fold("Add a login", "Site, username, password and an optional 2FA key", "", new TextBlock { Text = "Label" }, vaultLabel, new TextBlock { Text = "Site" }, vaultSite,
                new TextBlock { Text = "Username or email" }, vaultUser, new TextBlock { Text = "Password" }, vaultPass, new TextBlock { Text = "2FA setup key (optional)" }, vaultTotp, vaultAdd, vaultNote));
        foreach (var (title, icon, detail, go) in ConnectionLinks()) Link(title, icon, detail, () => { Save(); go(); }); // opens another panel: keep edits first

        Group("Privacy and control");
        Section(Page("Computer and browser", "\uE7F4", () => $"Computer use {ComputerUseOf(computer)}, own browser {OnOff(browser)}, browser control {OnOff(control)}"), "What agents may use",
            new TextBlock { Text = "Computer use" }, computer, desktopEngine, jevPress, browser, ownBrowser, ownBrowserNote, new TextBlock { Text = "Default browser for tasks" }, browserFirst, browserFirstNote, control, trustedNote, trusted, searxNote, searx);
        // Turning it on here uses the Tor and VPN choices on this page, so they are applied first.
        darkToggle.Click += (_, e) =>
        {
            settings = settings with { GoingDarkTor = darkTor.IsChecked == true, TorMode = (string)torMode.SelectedItem, TorDir = torDir.Text.Trim(),
                VpnClient = VpnOf(vpn), WireguardConf = wgConf.Text.Trim(), GoingDarkAllowRental = darkRental.IsChecked == true };
            ToggleGoingDark(darkToggle, e);
            PaintDark();
        };
        var darkPage = Page("Going Dark", "\uE708", () => settings.GoingDark ? "On" : "Off");
        Section(darkPage, "Going Dark", darkState, darkToggle, torRow, vpnRow, darkTor, new TextBlock { Text = "Tor" }, torMode, torDir,
            new TextBlock { Text = "VPN client (AgentDeck starts it and blocks its own network tools until the tunnel is up)", TextWrapping = TextWrapping.Wrap }, vpn, wgConf, darkRental, Note(GoingDark.Guidance));
        Section(Page("Run recorder", "\uE9D9", () => telemetryOff.IsChecked == true ? "Off" : "On"), "Flight logs",
            Note("AgentDeck logs each run's plan, decisions, tool names and failures on this PC so a bad run can be traced. Prompts, tool arguments and results are never recorded."), telemetryOff);

        Group("Assistant");
        var wattsPage = Page("Watts", "\uE720", () => (jarvisOn.IsChecked == true ? "On" : "Off") + ", " + UltronSummary());
        Section(wattsPage, "Watts", jarvisOn);
        Section(wattsPage, "On your desktop", WattsOnScreen());
        BuildUltronPage(wattsPage);
        Section(wattsPage, "Voice and dashboard", voiceLabel, jarvisVoice, jarvisTest, jarvisNote,
            new TextBlock { Text = "Voice engine" }, jarvisEngine, enginePill, engineNote, engineInstall, new TextBlock { Text = "Voice server (blank = this PC)" }, jarvisServer, jarvisShare,
            new TextBlock { Text = "Clone a voice (optional)" }, cloneClip, cloneBrowse, new TextBlock { Text = "What the clip says" }, cloneText, cloneNote,
            new TextBlock { Text = "Gods Eye View globe (optional)" }, godsEye, godsEyeDir, godsEyeNote,
            new TextBlock { Text = "World Monitor (optional)" }, worldMonitor, worldMonitorDir, worldMonitorNote);

        Group("You and this PC");
        var lookPage = Page("Look and sound", "\uE790", () => "Theme: " + chosenTheme + (readNotify() is { Sounds: true } n ? ", sounds on" : ", sounds off"));
        Section(lookPage, "You", new TextBlock { Text = "Your name" }, userName);
        Section(lookPage, "Theme", themeLabel, themeGrid, allThemes, themeHint);
        Section(lookPage, "Message colors", Fold("My messages", "Follows your theme unless you pick a color", "", userBubble), Fold("Agent messages", "Follows your theme unless you pick a color", "", agentBubble),
            Note("Set a background picture per project: Project settings in the left panel."));
        Section(lookPage, "Sounds and alerts", notifyUi);
        Section(lookPage, "Closing the window", new TextBlock { Text = "When I click the X" }, CloseBehaviorPick(), Note("In the tray, routines, running tasks and Watts carry on. Right-click the tray icon to quit."));

        Section(Page("Second brain", "\uE8F1", () => (library.Text.Trim() is { Length: > 0 } path ? path : "AgentDeck's own folder") + (brainSearch.IsChecked == true ? ", search on" : "")), "Markdown library folder", library,
            Note("Choose your vault folder to share notes across projects. Local search needs no Obsidian API key. Keep MAIN.md short because every chat receives it."), browse, captureChats, brainSearch, testLessons, LessonList());

        // Account, sharing and paired devices on one page; each part saves with its own button, so Save above leaves them alone.
        var devicesPage = Page("Devices and sharing", "\uE77B", AccountSummary);
        BuildAccountPage(devicesPage);
        var compute = new StackPanel();
        devicesPage.Children.Add(compute);
        BuildComputePage(compute);

        var updatesPage = Page("Updates and help", "\uE895", () => $"{BuildLabel}, update notices {OnOff(notify)}");
        Section(updatesPage, "This build", updateStatus, notify, new TextBlock { Text = "Look for builds in (optional)" }, updateFolder, checkNow, restartNow);
        Section(updatesPage, "Help", Note("Setup walks through sign-in, local models, apps, privacy, Watts and your look again. Each step saves as you go."), runSetup);

        var target = pages.FirstOrDefault(p => p.Title == open);
        if (target.Row is not null) opened = target.Row;
        Show(target.Page);
    }

    // One list row: icon, title over a muted detail line, and a trailing mark. A real button, so Tab and Enter work.
    private Button RowButton(string icon, string title, TextBlock detail, string mark)
    {
        var trailing = new TextBlock { Text = mark, FontFamily = Icons, FontSize = 11, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(trailing, Dock.Right);
        var content = new DockPanel { Children = { trailing } };
        if (icon.Length > 0)
            content.Children.Add(new TextBlock { Text = icon, FontFamily = Icons, FontSize = 17, Width = 22, Foreground = (Brush)FindResource("Mint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        content.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis }, detail } });
        return new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(14, 10, 12, 10), Margin = new Thickness(0, 0, 0, 6),
            Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line") };
    }

    // A row that opens in place to show its editor, for the API keys list.
    private StackPanel Fold(string title, string detail, string state, params UIElement[] editor) =>
        Fold(title, detail, state.Length == 0 ? null : new TextBlock { Text = state, FontSize = 12, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center }, state, editor);

    // The same row with a live state pill: the row's spoken name follows the pill when its check lands.
    private StackPanel Fold(string title, string detail, Task<ConnStatus> state, params UIElement[] editor)
    {
        var pill = StatusPill.Make(ConnState.Checking, StatusPill.Checking, title);
        var fold = Fold(title, detail, pill, StatusPill.Checking, editor);
        StatusPill.Watch(pill, title, state, now => AutomationProperties.SetName(fold.Children[0], $"{title}, {now.Text}"));
        return fold;
    }

    private StackPanel Fold(string title, string detail, FrameworkElement? badge, string state, UIElement[] editor)
    {
        var mark = new TextBlock { Text = detail, Foreground = (Brush)FindResource("Muted"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        var head = RowButton("", title, mark, "");
        if (badge is not null)
        {
            badge.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(badge, Dock.Right);
            ((DockPanel)head.Content).Children.Insert(1, badge);
        }
        AutomationProperties.SetName(head, state.Length > 0 ? $"{title}, {state}" : title);
        var inside = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(14, 4, 14, 10), Tag = SettingsSearch.FoldTag };
        foreach (var item in editor) inside.Children.Add(item);
        head.Click += (_, _) =>
        {
            inside.Visibility = inside.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (inside.Visibility == Visibility.Visible) { Motion.Enter(inside, 4); inside.Children.OfType<Control>().FirstOrDefault(c => c is TextBox or PasswordBox)?.Focus(); }
        };
        return new StackPanel { Children = { head, inside } };
    }

    private void Section(Panel body, string title, params UIElement[] items)
    {
        body.Children.Add(new TextBlock { Text = title, Foreground = (Brush)FindResource("Muted"), FontSize = 13, Margin = new Thickness(4, 12, 0, 8) });
        var stack = new StackPanel();
        foreach (var item in items)
            stack.Children.Add(item);
        body.Children.Add(new Border { Child = stack, Background = (Brush)FindResource("Canvas"), BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12, 16, 8) });
    }

    // Pickers and buttons shared by Settings and the first-run setup, so both show the same choices.
    private static readonly (string Id, string Label)[] ComputerUseChoices = [("risky", "Computer use: ask only before sending, buying, deleting, moving or recording"),
        ("ask", "Computer use: ask before each new app"), ("always", "Computer use: let agents use any app without asking"), ("never", "Computer use: off")];

    // Like Grok Bot's local tool permission: ask per app (default), always, or never.
    private ComboBox ComputerUsePick()
    {
        var pick = new ComboBox { ItemsSource = ComputerUseChoices.Select(c => c.Label).ToArray(), SelectedIndex = Math.Max(0, Array.FindIndex(ComputerUseChoices, c => c.Id == settings.ComputerUse)),
            Margin = new Thickness(0, 4, 0, 8), ToolTip = "Agents see the screen and use the mouse and keyboard in other apps on this PC. They can never control AgentDeck itself." };
        AutomationProperties.SetName(pick, "Computer use");
        return pick;
    }

    private static string ComputerUseOf(ComboBox pick) => ComputerUseChoices[Math.Max(0, pick.SelectedIndex)].Id;

    private ComboBox TorModePick()
    {
        var pick = new ComboBox { ItemsSource = new[] { "auto", "browser", "daemon" }, SelectedItem = settings.TorMode is "daemon" or "browser" ? settings.TorMode : "auto", Margin = new Thickness(0, 4, 0, 6),
            ToolTip = "browser: Tor Browser's port 9150. daemon: AgentDeck starts tor.exe from the folder below on port 9050." };
        AutomationProperties.SetName(pick, "Tor mode");
        return pick;
    }

    private ComboBox VpnPick()
    {
        var pick = new ComboBox { ItemsSource = GoingDark.VpnClients.Prepend("none").ToArray(), SelectedItem = GoingDark.VpnClients.Contains(settings.VpnClient) ? settings.VpnClient : "none", Margin = new Thickness(0, 4, 0, 6) };
        AutomationProperties.SetName(pick, "VPN client");
        return pick;
    }

    private static string VpnOf(ComboBox pick) => pick.SelectedItem is "none" or null ? "" : (string)pick.SelectedItem;

    private ComboBox JarvisVoicePick()
    {
        var pick = new ComboBox { ItemsSource = JarvisVoices.Select(JarvisVoiceName).ToArray(), SelectedItem = JarvisVoiceName(settings.JarvisVoice),
            Style = (Style)FindResource("DeckComboBox"), Margin = new Thickness(0, 4, 0, 12) };
        AutomationProperties.SetName(pick, "Watts backup voice");
        return pick;
    }

    private Button HearVoiceButton(ComboBox voice)
    {
        var hear = new Button { Content = "Hear this voice", Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        hear.Click += async (_, _) =>
        {
            hear.IsEnabled = false;
            if (!File.Exists(KokoroModel)) hear.Content = "Downloading the voice once (164 MB)\u2026";
            await LoadVoiceAsync(null);
            hear.Content = "Hear this voice"; hear.IsEnabled = true;
            await SayAsync("Good evening. All systems are online. What shall we work on?", JarvisVoices[Math.Max(0, voice.SelectedIndex)]);
        };
        return hear;
    }

    // OpenRouter signs in in the browser and hands back a key, so there is nothing to copy. It saves at once.
    private Button OpenRouterSignIn(TextBlock status, Action? after = null)
    {
        var button = new Button { Content = "Sign in with OpenRouter" };
        button.Click += async (_, _) =>
        {
            status.Text = "Finish signing in to OpenRouter in your browser.";
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var key = await OpenRouter.SignInAsync(u => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }), limit.Token);
                Vault.SaveKey(store, OpenRouter.KeyName, key);
                status.Text = "OpenRouter connected. Its models join the model list now.";
                after?.Invoke();
                UpdateHealth();
            }
            catch (OperationCanceledException) { status.Text = "OpenRouter sign-in timed out. Try again."; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException or System.Net.HttpListenerException) { status.Text = ex.Message; }
        };
        return button;
    }

    // The Connections hub: each opens its own panel or window. The top bar, Settings and its search share this list.
    private (string Title, string Icon, string Detail, Action Open)[] ConnectionLinks() =>
    [
        ("Connectors", "\uE71B", "Composio, Obsidian, AgentPhone, Orgo, your own MCP servers and phone access", () => ShowConnectors(this, new RoutedEventArgs())),
        ("Connect apps", "\uECAA", "Gmail, Slack, Notion, HubSpot and 1,000+ more, signed in on each app's own page", () => _ = OpenAppsAsync()),
        ("Email and phone", "\uE715", "AgentMail inboxes and AgentPhone numbers for agents", () => ShowCommunications(this, new RoutedEventArgs())),
        ("GitHub", "\uE943", "Accounts, repositories and sync", () => ShowGitHub(this, new RoutedEventArgs())),
    ];

    private void ShowConnections()
    {
        SettingsTitle.Text = "Connections";
        var body = SettingsBody;
        body.Children.Clear();
        var muted = (Brush)FindResource("Muted");
        body.Children.Add(new TextBlock { Text = "Sign in once and every agent can use it.", TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 12, Margin = new Thickness(0, 0, 0, 10) });
        foreach (var (title, icon, detail, go) in ConnectionLinks().Append(("Keys and logins", "\uE8D7", "API keys and saved site logins, encrypted on this PC", () => EditSettings("Keys and logins"))))
        {
            var row = RowButton(icon, title, new TextBlock { Text = detail, Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) }, "\uE76C");
            AutomationProperties.SetName(row, title);
            AutomationProperties.SetHelpText(row, detail);
            row.Click += (_, _) => go();
            body.Children.Add(row);
        }
        SettingsPanel.Visibility = Visibility.Visible;
        Motion.SlideIn(SettingsPanel);
        body.Children[1].Focus();
    }

    private Action? settingsSave;
    private string? settingsSaveTitle;
    private void SaveSettingsClick(object sender, RoutedEventArgs e) => settingsSave?.Invoke();

    private void CloseSettings(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsSave.Visibility = Visibility.Collapsed;
        SettingsPanel.SetResourceReference(Border.BackgroundProperty, "Panel");
        SettingsPanel.ClearValue(System.Windows.Documents.TextElement.ForegroundProperty); SettingsClose.ClearValue(Control.ForegroundProperty);
        ApplyAppearance(); // drops an unsaved theme preview
    }

    private TextBox? settingsSearch;

    private void SettingsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && settingsSearch is not null)
        {
            // Ctrl+F from any page goes back to the list and its search box.
            if (!settingsSearch.IsVisible) (LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(settingsSearch)) as FrameworkElement)?.SetCurrentValue(VisibilityProperty, Visibility.Visible);
            settingsSearch.Focus();
            settingsSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape)
            return;
        CloseSettings(sender, e);
        e.Handled = true;
    }
}
