using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentDeck;

// `dotnet run --project tests/AgentDeck.Smoke -- --audit <folder>`: renders every main surface at two window sizes,
// plus the menus, so clipped text and sizing bugs can be checked by eye without driving the real screen.
internal static class RenderAudit
{
    private const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;

    public static void Run(string output)
    {
        Directory.CreateDirectory(output);
        var folder = Path.Combine(Path.GetTempPath(), "agentdeck-audit-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        // IsTestHost matters: without it the first dispatcher pump runs the real OnStartup, which shuts the app down
        // (the installed copy holds the single-instance lock) and every resource lookup after that fails.
        if (Application.Current is null) new App { IsTestHost = true, ShutdownMode = ShutdownMode.OnExplicitShutdown }.InitializeComponent();
        using var store = new DeckStore(Path.Combine(folder, "audit.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true));
        store.Save("tour-done", true);
        store.Save("agents", new List<AgentProfile> { new("felix01", "Felix", "Claude Opus", "qwen3.5:9b", "Full-stack coding agent with a long role line to test wrapping"), new("vic01", "Victoria · Social media manager", "Codex", null, "Social media manager") });
        // Seven routines so the right column shows its "Show more" row; none is on, so nothing runs.
        store.Save("projects", new List<Project> { new("audit", "Audit chat", null, "General"), new("reply", "Chat Dec 24, 9:02 AM", null, "General"), new("wrong", "Chat Dec 24, 9:05 AM", null, "General"), new("wait", "Chat Dec 24, 9:09 AM", null, "General"), new("fresh", "Chat Dec 24, 9:12 AM", null, "General") });
        store.Save("entries:reply", new List<Entry> { new("You", "Compare the three roofing quotes and tell me which one to take", []), new("Codex", "Take the second quote. It includes the decking the others left out.", []) });
        store.Save("entries:wrong", new List<Entry> { new("You", "Pull this week's new listings in San Antonio", []), new("AgentDeck", "The listing site refused the request. Sign in again and retry.", []) });
        store.Save("entries:wait", new List<Entry> { new("You", "Draft the follow-up email to the title company", []) });
        store.Save("routines", Enumerable.Range(1, 7).Select(i => new Routine("r" + i, "felix01", $"Routine {i}: check the inbox and summarize", "Summarize", 60, false, false, ProjectId: "audit")).ToList());
        var window = new MainWindow(store, folder) { Width = 1320, Height = 820 };
        var root = (FrameworkElement)window.Content;
        void Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Flags)!.Invoke(window, args);
        window.ModelSuggestCard(new ModelIdea("vision", "Want a local model that can read images?", "None of your local models can look at pictures, so image messages need Codex.", "vl"),
            new ModelPick("Qwen/Qwen3-VL-8B-Instruct-GGUF", 120000, 800, new Quant("Q4_K_M", 5_400_000_000, "qwen3-vl-8b-q4_k_m.gguf"), "Runs on your GPU"), @"A:\Ollama\models");
        Snap(root, 1320, 820, Path.Combine(output, "model-suggest.png"));
        // Setup step 6: the second brain, with open, attach and profile buttons, on the setup window's dark sky.
        var brain = (FrameworkElement)typeof(MainWindow).GetMethod("SecondBrainChoice", Flags)!.Invoke(window, null)!;
        Snap(new Border { Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x22)), Padding = new Thickness(48, 0, 48, 24), Child = brain }, 800, 140, Path.Combine(output, "setup-second-brain.png"));
        // Setup steps 1 to 4: sign-ins, local engines, apps, and control and privacy.
        foreach (var step in new[] { "SignInList", "LocalList", "AppsList", "ControlList" })
        {
            var part = (FrameworkElement)typeof(MainWindow).GetMethod(step, Flags)!.Invoke(window, null)!;
            Snap(new Border { Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x22)), Padding = new Thickness(48, 0, 48, 24), Child = part }, 800, 420, Path.Combine(output, $"setup-{step.ToLowerInvariant()}.png"));
        }
        SidebarState.Unread.Add("reply"); SidebarState.Failed.Add("wrong"); SidebarState.Running.Add("wait");
        window.RefreshSidebar();
        // Chat bubbles follow the theme: one shot per theme family, no custom colors set.
        foreach (var theme in new[] { "Light", "Claude", "Dracula", "Grok Bot Light", "Grok Bot Dark" })
        {
            var field = typeof(MainWindow).GetField("settings", Flags)!;
            field.SetValue(window, (Settings)field.GetValue(window)! with { Theme = theme });
            window.ApplyAppearance();
            ((Panel)window.FindName("Conversation")).Children.Clear();
            Call("AddEntry", new Entry("You", "Check the comps on 123 Main St and https://example.com/listing", []));
            Call("AddEntry", new Entry("Hermes", "Hello. **How can I assist** you today?", []));
            Snap(root, 1320, 820, Path.Combine(output, $"bubbles-{theme.ToLowerInvariant()}.png"));
        }
        Appearance.Apply(window, "AgentDeck", null);
        foreach (var (w, h) in new[] { (1320, 820), (1000, 700) })
        {
            Snap(root, w, h, Path.Combine(output, $"main-{w}.png"));
            Call("EditSettings", new object?[] { null });
            Snap(root, w, h, Path.Combine(output, $"settings-{w}.png"));
            // Each category opens its own page in the same drawer; "Back to settings" returns to the list.
            var list = (StackPanel)((StackPanel)window.FindName("SettingsBody")).Children[0];
            foreach (var page in new[] { "Look and sound", "Keys and logins", "Providers", "Local models", "Routing", "Computer and browser", "Going Dark", "Ultron", "Hermes" })
            {
                Press(list, page);
                var shown = ((StackPanel)window.FindName("SettingsBody")).Children.OfType<StackPanel>().First(p => p.Visibility == Visibility.Visible);
                Snap(root, w, h, Path.Combine(output, $"settings-{page.ToLowerInvariant().Replace(' ', '-')}-{w}.png"));
                Press(shown, "Back to settings");
            }
            typeof(MainWindow).GetMethod("EditCompute", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, []);
            Snap(root, w, h, Path.Combine(output, $"settings-devices-and-sharing-{w}.png"));
            Call("ShowConnections");
            Snap(root, w, h, Path.Combine(output, $"connections-{w}.png"));
            Call("ShowConnectors", window, new RoutedEventArgs());
            Snap(root, w, h, Path.Combine(output, $"connectors-{w}.png"));
            ((FrameworkElement)window.FindName("SettingsPanel")).Visibility = Visibility.Collapsed;
        }
        // Right column with an agent active: avatar, name and role on top, routines capped with "Show more".
        ((ComboBox)window.FindName("AgentPick")).SelectedItem = "Felix";
        Call("RefreshOverview");
        foreach (var w in new[] { 1320, 1000 }) Snap(root, w, 820, Path.Combine(output, $"agent-{w}.png"));
        // The whole right column at its natural height, before and after "Show more".
        var overview = (StackPanel)window.FindName("OverviewBody");
        void SnapOverview(string name) { overview.UpdateLayout(); Snap(overview, (int)overview.ActualWidth, (int)overview.ActualHeight, Path.Combine(output, name), measure: false); }
        SnapOverview("overview-agent.png");
        Buttons(overview).First(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Show more")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Snap(root, 1320, 820, Path.Combine(output, "agent-1320.png"));
        SnapOverview("overview-agent-more.png");
        // The real "+" menu from the Chats header, drawn at its natural size without opening a popup.
        var add = (ContextMenu)typeof(MainWindow).GetMethod("SidebarAddMenu", Flags)!.Invoke(window, [root])!;
        add.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Snap(add, (int)Math.Ceiling(add.DesiredSize.Width), (int)Math.Ceiling(add.DesiredSize.Height), Path.Combine(output, "plus-menu.png"));
        // The Skills window: discovery runs off the UI thread, so pump the dispatcher until its last picture lands.
        // Two hidden skills, three on everywhere and one saved stack, so every state of the window is in the pictures.
        var known = CapabilityRegistry.Discover(null).Where(s => s.Kind == "Skill" && s.Portable && s.Path.Length > 0).Take(5).Select(s => s.Path).ToArray();
        store.Save("skills-hidden", known[..2]);
        store.Save("skills-global", known[2..]);
        store.Save("skill-stacks", new[] { new SkillStack("Trevor's daily kit", "Your stack.", [], [], "", known[2..]) });
        Environment.SetEnvironmentVariable("AGENTDECK_SKILLS_PNG", output);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var last = Path.Combine(output, "skills-agents-menu.png");
        File.Delete(last);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Call("ShowSkills", window, new RoutedEventArgs());
        while (!File.Exists(last))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Skills window did not render: " + ((TextBlock)window.FindName("ComposerStatus")).Text);
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
        Console.WriteLine($"skills window rendered in {clock.ElapsedMilliseconds} ms");
        Environment.SetEnvironmentVariable("AGENTDECK_SKILLS_PNG", null);
        window.Close();
    }

    internal static void Press(Panel panel, string? name) => panel.Children.OfType<Button>()
        .First(b => name is null || System.Windows.Automation.AutomationProperties.GetName(b) == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button) yield return button;
            foreach (var inner in Buttons(child)) yield return inner;
        }
    }

    private static void Snap(FrameworkElement element, int width, int height, string file, bool measure = true)
    {
        if (measure)
        {
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen()) dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(0, 0, width, height));
        bitmap.Render(backdrop);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
