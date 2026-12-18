using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AgentDeck;

// First-run tour: seven short steps, space themed. Replay it from Help or Settings.
public partial class MainWindow
{
    internal sealed record TourStep(string Kicker, string Title, string Body, Func<FrameworkElement?>? Extra = null, Func<bool>? Ready = null);
    private Action? tourGate; // re-checks whether the current step lets you move on

    internal TourStep[] TourSteps() =>
    [
        new("WELCOME ABOARD", "Hop on deck.",
            "AgentDeck puts Codex, Claude Code, Ollama, Hermes and its own built-in local runtime on one bridge. You give the mission. Your crew does the work."),
        new("PRE-FLIGHT CHECK", "Engines.",
            "AgentDeck runs GGUF models on this PC with its built-in local runtime, no Ollama needed. You only need one engine to continue: that runtime, Ollama, Codex, Claude, Gemini, Grok or Hermes. Hermes is optional. Each cloud engine signs in with its own account, no key to paste.", PreflightList,
            AnyEngineReady),
        new("LOCAL MODELS", "Sized for this PC.", LocalModelsBrief()),
        new("YOUR CREW", "Chats and agents live on the left.",
            "Press + to start a chat, open a project folder, or hire an agent. A blue dot means someone answered you. Right-click a chat to pick who works on it."),
        new("MISSION CONTROL", "Type the mission. Press Enter.",
            "Smart routing picks the right engine for the job. Type / for commands like /compact and /finish. Type @ to bring in a connector like Gmail or GitHub."),
        new("COMMS", "Plug in your tools.",
            "Composio is on board: 1,000+ apps like Gmail, Slack and GitHub. Sign in once, no keys to copy. The right panel shows what the agent used, changed and handed you.", ComposioSignIn),
        new("SECOND BRAIN", "Your notes, shared with every agent.",
            "AgentDeck made you a second brain: an Obsidian vault agents read before they ask and write to when something is worth keeping. Drop anything in raw/ and ask an agent to process it. Already have a vault? Use it instead.", SecondBrainChoice),
        new("T-MINUS ZERO", "Ready for launch.",
            "Pick your theme. Change it any time in Settings, and replay this tour from Help.", ThemePicker),
    ];

    // The setup specs check: what this PC can hold decides which models AgentDeck offers and lets you install.
    private string LocalModelsBrief()
    {
        var pc = hardware ??= DetectHardware();
        var gpu = pc.VramGb > 0 ? $"{pc.Gpu} with {pc.VramGb:0} GB of video memory" : "no dedicated GPU AgentDeck can measure";
        return $"This PC has {gpu} and {pc.RamGb:0} GB of RAM. AgentDeck sizes every model against that and blocks downloads that would not fit. "
            + "Find models from the library button at the bottom of the sidebar: chat, coding, uncensored, image, video and voice.";
    }

    // The step lets you move on once any engine can run: the built-in llama.cpp runtime, a local or cloud CLI, or Hermes.
    private bool AnyEngineReady() =>
        LocalInference.RuntimeInstalled || HermesClient.Installed(HermesSettings)
        || new[] { "ollama", "codex", "claude", "gemini", "grok" }.Any(command => ToolPath.Find(command) is not null);

    private FrameworkElement PreflightList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        (string Name, bool Ready, Action Get)[] engines =
        [
            ("Ollama  ·  free, local", ToolPath.Find("ollama") is not null, () => Open("https://ollama.com/download")),
            ("Codex", ToolPath.Find("codex") is not null, () => Open("https://developers.openai.com/codex/cli")),
            ("Claude Code", ToolPath.Find("claude") is not null, () => Open("https://claude.com/claude-code")),
            // Hermes is optional: its button installs and checks it right here, but the step no longer waits for it.
            // Gemini and Grok: Set up installs the CLI if needed and runs its own browser sign-in in a console window.
            ("Gemini CLI", ToolPath.Find("gemini") is not null, () => { }),
            ("Grok Build", ToolPath.Find("grok") is not null, () => { }),
            ("Ultron  ·  primary agent", UltronClient.Installed(UltronSettings), () => { }),
            ("Hermes  ·  optional", HermesClient.Installed(HermesSettings), () => { }),
        ];
        static TextBlock ReadyLabel() => new() { Text = "Ready", FontSize = 13, Foreground = TourAccent, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (name, ready, get) in engines)
        {
            // MinHeight is the Button style's 36 (margin zeroed below): a row with a button and a row with the Ready label stand the same height.
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MinHeight = 36 };
            var dot = new Ellipse { Width = 8, Height = 8, Fill = ready ? TourAccent : new SolidColorBrush(Color.FromRgb(0x5A, 0x63, 0x8A)), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            // A Button, not a TextBlock: the tour window starts DragMove on mouse down, which swallowed the TextBlock's click.
            FrameworkElement state = ready
                ? ReadyLabel()
                : new Button { Content = "Get it", FontSize = 13, Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            // Set up during the tour: swap the button for the same label and dot an engine that was ready at the start gets.
            void ShowReady()
            {
                var label = ReadyLabel();
                DockPanel.SetDock(label, Dock.Right);
                row.Children[row.Children.IndexOf(state)] = label;
                state = label;
                dot.Fill = TourAccent;
            }
            if (state is Button button && (name.StartsWith("Hermes") || name.StartsWith("Ultron")))
            {
                var ultron = name.StartsWith("Ultron");
                button.Content = "Set up";
                var progress = new TextBlock { FontSize = 12, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, -4, 0, 10), Visibility = Visibility.Collapsed };
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false; progress.Visibility = Visibility.Visible;
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                    try
                    {
                        var model = ultron ? (await SetUpUltronAsync(text => progress.Text = text, UltronSettings, deadline.Token)).Model : (await SetUpHermesAsync(text => progress.Text = text, null, deadline.Token)).Model;
                        ShowReady(); progress.Text = (ultron ? "Ultron" : "Hermes") + " is on and uses " + model + ".";
                    }
                    catch (Exception ex) { progress.Text = ShortError(ex); button.IsEnabled = ultron || !HermesClient.Installed(HermesSettings); if (!button.IsEnabled) button.Content = "Installed"; }
                    tourGate?.Invoke();
                };
                list.Children.Add(row); list.Children.Add(progress);
            }
            else if (state is Button cli && (name.StartsWith("Gemini") ? CliAgent.Gemini : name.StartsWith("Grok") ? CliAgent.Grok : null) is { } agent)
            {
                cli.Content = "Set up";
                cli.Click += async (_, _) =>
                {
                    cli.IsEnabled = false; cli.Content = "Finish in the window…";
                    var exit = -1;
                    try
                    {
                        var script = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes($"$Host.UI.RawUI.WindowTitle = 'Set up {agent.Label}'; {agent.SetupScript}"));
                        using var setup = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {script}") { UseShellExecute = true });
                        if (setup is not null) { await setup.WaitForExitAsync(); exit = setup.ExitCode; }
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    // The install added folders to PATH after AgentDeck started (npm globals, ~/.grok/bin): pick them up so the CLI is found now.
                    var machinePath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
                    var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
                    var current = Environment.GetEnvironmentVariable("PATH") ?? "";
                    var added = $"{machinePath};{userPath}".Split(';', StringSplitOptions.RemoveEmptyEntries).Where(f => !current.Split(';').Contains(f, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase);
                    Environment.SetEnvironmentVariable("PATH", string.Join(";", new[] { current }.Concat(added)));
                    var ready = exit == 0 && ToolPath.Find(agent.Command) is not null; // installed and the sign-in window closed cleanly
                    if (ready) ShowReady(); else { cli.Content = "Set up"; cli.IsEnabled = true; }
                    tourGate?.Invoke();
                };
            }
            else if (state is Button other) other.Click += (_, _) => get();
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(state);
            row.Children.Add(dot);
            row.Children.Add(new TextBlock { Text = name, FontSize = 15, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            if (!list.Children.Contains(row)) list.Children.Add(row);
        }
        return list;
    }

    private FrameworkElement ComposioSignIn()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        // Already connected (signed in earlier, or a Composio key is saved): say so instead of asking again.
        var connected = connectors.Any(c => c.Id == "composio" && c.On && (c.SignedIn || !string.IsNullOrEmpty(c.Secret)));
        var button = new Button { Content = connected ? "Reconnect Composio" : "Sign in to Composio", Padding = new Thickness(14, 8, 14, 8), MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Left };
        var status = new TextBlock { Foreground = Brushes.White, FontSize = 13, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = connected ? "Composio is connected. Nothing to do here." : "" };
        button.Click += async (_, _) => await SignInConnector("composio", Connectors.All.First(c => c.Id == "composio").SignIn!, button, status, null);
        panel.Children.Add(button);
        panel.Children.Add(status);
        return panel;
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
                settings = settings with { Theme = theme };
                store.Save("settings", settings);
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

    internal void ShowTour()
    {
        var steps = TourSteps();
        var index = 0;
        var sky = new Canvas { ClipToBounds = true, IsHitTestVisible = false };
        var random = new Random(7); // same sky every time
        for (var i = 0; i < 140; i++)
        {
            var size = random.NextDouble() < 0.12 ? 2.4 : 1.2;
            var star = new Ellipse { Width = size, Height = size, Fill = Brushes.White, Opacity = 0.25 + random.NextDouble() * 0.6 };
            Canvas.SetLeft(star, random.NextDouble() * 760);
            Canvas.SetTop(star, random.NextDouble() * 520);
            sky.Children.Add(star);
        }
        var kicker = new TextBlock { Foreground = TourAccent, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Foreground = Brushes.White, FontSize = 34, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var body = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xC4, 0xCB, 0xE8)), FontSize = 15, LineHeight = 23, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        var extra = new ContentControl();
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var skip = new Button { Content = "Skip tour", Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White, Padding = new Thickness(12, 8, 12, 8) };
        var back = new Button { Content = "Back", Style = (Style)FindResource("QuietButton"), Foreground = Brushes.White, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(8, 0, 0, 0) };
        var next = new Button { Padding = new Thickness(22, 10, 22, 10), Margin = new Thickness(8, 0, 0, 0), IsDefault = true, FontWeight = FontWeights.SemiBold,
            Background = TourAccent, Foreground = new SolidColorBrush(Color.FromRgb(0x07, 0x0B, 0x1A)), BorderBrush = TourAccent };
        var footer = new DockPanel { Margin = new Thickness(0, 28, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(skip);
        buttons.Children.Add(back);
        buttons.Children.Add(next);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(dots);
        var content = new DockPanel { Margin = new Thickness(48, 44, 48, 36) };
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        var words = new StackPanel();
        words.Children.Add(kicker);
        words.Children.Add(title);
        words.Children.Add(body);
        words.Children.Add(extra);
        content.Children.Add(words);
        var root = new Grid
        {
            Background = new LinearGradientBrush(Color.FromRgb(0x05, 0x07, 0x14), Color.FromRgb(0x14, 0x12, 0x33), 60),
            Children = { sky, content },
        };
        var dialog = new Window
        {
            Owner = LiveOwner(this), Width = 760, Height = 520, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Title = "Welcome to AgentDeck",
            Content = new Border { Child = root, BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x33, 0x58)), BorderThickness = new Thickness(1) },
        };
        void Show()
        {
            var step = steps[index];
            kicker.Text = $"{step.Kicker}  ·  {index + 1} OF {steps.Length}";
            title.Text = step.Title;
            body.Text = step.Body;
            extra.Content = step.Extra?.Invoke();
            back.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
            skip.Visibility = index == steps.Length - 1 ? Visibility.Collapsed : Visibility.Visible;
            next.Content = index == 0 ? "Let's go" : index == steps.Length - 1 ? "Launch" : "Next";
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
            else if (e.Key == Key.Right && index < steps.Length - 1 && next.IsEnabled) { index++; Show(); }
            else if (e.Key == Key.Left && index > 0) { index--; Show(); }
        };
        root.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) dialog.DragMove(); };
        Show();
        store.Save("tour-done", true);
        tourWindow = dialog;
        dialog.ShowDialog();
        tourWindow = null; tourGate = null;
    }
}
