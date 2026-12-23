using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AgentDeck;

internal static class WorkspaceUiChecks
{
    public static void Run(bool liveBrowser = false, bool sidebarOnly = false)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckWorkspace(liveBrowser, sidebarOnly); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException($"Workspace UI checks failed: {failure}", failure);
    }

    private static void CheckWorkspace(bool liveBrowser, bool sidebarOnly)
    {
        var app = new App { IsTestHost = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-ui-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        if (!sidebarOnly) FeatureChecks.Run(folder);
        using var store = new DeckStore(Path.Combine(folder, "test.db"));
        store.Save("settings", new Settings(SetupComplete: true));
        CheckSidebarAndToolbar(store, folder);
        CheckObjectiveTools(folder);
        if (sidebarOnly)
        {
            app.Shutdown();
            return;
        }
        var window = new MainWindow(store, folder);
        var expected = new Dictionary<string, string>
        {
            ["Canvas"] = "#FF141719", ["Panel"] = "#FF1B2022", ["Control"] = "#FF272E31",
            ["Line"] = "#FF384145", ["Text"] = "#FFE7EFEC", ["Muted"] = "#FFA6B5B1", ["Mint"] = "#FF91E6BC"
        };
        foreach (var (key, color) in expected)
            Require(((SolidColorBrush)app.FindResource(key)).Color.ToString() == color, $"Existing {key} palette value preserved");
        Require(OllamaClient.Resolve(null).ToString() == "http://127.0.0.1:11434/" && OllamaClient.Resolve("0.0.0.0:11500").ToString() == "http://127.0.0.1:11500/" && OllamaClient.Resolve("http://box.local").ToString() == "http://box.local:11434/", "Ollama address follows OLLAMA_HOST, with 0.0.0.0 meaning this PC");
        Require(LimitHandoff.IsUsageLimit("You have hit your usage limit") && !LimitHandoff.IsUsageLimit("file not found") && ModelBadges.Find("Claude Opus") is null && Brand.Slug("Claude Opus") == "claude" && ModelBadges.Find("Codex") is null && new LocalModel("GGUF · x", ["completion"]) { GgufPath = "x.gguf" }.GgufPath is not null, "Usage-limit handoff, real Claude/Codex marks and GGUF models are wired in");
        Require(MainWindow.RankSkills([new Capability("video-editing", "Cut and caption videos", "Claude", "skill", "Portable", "a", "", ""), new Capability("seo-audit", "Audit a site", "Claude", "skill", "Portable", "b", "", "")], "edit my video")[0].Name == "video-editing" && SkillStack.All.Length >= 8, "Skill search ranks by what you want to do and stacks are defined");
        {
            // Setup: six steps; every engine and app row is Ready or a clickable button; the local models step is the one gated step; choices save at once.
            var tour = window.TourSteps();
            Require(tour.Select(step => step.Kicker).SequenceEqual(["SIGN IN", "LOCAL MODELS", "CONNECT APPS", "CONTROL AND PRIVACY", "JARVIS", "YOU"]), "Setup is six steps: sign in, local models, apps, privacy, Jarvis, you");
            var signIn = (Panel)tour[0].Extra!()!;
            var rows = new[] { signIn, (Panel)tour[1].Extra!()!, (Panel)tour[2].Extra!()! }.SelectMany(step => step.Children.OfType<DockPanel>()).ToList();
            var states = rows.Select(row => row.Children[0]).ToList();
            Require(states.Count == 12 && states.All(state => state is Button { Content: "Get it" or "Set up" or "Sign in" or "Find" } or TextBlock { Text: "Ready" }), "Setup rows are Ready or a clickable button");
            Require(tour[1].Ready is not null && tour.Count(step => step.Ready is not null) == 1, "The local models step is the one gated step (any engine unlocks it)");
            Require(rows.All(row => row.MinHeight == 36 && row.Children[0] is not Button { Margin.Bottom: > 0 } && (row.Children[0] is not TextBlock label || label.Foreground == ((System.Windows.Shapes.Ellipse)row.Children[1]).Fill)), "Setup rows stand the same height and every Ready label matches its dot");
            Require(signIn.Children.OfType<CheckBox>().Count() == 1, "The Claude sign-in row carries the usage credits box");
            var computer = ((Panel)tour[3].Extra!()!).Children.OfType<ComboBox>().First();
            var computerBefore = computer.SelectedIndex;
            computer.SelectedIndex = 3;
            Require(store.Load("settings", new Settings()).ComputerUse == "never", "A setup choice saves the moment it changes");
            computer.SelectedIndex = computerBefore;
            var you = (Panel)tour[^1].Extra!()!;
            var themes = (WrapPanel)you.Children.OfType<ScrollViewer>().Single().Content;
            Require(themes.Children.Count == Appearance.Themes.Length && you.Children.OfType<TextBox>().Any(), "The last setup step asks your name and offers every theme");
            var pick = themes.Children.OfType<Button>().First(chip => (string)chip.Tag != "AgentDeck");
            pick.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(store.Load("settings", new Settings()).Theme == (string)pick.Tag, "Picking a theme in setup saves it");
            if (Environment.GetEnvironmentVariable("AGENTDECK_TOUR_PNG") is { Length: > 0 } png)
                foreach (var (part, name) in new[] { ((FrameworkElement)signIn, "signin"), ((FrameworkElement)you, "you") })
                {
                    var panel = new Border { Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x22)), Padding = new Thickness(20), Width = 700, Child = part };
                    panel.Measure(new Size(700, 600)); panel.Arrange(new Rect(panel.DesiredSize)); panel.UpdateLayout();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(png, name + ".png")); encoder.Save(file);
                }
            // Hermes is a Settings page now: every older entry point opens Settings on it. (The button is not clicked here: it would run a real install.)
            typeof(MainWindow).GetMethod("ShowHermes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [window, new RoutedEventArgs()]);
            var hermesPage = ((StackPanel)window.FindName("SettingsBody")).Children.OfType<StackPanel>().Single(page => page.Visibility == Visibility.Visible);
            Require(((TextBlock)window.FindName("SettingsTitle")).Text == "Settings" && hermesPage.Children.OfType<Button>().Any(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Back to settings")
                && hermesPage.Children.OfType<Border>().Count() == 1, "Hermes opens as one simple Settings page with everything else under Advanced");
            ((FrameworkElement)window.FindName("SettingsPanel")).Visibility = Visibility.Collapsed;
            var small = new LocalModel("small-tools", ["completion", "tools"], Bytes: 5_000_000_000, Parameters: 8);
            var big = new LocalModel("big-tools", ["completion", "tools"], Bytes: 17_000_000_000, Parameters: 27);
            var chat = new LocalModel("chat-only", ["completion"], Bytes: 2_000_000_000, Parameters: 3);
            // uv moved or removed the Python a Hermes venv was built on: detected, so AgentDeck rebuilds it instead of failing with "uv trampoline failed".
            var venv = Path.Combine(Path.GetTempPath(), "AgentDeck-hermes-venv-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(venv, "Scripts"));
            var launcher = Path.Combine(venv, "Scripts", "python.exe"); File.WriteAllText(launcher, "");
            File.WriteAllText(Path.Combine(venv, "pyvenv.cfg"), "home = " + Path.Combine(venv, "gone-python") + "\nversion_info = 3.14.3\n");
            var broken = !HermesClient.BaseInterpreter(launcher);
            Directory.CreateDirectory(Path.Combine(venv, "base")); File.WriteAllText(Path.Combine(venv, "base", "python.exe"), "");
            File.WriteAllText(Path.Combine(venv, "pyvenv.cfg"), "home = " + Path.Combine(venv, "base") + "\n");
            Require(broken && HermesClient.BaseInterpreter(launcher) && HermesClient.BaseInterpreter(Path.Combine(venv, "base", "python.exe")),
                "A Hermes venv whose base Python uv removed is caught before a run; a healthy venv or plain Python passes");
            Directory.Delete(venv, true);
            Require(HermesClient.Pick([chat, big, small], null) == "small-tools" && HermesClient.Pick([chat, big, small], "big-tools") == "big-tools"
                && HermesClient.Pick([chat], "missing") == "chat-only" && HermesClient.Pick([], null) is null, "Hermes picks your default tool model, else the smallest capable one");
        }
        Require(((FrameworkElement)window.FindName("WelcomePanel")).Visibility == Visibility.Visible, "New conversation has guidance");
        var submenu = new MenuItem { Header = "File", Items = { new MenuItem { Header = "Exit" } } };
        _ = new ContextMenu { Items = { submenu } };
        submenu.ApplyTemplate();
        Require(submenu.Template.FindName("PART_Popup", submenu) is System.Windows.Controls.Primitives.Popup, "Menu items with children have a submenu to open");
        var root = (FrameworkElement)window.Content;
        foreach (var width in new[] { 960d, 1320d })
        {
            root.Measure(new Size(width, 760));
            root.Arrange(new Rect(0, 0, width, 760));
            root.UpdateLayout();
            var prompt = (TextBox)window.FindName("Prompt");
            var run = (Button)window.FindName("RunButton");
            var mode = (ComboBox)window.FindName("RunMode");
            mode.ApplyTemplate();
            Require(prompt.ActualWidth >= 160, $"Prompt remains usable at {width} DIP");
            Require(run.TranslatePoint(new Point(run.ActualWidth, run.ActualHeight), root).X <= width,
                $"Primary action fits at {width} DIP");
            Require(mode.Template.FindName("PART_Popup", mode) is System.Windows.Controls.Primitives.Popup,
                "Mode picker keeps its required popup part");
            Require(mode.Focusable && prompt.Focusable && run.Focusable, "Primary controls remain keyboard focusable");
        }
        window.Close();
        store.Save("entries:general", new List<Entry> { new("Ollama", "Existing saved conversation", []) });
        var restored = new MainWindow(store, folder);
        Require(((FrameworkElement)restored.FindName("WelcomePanel")).Visibility == Visibility.Collapsed,
            "Guidance does not cover restored conversation");
        Require(((StackPanel)restored.FindName("Conversation")).Children.Count == 1, "Saved conversation still renders");
        restored.Close();
        {
            // Deleting a chat removes every saved value keyed to it.
            store.Save("entries:deleteme", new List<Entry> { new("You", "x", []) });
            store.DeleteFor("deleteme");
            Require(store.Load<List<Entry>>("entries:deleteme", []).Count == 0, "Deleting a chat removes its saved messages");
        }
        {
            // A hidden chat: everything Compact writes is sealed, and it leaves the screen with Going Dark.
            using var dark = new DeckStore(Path.Combine(folder, "hidden-chat.db"));
            var on = new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true, GoingDark: true, GoingDarkTor: false);
            dark.Save("settings", on);
            dark.Save("projects", new List<Project> { new("secret", "Secret", null, "General", Hidden: true), new("open", "Open", null, "General") });
            dark.Save("selected-project", "secret");
            dark.Save("entries:secret", new List<Entry> { new("You", "hidden words", []) });
            const System.Reflection.BindingFlags hiddenFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            static string? Shown(MainWindow w) => ((Project?)typeof(MainWindow).GetField("project", hiddenFlags)!.GetValue(w))?.Id;
            var archive = Path.Combine(folder, "archive", "secret.jsonl");
            var view = new MainWindow(dark, folder);
            view.ApplyGoingDark();
            view.Compact(0);
            Require(Shown(view) == "secret" && dark.Sealed!("summary:secret") && !dark.Sealed!("summary:open") && File.ReadAllLines(archive).All(l => l.StartsWith("dpapi:")), "Compacting a hidden chat seals its summary and archive");
            view.HideProject("secret", false);
            var plainArchive = File.ReadAllText(archive).Contains("hidden words");
            view.HideProject("secret", true);
            Require(plainArchive && !File.ReadAllText(archive).Contains("hidden words"), "Unhiding a chat opens its archive and hiding it seals the file again");
            typeof(MainWindow).GetField("settings", hiddenFlags)!.SetValue(view, on with { GoingDark = false });
            view.ApplyGoingDark();
            Require(Shown(view) == "open", "Turning Going Dark off leaves the open hidden chat");
            view.Close();
            dark.Save("settings", on with { GoingDark = false });
            dark.Save("selected-project", "secret");
            var again = new MainWindow(dark, folder);
            Require(Shown(again) == "open", "A hidden chat is not reopened at startup with Going Dark off");
            again.Close();
        }
        CheckChatAndSettings(store, folder);
        CheckAgentsAndModels(store, folder);
        CheckUsagePanel(store, folder);
        CheckBugSweep(store, folder);
        CheckGoalAndChat(folder);
        if (liveBrowser) CheckLiveBrowser(folder);
        app.Shutdown();
    }

    /// <summary>Which team calls give a local model tools, and that the assigned agent's read-only mode still holds there.</summary>
    private static void CheckObjectiveTools(string folder)
    {
        using var store = new DeckStore(Path.Combine(folder, "objective-tools.db"));
        store.Save("settings", new Settings(SetupComplete: true));
        store.Save("agents", new List<AgentProfile> { new("reader", "Reader", "Ollama · fixture", Approvals: Approvals.ReadOnly), new("worker", "Worker", "Ollama · fixture"), new("driver", "Driver", "Ollama · fixture", UseComputer: true) });
        var window = new MainWindow(store, folder);
        var owner = new Project("team", "Team", folder, "");
        ObjectiveStep Step(string title, string objective) => new(new WorkTask("t1", title, objective, "Done", []), ObjectiveRole.Routine);
        var download = Step("Get the mod", "Download Nexus mod 1187 for Skyrim Special Edition");
        ObjectiveProvider Local(string id) => new(Agent.Ollama, id, new LocalModel("fixture", ["completion", "tools"]), AgentId: id);
        // The prompt always repeats the objective, so it names a download even when the task does not.
        WorkspaceSession? Open(ObjectiveProvider provider, ObjectiveStep? step, bool code = false, object? schema = null) =>
            window.ObjectiveToolSession(owner, code, provider, step, schema, "Objective: download Nexus mod 1187", CancellationToken.None);
        static bool NoTools(WorkspaceSession? s) => s is null || s.Allowed.Length == 0; // a local model gets an empty session, so its chat has no browser loop to fall back to

        using (var session = Open(Local("worker"), download))
            Require(session is { AgentId: "worker", ProjectId: "team" } && session.Allowed.Contains("nexus_download") && session.IsReadOnly!() == false, "A local team worker's download task gets the download tools as its own agent");
        using (var session = Open(Local("reader"), download))
        {
            var refused = session!.CallAsync("nexus_download", [], CancellationToken.None).GetAwaiter().GetResult();
            Require(refused.Contains("read only"), "A read-only agent working on a team task is refused a download");
        }
        Require(NoTools(Open(Local("worker"), null)), "The final write-up of a download objective gets no tools, so it cannot download again");
        Require(NoTools(Open(Local("worker"), Step("Summarize", "List the three main points in a short paragraph"))), "A text task stays text even when the objective mentions a download");
        ObjectiveStep As(ObjectiveRole role, string title, string objective) => Step(title, objective) with { Role = role };
        var codeTask = As(ObjectiveRole.Implementation, "Add a settings page", "Add a settings page to the app and wire it to the menu");
        Require(window.ReadOnlyBlocker(true, Local("reader"), codeTask) is { } whyNot && whyNot.Contains("Read only") && window.ReadOnlyBlocker(true, Local("worker"), codeTask) is null
            && window.ReadOnlyBlocker(false, Local("reader"), codeTask) is null && window.ReadOnlyBlocker(true, Local("reader"), download) is null,
            "A read-only agent is never given a team code task, which writes files and runs the validation command; its other tasks are unchanged");
        Require(NoTools(Open(Local("worker"), download, schema: "{}")) && NoTools(Open(new(Agent.Ollama, "chat", new LocalModel("chat", ["completion"])), download)) && NoTools(Open(new(Agent.Gemini, "Gemini CLI"), download)),
            "Structured replies, models without tools and read-only CLIs get no tool session");
        // An agent switched to use the mouse and keyboard gets the screen tools on its tool tasks; routing and checks still go by the task.
        string[] screen = ["computer_windows", "computer_screenshot", "computer_elements", "computer_action"];
        using (var session = Open(Local("driver"), download))
            Require(session is { Needs.Desktop: false } && screen.All(session.Allowed.Contains) && session.Allowed.Contains("nexus_download"), "An agent allowed the mouse and keyboard gets the screen tools beside its download tools");
        using (var session = Open(Local("worker"), download))
            Require(session is not null && !session.Allowed.Intersect(screen).Any(), "An agent without the switch gets no screen tools");
        Require(NoTools(Open(Local("driver"), Step("Summarize", "List the three main points in a short paragraph"))), "A text task stays text for an agent allowed the mouse and keyboard");
        var driver = new AgentProfile("d", "D", "Claude", UseComputer: true);
        var fetchNeeds = MainWindow.StepNeeds(false, download);
        Require(MainWindow.WithComputer(false, driver, "risky", Agent.Claude, fetchNeeds) is { Desktop: true } && MainWindow.WithComputer(false, driver, "never", Agent.Claude, fetchNeeds) is null
            && MainWindow.WithComputer(true, driver, "risky", Agent.Claude, fetchNeeds) is null && MainWindow.WithComputer(false, driver, "risky", Agent.Hermes, fetchNeeds) is null
            && MainWindow.WithComputer(false, driver, "risky", Agent.Ultron, fetchNeeds) is null && MainWindow.WithComputer(false, driver with { UseComputer = false }, "risky", Agent.Claude, fetchNeeds) is null,
            "Screen tools need the agent's switch and computer use on, and never go to Git projects, Hermes or Ultron");
        // "Disengage safety protocols": the person's own words, for one command; changes that would outlast it still ask, and a read-only agent stays read only.
        Require(WorkspaceSession.SafetyTrigger("Post this to my page. Disengage safety protocols") && WorkspaceSession.SafetyTrigger("disengage all safety protocols and download it")
            && !WorkspaceSession.SafetyTrigger("Keep the safety protocols engaged") && !WorkspaceSession.SafetyTrigger("what are safety protocols?")
            && !WorkspaceSession.SafetyTrigger("Disengage safety protocols", routine: true) && !WorkspaceSession.SafetyTrigger("Disengage safety protocols", cardAnswer: true)
            && !WorkspaceSession.SafetyTrigger("@agent disengage safety protocols", shared: true),
            "Only the person's own \"disengage safety protocols\" turns safety off, never a routine, a question card's answer or a shared chat");
        WorkspaceSession.SafetyOffCommand.Value = true;
        using (var session = Open(Local("worker"), download))
            Require(session is { SafetyOff: true } && WorkspaceSession.SafetyDisengaged(session, false) && !WorkspaceSession.SafetyDisengaged(session, true),
                "A team task started by that command passes its approvals, but settings, skill and connector changes still ask");
        using (var session = Open(Local("reader"), download))
            Require(session!.CallAsync("nexus_download", [], CancellationToken.None).GetAwaiter().GetResult().Contains("read only"), "A read-only agent stays read only with safety off");
        WorkspaceSession.SafetyOffCommand.Value = false;
        using (var session = Open(Local("worker"), download))
            Require(session is { SafetyOff: false } && !WorkspaceSession.SafetyDisengaged(session, false) && !WorkspaceSession.SafetyDisengaged(null, false), "Without the words every approval still asks");
        // A Git project: fetching and research work, code changes stay in the isolated worktree.
        string[] changes = ["terminal_run", "settings_update", "computer_action", "github_sync", "skill_install", "agent_update", "image_generate"];
        using (var session = Open(Local("worker"), download, code: true))
            Require(session is { ToolPipe: not null } && session.Allowed.Contains("nexus_download") && session.Allowed.Contains("browser_download") && !session.Allowed.Intersect(changes).Any(), "In a Git project a download task gets the browser and download tools and nothing that changes code or settings");
        using (var session = Open(Local("worker"), As(ObjectiveRole.Review, "Check the docs", "Research the current documentation online and read the project files"), code: true))
            Require(session is not null && session.Allowed.Contains("browser_open") && session.Allowed.Contains("file_read") && !session.Allowed.Contains("download_file") && !session.Allowed.Intersect(changes).Any(), "In a Git project a research task can browse and read files");
        Require(NoTools(Open(Local("worker"), As(ObjectiveRole.Implementation, "Fix parser", "Fix the parser function in the app code and run the tests"), code: true))
            && NoTools(Open(Local("worker"), As(ObjectiveRole.Implementation, "Button", "Implement the download button on the settings page"), code: true))
            && MainWindow.StepNeeds(true, As(ObjectiveRole.Implementation, "Data", "Download the sample dataset from https://example.com/data.zip")) is { Download: true, Edits: false, Terminal: false },
            "In a Git project an implementation task keeps the sandbox; only one that does nothing but fetch a file uses the download tools");
        using (var session = Open(new(Agent.Codex, "Codex"), download))
            Require(session is { ToolPipe: not null } && session.Allowed.Contains("download_file"), "A cloud worker's download goes through AgentDeck's own tools, so its file is verified too");
        using (var session = Open(new(Agent.Hermes, "Grok", CloudModel: "grok-4"), null, schema: "{}"))
            Require(session is { Allowed.Length: 0, Hermes: { Model: "grok-4", BaseUrl: Thinker.XaiUrl, On: true } } && !session.Approve!("t", "d", true).GetAwaiter().GetResult().Ok, "A named Grok model on a team keeps its exact model and endpoint, and a text step may not act");
        // Which words oblige a task to produce a file.
        string[] fetch = ["Download the 7-Zip installer", "Open the release page and download the Windows build", "Use the browser to download the file. Save it"];
        string[] talk = ["Find the download link for the Windows build", "Find the page to download VLC", "Compare the download sizes", "Report how to download it"];
        Require(fetch.All(t => MainWindow.Fetches(Step("Task", t))) && !talk.Any(t => MainWindow.Fetches(Step("Task", t))), "Only a task that says to fetch a file owes one");
        Require(MainWindow.CannotDo(false, new(Agent.Gemini, "Gemini CLI"), download) is not null && MainWindow.CannotDo(false, Local("worker"), download) is null && MainWindow.CannotDo(false, new(Agent.Gemini, "Gemini CLI"), Step("Find", "Find the download link")) is null,
            "A download task never goes to a model that has no way to save a file");
        Require(MainWindow.ObjectiveCallLimit(false, Local("worker"), download) == TimeSpan.FromMinutes(30) && MainWindow.ObjectiveCallLimit(false, Local("worker"), Step("Read", "Read the project files")) == TimeSpan.FromMinutes(8)
            && MainWindow.ObjectiveCallLimit(false, Local("worker"), null) is null && MainWindow.ObjectiveCallLimit(true, Local("worker"), As(ObjectiveRole.Implementation, "Fix", "Fix the app code")) is null, "A local tool task gets the same time a normal chat gives it; other team calls keep the default");
        window.Close();
    }

    private static void CheckSidebarAndToolbar(DeckStore store, string folder)
    {
        var window = new MainWindow(store, folder);
        var root = (DockPanel)window.Content;
        var toolbar = (StackPanel)((DockPanel)((Border)root.Children[0]).Child).Children[0];
        // The header is icon buttons now: find them by their accessible name anywhere in the title bar.
        void Click(string title) => Descendants(root.Children[0]).OfType<Button>()
            .First(button => Equals(button.Content, title) || System.Windows.Automation.AutomationProperties.GetName(button) == title).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Layout()
        {
            root.Measure(new Size(1320, 760));
            root.Arrange(new Rect(0, 0, 1320, 760));
            root.UpdateLayout();
        }

        var column = (ColumnDefinition)window.FindName("ProjectsColumn");
        var splitter = (GridSplitter)window.FindName("ProjectsSplitter");
        void Drag(double distance)
        {
            splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
            splitter.RaiseEvent(new DragDeltaEventArgs(distance, 0));
            splitter.RaiseEvent(new DragCompletedEventArgs(distance, 0, false));
            Layout();
        }
        Layout();
        Drag(-1000);
        Require(Math.Abs(column.ActualWidth - 200) < 1, "Dragging the sidebar stops at 200 DIP: " + column.ActualWidth);
        Drag(45);
        Require(Math.Abs(column.ActualWidth - 245) < 1, "The sidebar can be widened again from its minimum: " + column.ActualWidth);
        Click("Projects");
        Layout();
        Require(column.ActualWidth == 0 && splitter.Visibility == Visibility.Collapsed, "Projects still hides the sidebar deliberately");
        Click("Projects");
        Layout();
        Require(Math.Abs(column.ActualWidth - 245) < 1 && splitter.Visibility == Visibility.Visible, "Projects restores the dragged width");

        var drawer = (FrameworkElement)window.FindName("SettingsPanel");
        var heading = (TextBlock)window.FindName("SettingsTitle");
        // One Connections entry in the top bar opens a hub; each row opens its own panel.
        Click("Connections");
        var hub = Descendants((DependencyObject)window.FindName("SettingsBody")).OfType<Button>().Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
        Require(drawer.Visibility == Visibility.Visible && heading.Text == "Connections" && new[] { "Connectors", "Connect apps", "Email and phone", "GitHub", "Keys and logins" }.All(hub.Contains),
            "Connections opens a hub with connectors, apps, email and phone, GitHub, and keys");
        Descendants((DependencyObject)window.FindName("SettingsBody")).OfType<Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "GitHub").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(drawer.Visibility == Visibility.Visible && heading.Text == "GitHub", "A hub row switches the open drawer to its panel");
        Click("Connections");
        Require(drawer.Visibility == Visibility.Visible && heading.Text == "Connections", "Connections switches back from another drawer");
        foreach (var title in new[] { "Settings", "Connections" })
        {
            Click(title);
            Require(drawer.Visibility == Visibility.Visible && heading.Text == title, $"{title} opens its drawer");
            Click(title);
            Require(drawer.Visibility == Visibility.Collapsed, $"Clicking {title} again closes its drawer");
        }

        typeof(MainWindow).GetField("roster", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(window, new Roster(false, false, [new("gemma:latest", ["completion"]), new("qwen:9b", ["completion"], Loaded: true)]));
        window.RefreshLocalModels();
        var models = ((ItemsControl)window.FindName("LocalModelsList")).Items.Cast<MainWindow.LocalModelRow>();
        Require(models.Select(model => model.Label).SequenceEqual(["qwen:9b · Loaded", "gemma:latest"]), "The sidebar lists model names with loaded models first");
        var fallback = LocalModelArtwork.IconFor("unrecognized-model");
        var modelIcons = LocalModelArtwork.ModelNames.Select(LocalModelArtwork.IconFor).ToArray();
        Require(modelIcons.Length == 27 && modelIcons.Distinct().Count() == 27 && !modelIcons.Contains(fallback),
            "Every installed model has a distinct icon and newly discovered models have a fallback");
        window.Close();
    }

    private static void CheckLiveBrowser(string folder)
    {
        var data = Path.Combine(folder, "browser-live");
        Directory.CreateDirectory(data);
        using var store = new DeckStore(Path.Combine(data, "test.db"));
        store.Save("settings", new Settings(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false));
        store.Save("tour-done", true); // the first-run tour is modal and would stall the live checks
        var window = new MainWindow(store, data)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -15000, Top = -15000,
        };
        var frame = new DispatcherFrame();
        Exception? failure = null;
        async Task ExerciseTabs()
        {
            window.Show();
            window.ShowTool("Browser", false);
            var first = await BrowserDriver.Open!().WaitAsync(TimeSpan.FromSeconds(15));
            await ShowPage(first, "First page");
            window.NewBrowserTab();
            var second = await BrowserDriver.Open!().WaitAsync(TimeSpan.FromSeconds(15));
            await ShowPage(second, "Second page");
            Require(!ReferenceEquals(first, second) && first.CoreWebView2.DocumentTitle == "First page" &&
                second.CoreWebView2.DocumentTitle == "Second page", "Live WebView2 tabs navigate independently");
            window.ShowTool("Files", false);
            window.ShowTool("Browser", false);
            Require(window.SwitchBrowserTab(0) && ReferenceEquals(await BrowserDriver.Open!(), first) &&
                first.CoreWebView2.DocumentTitle == "First page", "Live browser tab survives switching workspace tools");
            window.CloseBrowserTab(0);
            Require(ReferenceEquals(await BrowserDriver.Open!(), second) && second.CoreWebView2.DocumentTitle == "Second page",
                "Closing a live browser tab preserves its neighbor");
            await ExerciseDownloads();
            await ExerciseSignIn();
        }

        // browser_sign_in on a real WebView2 page: username, password and 2FA code land in the right boxes; the reply never holds them.
        async Task ExerciseSignIn()
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start(); var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            using var server = new System.Net.HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            _ = Task.Run(async () =>
            {
                while (server.IsListening)
                {
                    System.Net.HttpListenerContext context;
                    try { context = await server.GetContextAsync(); } catch { return; }
                    var body = System.Text.Encoding.UTF8.GetBytes("<!doctype html><title>Sign in</title><form><input id=user type=email><input id=pw type=password>" +
                        "<input id=otp autocomplete=one-time-code><input id=comment type=text></form>");
                    context.Response.ContentType = "text/html";
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
            const string password = "Live-pass-445566", key = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
            List<VaultEntry> entries = [new("site", "127.0.0.1", "me@test.dev", Vault.Protect(password), Vault.Protect(key)), new("other", "bank.com", "x", Vault.Protect("Other-pass-1"))];
            var audit = new List<VaultAudit>();
            var web = await BrowserDriver.Open!();
            await web.CoreWebView2.ExecuteScriptAsync($"location.href='http://127.0.0.1:{port}/'");
            await Task.Delay(1500);
            async Task<string> Value(string id) => System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync($"document.getElementById('{id}').value")) ?? "";
            var replies = new[]
            {
                await MainWindow.SignInAsync(web, "site", "username", null, entries, audit.Add),
                await MainWindow.SignInAsync(web, "site", "password", null, entries, audit.Add),
                await MainWindow.SignInAsync(web, "site", "code", null, entries, audit.Add),
            };
            var code = await Value("otp");
            Require(await Value("user") == "me@test.dev" && await Value("pw") == password && code.Length == 6 && code.All(char.IsAsciiDigit) && replies.All(r => r.StartsWith("Filled")) &&
                !string.Concat(replies).Contains(password) && !string.Concat(replies).Contains(code),
                "browser_sign_in types the username, password and 2FA code into a live page and never returns them");
            var wrongBox = await MainWindow.SignInAsync(web, "site", "password", "#comment", entries, audit.Add);
            var otherSite = await MainWindow.SignInAsync(web, "other", "password", null, entries, audit.Add);
            Require(wrongBox.Contains("only goes into a password box") && await Value("comment") == "" && otherSite.StartsWith("Error: Refused") && !otherSite.Contains("Other-pass-1"),
                "browser_sign_in refuses a password in a plain text box and a login saved for another site");

            // The secure form's result: saved to the vault for the page's site and typed in; the agent's reply holds no value.
            await web.CoreWebView2.ExecuteScriptAsync("location.reload()");
            await Task.Delay(1500);
            Require(System.Text.Json.JsonSerializer.Deserialize<string>(await web.CoreWebView2.ExecuteScriptAsync(Vault.SignInProbe)) == "password", "A live sign-in page is recognized, so the agent is told to sign in");
            var told = await MainWindow.CompleteLoginAsync(web, "127.0.0.1", "login", new LoginForm("new@test.dev", "Typed-pass-9911", "", ""), store, audit.Add);
            var saved = Vault.Load(store).SingleOrDefault(e => e.Site == "127.0.0.1");
            Require(saved is { Label: "127-0-0-1", Username: "new@test.dev" } && Vault.Unprotect(saved.Secret) == "Typed-pass-9911" && await Value("user") == "new@test.dev" &&
                await Value("pw") == "Typed-pass-9911" && told.Contains("Filled the username and password") && !told.Contains("Typed-pass-9911"),
                "A login typed in the secure form is saved for that site, filled into the page, and never shown to the agent");
            var codeTold = await MainWindow.CompleteLoginAsync(web, "127.0.0.1", "code", new LoginForm("", "", "", "246810"), store, audit.Add);
            Require(await Value("otp") == "246810" && codeTold.StartsWith("Typed the code") && !codeTold.Contains("246810"), "A texted code typed in the secure form goes into the page, not to the agent");
            Vault.Remove(store, "127-0-0-1");
            server.Stop();
        }

        async Task ExerciseDownloads()
        {
            var payload = System.Text.Encoding.UTF8.GetBytes("AgentDeck download fixture " + Guid.NewGuid());
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start(); var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            using var server = new System.Net.HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            _ = Task.Run(async () =>
            {
                while (server.IsListening)
                {
                    System.Net.HttpListenerContext context;
                    try { context = await server.GetContextAsync(); } catch { return; }
                    var file = context.Request.Url!.AbsolutePath.EndsWith(".bin");
                    var fake = context.Request.Url!.AbsolutePath == "/fake.zip"; // a sign-in page served under the file's name
                    var body = file ? payload : System.Text.Encoding.UTF8.GetBytes(fake ? "<!doctype html><title>Log in</title><form>Log in to download</form>" : context.Request.Url!.AbsolutePath == "/shadow" ? ShadowPage : context.Request.Url!.AbsolutePath == "/manual"
                        // A mod-site download page: the file starts a few seconds after the button, from a script, not a link.
                        ? "<!doctype html><title>Files</title><button onclick=\"setTimeout(()=>location.href='/tool.bin',3000)\">Slow download</button>"
                        : "<!doctype html><title>Releases</title><nav><a href=\"/history\">Download history</a></nav><a href=\"/tool.bin\">Download installer</a> <a href=\"/manual\">Manual download</a>");
                    context.Response.ContentType = file ? "application/octet-stream" : "text/html";
                    if (file) context.Response.AddHeader("Content-Disposition", "attachment; filename=\"..\\..\\tool.bin\"");
                    if (fake) context.Response.AddHeader("Content-Disposition", "attachment; filename=\"SkyFix.zip\"");
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
            var saved = Path.Combine(data, "downloads");
            var direct = System.Text.Json.JsonDocument.Parse(await window.BrowserDownloadAsync($"http://127.0.0.1:{port}/tool.bin", null, _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved)).RootElement;
            var path = direct.GetProperty("saved").GetString()!;
            Require(Path.GetDirectoryName(path) == saved && File.ReadAllBytes(path).SequenceEqual(payload) && direct.GetProperty("sha256").GetString() == expected,
                "browser_download saves a direct URL inside the download folder and reports its verified hash");
            await (await BrowserDriver.Open!()).CoreWebView2.ExecuteScriptAsync($"location.href='http://127.0.0.1:{port}/'");
            await Task.Delay(1500);
            var clicked = System.Text.Json.JsonDocument.Parse(await window.BrowserDownloadAsync(null, "Download installer", _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved)).RootElement;
            Require(clicked.GetProperty("saved").GetString() is { } second && second != path && Path.GetFileName(second) == "tool (2).bin" && File.ReadAllBytes(second).SequenceEqual(payload),
                "browser_download clicks a link by its text and never overwrites an earlier file");
            await (await BrowserDriver.Open!()).CoreWebView2.ExecuteScriptAsync($"location.href='http://127.0.0.1:{port}/'");
            await Task.Delay(1500);
            var menu = await window.BrowserDownloadAsync(null, "Download", _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved);
            Require(menu.StartsWith('{') && System.Text.Json.JsonDocument.Parse(menu).RootElement.GetProperty("saved").GetString() is { } fromPage && File.ReadAllBytes(fromPage).SequenceEqual(payload),
                "Clicking \"Download\" picks the page's download link, not a \"Download history\" link in the site menu" + (menu.StartsWith('{') ? "" : ": " + menu));
            var declined = await window.BrowserDownloadAsync($"http://127.0.0.1:{port}/tool.bin", null, _ => Task.FromResult(false), TimeSpan.FromSeconds(30), saved);
            Require(declined.StartsWith("Error: the user declined") && Directory.GetFiles(saved).Length == 3, "A declined download saves nothing");
            await (await BrowserDriver.Open!()).CoreWebView2.ExecuteScriptAsync($"location.href='http://127.0.0.1:{port}/'");
            await Task.Delay(1500);
            var hop = System.Diagnostics.Stopwatch.StartNew();
            var next = await window.BrowserDownloadAsync(null, "Manual download", _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved);
            Require(next.StartsWith("No file yet: the click opened another page") && next.Contains("/manual") && hop.Elapsed < TimeSpan.FromSeconds(20),
                "A click that only opens the next download page says so quickly instead of failing after the full wait");
            var slow = System.Text.Json.JsonDocument.Parse(await window.BrowserDownloadAsync(null, "Slow download", async _ => { await Task.Delay(TimeSpan.FromSeconds(2)); return true; }, TimeSpan.FromSeconds(30), saved)).RootElement;
            Require(slow.GetProperty("saved").GetString() is { } third && File.ReadAllBytes(third).SequenceEqual(payload),
                "A countdown button that starts the file from a script is downloaded, with the approval time off the start clock");
            var faked = await window.BrowserDownloadAsync($"http://127.0.0.1:{port}/fake.zip", null, _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved);
            Require(faked.StartsWith("Error: the site sent a web page instead of the file") && !File.Exists(Path.Combine(saved, "SkyFix.zip")),
                "A sign-in page saved as a zip is deleted and reported as not the file, never as a download: " + faked);
            await ExerciseControls(port, saved, payload);
            server.Stop();
        }

        // Nexus Mods draws its download buttons in a web component's shadow root and ignores script clicks: browser_elements must list them,
        // and browser_click, browser_type and browser_download must reach them with real input.
        async Task ExerciseControls(int port, string saved, byte[] payload)
        {
            var core = (await BrowserDriver.Open!()).CoreWebView2;
            async Task Load() { await core.ExecuteScriptAsync($"location.href='http://127.0.0.1:{port}/shadow'"); await Task.Delay(2000); }
            await Load();
            var list = await window.BrowserElementsAsync();
            var manual = System.Text.RegularExpressions.Regex.Match(list, @"\[(\d+)\] button ""Manual""");
            var history = System.Text.RegularExpressions.Regex.Match(list, @"\[(\d+)\] link ""Download history"".*\(site menu\)");
            Require(manual.Success && history.Success && int.Parse(manual.Groups[1].Value) < int.Parse(history.Groups[1].Value) && list.Contains("\"Frame button\"") && list.Contains("password \"") && !list.Contains("hunter2"),
                "browser_elements lists buttons inside shadow roots and frames with refs, puts site-menu links last and never shows a password: " + list.ReplaceLineEndings(" | "));
            var got = await window.BrowserDownloadAsync(null, null, _ => Task.FromResult(true), TimeSpan.FromSeconds(30), saved, int.Parse(manual.Groups[1].Value));
            Require(got.StartsWith('{') && File.ReadAllBytes(System.Text.Json.JsonDocument.Parse(got).RootElement.GetProperty("saved").GetString()!).SequenceEqual(payload),
                "browser_download by ref clicks a shadow-root button that ignores script clicks, and saves the file: " + got);
            await Load();
            var clicked = await window.BrowserClickAsync(null, "Trusted only");
            Require(core.DocumentTitle == "trusted" && clicked.StartsWith("Clicked button \"Trusted only\""), "browser_click sends a real click that a site can tell from a script: " + clicked);
            await window.BrowserClickAsync(null, "Frame button");
            Require(core.DocumentTitle == "frame", "browser_click reaches a button inside a same-site frame");
            var typed = await window.BrowserTypeAsync(null, "Search mods", "skyui", submit: true);
            Require(core.DocumentTitle == "searched:skyui", "browser_type types into a field and presses Enter: " + typed);
            Require((await window.BrowserTypeAsync(null, "Password", "secret", submit: false)).Contains("never types passwords"), "browser_type refuses password fields");
            Require((await window.BrowserClickAsync(99999, null)).Contains("Call browser_elements again"), "A stale ref says to list the page again");
        }

        static async Task ShowPage(Microsoft.Web.WebView2.Wpf.WebView2 web, string title)
        {
            var core = web.CoreWebView2;
            var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs args) =>
                complete.TrySetResult(args.IsSuccess);
            core.NavigationCompleted += Loaded;
            try
            {
                core.NavigateToString($"<!doctype html><title>{title}</title><p>AgentDeck tab fixture</p>");
                Require(await complete.Task.WaitAsync(TimeSpan.FromSeconds(10)), $"Live browser loads {title}");
            }
            finally { core.NavigationCompleted -= Loaded; }
        }

        window.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await ExerciseTabs(); }
            catch (Exception ex) { failure = ex; }
            finally { frame.Continue = false; }
        }));
        Dispatcher.PushFrame(frame);
        window.Close();
        if (failure is not null) throw new InvalidOperationException("Live browser checks failed.", failure);
    }

    private static void CheckBugSweep(DeckStore store, string folder)
    {
        var window = new MainWindow(store, folder);
        var root = (FrameworkElement)window.Content;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        if (Motion.On)
        {
            var stream = (TextBox)typeof(MainWindow).GetMethod("RenderEntry", flags)!.Invoke(window, [new Entry("Ollama", "", [])])!;
            typeof(MainWindow).GetMethod("Type", flags)!.Invoke(window, [stream, "First streamed word"]);
            typeof(MainWindow).GetField("lastTick", flags)!.SetValue(window, System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency);
            typeof(MainWindow).GetMethod("TypeTick", flags)!.Invoke(window, [null, EventArgs.Empty]);
            Require(true, "A stream frame before the first character does not index before the answer");
        }
        void Layout(double width)
        {
            window.FitWorkspace(width);
            root.Measure(new Size(width, 760));
            root.Arrange(new Rect(0, 0, width, 760));
            root.UpdateLayout();
        }
        void Capture(string name, double width)
        {
            if (Environment.GetEnvironmentVariable("AGENTDECK_AUDIT_IMAGES") is not { Length: > 0 } output) return;
            Directory.CreateDirectory(output);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, 760, 96, 96, PixelFormats.Pbgra32);
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen()) dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(0, 0, width, 760));
            bitmap.Render(backdrop);
            bitmap.Render(root);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name + ".png"));
            encoder.Save(file);
        }
        ((StackPanel)window.FindName("Conversation")).Children.Clear();
        var feed = (StackPanel)window.FindName("Conversation");
        var render = typeof(MainWindow).GetMethod("RenderEntry", flags)!;
        render.Invoke(window, [new Entry("You", "Find the latest offer and check the property photos.", [])]);
        var linked = (TextBox)render.Invoke(window, [new Entry("Victoria", "**Property photos are missing.**\n\n| Detail | Verified result |\n|---|---|\n| Asking price | $180,000 |\n| Offer | $165,352 |\n| Status | Accepted online |\n\n[Submission email](https://mail.google.com/mail/u/0/#all/one) · [Acceptance email](https://mail.google.com/mail/u/0/#all/two)", [])])!;
        Require(linked.Text.Contains("Acceptance email [2]"), "Two Gmail thread fragments stay separate in a real reply");
        var busy = typeof(MainWindow).GetMethod("SetBusy", flags)!;
        busy.Invoke(window, [true]);
        var draw = typeof(MainWindow).GetMethod("DrawProgress", flags)!;
        draw.Invoke(window, [new ToolProgress("Gmail", "Searching Gmail")]);
        draw.Invoke(window, [new ToolProgress("Gmail", "Reading Gmail threads")]);
        var toggle = (ToggleButton)window.FindName("ProgressToggle");
        toggle.IsChecked = true;
        Layout(1440);
        Require(((StackPanel)window.FindName("ProgressSteps")).Children.Count == 2 &&
            ((ContentControl)window.FindName("StepLogo")).Content is FrameworkElement &&
            ((TextBlock)window.FindName("ThinkingLabel")).Text == "Reading Gmail threads", "Expandable progress shows a service logo and ordered steps");
        Capture("gmail-activity", 1440);
        draw.Invoke(window, [new ToolProgress("Tools", "Finding connected tools")]);
        Require(((ContentControl)window.FindName("StepLogo")).Content is TextBlock { Text.Length: 1 },
            "Generic progress icons render as one glyph, never a six-character escape");
        var pony = (Border)window.FindName("PonyPanel");
        Require(window.RunCommand("/ponytail lite") && pony.Visibility == Visibility.Visible &&
            ((WrapPanel)window.FindName("PonyButtons")).Children.OfType<Button>().Any(b => b.Content?.ToString() == "ultra"),
            "The Ponytail command opens the mode controls inside the current chat");
        Layout(1440);
        Capture("pony-activity", 1440);
        Require(window.RunCommand("stop ponytail"), "Stop Ponytail is a local command without a model call");
        typeof(MainWindow).GetMethod("ShowPony", flags)!.Invoke(window, [false, true]);
        busy.Invoke(window, [false]);
        Require(((StackPanel)window.FindName("ProgressSteps")).Children.Count == 0 && toggle.IsChecked == false,
            "Task completion clears the live activity strip");
        feed.Children.Clear();
        var sample = "Review the strongest real estate videos for investors and wholesalers. Compare the opening hook, the questions viewers ask, and the evidence behind each claim. Build a useful shortlist with clear sources and a concrete angle for the next video.";
        var human = (TextBox)typeof(MainWindow).GetMethod("RenderEntry", flags)!.Invoke(window, [new Entry("You", sample, [])])!;
        var answer = (TextBox)typeof(MainWindow).GetMethod("RenderEntry", flags)!.Invoke(window, [new Entry("Ollama", sample + "\n\n" + sample, [])])!;
        foreach (var word in new[] { "hello", "please?", "ok", "Why is this not working" })
        {
            var shortBox = (TextBox)typeof(MainWindow).GetMethod("RenderEntry", flags)!.Invoke(window, [new Entry("You", word, [])])!;
            Layout(1320);
            var shown = shortBox.Tag is RichTextBox { Visibility: Visibility.Visible } richBox ? (FrameworkElement)richBox : shortBox;
            Require(shown.ActualHeight > 0 && shown.ActualHeight < MainWindow.ChatSize * 2.4, $"A short message stays on one line (\"{word}\", {shown.ActualWidth:0}x{shown.ActualHeight:0})");
        }
        // Choosing another folder updates this chat and its chip right away, every time (it used to keep the old folder).
        foreach (var name in new[] { "folder-one", "folder-two" })
        {
            var picked = Path.Combine(Path.GetTempPath(), "agentdeck-smoke-" + name);
            Directory.CreateDirectory(picked);
            window.SetChatFolder(picked);
            var chat = (Project?)typeof(MainWindow).GetField("project", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window);
            var chip = (Button)window.FindName("FolderChip");
            Require(chat?.Root == picked && chip.Content is StackPanel { Children: [TextBlock { Text: var label }, ..] } && label == "agentdeck-smoke-" + name,
                $"Choosing {name} switches the chat's folder and its chip");
        }
        var leftPane = (ColumnDefinition)window.FindName("ProjectsColumn");
        var rightPane = (ColumnDefinition)window.FindName("MonitorColumn");
        Layout(1920);
        var originalLeft = leftPane.Width;
        var originalRight = rightPane.Width;
        leftPane.Width = new GridLength(480);
        rightPane.Width = new GridLength(740);
        Layout(1920);
        Layout(960);
        Require(leftPane.ActualWidth + rightPane.ActualWidth <= 621, "Shrinking a wide sidebar and tool pane leaves the chat and splitters on screen");
        Layout(1920);
        Require(Math.Abs(leftPane.ActualWidth - 480) <= 1 && Math.Abs(rightPane.ActualWidth - 740) <= 1,
            "Expanding restores both chosen panel widths without reopening a tool");
        leftPane.Width = originalLeft;
        rightPane.Width = originalRight;
        Layout(1320);
        var answerBubble = (Border)((FrameworkElement)answer.Parent).Parent;
        double smallBubble = 0, smallScale = 0;
        foreach (var width in new[] { 960d, 1100d, 1320d, 1920d, 2560d, 3440d, 960d })
        {
            Layout(width);
            window.ShowTool("Files", false);
            Layout(width);
            var monitor = (FrameworkElement)window.FindName("MonitorPanel");
            Require(monitor.TranslatePoint(new Point(monitor.ActualWidth, 0), root).X <= width + 1, $"Opening Files keeps the workspace inside {width} DIP");
            foreach (var name in new[] { "RunButton", "ModeChip", "EffortChip", "FolderChip", "PackChip", "MoreChip" })
            {
                var control = (FrameworkElement)window.FindName(name);
                Require(control.TranslatePoint(new Point(control.ActualWidth, 0), root).X <= monitor.TranslatePoint(new Point(), root).X,
                    $"{name} stays in the chat column at {width} DIP");
            }
            var scale = (ScaleTransform)((FrameworkElement)window.FindName("ConversationContent")).LayoutTransform;
            if (smallBubble == 0) { smallBubble = answerBubble.MaxWidth; smallScale = scale.ScaleX; }
            if (width == 3440) Require(answerBubble.MaxWidth > smallBubble && scale.ScaleX > smallScale && ((TextBox)window.FindName("Prompt")).FontSize > MainWindow.ChatSize,
                "Maximizing grows both message widths and chat text, including existing replies");
            Require(answerBubble.TranslatePoint(new Point(answerBubble.ActualWidth, 0), root).X <= monitor.TranslatePoint(new Point(), root).X,
                $"Message bubbles reflow inside the chat at {width} DIP");
            Capture($"workspace-{width}", width);
        }
        Layout(960);
        Require(((FrameworkElement)window.FindName("CompactMenu")).Visibility == Visibility.Visible, "Narrow title bar keeps menus in one compact control");
        window.SaveConnectorLogin("composio", "https://connect.composio.dev/mcp", "Codex");
        var saved = store.Load<List<ConnectorState>>("connectors", []).Single(c => c.Id == "composio");
        Require(saved.On && saved.SignedIn && saved.OAuthProviders!.SequenceEqual(["Codex"]) && Connectors.CodexServers.Contains("composio") && !Connectors.ClaudeServers.Contains("composio"),
            "One successful OAuth login is persisted immediately and only reaches its authenticated provider");
        window.SaveConnectorLogin("composio", "https://connect.composio.dev/mcp", "Claude");
        Require(Connectors.ClaudeServers.Contains("composio") && store.Load<List<ConnectorState>>("connectors", []).Single(c => c.Id == "composio").OAuthProviders!.Length == 2,
            "Signing in the second provider preserves the first login");
        // AgentPhone signed in through the browser (no key) reaches agents like Orgo does, and still does after the connectors load again.
        window.SaveConnectorLogin("agentphone", "https://mcp.agentphone.ai/mcp", "Codex");
        typeof(MainWindow).GetMethod("LoadConnectors", flags)!.Invoke(window, []);
        Require(Connectors.CodexServers.Contains("agentphone") && store.Load<List<ConnectorState>>("connectors", []).Single(c => c.Id == "agentphone").SignedIn,
            "An AgentPhone browser sign-in persists and stays connected after the connectors reload");
        typeof(MainWindow).GetMethod("ShowConnectors", flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        Layout(960);
        var panel = (FrameworkElement)window.FindName("SettingsPanel");
        Require(panel.TranslatePoint(new Point(panel.ActualWidth, 0), root).X <= 961, "Connectors panel fits at minimum window width");
        var password = Descendants(panel).OfType<PasswordBox>().First();
        password.ApplyTemplate();
        Require(password.Background == Application.Current.FindResource("Control") && password.Template.FindName("PART_ContentHost", password) is ScrollViewer,
            "Connector keys use the dark theme and retain the native password content host");
        Capture("connectors-960", 960);
        Descendants(panel).OfType<Expander>().Single(x => Equals(x.Header, "Optional Local REST API plugin")).IsExpanded = true; // the REST plugin row is opt-in and starts closed
        Layout(960);
        var obsidianKey = Descendants(panel).OfType<PasswordBox>().Single(p => System.Windows.Automation.AutomationProperties.GetName(p) == "Local REST API key");
        var saveObsidian = Descendants(panel).OfType<Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Save and enable Obsidian");
        Require(!saveObsidian.IsEnabled, "Obsidian has its own Save and enable button under the key field");
        const string fixtureKey = "obsidian-fixture-key";
        var statusCache = "connector:obsidian:" + fixtureKey.GetHashCode();
        LiveCheck.Run(statusCache, () => Task.FromResult(new ConnStatus(ConnState.Connected, "Connected"))).GetAwaiter().GetResult();
        try
        {
            obsidianKey.Password = fixtureKey;
            Require(saveObsidian.IsEnabled, "Entering an Obsidian key enables the inline save");
            saveObsidian.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var savedRows = store.Load<List<ConnectorState>>("connectors", []);
            var obsidian = savedRows.Single(c => c.Id == "obsidian");
            Require(obsidian is { On: true, Secret: { } encrypted } && encrypted != fixtureKey && Connectors.Unprotect(encrypted) == fixtureKey,
                "Inline save encrypts and enables Obsidian");
            Require(savedRows.Single(c => c.Id == "agentphone").SignedIn && obsidianKey.Password.Length == 0 && panel.Visibility == Visibility.Visible,
                "Saving preserves other connectors, clears the key field and keeps the panel open");
            var row = (Panel)obsidianKey.Parent;
            var disconnectObsidian = Descendants(row).OfType<Button>().Single(b => b.Content as string == "Disconnect");
            disconnectObsidian.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(store.Load<List<ConnectorState>>("connectors", []).All(c => c.Id != "obsidian") &&
                Descendants(row).OfType<TextBlock>().All(t => t.Text != "Key saved and Obsidian enabled."),
                "Disconnect removes the saved key and clears the inline confirmation");
        }
        finally { LiveCheck.Forget(statusCache); }
        store.Save("connectors", new List<ConnectorState>());
        Connectors.Apply([]);
        window.Close();
    }

    private static void CheckGoalAndChat(string folder)
    {
        using var store = new DeckStore(Path.Combine(folder, "goal-chat.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, Mode: "Local-first", PermissionMode: "Full", AutoSkills: false));
        store.Save("notify", new NotifySettings(Sounds: false, Flash: false));
        var window = new MainWindow(store, folder);
        var root = (FrameworkElement)window.Content;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Require(!Descendants((DependencyObject)window.FindName("WelcomeGoal")).OfType<Button>().Any(), "A new chat opens straight to the message box, with no setup card");
        window.AskGoal(); // what /goal does
        var oneOff = Descendants((DependencyObject)window.FindName("WelcomeGoal")).OfType<Button>().Single(b => b.Content as string == "One-off task");
        oneOff.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        root.Measure(new Size(960, 680)); root.Arrange(new Rect(0, 0, 960, 680)); root.UpdateLayout();
        var goal = Descendants((DependencyObject)window.FindName("WelcomeGoal")).OfType<TextBox>().Single();
        goal.Text = "Find top real estate YouTube videos for content creation of my own";
        Require(goal.AcceptsReturn && goal.TextWrapping == TextWrapping.Wrap && ((ScrollViewer)window.FindName("WelcomeScroll")).ScrollableHeight >= 0, "End goal wraps long text inside a scrollable welcome area");
        using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters()))
            goal.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Require(window.Goal?.EndGoal == goal.Text && ((FrameworkElement)window.FindName("WelcomePanel")).Visibility == Visibility.Collapsed && ((StackPanel)window.FindName("WelcomeGoal")).Children.Count == 0,
            "Enter saves the end goal and dismisses the setup card and welcome overlay");
        typeof(MainWindow).GetMethod("RenderAll", flags)!.Invoke(window, null);
        Require(((FrameworkElement)window.FindName("WelcomePanel")).Visibility == Visibility.Collapsed && store.Load<List<Entry>>("entries:general", []).Any(e => e.Text.Contains(goal.Text)), "Saved goal stays in the conversation after rendering and reopening");
        Require(MainWindow.ChatMode("Full", null) == "Ask" && MainWindow.ChatMode("Full", folder) == "Full" && MainWindow.ChatMode("Build", folder) == "Build", "A folderless Full-mode chat can answer; coding modes keep worktree behavior with a folder");

        if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_CHAT") is { Length: > 0 } model)
        {
            var previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            typeof(MainWindow).GetField("roster", flags)!.SetValue(window, new Roster(false, false, [new LocalModel(model, ["completion", "tools"])]));
            var prompt = (TextBox)window.FindName("Prompt");
            var run = (Button)window.FindName("RunButton");
            prompt.Text = "Reply with exactly CHAT_STARTED. This is a chat input smoke check.";
            using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters()))
                prompt.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            // A second click during asynchronous preparation must be ignored.
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var frame = new System.Windows.Threading.DispatcherFrame();
            var start = DateTime.UtcNow;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) => { if (run.IsEnabled || DateTime.UtcNow - start > TimeSpan.FromSeconds(55)) frame.Continue = false; };
            timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame); timer.Stop();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            var entries = store.Load<List<Entry>>("entries:general", []);
            Require(run.IsEnabled && entries.Count(e => e.Author == "You") == 1 && entries.Any(e => e.Author.StartsWith("Ollama") && e.Text.Contains("CHAT_STARTED")),
                "LIVE: folderless Full-mode Send starts one local chat and displays its response");
        }
        window.Close();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    // Chat bubbles align by author; Settings opens as an in-window panel and Escape closes it.
    private static void CheckAgentsAndModels(DeckStore store, string folder)
    {
        var pc = new Hardware(32, 12, "Test GPU");
        using var tree = System.Text.Json.JsonDocument.Parse("""
            [{"path":"Qwen3-8B-Q8_0.gguf","size":8700000000},{"path":"Qwen3-8B-Q4_K_M.gguf","size":5000000000},{"path":"mmproj-F16.gguf","size":900000000},
             {"path":"big/Big-Q4_K_M-00001-of-00002.gguf","size":9000000000},{"path":"big/Big-Q4_K_M-00002-of-00002.gguf","size":9000000000},{"path":"q5_k_m/m-q5_k_m-00001-of-00002.gguf","size":3000000000},{"path":"m-q5_k_m.gguf","size":5900000000},{"path":"README.md","size":10}]
            """);
        var quants = MainWindow.Quants(tree.RootElement);
        Require(quants.Length == 3 && quants.Single(q => q.Tag == "Q4_K_M").Bytes == 5_000_000_000 && quants.Single(q => q.Tag == "Q5_K_M").Bytes == 5_900_000_000 && quants.All(q => q.Tag != "F16"),
            "GGUF quants are grouped by tag, split files add up, vision projectors are skipped");
        Require(MainWindow.BestQuant([new("Q8_0", 8_700_000_000), new("Q4_K_M", 5_000_000_000)], pc)!.Tag == "Q8_0"
            && MainWindow.Fit(8_700_000_000, pc) == "Runs on your GPU" && MainWindow.Fit(16_000_000_000, pc) == "Fits in RAM (slower, CPU)"
            && MainWindow.Fit(40_000_000_000, pc) == "Too big for this PC", "Model fit picks the best quant that runs on the GPU, then RAM, then too big");

        var md = Markdown.Render("Send the **Hugging Face model link** and `nvidia-smi`" + Environment.NewLine + "- **RAM** size", System.Windows.Media.Brushes.Black);
        var mdInlines = md.Blocks.OfType<System.Windows.Documents.Paragraph>().SelectMany(p => p.Inlines).ToArray();
        Require(mdInlines.OfType<System.Windows.Documents.Bold>().Count() == 2 && !new System.Windows.Documents.TextRange(md.ContentStart, md.ContentEnd).Text.Contains("**"),
            "Replies render **bold**, inline code and bullets instead of raw asterisks");
        var tableDoc = Markdown.Render("Before\n|Model|Score|\n|:---|---:|\n|**Local** [1]|9|\n|Other [2]|8|\nAfter",
            System.Windows.Media.Brushes.Black, sources: [("Local", new Uri("https://example.org")), ("Unsafe", new Uri("file:///C:/private"))],
            openSource: _ => { });
        var mdGrid = tableDoc.Blocks.OfType<System.Windows.Documents.Table>().Single();
        var tableText = new System.Windows.Documents.TextRange(tableDoc.ContentStart, tableDoc.ContentEnd).Text;
        var tableRuns = mdGrid.RowGroups[0].Rows.Cast<System.Windows.Documents.TableRow>().SelectMany(r => r.Cells.Cast<System.Windows.Documents.TableCell>())
            .SelectMany(c => c.Blocks.OfType<System.Windows.Documents.Paragraph>()).SelectMany(p => p.Inlines).ToArray();
        Require(mdGrid.Columns.Count == 2 && mdGrid.RowGroups[0].Rows.Count == 3 && !tableText.Contains('|')
            && !tableText.Contains("---") && tableText.Contains("After") && tableRuns.OfType<System.Windows.Documents.Bold>().Any()
            && tableRuns.OfType<System.Windows.Documents.Hyperlink>().Count() == 1,
            "Tables render aligned cells, emphasis and only safe clickable source references");
        var linksDoc = Markdown.Render("Submission [1] · Acceptance [2]", Brushes.Black, sources:
            [("Submission", new Uri("https://mail.google.com/mail/u/0/#all/one")), ("Acceptance", new Uri("https://mail.google.com/mail/u/0/#all/two"))], openSource: _ => { });
        var sourceItems = linksDoc.Blocks.OfType<System.Windows.Documents.Paragraph>().Single().Inlines.ToArray();
        Require(sourceItems.OfType<System.Windows.Documents.Hyperlink>().Count() == 2 && sourceItems.OfType<System.Windows.Documents.InlineUIContainer>().Count() == 2,
            "Gmail links have individual inline labels and logo marks");
        var compactDoc = Markdown.Render("Name | Value\n--- | ---\nA\\|B | `a|b`", System.Windows.Media.Brushes.Black);
        Require(compactDoc.Blocks.Single() is System.Windows.Documents.Table &&
            new System.Windows.Documents.TextRange(compactDoc.ContentStart, compactDoc.ContentEnd).Text.Contains("A|B"),
            "Tables without outer separators preserve literal pipes");
        if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_HF") is not null)
        {
            var live = MainWindow.SearchModels("coder", MainWindow.DetectHardware(), CancellationToken.None).GetAwaiter().GetResult();
            foreach (var pick in live.Take(6)) Console.WriteLine($"LIVE {pick.Fit} | {pick.Repo} | {pick.Quant?.Tag} {pick.Quant?.Bytes / 1073741824.0:0.0} GB");
            Require(live.Length > 0 && live[0].Quant is not null, "Live Hugging Face search returns sized models");
        }
        var felix = new AgentProfile("felix01", "Felix", "Claude Opus", "qwen3.5:9b", "Full-stack coding agent");
        store.Save("agents", new List<AgentProfile> { felix });
        store.Save("active-agent", "Felix");
        store.Save("settings", new Settings(ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true));
        Directory.CreateDirectory(Path.Combine(folder, "agents", "felix01"));
        File.WriteAllText(Path.Combine(folder, "agents", "felix01", "SOUL.md"), "Ship small changes.");
        File.WriteAllText(Path.Combine(folder, "agents", "felix01", "MEMORY.md"), "# Memory\n");
        var window = new MainWindow(store, folder);
        typeof(MainWindow).GetField("roster", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(window, new Roster(true, true, [new LocalModel("qwen3.5:9b", ["completion", "tools"])]));
        var rows = ((StackPanel)window.FindName("AgentProfiles")).Children.OfType<Button>().ToArray();
        Require(rows.Length == 1 && window.ActiveAgent?.Id == felix.Id && window.ActiveAgent.Thinker == felix.Thinker && ((ComboBox)window.FindName("AgentPick")).Items.Cast<string>().Take(3).SequenceEqual(new[] { MainWindow.SmartRouting, "Felix", "Auto" }),
            "Agents list shows Felix with an avatar row, and the composer picker offers smart routing or Felix");
        var delegated = false;
        var route = window.AgentRoute(felix, false, ref delegated);
        Require(route.Agent == Agent.Claude && route.Model?.Name == "qwen3.5:9b" && delegated && MainWindow.ClaudeModel(felix) == "opus",
            "Felix thinks with Claude Opus and hands work to his Qwen worker");
        var solo = felix with { Thinker = "Ollama · qwen3.5:9b", Worker = null };
        delegated = true;
        Require(window.AgentRoute(solo, false, ref delegated) is (Agent.Ollama, { Name: "qwen3.5:9b" }) && !delegated, "A single local model agent runs on its own");
        Require(window.AgentPrelude(felix).Contains("You are Felix") && window.AgentPrelude(felix).Contains("Ship small changes"), "The agent's soul and memory open every chat");
        var lib = window.Library;
        Directory.CreateDirectory(Path.Combine(lib, "wiki"));
        Require(window.MainContext().Contains("Never load the full wiki/index.md") && window.MainContext().Contains("no Obsidian API key"),
            "Local vault instructions search first without requiring a plugin");
        using (var localSession = new WorkspaceSession { Needs = TaskNeeds.Analyze("search my vault", null, false), Invoke = (_, _, _) => throw new InvalidOperationException() })
        {
            var method = typeof(MainWindow).GetMethod("KeyRequestToolAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var skipped = (Task<string>)method.Invoke(window, [new System.Text.Json.Nodes.JsonObject { ["name"] = "OBSIDIAN_API_KEY" }, localSession, CancellationToken.None])!;
            Require(skipped.IsCompletedSuccessfully && skipped.Result.Contains("require no key"), "A model requesting an Obsidian key gets local guidance without a prompt");
        }
        File.WriteAllText(Path.Combine(lib, "MAIN.md"), "Always use wrangler for Cloudflare.");
        Directory.CreateDirectory(Path.Combine(lib, "clozr"));
        File.WriteAllText(Path.Combine(lib, "clozr", "deploy.md"), "Clozr deploys from main.");
        File.WriteAllText(Path.Combine(folder, "agents", "felix01", "STYLE.md"), "Terse replies.");
        var reader = felix with { Files = [Path.Combine("clozr", "deploy.md"), Path.Combine("..", "secret.md")] };
        var knowledge = window.AgentPrelude(reader);
        Require(window.MainContext().Contains("wrangler") && window.LibraryFiles().Contains(Path.Combine("clozr", "deploy.md"))
            && knowledge.Contains("Clozr deploys from main") && knowledge.Contains("Terse replies"),
            "MAIN.md reaches every run; agents read their attached library files and extra notes in their folder");
        for (var i = 0; i < 65; i++) window.Learn($"ok\n```field-guide\n- lesson {i}\n```");
        var guide = File.ReadAllLines(Path.Combine(window.Library, "FIELD_GUIDE.md"));
        Require(guide.Length == 61 && guide[0] == "# Field guide" && guide[^1] == "- lesson 64" && window.MainContext().Contains("- lesson 64") && !window.MainContext().Contains("- lesson 4\n"),
            "Agents add lessons to a shared FIELD_GUIDE.md capped at 60 lines, and every run reads it");
        Connectors.Apply([new ConnectorState("agentmail", true, Connectors.Protect("am_test_key")), new ConnectorState("agentphone", false, Connectors.Protect("ap_x"))]);
        Require(Environment.GetEnvironmentVariable("AGENTDECK_MCP_AGENTMAIL_0") == "am_test_key" && !BrowserTool.CodexConfig.Contains("am_test_key")
            && BrowserTool.CodexConfig.Contains("agentmail = { url = \"https://mcp.agentmail.to/mcp\", env_http_headers = { \"x-api-key\" = \"AGENTDECK_MCP_AGENTMAIL_0\" }")
            && BrowserTool.ClaudeConfig.Contains("\"agentmail\":{\"type\":\"http\"") && BrowserTool.ClaudeConfig.Contains("${AGENTDECK_MCP_AGENTMAIL_0}")
            && BrowserTool.ClaudeAllowed.Contains("mcp__agentmail") && !BrowserTool.ClaudeAllowed.Contains("agentphone") && System.Text.Json.JsonDocument.Parse(BrowserTool.ClaudeConfig) is not null,
            "Turned-on connectors reach Codex and Claude as MCP servers, with keys only in environment variables");
        Connectors.Apply([]);
        delegated = false;
        Require(window.AgentRoute(felix with { Thinker = "Hermes", Worker = null }, false, ref delegated).Agent == Agent.Hermes
            && window.AgentRoute(felix with { Thinker = "Factory droid", Worker = null }, false, ref delegated).Agent == Agent.Droid
            && window.ModelChoices().Contains("Hermes") && window.ModelChoices().Contains("Factory droid"),
            "Hermes and Factory droid can be an agent's thinker or picked under the chat");
        window.SwarmPost("swarm-test", "You", "task", "Pick a name");
        window.SwarmPost("swarm-test", "Felix", "result", "Call it Deck");
        Require(window.SwarmThread("swarm-test").Count == 2 && window.SwarmContext("swarm-test", "Nova").Contains("[result] Felix: Call it Deck"),
            "Swarm chat keeps a per-project thread that the next agent reads");
        File.Delete(window.SwarmFile("swarm-test"));
        Require(window.NoAgentReason().StartsWith("No agent") && window.NoAgentReason().Contains("Settings"), "With no agent available the composer says which providers are out and why");
        Require(window.FindName("VersionText") is null && MainWindow.BuildLabel.StartsWith("v0.") && MainWindow.BuildLabel.Contains(" · ")
            && File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Settings.cs")).Contains("$\"{BuildLabel}, update notices"), "The version and build live in Settings, Updates, not the top bar");
        window.RemoteOwner = "you@example.com";
        Require(MainWindow.TailscaleSelf("""{"Self":{"DNSName":"pc.tail1.ts.net.","UserID":42},"User":{"42":{"LoginName":"you@example.com"},"7":{"LoginName":"guest@example.com"}}}""") == ("https://pc.tail1.ts.net/", "you@example.com")
            && !MainWindow.RemoteAllowed("you@example.com", null) && MainWindow.RemoteAllowed(" YOU@example.com", "you@example.com"), "Phone access knows the signed-in Tailscale account and refuses everyone until it does");
        window.StartRemote();
        using (var http = new System.Net.Http.HttpClient())
        {
            var blocked = http.GetAsync($"http://127.0.0.1:{MainWindow.RemotePort}/thread").GetAwaiter().GetResult().StatusCode;
            using var asked = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"http://127.0.0.1:{MainWindow.RemotePort}/");
            asked.Headers.Add("Tailscale-User-Login", "you@example.com");
            using var forged = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"http://127.0.0.1:{MainWindow.RemotePort}/");
            forged.Headers.Add("Tailscale-User-Login", "you@example.com");
            Require(http.Send(forged).StatusCode == System.Net.HttpStatusCode.Forbidden, "Phone access refuses a local program that types the Tailscale header itself");
            window.RemotePeerTrusted = (_, _) => true; // stand in for the Tailscale service, which the test cannot be
            using var stranger = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"http://127.0.0.1:{MainWindow.RemotePort}/thread");
            stranger.Headers.Add("Tailscale-User-Login", "guest@example.com");
            Require(http.Send(stranger).StatusCode == System.Net.HttpStatusCode.Forbidden, "Phone access refuses other people on the tailnet");
            var page = http.Send(asked);
            Require(blocked == System.Net.HttpStatusCode.Forbidden && page.IsSuccessStatusCode && page.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("AgentDeck"),
                "Phone access page answers only requests that come through Tailscale serve");
        }
        window.StopRemote();
        if (File.Exists(MainWindow.VoiceModel) && Environment.GetEnvironmentVariable("AGENTDECK_VOICE_WAV") is { } wav && File.Exists(wav))
        {
            var heardText = MainWindow.Transcribe(File.ReadAllBytes(wav)[44..]).GetAwaiter().GetResult();
            Require(heardText.Contains("terminal", StringComparison.OrdinalIgnoreCase), $"Push-to-talk transcribes speech on this PC ({heardText})");
        }
        var handed = Path.Combine(Path.GetTempPath(), "agentdeck-handoff.mp3");
        File.WriteAllBytes(handed, new byte[2048]);
        Require(MainWindow.HandedFiles($"Done. Saved to {handed}.\nAlso C:\\nope\\missing.wav") is [var only] && only == handed
            && window.FileCard(handed) is Border,
            "Files an agent writes out by full path become cards with Open and Show in folder");
        File.Delete(handed);
        Require(AgentActivity.Summary([new(ActivityKind.Connector, "agentmail", DateTimeOffset.Now), new(ActivityKind.Command, "dir", DateTimeOffset.Now),
            new(ActivityKind.Command, "git status", DateTimeOffset.Now)]) == "Used AgentMail, ran 2 commands",
            "The chat says which connectors and commands an agent used");
        window.Remember(felix, "Done.\n```memory\n- Trevor deploys with wrangler\n```");
        Require(File.ReadAllText(Path.Combine(folder, "agents", "felix01", "MEMORY.md")).Contains("Trevor deploys with wrangler"), "Agents save new memory lines to MEMORY.md");
        window.Remember(felix, "```memory\nTrevor deploys with wrangler\n```");
        Require(File.ReadAllText(Path.Combine(folder, "agents", "felix01", "MEMORY.md")).Split("Trevor deploys with wrangler").Length == 2, "A fact already saved is not saved again");
        var picker = (ComboBox)window.FindName("AgentPick");
        typeof(MainWindow).GetField("settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(window, new Settings(ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, SwitchAtPercent: 80));
        // This PC's real Claude usage must not decide the result: on a day it is past the slider the "not paused" half failed and hid every check after it.
        var realLimits = ClaudeClient.Limits.ToArray();
        ClaudeClient.Limits.Clear();
        ClaudeClient.Limits["test"] = new LimitWindow("5h", 85, null);
        var over = window.Effective();
        ClaudeClient.Limits.TryRemove("test", out _);
        Require(over.ClaudePaused && !window.Effective().ClaudePaused && window.ModelChoices().Contains("Ollama · qwen3.5:9b"),
            "Claude drops out of routing once its plan usage passes the slider limit, and every installed model is pickable");
        foreach (var (key, value) in realLimits) ClaudeClient.Limits[key] = value;
        window.GetType().GetMethod("RefreshAgents", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [null]);
        picker.SelectedItem = "Ollama · qwen3.5:9b";
        var single = window.ActiveAgent;
        delegated = true;
        Require(single is { Thinker: "Ollama · qwen3.5:9b" } && window.AgentRoute(single, false, ref delegated).Agent == Agent.Ollama,
            "Picking a model under the chat runs that model on its own");
        ((ComboBox)window.FindName("AgentPick")).SelectedItem = MainWindow.SmartRouting;
        Require(window.ActiveAgent is null && store.Load("active-agent", "") == MainWindow.SmartRouting, "Smart routing switches agents off");
        window.EditAgent(felix);
        Require(((TextBlock)window.FindName("SettingsTitle")).Text == "Edit Felix" && ((StackPanel)window.FindName("SettingsBody")).Children.OfType<Border>().Count() == 1
            && ((StackPanel)window.FindName("SettingsBody")).Children.OfType<Expander>().Single() is { IsExpanded: true, Content: StackPanel folded } && folded.Children.OfType<Border>().Count() == 10
            && folded.Children.OfType<TextBlock>().Select(t => t.Text).ToHashSet().SetEquals(
                ["Models", "Approvals", "Import", "Connections", "GitHub repository", "Soul (SOUL.md)", "Memory (MEMORY.md)", "Custom workflow", "Skills", "Library files"]),
            "Agent editor includes approvals, Markdown import, per-agent connections and a GitHub repository alongside its existing sections");
        window.Close();
        store.Save("agents", new List<AgentProfile>());
        store.Save("active-agent", MainWindow.SmartRouting);
    }

    private static void CheckChatAndSettings(DeckStore store, string folder)
    {
        store.Save("entries:general", new List<Entry> { new("You", "Get me a md file to fix the bug", []),
            new("Codex · Answer", "I can't verify live conditions for San Antonio right now. [See the current temperature and today's forecast from the National Weather Service.](https://forecast.weather.gov/MapClick.php?lat=29.4241&lon=-98.4936) Background: https://www.weather.gov/ewx/.",
                [new("CODEX_GEMINI_FLEX_FIX.md", "C:\\x\\CODEX_GEMINI_FLEX_FIX.md", 19_000, 0, 0)]),
            new("Ollama · Delegated worker", "<think>Check the field name first.</think>Here is the fix:\n```cs\nvar tier = \"flex\";\n```", []),
            new("Codex · Answer", "Two ways to do this.\n```question\n{\"question\": \"Which deploy target?\", \"options\": [\"Cloudflare Workers\", \"Local only\", \"Skip deploy\"], \"multi\": false}\n```", []),
            new("Codex · Answer", "Working through it.\n```tasks\n[{\"text\": \"Check why AgentDeck is down\", \"status\": \"done\"}, {\"text\": \"Add admin command cards\", \"status\": \"active\"}, {\"text\": \"Smoke test, commit, relaunch\", \"status\": \"pending\"}]\n```\nRun this:\n```powershell-admin\nGet-Service W32Time | Restart-Service\n```", []) });
        var window = new MainWindow(store, folder);
        var rows = ((StackPanel)window.FindName("Conversation")).Children.Cast<FrameworkElement>().ToArray();
        var reply = (StackPanel)((Border)((StackPanel)((StackPanel)rows[1]).Children[1]).Children[0]).Child;
        var replyText = ((TextBox)reply.Children[0]).Text;
        Require(!replyText.Contains("https://") && replyText.Contains("National Weather Service. [1]") && replyText.Contains("weather.gov [2]")
            && ((StackPanel)Details(reply).Single(x => (string?)x.Tag == "sources").Child).Children.Count == 2, "Links become numbered citations with a Sources list");
        var worker = (StackPanel)((Border)((StackPanel)((StackPanel)rows[2]).Children[1]).Children[0]).Child;
        Require(((TextBox)worker.Children[0]).Text == "Here is the fix:\n[code 1]"
            && Details(worker).Select(x => (string)x.Tag).SequenceEqual(["thinking"]) && Details(worker).All(x => x.Visibility == Visibility.Collapsed)
            && ((System.Windows.Controls.RichTextBox)((TextBox)worker.Children[0]).Tag).Document.Blocks.OfType<System.Windows.Documents.BlockUIContainer>().Count() == 1,
            "Thinking sits in a collapsed section; code shows in place as a box with a Copy button");
        var asking = (StackPanel)((Border)((StackPanel)((StackPanel)rows[3]).Children[1]).Children[0]).Child;
        var questionCard = asking.Children.OfType<Border>().Single(x => (string?)x.Tag == "question");
        Require(((TextBox)asking.Children[0]).Text == "Two ways to do this." && ((StackPanel)questionCard.Child).Children.OfType<Button>().Count() == 3
            && ((StackPanel)questionCard.Child).Children.OfType<CheckBox>().Any(), "Agent questions render as a card with options, own answer and fresh context");
        if (Environment.GetEnvironmentVariable("AGENTDECK_USAGE_PNG") is { Length: > 0 } questionPng)
        {
            var bubble = (FrameworkElement)((StackPanel)rows[3]).Children[1];
            bubble.Measure(new Size(620, double.PositiveInfinity));
            bubble.Arrange(new Rect(bubble.DesiredSize));
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)bubble.ActualWidth * 2, (int)bubble.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen())
                dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(bubble.RenderSize));
            shot.Render(backdrop);
            shot.Render(bubble);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
            using var file = File.Create(Path.ChangeExtension(questionPng, ".question.png"));
            encoder.Save(file);
        }
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var build = typeof(MainWindow).GetMethod("BuildContext", flags)!;
        var withHistory = (string)build.Invoke(window, ["Next step", new List<Attachment>(), 26000])!;
        typeof(MainWindow).GetField("freshContext", flags)!.SetValue(window, true);
        var fresh = (string)build.Invoke(window, ["Next step", new List<Attachment>(), 26000])!;
        Require(withHistory.Contains("Two ways to do this") && !fresh.Contains("Two ways to do this") && fresh.Contains("```question"),
            "Fresh context drops chat history; every agent is told how to ask");
        var steps = (StackPanel)((Border)((StackPanel)((StackPanel)rows[4]).Children[1]).Children[0]).Child;
        Require(!((TextBox)steps.Children[0]).Text.Contains("admin command") && !((TextBox)steps.Children[0]).Text.Contains("```")
            && ((StackPanel)steps.Children.OfType<Border>().Single(x => (string?)x.Tag == "tasks").Child).Children.Count == 4 // "Suggested steps" heading plus three steps (b134015)
            && steps.Children.OfType<Border>().Any(x => (string?)x.Tag == "admin") && fresh.Contains("```powershell-admin"),
            "Task checklists and admin command cards render; agents are told the admin format");
        var adminDir = Path.Combine(folder, "admin-check");
        Directory.CreateDirectory(adminDir);
        File.WriteAllText(Path.Combine(adminDir, "t.ps1"), "Write-Output 'hello from admin'; exit 3");
        using (var shell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
            AdminShell.Arguments(Path.Combine(adminDir, "t.ps1"), Path.Combine(adminDir, "t.log"))) { UseShellExecute = false, CreateNoWindow = true })!)
        {
            shell.WaitForExit(30_000);
            Require(shell.ExitCode == 3 && File.ReadAllText(Path.Combine(adminDir, "t.log")).Contains("hello from admin"), "Admin wrapper captures output and exit code");
        }
        window.ShowTool("Files", false);
        var host = (Grid)window.FindName("ToolHost");
        Require(((FrameworkElement)window.FindName("ActivityView")).Visibility == Visibility.Collapsed && host.Children.Count == 2
            && ((System.Windows.Controls.ColumnDefinition)window.FindName("MonitorColumn")).Width.Value >= 520, "Files tab opens a wider workspace panel and hides Activity");
        window.ShowTool("Terminal", false);
        // The pseudo console only attaches a child when the host has no console of its own (the desktop app). This console test host cannot show
        // command output, so it checks that a shell session starts; the typed-command path was checked in the running app.
        window.RunTerminal("Write-Output ('agent' + 'deck')");
        Require(window.TerminalText.Contains("PowerShell in"), "Terminal tab starts a pseudo-console shell session");
        // Built-in browser: leaving the tab, hiding the workspace or switching tools must never throw the browser (and its page) away.
        // A console test host cannot start WebView2 (no shown window), so this checks the control is created once and kept.
        window.ShowTool("Browser", false);
        var web = window.BrowserWeb;
        Require(web is not null, "Browser tab creates its WebView2 control on first open");
        window.ShowTool("Files", false);
        window.ToggleMonitor(window, new RoutedEventArgs());
        window.ToggleMonitor(window, new RoutedEventArgs());
        window.ShowTool("Browser", false);
        Require(ReferenceEquals(window.BrowserWeb, web) && web!.Visibility == Visibility.Visible, "Browser control is kept across tab switches and hiding the workspace");
        // Title bar: File, Edit, View and Help sit in the right-hand cluster with Alt access keys; only the logo and name stay left.
        var cluster = (StackPanel)((FrameworkElement)window.FindName("CompactMenu")).Parent;
        var names = cluster.Children.OfType<Button>().Select(b => System.Windows.Automation.AutomationProperties.GetName(b)).ToArray();
        Require(DockPanel.GetDock(cluster) == Dock.Right && names.Contains("Menu") && names.Contains("Projects") && names.Contains("Monitor") && names.Contains("Skills"),
            "Menu, Projects, Monitor and Skills sit as icon buttons in the slim header");
        // Who sent it and when: my messages carry my name and the time above them; a teammate's land on the left with their name.
        var at = new DateTimeOffset(2026, 12, 9, 8, 32, 0, TimeSpan.Zero).ToLocalTime();
        Require(MainWindow.Header(new Entry("You", "hi", [], at, Sender: "Trevor Rice")).EndsWith("Trevor Rice · Dec 9, " + at.ToString("h:mm tt")) || at.Date == DateTime.Today, "Message header reads name and time");
        var samBubble = Appearance.ParticipantBubble("Sam");
        Require(samBubble == Appearance.ParticipantBubble("sam") && samBubble != Appearance.ParticipantBubble("Jordan") &&
            Appearance.ReadableOn(samBubble) == System.Windows.Media.Brushes.White, "Shared chat colors are stable by participant with readable text");
        Require(MainWindow.MentionHandle("sam-dev") == "@sam-dev" && MainWindow.MentionHandle("Agent") is null &&
            MainWindow.MentionHandle("sam\n@agent") is null && MainWindow.MentionHandle(null) is null,
            "Participant mentions cannot insert agent commands or extra lines");
        var theme = (System.Windows.Media.SolidColorBrush)Application.Current.Resources["Canvas"];
        var before = theme.Color;
        var held = new TextBlock { Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Text"] }; // the way code-built views take a theme brush
        var holder = (StackPanel)window.FindName("SettingsBody");
        holder.Children.Add(held);
        Appearance.Apply(window, "Light", null);
        Require(held.Foreground == Application.Current.Resources["Text"], "A theme change repaints brushes that code already set");
        holder.Children.Remove(held);
        Appearance.Apply(window, "Claude", null, held);
        Require(held.Foreground == Application.Current.Resources["Text"], "A theme change also repaints a running chat's cards while another chat is open");
        Appearance.Apply(window, "Light", null);
        Require(new[] { typeof(TabControl), typeof(TabItem), typeof(DataGrid), typeof(DataGridColumnHeader), typeof(ToolTip), typeof(Expander), typeof(Slider) }
            .All(type => Application.Current.TryFindResource(type) is Style), "Tabs, grids, tooltips, expanders and sliders take the theme");
        Require(MainWindow.VisualPage(new("svg", "<svg/>")).Contains("fill:currentColor"), "An SVG with no colors of its own draws in the text color");
        Appearance.Apply(window, "Claude", null);
        Require(((System.Windows.Media.SolidColorBrush)Application.Current.Resources["Canvas"]).Color != before && ((System.Windows.Media.SolidColorBrush)Application.Current.Resources["Mint"]).Color.ToString() == "#FFD97757", "Claude theme repaints the window colors live");
        Appearance.Apply(window, "AgentDeck", null);
        Require(Appearance.Parse("#2F6FEB") is not null && Appearance.Parse("nonsense") is null && Appearance.ReadableOn(System.Windows.Media.Colors.White) == System.Windows.Media.Brushes.Black, "Bubble colors parse and pick readable text");
        // Composer chips and usage ring replace the big dropdown row; commands agents run show as collapsible rows.
        var agentChip = (Button)window.FindName("AgentChip");
        Require(((TextBlock)((StackPanel)agentChip.Content).Children[0]).Text == "Smart routing" && ((Button)window.FindName("ModeChip")).Content is StackPanel
            && ((FrameworkElement)window.FindName("LegacyControls")).Visibility == Visibility.Collapsed, "Composer shows agent and mode as compact chips instead of dropdown boxes");
        window.UpdateRing(50);
        Require(((FrameworkElement)window.FindName("UsageArc")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("UsageRing")).ToolTip is string ring && ring.Contains("50%"), "Usage ring in the composer shows the tightest limit");
        var usageFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(MainWindow).GetField("codexUsage", usageFlags)!.SetValue(window, ((string, LimitWindow[], DateTimeOffset)?)("Plus", new[] { new LimitWindow("5-hour limit", 42, DateTimeOffset.Now.AddHours(2)), new LimitWindow("Weekly limit", 71, DateTimeOffset.Now.AddDays(3)) }, DateTimeOffset.Now));
        var usageRing = (Button)window.FindName("UsageRing");
        typeof(MainWindow).GetMethod("ToggleUsage", usageFlags)!.Invoke(window, [usageRing, new RoutedEventArgs()]);
        var usagePopup = (System.Windows.Controls.Primitives.Popup)window.FindName("UsagePopup");
        static IEnumerable<object> Logical(object node) => node is DependencyObject d ? LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(c => Logical(c).Prepend(c)) : [];
        var usageText = string.Join("|", Logical(window.FindName("UsageRows")).OfType<TextBlock>().Select(t => t.Text));
        // An unshown test window cannot open a popup (WPF keeps IsOpen false), so check where it anchors and what it shows.
        Require(usagePopup.PlacementTarget == usageRing && usageText.Contains("5-hour limit") && usageText.Contains("42%") && usageText.Contains("Weekly limit") && usageText.Contains("71%"),
            "Clicking the usage ring opens the limits window with 5-hour and weekly bars and percentages");
        usagePopup.IsOpen = false;
        var conversation = (StackPanel)window.FindName("Conversation");
        var rowsBefore = conversation.Children.Count;
        window.ShowActivity(new ActivityItem("c1", "git log -4 --oneline", null, null, false));
        window.ShowActivity(new ActivityItem("c1", "git log -4 --oneline", "abc123 fix", 0, true));
        var activity = (StackPanel)conversation.Children[^1];
        var title = (DockPanel)activity.Children[0];
        var output = (TextBox)((StackPanel)((Border)activity.Children[1]).Child).Children[1];
        Require(conversation.Children.Count == rowsBefore + 1 && title.Children.OfType<TextBlock>().First().Text == "Reviewing commit history · Done" && ((Border)activity.Children[1]).Visibility == Visibility.Collapsed
            && output.Text.Contains("$ git log -4 --oneline") && output.Text.Contains("abc123 fix"), "Command activity is one collapsed row that opens to the shell output");
        // A console test host gives ConPTY no pseudo-console, so the agent run is only checked when the shell is live.
        if (window.TerminalText.Contains("PS "))
        {
            var agentRun = window.RunTerminalForAgent("Write-Output (6 * 7)", TimeSpan.FromSeconds(20));
            Require(agentRun.Wait(25_000) && agentRun.Result.Trim() == "42", "Agents run terminal commands and get only that command's output: " + (agentRun.IsCompleted ? agentRun.Result : "timeout"));
            var commented = window.RunTerminalForAgent("Write-Output (6 * 7) # note", TimeSpan.FromSeconds(20));
            Require(commented.Wait(25_000) && commented.Result.Trim() == "42", "A command ending in a comment still finishes");
        }
        Require(BrowserTool.CodexConfig.Contains("agentdeck = { command") && BrowserTool.CodexConfig.Contains("--mcp") && BrowserTool.ClaudeConfig.Contains("\"agentdeck\"")
            && BrowserTool.ClaudeAllowed.StartsWith("mcp__agentdeck"), "Codex and Claude get AgentDeck's terminal and browser tools");
        window.ShowTool("Activity", false);
        Require(rows[0].HorizontalAlignment == HorizontalAlignment.Right && rows[1].HorizontalAlignment == HorizontalAlignment.Left, "Your messages sit right, agent replies left");
        var strip = (StackPanel)((StackPanel)((StackPanel)rows[1]).Children[1]).Children[1];
        Require(strip.Opacity == 0 && strip.Children.OfType<StackPanel>().Sum(b => b.Children.OfType<Button>().Count()) == 5,
            "Beside each agent reply, one hidden strip holds copy and reply plus run again, pin and read aloud (one copy, not two)");
        Require(((StackPanel)((StackPanel)rows[0]).Children[1]).Children[1] is StackPanel { Opacity: 0 } && System.Windows.Controls.ToolTipService.GetToolTip(((StackPanel)((StackPanel)rows[1]).Children[1]).Children[0]) is null or string,
            "Your own messages get the same strip under the bubble, and a bubble hover shows when it was sent");
        Require(MainWindow.Ago(DateTimeOffset.Now) == "Just now" && MainWindow.Ago(DateTimeOffset.Now.AddMinutes(-5)) == "5 min ago", "Reply timestamp reads Just now, then minutes");
        var edit = window.GetType().GetMethod("EditSettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var settingsBody = (StackPanel)window.FindName("SettingsBody");
        edit.Invoke(window, [null]);
        var panel = (FrameworkElement)window.FindName("SettingsPanel");
        var categories = (StackPanel)settingsBody.Children[0];
        Require(panel.Visibility == Visibility.Visible && categories.Children.OfType<Button>().Count(b => b.Content is DockPanel) == 18
            && categories.Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual(["Agents and models", "Routing", "Connections", "Privacy and control", "Jarvis and HUD", "You and this PC"]),
            "Settings opens to six groups: fourteen pages and four connection rows");
        // Deep links: the moon, usage window, effort chip and Jarvis menus open their page directly.
        string Shown() => ((TextBlock)((StackPanel)((Button)settingsBody.Children.OfType<StackPanel>().Single(p => p.Visibility == Visibility.Visible).Children[0]).Content).Children[1]).Text;
        var linked = new[] { "Going Dark", "Providers", "Routing", "Jarvis", "Devices and sharing", "Keys and logins" }.Select(page => { edit.Invoke(window, [page]); return Shown() == page; }).ToArray();
        Require(linked.All(ok => ok), "Settings opens straight to a page by its title");
        {
            // With no OpenRouter key, Providers says so on a pill and offers Sign in; Disconnect only shows once a key is saved.
            var envKey = Environment.GetEnvironmentVariable(OpenRouter.KeyName);
            Environment.SetEnvironmentVariable(OpenRouter.KeyName, null);
            try
            {
                edit.Invoke(window, ["Providers"]);
                var pill = Logical(settingsBody).OfType<Border>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("OpenRouter:", StringComparison.Ordinal));
                var buttons = ((WrapPanel)((StackPanel)((StackPanel)pill.Parent).Parent).Children[1]).Children.OfType<Button>().ToList();
                Require(Vault.Key(OpenRouter.KeyName) is null && System.Windows.Automation.AutomationProperties.GetName(pill) == "OpenRouter: not connected" && ((TextBlock)pill.Child).Text == "Not connected"
                    && Equals(buttons[0].Content, "Sign in") && buttons[1] is { Content: "Disconnect", Visibility: Visibility.Collapsed },
                    $"Providers shows OpenRouter: not connected with a Sign in button when no key is saved (key {(Vault.Key(OpenRouter.KeyName) is null ? "none" : "set")}, pill {System.Windows.Automation.AutomationProperties.GetName(pill)}, buttons {string.Join("/", buttons.Select(b => $"{b.Content}:{b.Visibility}"))})");
            }
            finally { Environment.SetEnvironmentVariable(OpenRouter.KeyName, envKey); }
        }
        // Going Dark is one switch: its page button flips it at once and Save never writes it back (it used to undo a moon click).
        var settingsField = typeof(MainWindow).GetField("settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var beforeDark = (Settings)settingsField.GetValue(window)!;
        settingsField.SetValue(window, beforeDark with { GoingDark = false, GoingDarkTor = false }); // no Tor download in a test
        edit.Invoke(window, ["Going Dark"]);
        Descendants(settingsBody).OfType<Button>().First(b => Equals(b.Content, "Turn on Going Dark")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // Save refreshes provider health asynchronously: give it the UI context so its continuation never lands on a pool thread.
        var saveContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        window.GetType().GetMethod("SaveSettingsClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [window, new RoutedEventArgs()]);
        SynchronizationContext.SetSynchronizationContext(saveContext);
        Require(((Settings)settingsField.GetValue(window)!).GoingDark && store.Load("settings", new Settings()).GoingDark, "Saving Settings keeps a Going Dark switch made on its page");
        window.GetType().GetMethod("ToggleGoingDark", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [window, new RoutedEventArgs()]);
        settingsField.SetValue(window, (Settings)settingsField.GetValue(window)! with { GoingDarkTor = beforeDark.GoingDarkTor });
        store.Save("settings", (Settings)settingsField.GetValue(window)!);
        edit.Invoke(window, [null]);
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(1320, 820));
        root.Arrange(new Rect(0, 0, 1320, 820));
        root.UpdateLayout();
        window.GetType().GetMethod("SetBusy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [true]);
        ((TextBlock)window.FindName("ThinkingLabel")).Text = "Running a command";
        ((TextBlock)window.FindName("ThinkingTime")).Text = "19s";
        root.UpdateLayout();
        Require(((FrameworkElement)window.FindName("ThinkingRow")).Visibility == Visibility.Visible, "Thinking indicator shows while an agent works");
        var projectsList = (ListBox)window.FindName("ProjectsList");
        Require(projectsList.IsEnabled, "Chat list stays usable during a normal run (parallel sessions)");
        projectsList.IsEnabled = false; // Build, Plan, Swarm and Orchestrate still lock it
        root.UpdateLayout();
        Require(!projectsList.IsEnabled && System.Windows.Media.VisualTreeHelper.GetChild(projectsList, 0) is Border { Background: SolidColorBrush { Color: var listColor } }
            && (listColor.A == 0 || listColor == ((SolidColorBrush)Application.Current.FindResource("Panel")).Color), "Projects list keeps its dark surface (or shows the sidebar through) while a run is busy");
        Require(panel.ActualWidth <= 420 && panel.ActualHeight > 600, "Settings panel docks to the right edge");
        if (Environment.GetEnvironmentVariable("AGENTDECK_USAGE_PNG") is { Length: > 0 } png)
        {
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1320, 820, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.ChangeExtension(png, ".window.png"));
            encoder.Save(file);
        }
        using (var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters()))
            panel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
        Require(panel.Visibility == Visibility.Collapsed, "Escape closes the settings panel");
        ((List<Attachment>)typeof(MainWindow).GetField("draft", flags)!.GetValue(window)!).Add(new("Screenshot 2026-12-06 173645.png", "C:/x/s.png", 90_000, 1027, 725));
        typeof(MainWindow).GetMethod("RefreshDraft", flags)!.Invoke(window, null);
        Require(((WrapPanel)window.FindName("DraftAttachments")).Children[0] is Grid { Children.Count: 2 }, "Remove badge sits on the attachment card");
        ((FrameworkElement)window.FindName("DropOverlay")).Visibility = Visibility.Visible;
        if (Environment.GetEnvironmentVariable("AGENTDECK_USAGE_PNG") is { Length: > 0 } dropPng)
        {
            root.Measure(new Size(1320, 820));
            root.Arrange(new Rect(0, 0, 1320, 820));
            root.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1320, 820, 96, 96, PixelFormats.Pbgra32);
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen())
                dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(0, 0, 1320, 820));
            bitmap.Render(backdrop);
            bitmap.Render(root);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.ChangeExtension(dropPng, ".drop.png"));
            encoder.Save(file);
        }
        Require(TextSafety.Answer("noise " + "Okay, the user said test... </think> Got it!") == "Got it!" && TextSafety.Answer("<think>still going") == ""
            && TextSafety.Answer("Plain answer") == "Plain answer", "Ollama reasoning is hidden, only the answer shows");
        BrowserTool.Enabled = true;
        using (var config = System.Text.Json.JsonDocument.Parse(BrowserTool.ClaudeConfig))
            Require(config.RootElement.GetProperty("mcpServers").GetProperty(BrowserTool.Server).GetProperty("args")[0].GetString() == "--browser-proxy", "Chrome MCP config is valid JSON for Claude Code");
        Require(BrowserTool.CodexConfig.Contains("\"--browser-proxy\", \"chrome\""), "Codex gets the Chrome server through the proxy");
        BrowserTool.Enabled = false;
        window.Close();
    }

    // Seeds sample limits and runs, renders the usage card, and checks it lists all three sources.
    private static void CheckUsagePanel(DeckStore store, string folder)
    {
        var now = DateTimeOffset.Now;
        store.Save("assignments", new List<Assignment>
        {
            new(now.AddHours(-2), Agent.Codex, 1, true, 48_200, 3_900), new(now.AddHours(-1), Agent.Codex, 1, true, 21_000, 2_100),
            new(now.AddHours(-3), Agent.Claude, 1, true, 12_400, 1_800), new(now.AddMinutes(-30), Agent.Ollama, 2, true, 6_300, 900),
        });
        store.Save("claude-limits", new Dictionary<string, LimitWindow>
        {
            ["five_hour"] = new("5-hour limit", 9, now.AddHours(3)), ["seven_day"] = new("Weekly · all models", 2, now.AddDays(2)),
        });
        ClaudeClient.Limits.Clear();
        var window = new MainWindow(store, folder);
        typeof(MainWindow).GetField("codexUsage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(window, ((string, LimitWindow[], DateTimeOffset)?)("plus", [new("5-hour limit", 41, now.AddHours(2)), new("Weekly limit", 93, now.AddDays(4))], now));
        window.GetType().GetMethod("RenderUsage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null);
        var card = (FrameworkElement)((System.Windows.Controls.Primitives.Popup)window.FindName("UsagePopup")).Child;
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        card.Arrange(new Rect(card.DesiredSize));
        card.UpdateLayout();
        var rows = (StackPanel)window.FindName("UsageRows");
        Require(rows.Children.Count == 3, "Usage panel lists Claude, Codex and local models");
        var plans = (CheckBox)window.FindName("UsagePreferSubscriptions");
        var paid = (CheckBox)window.FindName("UsageAllowPaidApi");
        var before = store.Load("settings", new Settings());
        void Toggle(CheckBox box)
        {
            box.IsChecked = box.IsChecked != true;
            box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Toggle(plans);
        var after = store.Load("settings", new Settings());
        Require(after.PreferSubscriptions != before.PreferSubscriptions && after.AllowPaidApiAuto == before.AllowPaidApiAuto
            && after.ClaudeCreditsOff == before.ClaudeCreditsOff, "Changing subscription priority preserves spend controls");
        Toggle(paid);
        Require(store.Load("settings", new Settings()).AllowPaidApiAuto != before.AllowPaidApiAuto, "Paid API permission saves independently");
        Toggle(paid);
        Toggle(plans);
        Require(card.DesiredSize.Width <= 400, "Usage card fits beside the header at the 960 DIP minimum");
        Require(((Button)window.FindName("UsageButton")).Content as string == "Usage · Codex 93%", "Usage button shows the highest Codex limit");
        if (Environment.GetEnvironmentVariable("AGENTDECK_USAGE_PNG") is { Length: > 0 } png)
        {
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(card.ActualWidth * 2), (int)(card.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen())
                dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(card.RenderSize));
            bitmap.Render(backdrop);
            bitmap.Render(card);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(png);
            encoder.Save(file);
        }
        window.Close();
    }

    private static IEnumerable<Border> Details(StackPanel card) =>
        card.Children.OfType<StackPanel>().Single(x => (string?)x.Tag == "details").Children.OfType<Border>();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private const string ShadowPage = """
        <!doctype html><title>Mod files</title>
        <nav><a href="/history">Download history</a></nav>
        <mod-download></mod-download>
        <button id="t">Trusted only</button>
        <input placeholder="Search mods" id="s">
        <input type="password" aria-label="Password" value="hunter2">
        <iframe srcdoc="<button onclick=&quot;parent.document.title='frame'&quot;>Frame button</button>" style="height:60px"></iframe>
        <script>
          customElements.define('mod-download', class extends HTMLElement {
            connectedCallback() {
              const root = this.attachShadow({ mode: 'open' });
              root.innerHTML = '<button>Vortex</button><button id="m">Manual</button>';
              root.getElementById('m').addEventListener('click', e => { if (e.isTrusted) location.href = '/tool.bin'; });
            }
          });
          document.getElementById('t').addEventListener('click', e => { if (e.isTrusted) document.title = 'trusted'; });
          document.getElementById('s').addEventListener('keydown', e => { if (e.key === 'Enter') document.title = 'searched:' + e.target.value; });
        </script>
        """;
}
