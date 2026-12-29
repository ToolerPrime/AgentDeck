using AgentDeck;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;

internal static class FeatureChecks
{
    /// <summary>The messages waiting their turn. Shared with --remote-checks, which runs this cast while the default group is blocked.</summary>
    internal static List<(string Chat, string Text, Attachment[] Files, MainWindow.ButtonSend? Button)> Queued(MainWindow window) =>
        (List<(string Chat, string Text, Attachment[] Files, MainWindow.ButtonSend? Button)>)typeof(MainWindow).GetField("queuedMessages", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    public static void Run(string folder)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var dispatcher = Dispatcher.CurrentDispatcher;
        CompanionChecks();
        ChatCopyChecks.Run(folder);
        OrchestrationChecks.RunUi(folder);
        DraftCardChecks.Run(folder);
        JarvisChecks.Run(folder);
        var task = RunAsync(folder);
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        SynchronizationContext.SetSynchronizationContext(previous);
        task.GetAwaiter().GetResult();
    }
    private static void CompanionChecks()
    {
        var before = JsonSerializer.Deserialize<AgentProfile>("""{"Id":"a","Name":"Legacy","Thinker":"Codex"}""")!;
        Check(before.BotColor == null, "Existing pictures and initials remain the default");
        var profiles = MainWindow.BotColors.Select((color, i) => before with { Id = i.ToString(), BotColor = color }).ToArray();
        var saved = JsonSerializer.Deserialize<AgentProfile[]>(JsonSerializer.Serialize(profiles))!;
        Check(saved.Length == 6 && saved.Select(p => p.BotColor).SequenceEqual(MainWindow.BotColors), "Bot colors survive a profile reload");
        Check(MainWindow.RunFace(0, 0, 0, 100) == MainWindow.BotState.Thinking &&
              MainWindow.RunFace(0, 0, 101, 100) == MainWindow.BotState.Working &&
              MainWindow.RunFace(0, 101, 0, 100) == MainWindow.BotState.Replying &&
              MainWindow.RunFace(1, 101, 101, 100) == MainWindow.BotState.Waiting &&
              MainWindow.RunFace(0, 101, 101, 102) == MainWindow.BotState.Thinking, "Run activity priority and expiry");
        Check(MainWindow.ResultFace("Stopped") == MainWindow.BotState.Idle &&
              MainWindow.ResultFace("Completed") == MainWindow.BotState.Done &&
              MainWindow.ResultFace("Timed out") == MainWindow.BotState.Attention &&
              MainWindow.ResultFace("Needs review: no answer") == MainWindow.BotState.Attention, "Only success celebrates");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
    private static async Task Git(string root, params string[] args)
    {
        using var cli = new ProviderProcess("git", root, args);
        await cli.ReadAllAsync(CancellationToken.None);
        if (await cli.ExitAsync(CancellationToken.None) != 0) throw await cli.FailureAsync("fixture git", CancellationToken.None);
    }
    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }
    private static void Capture(MainWindow window, string name, int width = 1440)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, 900)); root.Arrange(new Rect(0, 0, width, 900)); root.UpdateLayout();
        if (Environment.GetEnvironmentVariable("AGENTDECK_AUDIT_IMAGES") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap(width, 900, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle((Brush)Application.Current.FindResource("Canvas"), null, new Rect(0, 0, width, 900));
        bitmap.Render(background); bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(file);
    }
    // Projects are folders with sessions under them; sessions share the project's context; plain chats carry no avatar bubble.
    private static void ProjectSessions(string folder)
    {
        var site = Path.Combine(folder, "site-project"); Directory.CreateDirectory(site);
        using var store = new DeckStore(Path.Combine(folder, "project-sessions.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true, AutoSkills: false));
        store.Save("projects", new List<Project> { new("site", "Site", site, "General"), new("loose", "Loose chat", null, "General"), new("agentchat", "Agent chat", null, "General", Agents: ["a1"]) });
        store.Save("entries:site", new List<Entry> { new("You", "Use Tailwind for all styling in this site", []), new("Codex", "Noted, Tailwind everywhere.", []) });
        var window = new MainWindow(store, folder);
        var list = (ListBox)window.FindName("ProjectsList");
        window.RefreshSidebar();
        window.NewSession("site");
        var projects = (List<Project>)typeof(MainWindow).GetField("projects", Flags)!.GetValue(window)!;
        var session = projects.Single(p => p.Parent == "site");
        Check(projects.Select(p => p.Id).Take(2).SequenceEqual(["site", session.Id]) && session.Root == site && (list.SelectedItem as Project)?.Id == session.Id,
            "The + on a project folder makes a new session under it, in the same folder, and opens it");
        Check(session.AvatarVisibility == Visibility.Collapsed && session.RowMargin.Left > 20 && projects.Single(p => p.Id == "site").FolderVisibility == Visibility.Visible
            && projects.Single(p => p.Id == "loose").AvatarVisibility == Visibility.Collapsed && projects.Single(p => p.Id == "agentchat").AvatarVisibility == Visibility.Visible,
            "Sessions sit indented under a folder row; only agent chats show an avatar bubble");
        var shared = (string)typeof(MainWindow).GetMethod("ProjectContext", Flags)!.Invoke(window, null)!;
        Check(shared.Contains("Use Tailwind for all styling") && shared.Contains("Main project chat"), "A session's run includes the project's main conversation as shared context");
        store.Save($"entries:{session.Id}", new List<Entry> { new("You", "Build the pricing page", []), new("Codex", "Pricing page done at /pricing", []) });
        list.SelectedItem = projects.Single(p => p.Id == "site");
        var back = (string)typeof(MainWindow).GetMethod("ProjectContext", Flags)!.Invoke(window, null)!;
        Check(back.Contains("Pricing page done at /pricing"), "The project's main chat sees what its sessions did");
        Capture(window, "project-sessions");
        list.SelectedItem = projects.Single(p => p.Id == session.Id);
        window.ForkChat();
        var fork = projects.Single(p => p.Name.EndsWith("(fork)"));
        Check(fork.Parent == "site" && store.Load<List<Entry>>($"entries:{fork.Id}", []).Any(e => e.Text == "Pricing page done at /pricing") && (list.SelectedItem as Project)?.Id == fork.Id,
            "/fork copies the conversation into a new session in the same project and opens it");
        // Parallel sessions: a run keeps going in its own chat while you switch to, and run, another.
        var prompt = (TextBox)window.FindName("Prompt");
        var begin = typeof(MainWindow).GetMethod("BeginRun", Flags)!;
        var endRun = typeof(MainWindow).GetMethod("EndRun", Flags)!;
        var runChat = (AsyncLocal<string?>)typeof(MainWindow).GetField("RunChat", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        CancellationTokenSource? Active() => (CancellationTokenSource?)typeof(MainWindow).GetProperty("activeRun", Flags)!.GetValue(window);
        var forkEntries = (List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!;
        var forkRun = begin.Invoke(window, [fork, forkEntries, new CancellationTokenSource(), false])!;
        Check(Active() is not null && list.IsEnabled && fork is { Dot: "yellow", DotLine: "Waiting for a response" }, "A running chat shows a yellow dot and leaves the chat list usable");
        prompt.Text = "also add a FAQ";
        var tray = (List<Attachment>)typeof(MainWindow).GetField("draft", Flags)!.GetValue(window)!;
        var brief = new Attachment("faq.txt", "C:/x/faq.txt", 10, 0, 0);
        tray.Add(brief);
        ((Task)typeof(MainWindow).GetMethod("SubmitAsync", Flags)!.Invoke(window, null)!).GetAwaiter().GetResult();
        var queued = Queued(window);
        Check(queued.Count == 1 && queued[0].Chat == fork.Id && queued[0].Text == "also add a FAQ" && queued[0].Files.SequenceEqual([brief]) && tray.Count == 0 && prompt.Text.Length == 0 && ((TextBlock)window.FindName("ComposerStatus")).Text.StartsWith("Queued"),
            "Enter while the agent works queues the message and its files for that chat instead of dropping it");
        queued.Clear();
        list.SelectedItem = projects.Single(p => p.Id == "loose");
        Check(Active() is null && ((Button)window.FindName("RunButton")).IsEnabled && !((Button)window.FindName("CancelButton")).IsEnabled,
            "Switching away from a running chat gives you an idle composer in the other chat");
        typeof(MainWindow).GetMethod("AddEntry", Flags)!.Invoke(window, [new Entry("Codex", "FAQ section added", [])]);
        var looseEntries = (List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!;
        Check(looseEntries.All(e => e.Text != "FAQ section added") && store.Load<List<Entry>>($"entries:{fork.Id}", []).Any(e => e.Text == "FAQ section added"),
            "A background run's reply lands in its own chat, not the one on screen");
        runChat.Value = null;
        var looseRun = begin.Invoke(window, [projects.Single(p => p.Id == "loose"), looseEntries, new CancellationTokenSource(), false])!;
        var sessionProperty = forkRun.GetType().GetProperty("Session")!;
        var outputField = forkRun.GetType().GetField("BotOutputUntil")!;
        var resolve = typeof(MainWindow).GetMethod("CompanionFace", Flags)!;
        MainWindow.BotState FaceFor(string id) => (MainWindow.BotState)resolve.Invoke(window, [id, 100L, 0L])!;
        WorkspaceSession BotSession(string id) => new() { AgentId = id, Needs = (TaskNeeds)typeof(MainWindow).GetField("TextOnly", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!,
            Invoke = (_, _, _) => throw new InvalidOperationException() };
        using (var first = BotSession("bot-a"))
        using (var second = BotSession("bot-b"))
        {
            sessionProperty.SetValue(forkRun, first);
            sessionProperty.SetValue(looseRun, second);
            outputField.SetValue(forkRun, 200L);
            Check(FaceFor("bot-a") == MainWindow.BotState.Replying && FaceFor("bot-b") == MainWindow.BotState.Thinking &&
                  FaceFor("bot-c") == MainWindow.BotState.Idle, "Parallel chat animations follow the session owner");
            sessionProperty.SetValue(forkRun, null);
            sessionProperty.SetValue(looseRun, null);
            outputField.SetValue(forkRun, 0L);
        }
        Check(SidebarState.Running.SetEquals([fork.Id, "loose"]) && Active() is not null, "Two chats run at the same time");
        list.SelectedItem = projects.Single(p => p.Id == fork.Id);
        Check(((List<Entry>)typeof(MainWindow).GetField("entries", Flags)!.GetValue(window)!).Any(e => e.Text == "FAQ section added") && ((Button)window.FindName("CancelButton")).IsEnabled,
            "Coming back to a running chat shows what it did meanwhile and lets you stop it");
        endRun.Invoke(window, [fork.Id]); endRun.Invoke(window, ["loose"]);
        runChat.Value = null;
        Check(SidebarState.Running.Count == 0 && fork.Dot == "" && Active() is null, "Finished runs clear their yellow dots");
        // Dots and names in the chat list.
        store.Save("entries:loose", new List<Entry> { new("You", "hello", []), new("Codex", "**Two** listings changed price today.", []) });
        window.MarkUnread("loose", null);
        var row = projects.Single(p => p.Id == "loose");
        Check(row is { Dot: "blue", DotLine: "Two listings changed price today." }, "A new reply shows a blue dot and its first words");
        window.MarkUnread("loose", null, failed: true);
        Check(row.Dot == "red", "A run that went wrong shows a red dot");
        window.MarkUnread("loose", null);
        Check(row.Dot == "blue", "A later good reply turns the red dot blue");
        list.SelectedItem = projects.Single(p => p.Id == "loose");
        Check(row is { Dot: "", DotLine: "" }, "Opening the chat clears its dot");
        list.SelectedItem = projects.Single(p => p.Id == fork.Id);
        Check(MainWindow.AutoTitle("Can you check the comps on 123 Main St. for me? Then draft an offer.") == "Check the comps on 123 Main St. for me" &&
            new Project("n", "Chat Dec 25, 3:04 PM", null, "").SidebarTitle == "New chat" && new Project("n", "Chat Dec 25, 3:04 PM (fork)", null, "").SidebarTitle == "New chat",
            "A chat is named by its first sentence, and never by a date");
        SidebarState.Collapsed.Add("site");
        window.RefreshSidebar();
        Check(!System.Windows.Data.CollectionViewSource.GetDefaultView(list.ItemsSource).Cast<Project>().Any(p => p.Id == session.Id), "Collapsing a project folder hides its sessions");
        SidebarState.Collapsed.Remove("site");
        window.Close();
    }

    // LLM + model pickers, capability routing (explicit -> uncensored, long PDF -> Codex), "@" chat mentions.
    private static void ModelPickers(string folder)
    {
        string[] chat = ["completion", "tools"];
        var qwen = new LocalModel("qwen3:8b", chat, Parameters: 8, ContextTokens: 40000);
        var open = new LocalModel("huihui_ai/qwen3-abliterated:8b", chat, Parameters: 8, ContextTokens: 40000);
        var settings = new Settings(SetupComplete: true, CodexPaused: false, ClaudePaused: true);
        var browse = TaskNeeds.Analyze("open pornhub in the agentdeck browser", null, false);
        Check(browse.Explicit && browse.Browser && !TaskNeeds.Analyze("write a poem about the sea", null, false).Explicit, "Explicit requests are recognised; ordinary ones are not");
        var route = CapabilityRouter.Select(settings, new Roster(true, false, [qwen, open]), browse, new WorkspaceAccess(Browser: true), [], DateTimeOffset.Now);
        Check(route.Model?.Name == open.Name, "An explicit browser task moves off Codex and filtered models to an uncensored model with tools");
        string? noOpen = null;
        try { CapabilityRouter.Select(settings, new Roster(true, false, [qwen]), browse, new WorkspaceAccess(Browser: true), [], DateTimeOffset.Now); } catch (InvalidOperationException ex) { noOpen = ex.Message; }
        Check(noOpen?.Contains("uncensored") == true, "With no uncensored model installed, AgentDeck says which one to install instead of using a filtered one");
        Check(ModelCatalog.Minor().IsMatch("a 16 year old") && ModelCatalog.Minor().IsMatch("kids") && !ModelCatalog.Minor().IsMatch("an 18 year old adult"), "Sexual content involving minors is blocked; adults are not");
        var pdfNeeds = TaskNeeds.Analyze("summarize this", null, false) with { Pdf = true };
        Check(CapabilityRouter.Select(settings, new Roster(true, true, [qwen]), pdfNeeds, new WorkspaceAccess(), [], DateTimeOffset.Now).Agent == Agent.Codex, "A long PDF routes to Codex, which opens the extracted text");

        using var store = new DeckStore(Path.Combine(folder, "model-pickers.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, AutoSkills: false));
        store.Save("projects", new List<Project> { new("main", "Main", null, "General"), new("notes", "Launch notes", null, "General") });
        store.Save("entries:notes", new List<Entry> { new("You", "Launch date is March 3", []) });
        var window = new MainWindow(store, folder);
        typeof(MainWindow).GetField("roster", Flags)!.SetValue(window, new Roster(false, false, [qwen, open, new LocalModel("llama3.2:3b", ["completion"], Parameters: 3)]));
        var qwenOptions = window.ModelOptions("Qwen");
        Check(qwenOptions.Any(o => o.Label == "qwen3:8b" && o.Unavailable is null && o.Tags.Contains("Tools")) && qwenOptions.Any(o => o.Label == open.Name && o.Tags.Contains("Uncensored"))
            && qwenOptions.Any(o => o.Label == "qwen3:32b" && o.Unavailable!.StartsWith("not installed")), "The Qwen model list shows installed models with tags and greys out missing ones with the pull command");
        Check(window.ModelOptions("Claude").All(o => o.Unavailable is { Length: > 0 }) && window.ModelOptions("Claude").Any(o => o.Label == "Opus 5.5"), "Claude models stay visible but greyed out, with the reason, when Claude cannot run");
        Check(window.LlmProviders().Take(8).SequenceEqual(new[] { "ChatGPT", "Claude", "Gemini", "Grok", "Qwen", "DeepSeek", "NVIDIA", "Mistral" }) && window.LlmProviders().Contains("Llama"), "The LLM picker lists ChatGPT, Claude, Gemini, Grok, Qwen, DeepSeek, NVIDIA, Mistral, then other installed families");
        Check(window.ModelOptions("NVIDIA").Any(o => o.Label == "nemotron-3-nano:4b") &&
            window.ModelOptions("Mistral").Any(o => o.Label == "mistral-5-nano:latest" && o.Unavailable?.StartsWith("Rental only") == true), "NVIDIA offers small Nemotron while large Mistral requires rental");
        window.PickProvider("Qwen");
        var modelChip = (Button)window.FindName("ModelChip");
        Check((window.FindName("AgentPick") as ComboBox)?.SelectedItem as string == "Ollama · " + open.Name || (window.FindName("AgentPick") as ComboBox)?.SelectedItem as string == "Ollama · qwen3:8b", "Picking an LLM selects one of its usable models");
        Check(modelChip.Visibility == Visibility.Visible && window.ActiveAgent?.Thinker.StartsWith("Ollama · qwen") == true, "The model picker appears next to the LLM picker and drives routing");
        Capture(window, "model-pickers");
        window.SelectChoice("Codex · gpt-test");
        Check(window.ActiveAgent?.Thinker == "Codex · gpt-test" && MainWindow.ClaudeModel(new AgentProfile("model", "x", "Claude · claude-opus-5-5")) == "claude-opus-5-5", "Specific ChatGPT and Claude models reach Codex and Claude Code");
        window.PickProvider(MainWindow.SmartRouting);
        Check(modelChip.Visibility == Visibility.Collapsed && window.ActiveAgent is null, "Smart routing hides the model picker");
        var pdf = Path.Combine(folder, "brief.pdf");
        var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddText("Quarterly revenue was 42 million dollars across all regions.", 12, new UglyToad.PdfPig.Core.PdfPoint(25, 700), builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica));
        File.WriteAllBytes(pdf, builder.Build());
        var build = typeof(MainWindow).GetMethod("BuildContext", Flags)!;
        var context = (string)build.Invoke(window, ["@Launch notes what is in this PDF?", new List<Attachment> { new("brief.pdf", pdf, new FileInfo(pdf).Length, 0, 0) }, 26000])!;
        Check(context.Contains("Quarterly revenue was 42 million"), "A dropped PDF is read into the message, so any model can answer about it");
        Check(context.Contains("Mentioned chat @Launch notes") && context.Contains("Launch date is March 3"), "@ a chat brings its latest messages along");
        window.HideProject("notes", true);
        Check(!((string)build.Invoke(window, ["@Launch notes when is it?", new List<Attachment>(), 26000])!).Contains("March 3"), "@ never brings a hidden chat's messages into another chat");
        var guide = Path.Combine(window.Library, "FIELD_GUIDE.md");
        var savedGuide = File.Exists(guide) ? File.ReadAllText(guide) : null;
        File.WriteAllLines(guide, Enumerable.Range(1, 60).Select(i => $"- lesson {i} " + new string('g', 280)).Prepend("# Field guide"));
        store.Save("summary:main", string.Join("\n", Enumerable.Repeat("- You: " + new string('s', 200), 28)));
        typeof(MainWindow).GetField("entries", Flags)!.SetValue(window, Enumerable.Range(1, 40).Select(i => new Entry("You", $"note {i}. " + new string('x', 1500), [])).ToList());
        var crowded = (string)build.Invoke(window, ["What is next?", new List<Attachment>(), 26000])!;
        Check(crowded.Length <= 26000 && crowded.Contains("What is next?") && crowded.Contains("note 40."), $"A long chat with a full field guide still sends: background is trimmed to fit ({crowded.Length:N0} characters)");
        if (savedGuide is null) File.Delete(guide); else File.WriteAllText(guide, savedGuide);
        window.Close();
    }

    private static void DocumentViewerChecks(string folder)
    {
        var rows = FileViewer.ParseDelimited("Name,Note\r\n\"Smith, J\",\"said \"\"hi\"\"\nthen left\"\r\nLee,ok");
        Check(rows.Count == 3 && rows[1][0] == "Smith, J" && rows[1][1] == "said \"hi\"\nthen left" && rows[2][1] == "ok", "CSV keeps quoted commas, quotes and line breaks in their cell");
        Check(FileViewer.ParseDelimited("a;b;c\n1;2;3")[1].Length == 3, "Semicolon CSV is detected");
        Check(FileViewer.ColumnName(0) == "A" && FileViewer.ColumnName(26) == "AA" && FileViewer.ColumnName(701) == "ZZ", "Spreadsheet column names count like Excel");
        var xlsx = Path.Combine(folder, "book.xlsx");
        using (var zip = System.IO.Compression.ZipFile.Open(xlsx, System.IO.Compression.ZipArchiveMode.Create))
        {
            void Put(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
            const string ns = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
            Put("xl/workbook.xml", $"<workbook {ns} xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Deals\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Put("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Put("xl/sharedStrings.xml", $"<sst {ns}><si><t>Address</t></si><si><r><t>12 </t></r><r><t>Oak St</t></r></si></sst>");
            Put("xl/worksheets/sheet1.xml", $"<worksheet {ns}><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"C1\" t=\"inlineStr\"><is><t>Price</t></is></c></row><row r=\"3\"><c r=\"A3\" t=\"s\"><v>1</v></c><c r=\"C3\"><v>215000</v></c><c r=\"D3\" t=\"b\"><v>1</v></c></row></sheetData></worksheet>");
        }
        var book = FileViewer.ReadXlsx(xlsx);
        Check(book.Count == 1 && book[0].Name == "Deals" && book[0].Rows[0].SequenceEqual(new[] { "Address", "", "Price" }) && book[0].Rows[1].Length == 0
            && book[0].Rows[2].SequenceEqual(new[] { "12 Oak St", "", "215000", "TRUE" }), "XLSX sheets read shared, rich and inline strings, numbers, booleans, gaps and blank rows");
        Check(FileViewer.Supports("a.PDF") && FileViewer.Supports("b.xlsx") && !FileViewer.Supports("c.exe"), "The viewer opens documents, sheets and text, never programs");
        var host = new Window { ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000, Width = 10, Height = 10 };
        host.Show();
        FileViewer.Show(host, xlsx);
        var shown = host.OwnedWindows.OfType<Window>().Single();
        Check(shown.Title == "book.xlsx" && FindVisual<DataGrid>(shown) is { Items.Count: 2 }, "Opening a spreadsheet shows it in a grid with its header row");
        shown.Close(); host.Close();
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is Window w) w.UpdateLayout();
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) return found;
            if (FindVisual<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private static async Task Toolkit(string folder)
    {
        TaskNeeds N(string p) => TaskNeeds.Analyze(p, null, false);
        var research = N("do deep research on the San Antonio rental market");
        Check(research.Browser && research.Research && research.Tier == Tier.Heavy, "Deep research gets the browser and the smartest tier");
        Check(N("analyze this sales data and chart it").Terminal && N("make a powerpoint slide deck about our Q3 results").CodeRun, "Data analysis and document files get code execution");
        Check(N("prove that the square root of 2 is irrational").Tier == Tier.Heavy, "Proofs and math go to the smartest tier");
        var speech = N("make a voiceover of this script");
        Check(speech.Speech && WorkspaceSession.Names(speech, null).Contains("speech_generate"), "Voice audio requests get the speech tool");
        foreach (var (ask, kind) in new[] { ("generate a video of a house tour", "video"), ("compose a jingle for our brand", "music") })
        {
            string? why = null; try { CapabilityRouter.CheckAccess(N(ask), new WorkspaceAccess(true, true, true)); } catch (InvalidOperationException ex) { why = ex.Message; }
            // On a PC with ComfyUI and a local video model the request gets video_generate instead; either way it is never a silent no-op.
            Check(why?.Contains(kind + " generation") == true || kind == "video" && N(ask).VideoGeneration, $"A {kind} request without a {kind} tool says what to connect instead of pretending");
        }
        Check(N("write a poem about the sea").Tier != Tier.Heavy && !N("write a poem about the sea").Tools, "Plain writing stays a cheap text task");

        using var store = new DeckStore(Path.Combine(folder, "toolkit.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, AutoSkills: false));
        var window = new MainWindow(store, folder);
        var bar = (Window)typeof(MainWindow).GetMethod("BuildQuickChat", Flags)!.Invoke(window, [])!;
        Check(bar.Topmost && !bar.ShowInTaskbar && MainWindow.QuickChatKey(0x0312, 0x4448) && !MainWindow.QuickChatKey(0x0312, 0x4447), "Quick chat builds as a floating bar on its own hotkey, apart from dictation");
        var popup = (StackPanel)((Border)bar.Content).Child;
        var buttons = ((DockPanel)popup.Children[1]).Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
        Check(buttons.Length == 2 && buttons[0].IsEnabled && !buttons[1].IsEnabled &&
            System.Windows.Automation.AutomationProperties.GetName(buttons[0]) == "Start voice typing", "Quick chat has a labeled microphone and disables empty send");
        bar.Close();
        DocumentViewerChecks(folder);
        var voice = new WattsCompanion(WattsArt.Folder);
        voice.Heard("what's on my calendar");
        voice.State("Speaking", "Two meetings after lunch.");
        voice.State("Thinking", "Working on it…");
        Check(voice.TranscriptText() == "You: what's on my calendar\nWatts: Two meetings after lunch.", "Watts keeps the call as turns, without status lines");
        var hud = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Jarvis", "hud.html"));
        Check(hud.Contains("send(\"keep\")") && hud.Contains("send(\"copy\")") && hud.Contains("m.turns"), "The dashboard offers Copy and Add to chat once the call has turns");
        voice.Close();
        var said = (string)typeof(MainWindow).GetMethod("SpeakToFile", Flags)!.Invoke(window, ["Testing the voice tool."])!;
        var wav = JsonDocument.Parse(said).RootElement.GetProperty("path").GetString()!;
        Check(File.Exists(wav) && new FileInfo(wav).Length > 10000, "The speech tool writes a real WAV file");
        var draftBox = new TextBox { Text = "Keep this" };
        var sendQuick = new Button();
        var pendingVoice = new TaskCompletionSource<string>();
        var stops = 0;
        var quick = new QuickVoice(draftBox, new Button(), sendQuick, new TextBlock(), () => true,
            () => { stops++; return new byte[7200]; }, _ => pendingVoice.Task);
        await quick.ToggleAsync();
        Check(quick.Recording && !sendQuick.IsEnabled, "Dictation blocks sending before review");
        quick.Cancel();
        Check(stops == 1 && !quick.Recording && sendQuick.IsEnabled, "Closing the popup releases its microphone");
        await quick.ToggleAsync();
        var late = quick.ToggleAsync();
        quick.Cancel();
        pendingVoice.SetResult("discard this");
        await late;
        Check(draftBox.Text == "Keep this", "Late transcription cannot change a reopened draft");
        if (File.Exists(MainWindow.VoiceModel))
        {
            var micButton = new Button();
            var liveDraft = new TextBox { Text = "Initial" };
            var liveSend = new Button();
            var quickSpeech = new QuickVoice(liveDraft, micButton, liveSend, new TextBlock(), () => true,
                () => MainWindow.ClipPcm(wav, 16000), MainWindow.Transcribe);
            micButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await quickSpeech.ToggleAsync();
            Check(liveDraft.Text.StartsWith("Initial ") && liveDraft.Text.Contains("voice", StringComparison.OrdinalIgnoreCase) && liveSend.IsEnabled,
                "Local Whisper inserts spoken words in the popup for review with no Jarvis session");
        }
        await window.TranscribeAttachments([new Attachment("note.wav", wav, new FileInfo(wav).Length, 0, 0)], CancellationToken.None);
        var context = (string)typeof(MainWindow).GetMethod("BuildContext", Flags)!.Invoke(window, ["what does it say?", new List<Attachment> { new("note.wav", wav, new FileInfo(wav).Length, 0, 0) }, 26000])!;
        Check(context.Contains("Attached audio note.wav") && (!File.Exists(MainWindow.VoiceModel) || context.Contains("voice", StringComparison.OrdinalIgnoreCase)),
            "Dropped audio is transcribed on this PC and sent as text (when the speech model is installed)");
        window.Close();
    }

    private sealed class ZipStub(byte[] zip) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(zip) });
    }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true))
            foreach (var (name, text) in files) using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(text);
        return memory.ToArray();
    }

    private static async Task Store(string folder)
    {
        Check(StoreCatalog.MediaTags.All(t => StoreCatalog.Create.Any(c => c.Tags.Contains(t) && c.McpUrl!.StartsWith("https://"))),
            "The Store pins music, video, 3D, image editing and transcription connectors with real MCP addresses");
        Check(StoreCatalog.TagsFor("Generate music from a text description").Contains("Music") && StoreCatalog.TagsFor("Transcribe audio with Whisper").Contains("Transcription")
            && StoreCatalog.TagsFor("Remove background from product photos").Contains("Image editing"), "Store items are tagged by what they make");
        Check(StoreCatalog.Packs.Length >= 10 && StoreCatalog.Packs.All(p => p.SkillSearches.Length > 0 && p.Connectors.All(c => StoreCatalog.Create.Any(x => x.Id == c) || Connectors.All.Any(x => x.Id == c))),
            "Every industry pack has skills to find and only connectors AgentDeck knows");
        var listed = StoreCatalog.Create.Concat(StoreCatalog.Popular).ToArray();
        Check(StoreCatalog.Popular.Length >= 30 && StoreCatalog.Popular.All(c => c.Official) && listed.All(c => Uri.TryCreate(c.McpUrl, UriKind.Absolute, out var u) && u.Scheme == "https")
            && listed.Select(c => StoreCatalog.ConnectorId(c)).Distinct().Count() == listed.Length,
            "The Connectors tab lists official servers with their own https MCP addresses and no Smithery lookup");

        var roots = new[] { Path.Combine(folder, "skills-a"), Path.Combine(folder, "skills-b") };
        var skill = new StoreItem("skill", "someone/good-skill", "Good skill", "someone", "", 10, "other", []);
        await StoreCatalog.InstallSkillAsync(skill, roots, CancellationToken.None, new System.Net.Http.HttpClient(new ZipStub(Zip(("SKILL.md", "---\nname: good\n---\nhi"), ("scripts/run.py", "print(1)")))));
        Check(roots.All(r => File.Exists(Path.Combine(r, "good-skill", "SKILL.md")) && File.Exists(Path.Combine(r, "good-skill", "scripts", "run.py"))),
            "A Store skill installs into every agent's skill folder");
        async Task<bool> Installs(string id)
        {
            try { await StoreCatalog.InstallSkillAsync(skill with { Id = id }, roots, CancellationToken.None, new System.Net.Http.HttpClient(new ZipStub(Zip(("SKILL.md", "from the store"))))); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var own = Path.Combine(roots[1], "my-seo", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllText(own, "mine");
        Check(!await Installs("someone/my-seo") && File.ReadAllText(own) == "mine" && !Directory.Exists(Path.Combine(roots[0], "my-seo"))
            && !await Installs("other/good-skill") && await Installs("someone/good-skill"),
            "A Store install never replaces your own skill or another publisher's, and can still reinstall its own");
        foreach (var (bad, why) in new[] { (Zip(("SKILL.md", "x"), ("../escape.txt", "x")), "a path outside its folder"), (Zip(("readme.md", "x")), "no SKILL.md") })
        {
            string? error = null;
            try { await StoreCatalog.InstallSkillAsync(skill with { Id = "someone/bad" }, roots, CancellationToken.None, new System.Net.Http.HttpClient(new ZipStub(bad))); }
            catch (InvalidOperationException ex) { error = ex.Message; }
            Check(error is not null && !File.Exists(Path.Combine(folder, "skills-a", "escape.txt")), $"A skill archive with {why} is refused");
        }

        Check(StoreIcons.BrandSlug("nano-banana-pro") == "googlegemini" && StoreIcons.BrandSlug("Slack") == "slack" && StoreIcons.BrandSlug("openai-whisper") == "openai",
            "Store skills named for a brand get that brand's logo");
        Check(StoreIcons.Sources(skill).Last() == "https://github.com/someone.png?size=80", "Skills with no brand show their publisher's picture");
        Check(StoreIcons.Svg("""<svg viewBox="0 0 24 24"><path fill="#4A154B" d="M0 0h10v10H0z"/></svg>""") is not null
            && StoreIcons.Svg("""<svg viewBox="0 0 10 10"><defs><linearGradient id="g"><stop stop-color="#f50"/></linearGradient></defs><circle cx="5" cy="5" r="4" fill="url(#g)"/></svg>""") is not null,
            "SVG logos (plain and gradient) are drawn instead of left blank");
        if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_STORE") == "1")
        {
            var skills = await StoreCatalog.SkillsAsync("All time", "All", "", CancellationToken.None);
            var links = await StoreCatalog.ConnectorsAsync("Most used", "", CancellationToken.None);
            var all = skills.Concat(links).ToArray();
            var shown = (await Task.WhenAll(all.Select(StoreIcons.LoadAsync))).Count(i => i is not null);
            if (Environment.GetEnvironmentVariable("AGENTDECK_STORE_GRID") is { } gridPath)
            {
                var images = await Task.WhenAll(all.Select(StoreIcons.LoadAsync));
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 10 * 48, 10 * 48));
                    for (var i = 0; i < images.Length && i < 100; i++) if (images[i] is { } im) dc.DrawImage(im, new Rect(i % 10 * 48 + 6, i / 10 * 48 + 6, 36, 36));
                }
                var bmp = new RenderTargetBitmap(480, 480, 96, 96, PixelFormats.Pbgra32); bmp.Render(visual);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
                using var file = File.Create(gridPath); png.Save(file);
            }
            await StoreWindow(folder);
            Console.WriteLine($"LIVE: {shown} of {all.Length} store logos loaded; no logo: " + string.Join(", ", all.Zip(await Task.WhenAll(all.Select(StoreIcons.LoadAsync))).Where(z => z.Second is null).Select(z => z.First.Name)));
        }

        TaskNeeds N(string p) => TaskNeeds.Analyze(p, null, false);
        Check(N("generate a video of a house tour") is { NoExecutor: "video generation" } or { VideoGeneration: true }, "Without a video app, video requests still say what to connect (or render on this PC's ComfyUI)");
        Connectors.Apply([new ConnectorState("runway", true, null, "https://mcp.runwayml.com/mcp", null, false, "Runway")]);
        var localReady = VideoGeneration.LocalReady;
        TaskNeeds video;
        try
        {
            VideoGeneration.LocalReady = () => true;
            Check(N("generate a video of a house tour") is { VideoGeneration: true, Connector: false }, "Local ComfyUI wins over an idle Runway connection");
            Check(N("generate a video of a house tour using Runway").Connector, "Explicit Runway still uses its connector");
            VideoGeneration.LocalReady = () => false;
            video = N("generate a video of a house tour");
        }
        finally { VideoGeneration.LocalReady = localReady; Connectors.Apply([]); }
        Check(video.NoExecutor is null && video.Connector, "Once Runway is connected from the Store, video requests route to an agent that can use it");
        var mesh = N("which model should handle downloading the installer?");
        Check(mesh.Mesh && WorkspaceSession.Names(mesh, null).Contains("mesh_find_best_agent"), "Routing questions get the read-only mesh tools");
    }

    // Opens the real Store window against the live catalogs: types a search, clicks each tab, saves pictures when AGENTDECK_STORE_SHOTS is a folder.
    private static async Task StoreWindow(string folder)
    {
        using var store = new DeckStore(Path.Combine(folder, "store-ui.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, AutoSkills: false));
        var window = new MainWindow(store, folder);
        typeof(MainWindow).GetMethod("ShowStore", Flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        var dialog = Application.Current.Windows.OfType<Window>().Single(w => w.Title == "Store");
        dialog.UpdateLayout();
        var all = Children(dialog).ToArray();
        var status = all.OfType<TextBlock>().First(t => t.TextWrapping == TextWrapping.Wrap && t.FontSize == 12);
        var search = all.OfType<TextBox>().Single();
        var list = (StackPanel)all.OfType<ScrollViewer>().First(v => v.Content is StackPanel).Content;
        async Task<bool> Until(Func<bool> done) { for (var i = 0; i < 150 && !done(); i++) await Task.Delay(200); return done(); }
        async Task Shot(string name)
        {
            await Task.Delay(2500); // logos load after the list
            if (Environment.GetEnvironmentVariable("AGENTDECK_STORE_SHOTS") is not { } dir) return;
            dialog.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32); bmp.Render((Visual)dialog.Content);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
            using var file = File.Create(Path.Combine(dir, name + ".png")); png.Save(file);
        }
        Check(await Until(() => list.Children.Count >= 40 && status.Text.StartsWith("Skills are")), "LIVE: the Store opens with the top skills and an explainer");
        await Shot("1-skills");
        search.Text = "slack";
        Check(await Until(() => status.Text.Contains("match \"slack\"") && list.Children.Count > 0), "LIVE: typing in the Store search finds skills without pressing Enter");
        await Shot("2-search-slack");
        Button Tab(string label) => Children(dialog).OfType<Button>().First(b => b.Content as string == label);
        search.Text = "";
        Tab("Connectors").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(await Until(() => status.Text.StartsWith("Connectors are") && list.Children.Count >= 40), "LIVE: the Connectors tab loads the top connectors");
        await Shot("3-connectors");
        search.Text = "video";
        Check(await Until(() => status.Text.Contains("match \"video\"") && list.Children.Count > 0), "LIVE: connector search finds video tools");
        await Shot("4-connectors-video");
        Tab("Packs").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(await Until(() => list.Children.Count == StoreCatalog.Packs.Length), "LIVE: the Packs tab lists every pack");
        await Shot("5-packs");
        Tab("Skills").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(await Until(() => status.Text.Contains("match \"video\"") || status.Text.StartsWith("Skills are")), "LIVE: going back to Skills loads again");
        dialog.Close(); window.Close();
    }

    private static void SecondBrain(string folder)
    {
        var vault = Path.Combine(folder, "brain"); var old = Path.Combine(folder, "old-library"); var config = Path.Combine(folder, "obsidian", "obsidian.json");
        Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "MAIN.md"), "keep me");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!); File.WriteAllText(config, "{\"vaults\":{\"a1\":{\"path\":\"C:\\\\other\",\"ts\":1,\"open\":true}}}");
        MainWindow.CreateVault(vault, old); MainWindow.RegisterVault(vault, config); MainWindow.RegisterVault(vault, config);
        var vaults = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!["vaults"]!.AsObject();
        Check(Directory.Exists(Path.Combine(vault, ".obsidian")) && Directory.Exists(Path.Combine(vault, "wiki")) && File.ReadAllText(Path.Combine(vault, "MAIN.md")) == "keep me",
            "The second brain vault is created as an Obsidian vault and keeps the old Library notes");
        Check(vaults.Count == 2 && vaults.Single(v => v.Value!["path"]!.GetValue<string>() == vault).Value!["open"]!.GetValue<bool>() && vaults["a1"]!["open"] is null,
            "The vault is registered in Obsidian once, opens by default, and other vaults are kept");

        // The template: rules, prompt, index and a blank profile; seeding fills gaps and never overwrites.
        var template = BrainTemplateSource();
        var fresh = Path.Combine(folder, "fresh");
        MainWindow.CreateVault(fresh, Path.Combine(folder, "none"), template);
        Check(new[] { "CLAUDE.md", "AGENTS.md", "README.md", "prompts/translate.md", "wiki/index.md", "wiki/_log.md", "wiki/personal/profile.md", "raw/research/.gitkeep", "archive/.gitkeep", "projects/.gitkeep" }
                .All(f => File.Exists(Path.Combine(fresh, f))),
            "A new second brain gets the rules, translate prompt, index, run log, profile and folders from the template");
        var mine = Path.Combine(folder, "mine");
        Directory.CreateDirectory(Path.Combine(mine, "wiki")); File.WriteAllText(Path.Combine(mine, "CLAUDE.md"), "my rules"); File.WriteAllText(Path.Combine(mine, "wiki", "index.md"), "my index");
        var added = MainWindow.SeedVault(mine, template);
        Check(File.ReadAllText(Path.Combine(mine, "CLAUDE.md")) == "my rules" && File.ReadAllText(Path.Combine(mine, "wiki", "index.md")) == "my index"
                && File.Exists(Path.Combine(mine, "prompts", "translate.md")) && added > 0 && MainWindow.SeedVault(mine, template) == 0,
            "Attaching a vault adds only what is missing and keeps the user's own CLAUDE.md and index");

        // Setup only: the template never carries anyone's personal notes, names, companies or machines.
        var personal = new System.Text.RegularExpressions.Regex(@"\b(trevor|trevo|tyler|home ?pros|selltohomepros|compr|clozr|buyr|talkr|findr|jarvis|nealcaffery|san antonio)\b|100\.(87|92)\.\d",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var leaks = Directory.GetFiles(template, "*", SearchOption.AllDirectories).Where(f => personal.IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(template, f)).ToArray();
        Check(leaks.Length == 0, "The second brain template holds no personal info" + (leaks.Length > 0 ? ": " + string.Join(", ", leaks) : ""));
        Check(!Directory.EnumerateDirectories(template, "*", SearchOption.AllDirectories).Any(d => Path.GetFileName(d) is "__pycache__" or ".git" or ".claude")
                && File.ReadAllLines(Path.Combine(template, "wiki", "personal", "profile.md")).Contains("- Name:"),
            "The template ships no caches, git history or skills, and the profile starts blank");
        Check(SkillStack.All.All(s => !s.Connectors.Contains("obsidian")), "No skill stack turns on the Obsidian API-key connector");

        // Capture: each chat message lands in raw/agentdeck once; as-is vaults and vaults without raw/ are left alone.
        var t0 = new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);
        var chat = new List<Entry> { new("You", "How do I renew the lease?", [], t0), new("Codex", "Call the landlord first.", [], t0.AddMinutes(1)) };
        var captured = Path.Combine(fresh, "raw", "agentdeck");
        var last = SecondBrainServices.Capture(fresh, "c1", "Lease renewal", chat, null);
        var again = SecondBrainServices.Capture(fresh, "c1", "Lease renewal", chat, last);
        chat.Add(new("You", "And the deposit?", [], t0.AddMinutes(5)));
        var more = SecondBrainServices.Capture(fresh, "c1", "Lease renewal", chat, last);
        var notes = Directory.GetFiles(captured);
        Check(last == t0.AddMinutes(1) && again is null && more == t0.AddMinutes(5) && notes.Length == 2
                && notes.Count(f => File.ReadAllText(f).Contains("Call the landlord first.")) == 1 && notes.Count(f => File.ReadAllText(f).Contains("And the deposit?")) == 1,
            "Chat capture writes each message to raw/agentdeck once, and a later capture holds only the new messages");
        Check(SecondBrainServices.Capture(fresh, "c2", "Agent only", [new("Codex", "Routine ran.", [], t0)], null) is null && Directory.GetFiles(captured).Length == 2,
            "A chat with nothing from the user is not captured");
        var modes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [mine] = false };
        Check(MainWindow.CaptureAllowed(true, fresh, modes) && !MainWindow.CaptureAllowed(true, mine, modes) && !MainWindow.CaptureAllowed(false, fresh, modes)
                && !MainWindow.CaptureAllowed(true, Path.Combine(folder, "no-raw"), modes),
            "Capture skips vaults used as they are, vaults without raw/, and is off when the setting is off");

        // Claude Code hook: replaces an old capture hook and the kit's stray null, keeps everything else.
        var claudeSettings = Path.Combine(folder, "claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(claudeSettings)!);
        File.WriteAllText(claudeSettings, "{\"model\":\"opus\",\"hooks\":{\"SessionEnd\":[null,{\"hooks\":[{\"type\":\"command\",\"command\":\"other.exe\"}]},{\"hooks\":[{\"type\":\"command\",\"command\":\"python old/session_to_md.py\"}]}],\"Stop\":[{\"hooks\":[]}]}}");
        SecondBrainServices.InstallClaudeHook(claudeSettings, fresh, "python");
        var hooked = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(claudeSettings))!;
        var sessionEnd = hooked["hooks"]!["SessionEnd"]!.AsArray();
        Check(hooked["model"]!.GetValue<string>() == "opus" && hooked["hooks"]!["Stop"] is not null && sessionEnd.Count == 2 && sessionEnd.All(h => h is not null)
                && sessionEnd[0]!.ToJsonString().Contains("other.exe") && sessionEnd[1]!.ToJsonString().Contains(Path.Combine(fresh, "scripts", "session_to_md.py").Replace('\\', '/'))
                && File.Exists(claudeSettings + ".bak"),
            "The Claude Code capture hook replaces the old one, drops nulls, keeps other hooks and settings, and backs up the file");

        // Second brain search: keyless local connector reaches agents only while qmd answers.
        var brainOn = new[] { new ConnectorState("brain", true, null) };
        Connectors.BrainUp = false; Connectors.Apply(brainOn);
        var whenDown = Connectors.Active.Any(a => a.Id == "brain");
        Connectors.BrainUp = true; Connectors.Apply(brainOn);
        var whenUp = Connectors.Active.FirstOrDefault(a => a.Id == "brain");
        Connectors.BrainUp = false; Connectors.Apply([]);
        Check(!whenDown && whenUp.Url == SecondBrainServices.SearchUrl && whenUp.Headers.Length == 0 && Connectors.All.Single(c => c.Id == "brain").Keyless,
            "Second brain search needs no key and is handed to agents only while qmd is running");
        Check(SecondBrainServices.CollectionFor([("wiki", "Collection: wiki\n  Path:     " + Path.Combine(fresh, "wiki") + "\n"), ("notes", "Path: C:\\elsewhere")], Path.Combine(fresh, "wiki") + "\\") == "wiki"
                && SecondBrainServices.CollectionFor([("notes", "Path: C:\\elsewhere")], Path.Combine(fresh, "wiki")) is null
                && SecondBrainServices.NodeMajor("v22.19.0\n") == 22 && SecondBrainServices.NodeMajor("") == 0,
            "qmd setup reuses a collection that already indexes the vault and reads the Node.js version");

        // Bubble header names the model Smart routing chose, not just the engine.
        var sized = new SmartPlan(Tier.Heavy, "rules", false, "opus", "high", "Auto");
        Check(MainWindow.ModelLabel(Agent.Claude, null, null, sized) == "opus"
                && MainWindow.ModelLabel(Agent.Claude, null, new AgentProfile("a", "A", "Claude Sonnet", null, ""), sized) == "sonnet"
                && MainWindow.ModelLabel(Agent.Codex, null, new AgentProfile("b", "B", "Codex · gpt-x", null, ""), sized) == "gpt-x · high"
                && MainWindow.ModelLabel(Agent.Hermes, null, null, null, "qwen3.5:9b") == "qwen3.5:9b"
                && MainWindow.ModelLabel(Agent.Gemini, null, null, sized) is null,
            "Reply headers name the model the router or agent picked (Claude size, Codex model and effort, Hermes model)");
    }

    // The template as committed in the repo, so the privacy scan checks what ships.
    private static string BrainTemplateSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "AgentDeck", "SecondBrain", "template"))) return Path.Combine(dir.FullName, "src", "AgentDeck", "SecondBrain", "template");
        return MainWindow.BrainTemplate;
    }

    private static async Task RunAsync(string folder)
    {
        await GeneralWorkspaceChecks.UiAsync(folder);
        ProjectSessions(folder);
        ModelPickers(folder);
        SecondBrain(folder);
        await Toolkit(folder);
        await Store(folder);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var repo = Path.Combine(folder, "review-repo"); Directory.CreateDirectory(repo);
        await Git(repo, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "notes.md"), "keep\nold\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "before old name.txt"), "same\n");
        await Git(repo, "add", ".");
        await Git(repo, "-c", "user.name=Smoke", "-c", "user.email=smoke@example.invalid", "-c", "commit.gpgSign=false", "commit", "-m", "fixture");
        await Git(repo, "switch", "-c", "review");
        await File.WriteAllTextAsync(Path.Combine(repo, "notes.md"), "keep\nnew\nextra\n");
        await Git(repo, "add", "notes.md");
        await File.AppendAllTextAsync(Path.Combine(repo, "notes.md"), "later\n");
        await Git(repo, "mv", "before old name.txt", "after new name.txt");
        await File.WriteAllTextAsync(Path.Combine(repo, "new space ü.md"), "fresh\n");
        await File.WriteAllBytesAsync(Path.Combine(repo, "image.bin"), [0, 1, 2]);
        var snapshot = await GitChanges.ReadAsync(repo, false, timeout.Token);
        var notes = snapshot.Files.Single(f => f.Path == "notes.md");
        Check(notes.Added == 3 && notes.Removed == 1, "Changes counts combine staged and unstaged edits against HEAD");
        Check(snapshot.Files.Single(f => f.Path == "after new name.txt").Previous == "before old name.txt", "NUL-delimited status preserves renamed paths containing spaces");
        Check(snapshot.Files.Single(f => f.Path == "new space ü.md").Added == 1 && snapshot.Files.Single(f => f.Path == "image.bin").Binary, "Untracked Unicode filenames and binary files appear with accurate metadata");
        var patch = await GitChanges.DiffAsync(snapshot, notes, timeout.Token);
        Check(patch.Contains("-old") && patch.Contains("+new") && patch.Contains("+later"), "Selecting a tracked file produces its combined real diff");
        await Git(repo, "branch", "--set-upstream-to", "main");
        var branch = await GitChanges.ReadAsync(repo, true, timeout.Token);
        Check(branch.Upstream == "main" && branch.Files.Any(f => f.Path == "notes.md"), "Branch comparison resolves the configured upstream and merge base");
        var unborn = Path.Combine(folder, "unborn-repo"); Directory.CreateDirectory(unborn); await Git(unborn, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(unborn, "first.txt"), "first\n");
        Check((await GitChanges.ReadAsync(unborn, false, timeout.Token)).Files.Single().Added == 1, "Changes works before the repository has its first commit");

        using var store = new DeckStore(Path.Combine(folder, "feature-views.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true, AutoSkills: false));
        store.Save("projects", new List<Project> { new("general", "Review workspace", repo, "General") });
        var window = new MainWindow(store, folder);
        window.ShowTool("Changes", false); await window.LoadChanges();
        var filter = (TextBox)typeof(MainWindow).GetField("changeFilter", Flags)!.GetValue(window)!;
        var list = (ListBox)typeof(MainWindow).GetField("changeList", Flags)!.GetValue(window)!;
        filter.Text = "notes.md";
        await (Task)typeof(MainWindow).GetMethod("ShowSelectedDiff", Flags)!.Invoke(window, null)!;
        var codeLines = (ListBox)typeof(MainWindow).GetField("changeLines", Flags)!.GetValue(window)!;
        var shown = codeLines.Items.OfType<ListBoxItem>().Select(i => i.Tag).OfType<MainWindow.DiffLine>().ToList();
        Check(list.Items.Count == 1 && shown.Any(l => l is { Kind: '+', Text: "later", New: 4 }) && shown.Any(l => l is { Kind: '-', Text: "old", Old: 2 })
            && shown.Any(l => l is { Kind: ' ', Text: "keep", Old: 1, New: 1 }) && codeLines.Items.OfType<ListBoxItem>().Any(i => i.Background is SolidColorBrush),
            "Changes shows the whole file as numbered code lines with added and removed lines colored");
        var keepRow = codeLines.Items.OfType<ListBoxItem>().First(i => i.Tag is MainWindow.DiffLine { Text: "keep" });
        typeof(MainWindow).GetMethod("OpenLineActions", Flags)!.Invoke(window, [keepRow]);
        Capture(window, "changes-line-actions");
        var box = codeLines.Items.OfType<ListBoxItem>().Where(i => i.Tag as string == "line-actions").SelectMany(Children).OfType<TextBox>().Single();
        Check(codeLines.Items.IndexOf(keepRow) + 1 == codeLines.Items.IndexOf(codeLines.Items.OfType<ListBoxItem>().Single(i => i.Tag as string == "line-actions")), "Clicking a code line opens a comment and edit box right under it");
        box.Text = "Explain why this stays";
        box.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window) ?? new HwndSource(0, 0, 0, 0, 0, "smoke", IntPtr.Zero), 0, System.Windows.Input.Key.Enter) { RoutedEvent = UIElement.PreviewKeyDownEvent });
        Check(store.Load<List<ChangeComment>>("change-comments:general", []) is [{ Path: "notes.md", Text: "Explain why this stays", Code: [{ Text: "keep", New: 1 }] }] &&
            codeLines.Items.OfType<ListBoxItem>().Any(i => i.Tag is ChangeComment) && !codeLines.Items.OfType<ListBoxItem>().Any(i => i.Tag as string == "line-actions"),
            "A line comment is pinned under its line and saved with the file, line number and code");
        var notesPath = Path.Combine(repo, "notes.md");
        MainWindow.ReplaceLine(notesPath, 4, "later", "later, edited");
        Check(await File.ReadAllTextAsync(notesPath) == "keep\nnew\nextra\nlater, edited\n", "Editing a line rewrites only that line of the file");
        var crlf = Path.Combine(folder, "crlf.txt"); await File.WriteAllBytesAsync(crlf, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("a\r\nb\r\n")]);
        MainWindow.ReplaceLine(crlf, 2, "b", "B");
        var refused = false; try { MainWindow.ReplaceLine(crlf, 1, "stale", "x"); } catch (InvalidOperationException) { refused = true; }
        Check(System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(crlf)) == "\uFEFFa\r\nB\r\n" && refused, "Line edits keep the BOM and CRLF endings and refuse when the file changed since it was shown");
        filter.Text = "";
        typeof(MainWindow).GetMethod("ToggleChangesExpanded", Flags)!.Invoke(window, null);
        Capture(window, "changes-expanded");
        Check(((Border)window.FindName("ChangesOverlay")).Visibility == Visibility.Visible, "Changes expands into the full review workspace");
        typeof(MainWindow).GetMethod("ToggleChangesExpanded", Flags)!.Invoke(window, null);
        Check(((Border)window.FindName("ChangesOverlay")).Child is null, "Returning to chat restores the same Changes control");
        window.ShowTool("Activity", false);
        ((StackPanel)window.FindName("Conversation")).Children.Clear();
        var rawPlan = JsonSerializer.Serialize(new { tasks = new[] { new { id = "research", title = "Review the strongest video ideas", objective = "Compare the hook, audience questions and evidence in each example. Return a useful shortlist with sources.", acceptance = "Each idea includes a source, a clear angle and a reason it fits the audience.", dependsOn = Array.Empty<string>() } } });
        var planned = (TextBox)typeof(MainWindow).GetMethod("RenderEntry", Flags)!.Invoke(window, [new Entry("Codex · Codex · Worktree plan", rawPlan, [])])!;
        Check(((Panel)planned.Parent).Children.OfType<FrameworkElement>().Any(x => x.Tag as string == "work-plan") && planned.Text.Length == 0,
            "Structured task plans render task cards with completion criteria instead of a raw JSON bubble");
        Check(MainWindow.ReadPlan("{\"tasks\":[{\"title\":\"bad\"}]}") is null && MainWindow.ReadPlan("{\"other\":1}") is null && MainWindow.DisplayAuthor("Codex · Codex · Worktree plan") == "Codex · Worktree plan", "Malformed task JSON falls back safely and duplicate provider labels are removed");
        Capture(window, "plan-card");

        var png = Path.Combine(folder, "preview-fixture.png");
        var pixels = Enumerable.Range(0, 320 * 180).SelectMany(i => new byte[] { (byte)(i % 255), 140, 20, 255 }).ToArray();
        var image = BitmapSource.Create(320, 180, 96, 96, PixelFormats.Bgra32, null, pixels, 320 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var file = File.Create(png)) encoder.Save(file);
        var attachment = Media.Import(png, folder);
        var thumb = await Media.ThumbnailAsync(attachment);
        Check(thumb is { IsFrozen: true, PixelWidth: <= 480 }, "Image preview is a real, bounded thumbnail that can be reused across UI threads");
        using (File.Open(attachment.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Check(await Media.ThumbnailAsync(new("missing.png", Path.Combine(folder, "missing.png"), 0, 10, 10)) is null, "Missing attachment previews fail without crashing the conversation");
        var drafts = (List<Attachment>)typeof(MainWindow).GetField("draft", Flags)!.GetValue(window)!;
        drafts.Add(attachment);
        if (ToolPath.Find("ffmpeg") is not null)
        {
            var clip = Path.Combine(folder, "preview-fixture.mp4");
            using var cli = new ProviderProcess("ffmpeg", folder, ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=0x00AACC:s=160x90:d=0.3", "-c:v", "libx264", "-pix_fmt", "yuv420p", clip]);
            await cli.ReadAllAsync(timeout.Token);
            if (await cli.ExitAsync(timeout.Token) != 0) throw await cli.FailureAsync("video fixture", timeout.Token);
            var video = Media.Import(clip, folder); var frame = await Media.ThumbnailAsync(video);
            Check(video.IsVideo && !video.IsImage && frame is not null && video.Detail.Contains("transcribed"), "Video attachment shows a decoded real frame and says its speech is transcribed");
            drafts.Add(video);
            var context = (string)typeof(MainWindow).GetMethod("BuildContext", Flags)!.Invoke(window, ["What is attached?", new List<Attachment> { video }, 26000])!;
            Check(context.Contains("Attached video") && !context.Contains("ftyp"), "Videos go to the model as a transcript, never as binary data, and do not block chat");
            if (Environment.GetEnvironmentVariable("AGENTDECK_LIVE_VIDEO") is not null)
            {
                var owner = new Window { Title = "AgentDeck media check", Width = 300, Height = 150 };
                owner.Show();
                Media.PreviewVideo(owner, video);
                var previewWindow = Application.Current.Windows.Cast<Window>().Single(w => w.Title == video.Name);
                try
                {
                    var player = Children(previewWindow).OfType<MediaElement>().Single();
                    var until = DateTime.UtcNow.AddSeconds(8);
                    while (player.NaturalVideoWidth == 0 && DateTime.UtcNow < until) await Task.Delay(50);
                    Check(player.NaturalVideoWidth == 160 && player.NaturalVideoHeight == 90, "LIVE: native video preview opens and decodes the MP4 fixture");
                    var play = Children(previewWindow).OfType<Button>().Single(b => b.Content as string == "Play / pause");
                    play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(player.Volume == 1, "LIVE: preview play control enables playback on demand");
                }
                finally { previewWindow.Close(); owner.Close(); }
            }
        }
        typeof(MainWindow).GetMethod("RefreshDraft", Flags)!.Invoke(window, null);
        var strip = (WrapPanel)window.FindName("DraftAttachments");
        var previewImages = new List<Image>();
        foreach (var button in strip.Children.OfType<Grid>().Select(g => g.Children.OfType<Button>().First()))
        {
            previewImages.Add(((StackPanel)button.Content).Children.OfType<Grid>().Single().Children.OfType<Image>().Single());
            button.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        }
        var waitUntil = DateTime.UtcNow.AddSeconds(12);
        while (previewImages.Any(i => i.Source is null) && DateTime.UtcNow < waitUntil) await Task.Delay(30);
        Check(previewImages.Count > 0 && previewImages.All(i => i.Source is not null), "Draft attachment controls load visible image and video thumbnails asynchronously");
        Capture(window, "attachment-previews");
        var link = new GitHubLink("fixture", "personal-account", "example/long-repository-name-for-responsive-testing", repo);
        store.Save("github-accounts", new List<GitHubAccount> { new("personal-account", Connectors.Protect("fixture-personal")), new("work-account", Connectors.Protect("fixture-work")) });
        store.Save("github-repositories", new List<GitHubLink> { link });
        window.LinkChatRepository(link);
        Check(store.Load<List<Project>>("projects", []).Single(p => p.Id == "general").Repository == link.Id, "GitHub repository and account binding persists with the chat");
        await Git(repo, "remote", "add", "origin", link.Url);
        WorkspaceSession? githubSession = null;
        using (githubSession = new WorkspaceSession { Root = repo, ProjectId = "general", Repository = link, Needs = TaskNeeds.Analyze("git status", null, false),
            Invoke = (name, arguments, ct) => (Task<string>)typeof(MainWindow).GetMethod("WorkspaceTool", Flags)!.Invoke(window, [name, arguments, githubSession!, ct])! })
        {
            var actualStatus = await githubSession.CallAsync("github_status", [], CancellationToken.None);
            using var parsedStatus = JsonDocument.Parse(actualStatus);
            Check(parsedStatus.RootElement.Str("Branch") == "review", "A chat's GitHub status tool executes the real native repository handler");
            store.Save("github-repositories", new List<GitHubLink> { link with { Account = "work-account" } });
            var mismatchDenied = false;
            try { await githubSession.CallAsync("github_status", [], CancellationToken.None); } catch (UnauthorizedAccessException) { mismatchDenied = true; }
            Check(mismatchDenied, "An in-flight chat cannot silently switch its GitHub account binding");
            store.Save("github-repositories", new List<GitHubLink> { link });
        }
        typeof(MainWindow).GetMethod("ShowGitHub", Flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        var body = (StackPanel)window.FindName("SettingsBody");
        Check(body.Children.OfType<Border>().Count() == 4, "GitHub panel includes accounts, repository connection, sync and reviewed commits");
        foreach (var width in new[] { 960, 1440, 3440 })
        {
            Capture(window, "github-" + width, width);
            Check(Children(body).OfType<Button>().All(b => b.ActualWidth <= body.ActualWidth + 1), "GitHub controls fit without horizontal overlap at " + width + " DIP");
        }
        {
            // Dead-button sweep: every Button reachable in the window and each drawer must do something when clicked.
            static IEnumerable<object> Logical(object node) => node is DependencyObject d ? LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(c => Logical(c).Prepend(c)) : [];
            static bool Wired(Button b)
            {
                if (b.Command is not null) return true;
                var handlers = typeof(UIElement).GetProperty("EventHandlersStore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(b);
                return handlers?.GetType().GetMethod("GetRoutedEventHandlers")!.Invoke(handlers, [System.Windows.Controls.Primitives.ButtonBase.ClickEvent]) is Array { Length: > 0 };
            }
            static string Name(Button b) => b.Content as string ?? b.ToolTip as string ?? System.Windows.Automation.AutomationProperties.GetName(b) ?? b.Name;
            var dead = new List<string>();
            void Sweep(string where) => dead.AddRange(Logical(window).OfType<Button>().Where(b => !Wired(b)).Select(b => where + ": " + Name(b)));
            Sweep("Window");
            foreach (var page in new[] { "ShowConnectors", "ShowGitHub", "ShowSettings" })
            {
                typeof(MainWindow).GetMethod(page, Flags)!.Invoke(window, [window, new RoutedEventArgs()]);
                Sweep(page);
            }
            Check(dead.Count == 0, "Every button in the window and the Connectors, GitHub and Settings drawers has a click action" + (dead.Count == 0 ? "" : ": dead " + string.Join(", ", dead.Distinct())));
        }
        var setupAgent = new AgentProfile("setup-fixture", "New agent", "Auto", "Auto", Onboarding: true, Repository: link.Id);
        store.Save("agents", new List<AgentProfile> { setupAgent }); store.Save("active-agent", "New agent");
        typeof(MainWindow).GetMethod("LoadAgents", Flags)!.Invoke(window, null);
        window.NewChat();
        Check(store.Load<List<Project>>("projects", []).First() is { Repository: "fixture" } chat && chat.Root == repo, "New agent chats inherit their configured repository and checkout");
        var setup = typeof(MainWindow).GetMethod("HandleAgentSetup", Flags)!;
        setup.Invoke(window, ["Call you Searchlight"]);
        Check(window.ActiveAgent is { Name: "Searchlight", Onboarding: true, Role: "" }, "A name-only onboarding reply asks for the agent's role next");
        setup.Invoke(window, ["My SEO and AEO agent for evidence-based search optimization"]);
        var suggested = window.RecommendAgentStack("My SEO and AEO agent for evidence-based search optimization");
        Check(window.ActiveAgent is { Onboarding: false, Skills.Length: >= 4 } ready && Thinker.Parse(ready.Thinker) is not null && ready.Thinker == suggested.Thinker && ready.Worker == suggested.Worker && window.AgentKnowledge(ready).Contains("Use routine_create"), "Conversational setup saves the recommended stack and baseline instructions");
        window.EditAgent(window.ActiveAgent);
        var importedNote = Path.Combine(folder, "agent-role-note.md"); File.WriteAllText(importedNote, "Remember to cite search evidence.");
        Check((bool)typeof(MainWindow).GetMethod("ImportAgentDrop", Flags)!.Invoke(window, [new[] { importedNote }])!, "Markdown drops are handled by the open agent editor");
        Capture(window, "agent-setup");
        typeof(MainWindow).GetMethod("ShowCommunications", Flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        foreach (var width in new[] { 960, 1440, 3440 }) { Capture(window, "email-phone-" + width, width); Check(Children((StackPanel)window.FindName("SettingsBody")).OfType<Button>().All(b => b.ActualWidth <= 332), "Email and phone controls fit at " + width + " DIP"); }
        typeof(MainWindow).GetMethod("ShowHermes", Flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        Capture(window, "hermes-setup");
        window.Close();
    }
}
