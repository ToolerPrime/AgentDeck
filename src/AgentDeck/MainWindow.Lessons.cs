using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

// Lesson tests (off by default): a lesson an agent writes is tried on Arena tasks by a model on this PC, then waits here for the user to keep or drop it.
public partial class MainWindow
{
    private const int MaxLessons = 50;
    private readonly CancellationTokenSource lessonStop = new();
    private Task lessonWork = Task.CompletedTask;
    internal TimeSpan LessonPause = TimeSpan.FromMinutes(2); // lets a chat's follow-up go first, and the model list load after a start
    internal Func<string, CancellationToken, Task<string>>? TestLessonModel;

    internal Lesson[] Lessons => store.Load(LessonTrial.StoreKey, Array.Empty<Lesson>());

    private static bool SameLesson(Lesson a, Lesson b) => a.File == b.File && a.Text == b.Text;

    /// <summary>Saves what the model that finished a task wrote for the one that failed it, and says so in the chat. A lesson from a local-only chat or a project
    /// team stays with that project's own notes, and one that must be tested first joins that list, as every lesson does.</summary>
    private void TeachModel(string failed, string? lesson, string from, string projectId, bool localOnly)
    {
        if (lesson is null || failed == from) return;
        try
        {
            if (localOnly || TeamScoped(projectId) || settings.TestLessons) Learn($"```field-guide\n- For {failed}: {lesson}\n```", projectId, localOnly);
            else ModelLessons.Add(failed, lesson, from);
            Log($"{from} taught {failed} a lesson");
            if (project?.Id == projectId) Note($"{from} left a lesson for {failed}: {lesson}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Lesson not saved: " + ShortError(ex)); }
    }

    private void QueueLessons(string file, string[] lines)
    {
        var known = Lessons;
        var guide = File.Exists(file) ? File.ReadAllLines(file) : [];
        var fresh = lines.Distinct().Where(l => !guide.Contains(l) && !known.Any(k => k.File == file && k.Text == l)).Select(l => new Lesson(l, file, DateTimeOffset.Now)).ToArray();
        if (fresh.Length == 0) return;
        // A full list drops the oldest harmful lesson first, then unproven, then helpful, then untested ones.
        var all = known.Concat(fresh).ToList();
        while (all.Count > MaxLessons) all.Remove(all.MaxBy(l => l.Verdict)!);
        store.Save(LessonTrial.StoreKey, all.ToArray());
        Log($"{fresh.Length} new {(fresh.Length == 1 ? "lesson waits" : "lessons wait")} for a test before joining the field guide");
        StartLessonTests();
    }

    internal void StartLessonTests()
    {
        if (settings.TestLessons && lessonWork.IsCompleted && !lessonStop.IsCancellationRequested && Lessons.Any(l => l.Verdict == LessonVerdict.Waiting))
            lessonWork = TestLessonsAsync(lessonStop.Token);
    }

    internal Task LessonsForTests => lessonWork;

    private bool LessonsMayRun => !settings.LocalPaused && !preparing && live.Count == 0;

    private async Task TestLessonsAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(LessonPause, ct);
            while (settings.TestLessons && Lessons.FirstOrDefault(l => l.Verdict == LessonVerdict.Waiting) is { } lesson)
            {
                var ask = TestLessonModel;
                if (ask is null)
                {
                    if (LessonModel(roster.Models, settings.LocalModel) is not { } model) { Log("Lesson tests need a local model on this PC"); return; }
                    ask = async (prompt, c) => (await LocalInference.RunAsync(model, prompt, [], _ => { }, c)).Text;
                }
                // Each question waits for running chats, so a test holds the GPU for one short answer at most.
                async Task<string> Polite(string prompt, CancellationToken c)
                {
                    while (true)
                    {
                        var (on, free) = await Dispatcher.InvokeAsync(() => (settings.TestLessons, LessonsMayRun));
                        if (!on) throw new OperationCanceledException("Lesson tests were turned off.");
                        if (free) return await ask(prompt, c);
                        await Task.Delay(TimeSpan.FromSeconds(5), c);
                    }
                }
                var (verdict, note) = await Task.Run(() => LessonTrial.RunAsync(lesson.Text, Polite, ct), ct);
                if (!Lessons.Any(l => SameLesson(l, lesson))) continue; // the user kept or dropped it during the test
                store.Save(LessonTrial.StoreKey, Lessons.Select(l => SameLesson(l, lesson) ? l with { Verdict = verdict, Note = note } : l).ToArray());
                Log($"Lesson test: {verdict}. {note}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Log("Lesson test stopped, the lesson keeps waiting: " + ShortError(ex)); }
    }

    /// <summary>Only a model on this PC, so a test never costs money or sends a lesson out: the user's own pick, then a loaded one, then the smallest.</summary>
    internal static LocalModel? LessonModel(IEnumerable<LocalModel> models, string? chosen) =>
        models.Where(m => m.Completion && GoingDark.OnPc(m) && ModelCatalog.RentalGb(m.Name) <= 0)
            .OrderByDescending(m => m.Id == chosen || m.Name == chosen).ThenByDescending(m => m.Loaded).ThenBy(m => m.Bytes > 0 ? m.Bytes : long.MaxValue).FirstOrDefault();

    internal void KeepLesson(Lesson lesson)
    {
        AddToGuide(lesson.File, [lesson.Text]); // first, so a locked guide file leaves the lesson in the list
        DropLesson(lesson);
    }

    internal void DropLesson(Lesson lesson) => store.Save(LessonTrial.StoreKey, Lessons.Where(l => !SameLesson(l, lesson)).ToArray());

    private StackPanel LessonList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        void Paint()
        {
            list.Children.Clear();
            foreach (var lesson in Lessons.Reverse().OrderByDescending(l => l.Verdict == LessonVerdict.Helped))
            {
                list.Children.Add(new TextBlock { Text = lesson.Text.TrimStart('-', ' '), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 2) });
                list.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Muted"), Text = lesson.Verdict switch
                {
                    LessonVerdict.Helped => "Helped on practice tasks. ",
                    LessonVerdict.Hurt => "Made answers worse. ",
                    LessonVerdict.Unproven => "No clear difference. ",
                    _ => "Waiting for its test.",
                } + lesson.Note });
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                void Add(string label, Action<Lesson> act)
                {
                    var button = new Button { Content = label, Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 0, 8, 0) };
                    AutomationProperties.SetName(button, $"{label}: {lesson.Text.TrimStart('-', ' ')}");
                    button.Click += (_, _) =>
                    {
                        try { act(lesson); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { ComposerStatus.Text = "The lesson was not changed: " + ShortError(ex); }
                        Paint();
                    };
                    row.Children.Add(button);
                }
                Add("Keep lesson", KeepLesson);
                Add("Drop lesson", DropLesson);
                list.Children.Add(row);
            }
        }
        Paint();
        return list;
    }
}
