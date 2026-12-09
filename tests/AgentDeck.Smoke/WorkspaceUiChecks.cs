using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgentDeck;

internal static class WorkspaceUiChecks
{
    public static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckWorkspace(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException($"Workspace UI checks failed: {failure.Message}", failure);
    }

    private static void CheckWorkspace()
    {
        var app = new App();
        app.InitializeComponent();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-ui-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var store = new DeckStore(Path.Combine(folder, "test.db"));
        store.Save("settings", new Settings(SetupComplete: true));
        var window = new MainWindow(store, folder);
        var expected = new Dictionary<string, string>
        {
            ["Canvas"] = "#FF141719", ["Panel"] = "#FF1B2022", ["Control"] = "#FF272E31",
            ["Line"] = "#FF384145", ["Text"] = "#FFE7EFEC", ["Muted"] = "#FFA6B5B1", ["Mint"] = "#FF91E6BC"
        };
        foreach (var (key, color) in expected)
            Require(((SolidColorBrush)app.FindResource(key)).Color.ToString() == color, $"Existing {key} palette value preserved");
        Require(((FrameworkElement)window.FindName("WelcomePanel")).Visibility == Visibility.Visible, "New conversation has guidance");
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
        CheckChatAndSettings(store, folder);
        CheckAgentsAndModels(store, folder);
        CheckUsagePanel(store, folder);
        CheckBrowserAndFiles(store, folder);
        Require(ModelBadges.Find("Claude Opus") is { } opus && ModelBadges.Find("Claude Sonnet") is { } sonnet &&
            !ReferenceEquals(opus, sonnet) && ModelBadges.Find("GGUF · Qwen3.5-4B") is not null && ModelBadges.Find("Automatic") is null,
            "Model badges resolve by family and avoid badges on routing labels");
        app.Shutdown();
    }

    private static void CheckBrowserAndFiles(DeckStore store, string folder)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        store.Save("settings", new Settings(SetupComplete: true, ClearBrowserWhenHidden: true));
        var projectFolder = Path.Combine(folder, "workspace");
        Directory.CreateDirectory(projectFolder);
        var readme = Path.Combine(projectFolder, "README.md");
        var code = Path.Combine(projectFolder, "Program.cs");
        File.WriteAllText(readme, "README preview");
        File.WriteAllText(code, "Code preview");
        store.Save("projects", new List<Project> { new("general", "Workspace", projectFolder, "General") });
        var window = new MainWindow(store, folder);
        window.ShowTool("Files", false);
        var openFile = typeof(MainWindow).GetMethod("OpenFile", flags)!;
        var fileTabs = (StackPanel)typeof(MainWindow).GetField("fileTabs", flags)!.GetValue(window)!;
        openFile.Invoke(window, [readme]);
        openFile.Invoke(window, [code]);
        openFile.Invoke(window, [readme]);
        Require(fileTabs.Children.Count == 2 &&
            ((TextBox)typeof(MainWindow).GetField("fileView", flags)!.GetValue(window)!).Text == "README preview",
            "Multiple file tabs preserve selection without duplicating an open file");

        window.ShowTool("Browser", false);
        var browserPages = (System.Collections.IList)typeof(MainWindow).GetField("browserPages", flags)!.GetValue(window)!;
        Require(browserPages.Count == 1 && browserPages[0] is Microsoft.Web.WebView2.Wpf.WebView2,
            "Browser starts in a WebView2 tab");
        var tools = (Dictionary<string, FrameworkElement>)typeof(MainWindow).GetField("tools", flags)!.GetValue(window)!;
        var toolbar = (DockPanel)((DockPanel)tools["Browser"]).Children[0];
        toolbar.Children.OfType<Button>().Single(button => Equals(button.Content, "+")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(browserPages.Count == 2, "New browser tab stays inside the workspace");

        window.ShowTool("Files", false);
        Require(browserPages.Count == 0 && !tools.ContainsKey("Browser") && fileTabs.Children.Count == 2,
            "Leaving Browser clears browser tabs while preserving open files");
        window.Close();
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
        Require(rows.Length == 1 && window.ActiveAgent == felix && ((ComboBox)window.FindName("AgentPick")).Items.Count == 2,
            "Agents list shows Felix with an avatar row, and the composer picker offers smart routing or Felix");
        var delegated = false;
        var route = window.AgentRoute(felix, false, ref delegated);
        Require(route.Agent == Agent.Claude && route.Model?.Name == "qwen3.5:9b" && delegated && MainWindow.ClaudeModel(felix) == "opus",
            "Felix thinks with Claude Opus and hands work to his Qwen worker");
        var solo = felix with { Thinker = "Ollama · qwen3.5:9b", Worker = null };
        delegated = true;
        Require(window.AgentRoute(solo, false, ref delegated) is (Agent.Ollama, { Name: "qwen3.5:9b" }) && !delegated, "A single local model agent runs on its own");
        Require(window.AgentPrelude(felix).Contains("You are Felix") && window.AgentPrelude(felix).Contains("Ship small changes"), "The agent's soul and memory open every chat");
        window.Remember(felix, "Done.\n```memory\n- Trevor deploys with wrangler\n```");
        Require(File.ReadAllText(Path.Combine(folder, "agents", "felix01", "MEMORY.md")).Contains("Trevor deploys with wrangler"), "Agents save new memory lines to MEMORY.md");
        ((ComboBox)window.FindName("AgentPick")).SelectedItem = MainWindow.SmartRouting;
        Require(window.ActiveAgent is null && store.Load("active-agent", "") == MainWindow.SmartRouting, "Smart routing switches agents off");
        window.EditAgent(felix);
        Require(((TextBlock)window.FindName("SettingsTitle")).Text == "Edit Felix" && ((StackPanel)window.FindName("SettingsBody")).Children.OfType<Border>().Count() == 4,
            "Agent editor has profile, models, soul and memory sections");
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
        var reply = (StackPanel)((Border)((StackPanel)rows[1]).Children[1]).Child;
        var replyText = ((TextBox)reply.Children[0]).Text;
        Require(!replyText.Contains("https://") && replyText.Contains("National Weather Service. [1]") && replyText.Contains("weather.gov [2]")
            && ((StackPanel)Details(reply).Single(x => (string?)x.Tag == "sources").Child).Children.Count == 2, "Links become numbered citations with a Sources list");
        var worker = (StackPanel)((Border)((StackPanel)rows[2]).Children[1]).Child;
        Require(((TextBox)worker.Children[0]).Text == "Here is the fix:\n[code 1]"
            && Details(worker).Select(x => (string)x.Tag).SequenceEqual(["thinking", "code0"]) && Details(worker).All(x => x.Visibility == Visibility.Collapsed),
            "Thinking and code sit in collapsed sections under the answer");
        var asking = (StackPanel)((Border)((StackPanel)rows[3]).Children[1]).Child;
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
        var withHistory = (string)build.Invoke(window, ["Next step", new List<Attachment>()])!;
        typeof(MainWindow).GetField("freshContext", flags)!.SetValue(window, true);
        var fresh = (string)build.Invoke(window, ["Next step", new List<Attachment>()])!;
        Require(withHistory.Contains("Two ways to do this") && !fresh.Contains("Two ways to do this") && fresh.Contains("```question"),
            "Fresh context drops chat history; every agent is told how to ask");
        var steps = (StackPanel)((Border)((StackPanel)rows[4]).Children[1]).Child;
        Require(!((TextBox)steps.Children[0]).Text.Contains("admin command") && !((TextBox)steps.Children[0]).Text.Contains("```")
            && ((StackPanel)steps.Children.OfType<Border>().Single(x => (string?)x.Tag == "tasks").Child).Children.Count == 3
            && steps.Children.OfType<Border>().Any(x => (string?)x.Tag == "admin") && fresh.Contains("```powershell-admin") && fresh.Contains("```tasks"),
            "Task checklists and admin command cards render; agents are told both formats");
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
        window.RunTerminal("Write-Output ('agent' + 'deck')");
        for (var i = 0; i < 100 && !window.TerminalText.Contains("agentdeck"); i++)
            Thread.Sleep(100);
        Require(window.TerminalText.Contains("PS> Write-Output") && window.TerminalText.Contains("agentdeck"), "Terminal tab runs PowerShell and shows the output: " + window.TerminalText);
        var homes = Directory.CreateTempSubdirectory("agentdeck-sync-");
        try
        {
            var codex = Directory.CreateDirectory(Path.Combine(homes.FullName, "codex", "sessions", "2026", "12", "09"));
            File.WriteAllText(Path.Combine(codex.FullName, "a.jsonl"), $"{{\"type\":\"session_meta\",\"payload\":{{\"cwd\":{System.Text.Json.JsonSerializer.Serialize(homes.FullName)}}}}}\n");
            File.WriteAllText(Path.Combine(homes.FullName, "codex", "auth.json"), "{}");
            var found = CliSync.Scan(Path.Combine(homes.FullName, "codex"), Path.Combine(homes.FullName, "claude"));
            Require(found[0].SignedIn && found[0].Recent.Single().Folder == homes.FullName && !found[1].SignedIn && found[1].Recent.Length == 0
                && CliSync.Status(found).StartsWith("Sync: Codex"), "Sync reads Codex session folders and sign-in presence without credentials");
        }
        finally { homes.Delete(true); }
        Require(ModelBadges.Find("gpt-6.2-astra") is not null && ModelBadges.Find("Claude Opus") is not null && ModelBadges.Find("gpt-6.1-sol") is not null,
            "Paid models get icons from the new sheet");
        window.ShowTool("Activity", false);
        Require(rows[0].HorizontalAlignment == HorizontalAlignment.Right && rows[1].HorizontalAlignment == HorizontalAlignment.Left, "Your messages sit right, agent replies left");
        window.GetType().GetMethod("EditSettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, [false]);
        var panel = (FrameworkElement)window.FindName("SettingsPanel");
        Require(panel.Visibility == Visibility.Visible && ((StackPanel)window.FindName("SettingsBody")).Children.OfType<Border>().Count() == 4, "Settings groups models, workspace, connections and routing");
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
        Require(!projectsList.IsEnabled && System.Windows.Media.VisualTreeHelper.GetChild(projectsList, 0) is Border { Background: SolidColorBrush { Color: var listColor } }
            && listColor == ((SolidColorBrush)Application.Current.FindResource("Panel")).Color, "Projects list keeps its dark surface while a run is busy");
        Require(panel.ActualWidth <= 380 && panel.ActualHeight > 600, "Settings panel docks to the right edge");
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
            Require(config.RootElement.GetProperty("mcpServers").GetProperty(BrowserTool.Server).GetProperty("args")[3].GetString() == "chrome-devtools-mcp@1.15.0", "Chrome MCP config is valid JSON for Claude Code");
        Require(BrowserTool.CodexConfig.Contains("--autoConnect"), "Codex gets the auto-connect Chrome server");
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
}
