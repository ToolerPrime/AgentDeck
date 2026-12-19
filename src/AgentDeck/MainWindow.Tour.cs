using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AgentDeck;

// First-run setup: six short steps, space themed. Every choice saves the moment it is made, so closing early keeps what was set.
// Run it again from the menu or Settings, Updates and help.
public partial class MainWindow
{
    internal sealed record TourStep(string Kicker, string Title, string Body, Func<FrameworkElement?>? Extra = null, Func<bool>? Ready = null);
    private Action? tourGate; // re-checks whether the current step lets you move on
    private Action? afterSetup; // a drawer asked for during setup (the model search) opens once the setup window closes

    internal TourStep[] TourSteps() =>
    [
        new("SIGN IN", "Sign in to your engines.",
            "Each engine signs in with its own account in your browser, nothing to copy. One is enough to start; add more any time in Settings, Providers.", SignInList),
        new("LOCAL MODELS", "Sized for this PC.", LocalModelsBrief(), LocalList, AnyEngineReady),
        new("CONNECT APPS", "Plug in your tools.",
            "Sign in once and every agent can use them. Composio brings 1,000+ apps like Gmail, Slack and GitHub, Orgo gives agents cloud computers, and AgentPhone gives them a phone number.", AppsList),
        new("CONTROL AND PRIVACY", "Decide what agents may touch.",
            "Agents always ask before anything risky. Going Dark keeps work on this PC: local uncensored models, the browser through Tor, and your VPN enforced.", ControlList),
        new("JARVIS", "A voice for the whole deck.",
            "Say \u201CJarvis\u201D and ask for anything. He listens with Windows speech recognition and speaks with a voice that runs on this PC.", JarvisList),
        new("YOU", "Make it yours.",
            "Your name, your theme and your second brain: an Obsidian vault agents read before they ask and write to when something is worth keeping.", YouList),
    ];

    // The setup specs check: what this PC can hold decides which models AgentDeck offers and lets you install.
    private string LocalModelsBrief()
    {
        var pc = hardware ??= DetectHardware();
        var gpu = pc.VramGb > 0 ? $"{pc.Gpu} with {pc.VramGb:0} GB of video memory" : "no dedicated GPU AgentDeck can measure";
        return $"This PC has {gpu} and {pc.RamGb:0} GB of RAM. AgentDeck sizes every model against that and blocks downloads that would not fit. "
            + "Set up one engine here or in the step before to continue.";
    }

    // The step lets you move on once any engine can run: the built-in llama.cpp runtime, a local or cloud CLI, OpenRouter, or Hermes.
    private bool AnyEngineReady() =>
        LocalInference.RuntimeInstalled || HermesClient.Installed(HermesSettings) || Vault.Key(OpenRouter.KeyName) is not null
        || new[] { "ollama", "codex", "claude", "gemini", "grok" }.Any(command => ToolPath.Find(command) is not null);

    private static TextBlock ReadyLabel() => new() { Text = "Ready", FontSize = 13, Foreground = TourAccent, VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock SetupNote(string text) => new() { Text = text, FontSize = 12, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, -4, 0, 10) };

    // A Button, not a TextBlock: the setup window starts DragMove on mouse down, which swallows a TextBlock's click.
    private Button SetupButton(string text) => new() { Content = text, FontSize = 13, Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White,
        Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };

    // One setup row: a dot, the name, and an action that turns into "Ready" once its job is done.
    // MinHeight is the Button style's 36: a row with a button and a row with the Ready label stand the same height.
    private static DockPanel SetupRow(string name, bool ready, Button action, out Action showReady)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MinHeight = 36 };
        var dot = new Ellipse { Width = 8, Height = 8, Fill = ready ? TourAccent : new SolidColorBrush(Color.FromRgb(0x5A, 0x63, 0x8A)), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement state = ready ? ReadyLabel() : action;
        DockPanel.SetDock(state, Dock.Right);
        row.Children.Add(state);
        row.Children.Add(dot);
        row.Children.Add(new TextBlock { Text = name, FontSize = 15, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        showReady = () =>
        {
            if (state is not Button) return;
            var label = ReadyLabel();
            DockPanel.SetDock(label, Dock.Right);
            row.Children[0] = label;
            state = label;
            dot.Fill = TourAccent;
        };
        return row;
    }

    private static void OpenPage(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    // An install adds folders to PATH after AgentDeck started (npm globals, ~/.grok/bin): pick them up so the CLI is found now.
    private static void RefreshPath()
    {
        var machinePath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
        var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
        var current = Environment.GetEnvironmentVariable("PATH") ?? "";
        var added = $"{machinePath};{userPath}".Split(';', StringSplitOptions.RemoveEmptyEntries).Where(f => !current.Split(';').Contains(f, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase);
        Environment.SetEnvironmentVariable("PATH", string.Join(";", new[] { current }.Concat(added)));
    }

    private void SaveSetting(Settings next)
    {
        settings = next;
        store.Save("settings", settings);
    }

    // Step 1: Codex and Claude Code sign in through their own CLI, OpenRouter in the browser, Gemini and Grok through their setup script.
    private FrameworkElement SignInList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var credits = new CheckBox { Content = new TextBlock { Text = "I confirmed usage credits are off in Claude Code", Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
            IsChecked = settings.ClaudeCreditsOff, Margin = new Thickness(20, -4, 0, 10), ToolTip = "Check /usage in the Claude Code CLI. AgentDeck only runs Claude when this is ticked." };
        credits.Click += (_, _) => { SaveSetting(settings with { ClaudeCreditsOff = credits.IsChecked == true }); UpdateHealth(); };
        foreach (var claude in new[] { false, true })
        {
            var (name, command, url) = claude ? ("Claude Code", "claude", "https://claude.com/claude-code") : ("Codex", "codex", "https://developers.openai.com/codex/cli");
            var button = SetupButton(ToolPath.Find(command) is null ? "Get it" : "Sign in");
            var row = SetupRow(name, claude ? roster.Claude : roster.Codex, button, out var showReady);
            var note = SetupNote("");
            button.Click += async (_, _) =>
            {
                RefreshPath();
                if (ToolPath.Find(command) is null) { OpenPage(url); button.Content = "Sign in"; note.Text = $"Install {name}, then press Sign in."; return; }
                button.IsEnabled = false;
                note.Text = "Finish signing in in the window that opened.";
                if (await SignInCliAsync(claude))
                {
                    // Signing in to Claude here is the go-ahead to use it: unpause it and take the credits box as confirmed.
                    SaveSetting(claude ? settings with { ClaudePaused = false, ClaudeCreditsOff = true } : settings with { CodexPaused = false });
                    if (claude) credits.IsChecked = true;
                    showReady();
                    note.Text = $"{name} is signed in.";
                }
                else note.Text = "Sign-in did not finish. Press Sign in to try again.";
                button.IsEnabled = true;
                UpdateHealth();
                tourGate?.Invoke();
            };
            list.Children.Add(row);
            if (claude) list.Children.Add(credits);
            list.Children.Add(note);
        }
        var openRouterNote = SetupNote("");
        var openRouter = SetupButton("Sign in");
        var openRouterRow = SetupRow("OpenRouter  \u00B7  Kimi, DeepSeek, GLM, Qwen", Vault.Key(OpenRouter.KeyName) is not null, openRouter, out var openRouterReady);
        // The shared sign-in button does the work; this row's button just starts it.
        var signIn = OpenRouterSignIn(openRouterNote, () => { openRouterReady(); tourGate?.Invoke(); });
        openRouter.Click += (_, _) => signIn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        list.Children.Add(openRouterRow);
        list.Children.Add(openRouterNote);
        foreach (var agent in new[] { CliAgent.Gemini, CliAgent.Grok })
        {
            var button = SetupButton("Set up");
            var row = SetupRow(agent.Label, ToolPath.Find(agent.Command) is not null, button, out var showReady);
            // Set up installs the CLI if needed and runs its own browser sign-in in a console window.
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false; button.Content = "Finish in the window\u2026";
                var exit = -1;
                try
                {
                    var script = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes($"$Host.UI.RawUI.WindowTitle = 'Set up {agent.Label}'; {agent.SetupScript}"));
                    using var setup = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {script}") { UseShellExecute = true });
                    if (setup is not null) { await setup.WaitForExitAsync(); exit = setup.ExitCode; }
                }
                catch (System.ComponentModel.Win32Exception) { }
                RefreshPath();
                if (exit == 0 && ToolPath.Find(agent.Command) is not null) showReady(); // installed and the sign-in window closed cleanly
                else { button.Content = "Set up"; button.IsEnabled = true; }
                tourGate?.Invoke();
            };
            list.Children.Add(row);
        }
        return list;
    }

    // Step 2: local engines, local servers, and a model search that opens when setup closes.
    private FrameworkElement LocalList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var ollama = SetupButton("Get it");
        ollama.Click += (_, _) => OpenPage("https://ollama.com/download");
        list.Children.Add(SetupRow("Ollama  \u00B7  free, local", ToolPath.Find("ollama") is not null, ollama, out _));
        foreach (var ultron in new[] { true, false })
        {
            var button = SetupButton("Set up");
            var row = SetupRow(ultron ? "Ultron  \u00B7  primary agent" : "Hermes  \u00B7  optional", ultron ? UltronClient.Installed(UltronSettings) : HermesClient.Installed(HermesSettings), button, out var showReady);
            var progress = SetupNote("");
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                try
                {
                    var model = ultron ? (await SetUpUltronAsync(text => progress.Text = text, UltronSettings, deadline.Token)).Model : (await SetUpHermesAsync(text => progress.Text = text, null, deadline.Token)).Model;
                    showReady(); progress.Text = (ultron ? "Ultron" : "Hermes") + " is on and uses " + model + ".";
                }
                catch (Exception ex) { progress.Text = ShortError(ex); button.IsEnabled = ultron || !HermesClient.Installed(HermesSettings); if (!button.IsEnabled) button.Content = "Installed"; }
                tourGate?.Invoke();
            };
            list.Children.Add(row);
            list.Children.Add(progress);
        }
        var find = SetupButton("Find");
        var serversNote = SetupNote("");
        var servers = SetupRow("LM Studio, Lemonade or llama.cpp servers", (settings.LocalServers?.Length ?? 0) > 0, find, out var serversReady);
        find.Click += async (_, _) =>
        {
            find.IsEnabled = false; serversNote.Text = "Looking for servers on this PC\u2026";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var found = await LocalServers.DetectAsync(timeout.Token);
            if (found.Length > 0)
            {
                SaveSetting(settings with { LocalServers = (settings.LocalServers ?? []).Concat(found).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() });
                LocalServers.Urls = settings.LocalServers ?? [];
                serversReady();
                UpdateHealth();
            }
            serversNote.Text = found.Length == 0 ? "No server answered. Start one in LM Studio, Lemonade or llama-server, then press Find again." : $"Found {found.Length}. Their models join the model list.";
            find.IsEnabled = true;
            tourGate?.Invoke();
        };
        list.Children.Add(servers);
        list.Children.Add(serversNote);
        var query = new TextBox { Tag = "e.g. qwen coder, or uncensored", MinWidth = 260, Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "For example qwen coder, or uncensored" };
        System.Windows.Automation.AutomationProperties.SetName(query, "Search for a model");
        var search = SetupButton("Search after setup");
        var searchNote = SetupNote("");
        search.Click += (_, _) =>
        {
            var text = query.Text.Trim();
            afterSetup = () => ShowModelSearch(text.Length == 0 ? null : text);
            searchNote.Text = "The model library opens when you finish setup.";
        };
        list.Children.Add(new TextBlock { Text = "Find a model to download", FontSize = 13, Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 6) });
        list.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { query, search } });
        list.Children.Add(searchNote);
        return list;
    }

    // Step 3: one-click sign-ins that need no key, then the full app catalog.
    private FrameworkElement AppsList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        // Connector sign-ins are saved for an agent CLI's OAuth: Codex when it is installed, otherwise Claude Code.
        var provider = Connectors.OnPath("codex") ? "Codex" : Connectors.OnPath("claude") ? "Claude" : null;
        foreach (var id in new[] { "composio", "orgo", "agentphone" })
        {
            var def = Connectors.All.First(c => c.Id == id);
            var connected = connectors.Any(c => c.Id == id && c.On && (c.SignedIn || !string.IsNullOrEmpty(c.Secret)));
            var button = SetupButton("Sign in");
            button.IsEnabled = provider is not null;
            var row = SetupRow(def.Name, connected, button, out var showReady);
            var status = SetupNote(provider is null && !connected ? "Sign in to Codex or Claude Code first, in the first step." : "");
            button.Click += async (_, _) =>
            {
                await SignInConnector(id, def.SignIn!, button, status, null, provider!);
                if (connectors.Any(c => c.Id == id && c.SignedIn)) showReady();
            };
            list.Children.Add(row);
            list.Children.Add(status);
        }
        var more = SetupButton("More apps\u2026");
        more.HorizontalAlignment = HorizontalAlignment.Left;
        more.Click += (_, _) => _ = OpenAppsAsync();
        list.Children.Add(more);
        return list;
    }

    // Step 4: computer use, browser control and Going Dark, each saved as it changes.
    private FrameworkElement ControlList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        TextBlock Label(string text) => new() { Text = text, FontSize = 13, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 2), TextWrapping = TextWrapping.Wrap };
        CheckBox Box(string text, bool on) => new() { Content = new TextBlock { Text = text, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap }, IsChecked = on, Margin = new Thickness(0, 4, 0, 8) };
        var computer = ComputerUsePick();
        computer.SelectionChanged += (_, _) => SaveSetting(settings with { ComputerUse = ComputerUseOf(computer) });
        var control = Box("Let agents control the browser (click, type and navigate in the Browser tab)", settings.BrowserControl);
        control.Click += (_, _) =>
        {
            SaveSetting(settings with { BrowserControl = control.IsChecked == true });
            BrowserDriver.Control = BrowserTool.Control = settings.BrowserControl;
        };
        var torMode = TorModePick();
        var vpn = VpnPick();
        torMode.SelectionChanged += (_, _) => { SaveSetting(settings with { TorMode = (string)torMode.SelectedItem }); if (settings.GoingDark) ApplyGoingDark(); };
        vpn.SelectionChanged += (_, _) => { SaveSetting(settings with { VpnClient = VpnOf(vpn) }); if (settings.GoingDark) ApplyGoingDark(); };
        var dark = Box("Turn on Going Dark now (switch it any time with the moon in the top bar)", settings.GoingDark);
        dark.Click += (_, e) => { if ((dark.IsChecked == true) != settings.GoingDark) ToggleGoingDark(dark, e); };
        list.Children.Add(Label("Computer use"));
        list.Children.Add(computer);
        list.Children.Add(control);
        list.Children.Add(dark);
        list.Children.Add(Label("Tor for the browser"));
        list.Children.Add(torMode);
        list.Children.Add(Label("VPN client (AgentDeck starts it and blocks its own network tools until the tunnel is up)"));
        list.Children.Add(vpn);
        var guidance = SetupNote(GoingDark.Guidance);
        guidance.Margin = new Thickness(0, 6, 0, 0);
        list.Children.Add(guidance);
        return list;
    }

    // Step 5: Jarvis on or off, his voice, and a sample.
    private FrameworkElement JarvisList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var on = new CheckBox { Content = new TextBlock { Text = "Turn on Jarvis: say \u201CJarvis\u201D or \u201CHey Jarvis\u201D, then ask for anything", Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
            IsChecked = settings.Jarvis, Margin = new Thickness(0, 0, 0, 10) };
        on.Click += (_, _) => { SaveSetting(settings with { Jarvis = on.IsChecked == true }); ApplyJarvis(); };
        var voice = JarvisVoicePick();
        voice.SelectionChanged += (_, _) => SaveSetting(settings with { JarvisVoice = JarvisVoices[Math.Max(0, voice.SelectedIndex)] });
        var hear = HearVoiceButton(voice);
        hear.Foreground = Brushes.White;
        var more = SetupNote("Bigger voices, cloning and the HUD globe are in Settings, Jarvis.");
        more.Margin = new Thickness(0, 4, 0, 0);
        list.Children.Add(on);
        list.Children.Add(new TextBlock { Text = "Voice", FontSize = 13, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 2) });
        list.Children.Add(voice);
        list.Children.Add(hear);
        list.Children.Add(more);
        return list;
    }

    // Step 6: name, theme and second brain.
    private FrameworkElement YouList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var name = new TextBox { Tag = "Your name", Text = settings.UserName, MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0), ToolTip = "Shown above every message you send" };
        System.Windows.Automation.AutomationProperties.SetName(name, "Your name");
        name.TextChanged += (_, _) => { if (name.Text.Trim().Length > 0) SaveSetting(settings with { UserName = name.Text.Trim() }); };
        list.Children.Add(new TextBlock { Text = "Your name", FontSize = 13, Foreground = Brushes.White });
        list.Children.Add(name);
        list.Children.Add(ThemePicker());
        list.Children.Add(SecondBrainChoice());
        return list;
    }

    // Every theme as a swatch in its own colors; picking one applies and saves it right away.
    private FrameworkElement ThemePicker()
    {
        var grid = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        void Paint() { foreach (Button chip in grid.Children) chip.BorderBrush = (string)chip.Tag == settings.Theme ? TourAccent : Brushes.Transparent; }
        foreach (var theme in Appearance.Themes)
        {
            var colors = Appearance.Palette(theme).Select(h => new SolidColorBrush((Color)ColorConverter.ConvertFromString(h))).ToArray();
            var chip = new Button { Tag = theme, Content = theme, Width = 104, Height = 30, Margin = new Thickness(0, 0, 4, 6), FontSize = 11, BorderThickness = new Thickness(2),
                Background = colors[0], Foreground = colors[4], ToolTip = theme };
            System.Windows.Automation.AutomationProperties.SetName(chip, theme + " theme");
            chip.Click += (_, _) =>
            {
                SaveSetting(settings with { Theme = theme });
                ApplyAppearance();
                Paint();
            };
            grid.Children.Add(chip);
        }
        Paint();
        return new ScrollViewer { Content = grid, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private Window? tourWindow;

    private static readonly SolidColorBrush TourAccent = (SolidColorBrush)new SolidColorBrush(Color.FromRgb(0x8F, 0xD3, 0xFF)).GetAsFrozen();

    internal void ShowSetup()
    {
        if (tourWindow is not null) { tourWindow.Activate(); return; }
        var steps = TourSteps();
        var index = 0;
        var sky = new Canvas { ClipToBounds = true, IsHitTestVisible = false };
        var random = new Random(7); // same sky every time
        for (var i = 0; i < 140; i++)
        {
            var size = random.NextDouble() < 0.12 ? 2.4 : 1.2;
            var star = new Ellipse { Width = size, Height = size, Fill = Brushes.White, Opacity = 0.25 + random.NextDouble() * 0.6 };
            Canvas.SetLeft(star, random.NextDouble() * 800);
            Canvas.SetTop(star, random.NextDouble() * 640);
            sky.Children.Add(star);
        }
        var kicker = new TextBlock { Foreground = TourAccent, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Foreground = Brushes.White, FontSize = 30, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var body = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xC4, 0xCB, 0xE8)), FontSize = 15, LineHeight = 23, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        var extra = new ContentControl { Margin = new Thickness(0, 0, 12, 0), Focusable = false };
        var scroll = new ScrollViewer { Content = extra, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var skip = new Button { Content = "Skip setup", Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White, Padding = new Thickness(12, 8, 12, 8) };
        var back = new Button { Content = "Back", Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(8, 0, 0, 0) };
        var next = new Button { Padding = new Thickness(22, 10, 22, 10), Margin = new Thickness(8, 0, 0, 0), IsDefault = true, FontWeight = FontWeights.SemiBold,
            Background = TourAccent, Foreground = new SolidColorBrush(Color.FromRgb(0x07, 0x0B, 0x1A)), BorderBrush = TourAccent };
        var footer = new DockPanel { Margin = new Thickness(0, 20, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(skip);
        buttons.Children.Add(back);
        buttons.Children.Add(next);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(dots);
        var content = new DockPanel { Margin = new Thickness(48, 40, 48, 32) };
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        // The step's controls scroll under a fixed heading, so a long step never pushes the buttons off the window.
        var words = new DockPanel();
        foreach (var top in new FrameworkElement[] { kicker, title, body }) { DockPanel.SetDock(top, Dock.Top); words.Children.Add(top); }
        words.Children.Add(scroll);
        content.Children.Add(words);
        var root = new Grid
        {
            Background = new LinearGradientBrush(Color.FromRgb(0x05, 0x07, 0x14), Color.FromRgb(0x14, 0x12, 0x33), 60),
            Children = { sky, content },
        };
        var dialog = new Window
        {
            Owner = LiveOwner(this), Width = 800, Height = 640, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Title = "Set up AgentDeck",
            Content = new Border { Child = root, BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x33, 0x58)), BorderThickness = new Thickness(1) },
        };
        void Show()
        {
            var step = steps[index];
            kicker.Text = $"{step.Kicker}  \u00B7  {index + 1} OF {steps.Length}";
            title.Text = step.Title;
            body.Text = step.Body;
            extra.Content = step.Extra?.Invoke();
            scroll.ScrollToTop();
            back.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
            skip.Visibility = index == steps.Length - 1 ? Visibility.Collapsed : Visibility.Visible;
            next.Content = index == steps.Length - 1 ? "Launch" : "Next";
            tourGate = () => { next.IsEnabled = steps[index].Ready?.Invoke() ?? true; next.ToolTip = next.IsEnabled ? null : "Set up one engine first"; };
            tourGate();
            dots.Children.Clear();
            for (var i = 0; i < steps.Length; i++)
                dots.Children.Add(new Ellipse { Width = i == index ? 18 : 6, Height = 6, Margin = new Thickness(0, 0, 6, 0),
                    Fill = i == index ? TourAccent : new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)) });
        }
        next.Click += (_, _) => { if (index == steps.Length - 1) dialog.Close(); else { index++; Show(); } };
        back.Click += (_, _) => { if (index > 0) { index--; Show(); } };
        skip.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) dialog.Close();
            else if (e.OriginalSource is TextBoxBase or ComboBox or ComboBoxItem) return; // arrows belong to the field being edited
            else if (e.Key == Key.Right && index < steps.Length - 1 && next.IsEnabled) { index++; Show(); }
            else if (e.Key == Key.Left && index > 0) { index--; Show(); }
        };
        root.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) dialog.DragMove(); };
        Show();
        // Each step saved as it went, so skipping or closing early still counts as set up; Run setup again reopens it.
        dialog.Closed += (_, _) => { store.Save("tour-done", true); SaveSetting(settings with { SetupComplete = true }); };
        tourWindow = dialog;
        dialog.ShowDialog();
        tourWindow = null; tourGate = null;
        var then = afterSetup;
        afterSetup = null;
        then?.Invoke();
    }
}
