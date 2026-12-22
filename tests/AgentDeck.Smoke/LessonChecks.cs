using System.IO;
using AgentDeck;

// Lesson tests: scripted models only, except LiveAsync, which is run by hand.
internal static class LessonChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    // Answers every lesson task correctly, found by the task text inside the prompt.
    private static async Task<string> Right(string prompt, CancellationToken ct)
    {
        foreach (var f in Arena.LessonFixtures)
            if (prompt.EndsWith(f.Begin("").Prompt, StringComparison.Ordinal)) return (await f.SolveAsync("", prompt, ct)).Text;
        throw new InvalidOperationException("Unknown prompt");
    }

    public static async Task RunAsync()
    {
        var ct = CancellationToken.None;
        Check(Arena.LessonFixtures.GroupBy(f => f.Capability).All(g => g.Count() == 10) && Arena.LessonFixtures.All(f => f.Holdout) &&
            Arena.LessonFixtures.Select(f => f.Begin("").Prompt).Distinct().Count() == 30, "Lessons are tested on 30 different tasks, 10 of each kind");
        Task<string> Helped(string p, CancellationToken c) => p.Contains("magic") ? Right(p, c) : Task.FromResult("no");
        Task<string> Hurt(string p, CancellationToken c) => p.Contains("magic") ? Task.FromResult("no") : Right(p, c);
        Task<string> Mixed(string p, CancellationToken c) => p.Contains("Triage") == p.Contains("magic") ? Right(p, c) : Task.FromResult("no");
        Check((await LessonTrial.RunAsync("- magic", Helped, ct)).Verdict == LessonVerdict.Helped, "A lesson that turns wrong answers right is marked as helpful");
        Check((await LessonTrial.RunAsync("- magic", Hurt, ct)).Verdict == LessonVerdict.Hurt, "A lesson that turns right answers wrong is marked as harmful");
        Check((await LessonTrial.RunAsync("- magic", Mixed, ct)).Verdict == LessonVerdict.Hurt, "A lesson that helps one kind of task and breaks another is harmful");
        Check((await LessonTrial.RunAsync("- magic", Right, ct)) is { Verdict: LessonVerdict.Unproven, Note: var note } && note.Contains("20 to 20 of 20"), "A lesson that changes nothing is unproven, with its scores");
        var bare = 0;
        await LessonTrial.RunAsync("- magic", (p, c) => { if (!p.StartsWith("Field guide", StringComparison.Ordinal)) bare++; return Right(p, c); }, ct);
        Check(bare == 0, "The run without the lesson gets a filler line, so extra text alone cannot win");
        var calls = 0;
        var stopped = false;
        try { await LessonTrial.RunAsync("- magic", (p, c) => ++calls > 7 ? throw new IOException("gone") : Right(p, c), ct); } catch (InvalidOperationException) { stopped = true; }
        Check(stopped && calls == 8, "A model that stops answering ends the test with no verdict");

        LocalModel M(string name, long bytes, bool loaded = false, string source = "local") => new(name, ["completion"], Source: source, Bytes: bytes, Loaded: loaded) { GgufPath = source == "local" ? "x.gguf" : null };
        var models = new[] { M("remote", 1, true, "peer"), M("big", 9), M("small", 2), M("warm", 5, true) };
        Check(MainWindow.LessonModel(models, "big")?.Name == "big" && MainWindow.LessonModel(models, null)?.Name == "warm" && MainWindow.LessonModel(models, "remote")?.Name == "warm" &&
            MainWindow.LessonModel(models[..1], null) is null, "Only a model on this PC tests lessons");

        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-lessons", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        const string say = "ok\n```field-guide\n- magic\n```";
        string[] Guide(MainWindow w) => File.Exists(Path.Combine(w.Library, "FIELD_GUIDE.md")) ? File.ReadAllLines(Path.Combine(w.Library, "FIELD_GUIDE.md")) : [];
        TestWindow.Run(Path.Combine(folder, "off"), (w, _) =>
        {
            w.Learn(say);
            Check(!new Settings().TestLessons && Guide(w).Contains("- magic") && w.Lessons.Length == 0, "Off by default: a lesson joins the field guide at once, as before");
            return Task.CompletedTask;
        });
        TestWindow.Run(Path.Combine(folder, "on"), async (w, _) =>
        {
            (w.LessonPause, w.TestLessonModel) = (TimeSpan.Zero, Helped);
            w.Learn(say);
            Check(w.Lessons.Length == 1 && !Guide(w).Contains("- magic"), "On: a new lesson waits for its test");
            await w.LessonsForTests;
            Check(w.Lessons is [{ Verdict: LessonVerdict.Helped }] && !Guide(w).Contains("- magic"), "A lesson that wins is marked as helpful and still waits for the user");
            w.KeepLesson(w.Lessons[0]);
            Check(w.Lessons.Length == 0 && Guide(w).Contains("- magic"), "The user keeps it and it joins the field guide");
            w.TestLessonModel = Right;
            w.Learn(say.Replace("magic", "plain"));
            await w.LessonsForTests;
            Check(w.Lessons is [{ Verdict: LessonVerdict.Unproven }] && !Guide(w).Contains("- plain"), "A lesson that does not win waits for the user too");
            w.Learn(say.Replace("magic", "plain"));
            Check(w.Lessons is [{ Verdict: LessonVerdict.Unproven }], "The same lesson is not queued or tested twice");
            w.Invoke("EditSettings", "Second brain");
            if (Environment.GetEnvironmentVariable("LESSON_SHOT") is { Length: > 0 } shot) await ShootAsync(w, shot);
            var list = (System.Windows.Controls.StackPanel)w.Invoke("LessonList")!;
            var keep = list.Children.OfType<System.Windows.Controls.StackPanel>().Single().Children.OfType<System.Windows.Controls.Button>().First();
            Check(System.Windows.Automation.AutomationProperties.GetName(keep) == "Keep lesson: plain", "Each lesson button names its lesson for a screen reader");
            keep.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check(w.Lessons.Length == 0 && list.Children.Count == 0 && Guide(w).Contains("- plain"), "Keep lesson adds a lesson that did not win and clears its row");
            w.Learn(say.Replace("magic", "private"), local: true);
            Check(w.Lessons.Length == 0 && !Guide(w).Contains("- private"), "A lesson from a local-only chat is never queued for, or added to, the shared guide");
            w.TestLessonModel = (_, _) => throw new IOException("gone");
            w.Learn(say.Replace("magic", "later"));
            await w.LessonsForTests;
            Check(w.Lessons is [{ Verdict: LessonVerdict.Waiting }], "A failed model leaves the lesson waiting");
            w.DropLesson(w.Lessons[0]);
            w.Learn(say.Replace("magic", "from the user"), fromUser: true);
            Check(w.Lessons.Length == 0 && Guide(w).Contains("- from the user"), "The user's own feedback is saved without a test");
        }, new Settings(CodexPaused: true, SetupComplete: true, UpdateNotify: false, TestLessons: true), show: true);
        try { Directory.Delete(folder, true); } catch (IOException) { }
    }

    // LESSON_SHOT=file.png saves how the settings page looks.
    private static async Task ShootAsync(MainWindow w, string file)
    {
        var panel = (System.Windows.FrameworkElement)w.FindName("SettingsPanel");
        var box = Boxes(panel).First(c => c.Content is System.Windows.Controls.TextBlock t && t.Text.StartsWith("Test each new lesson", StringComparison.Ordinal));
        for (System.Windows.DependencyObject? p = box; p is not null; p = System.Windows.LogicalTreeHelper.GetParent(p)) if (p is System.Windows.UIElement e) e.Visibility = System.Windows.Visibility.Visible;
        await Task.Delay(600);
        ((System.Windows.FrameworkElement)box.Parent).BringIntoView();
        await Task.Delay(600);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth * 2, (int)panel.ActualHeight * 2, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawRectangle(new System.Windows.Media.VisualBrush(panel), null, new(0, 0, panel.ActualWidth, panel.ActualHeight));
        bmp.Render(visual);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var stream = File.Create(file);
        png.Save(stream);
    }

    private static IEnumerable<System.Windows.Controls.CheckBox> Boxes(System.Windows.DependencyObject root) =>
        System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>().SelectMany(c => (c is System.Windows.Controls.CheckBox b ? new[] { b } : []).Concat(Boxes(c)));

    /// <summary>By hand: --lesson-live "model name" "lesson text", on a real local model.</summary>
    public static async Task LiveAsync(string modelName, string lesson)
    {
        var model = (await LocalInference.DiscoverAsync(CancellationToken.None)).First(m => GoingDark.OnPc(m) && m.Name.Contains(modelName, StringComparison.OrdinalIgnoreCase));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (verdict, note) = await LessonTrial.RunAsync("- " + lesson, async (p, c) => (await LocalInference.RunAsync(model, p, [], _ => { }, c)).Text, CancellationToken.None);
        Console.WriteLine($"LIVE {model.Name}: {verdict} in {clock.Elapsed.TotalSeconds:F0} s. {note}");
    }
}
