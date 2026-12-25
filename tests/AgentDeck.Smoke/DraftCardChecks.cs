using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentDeck;

// An outbound email shows in the chat as an editable draft; what the owner edits is what is sent, Discard sends nothing.
internal static class DraftCardChecks
{
    public static void Run(string folder)
    {
        using var store = new DeckStore(Path.Combine(folder, "draft.db"));
        store.Save("settings", new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true));
        var window = new MainWindow(store, folder);
        var review = typeof(MainWindow).GetMethod("ReviewInline", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var content = (StackPanel)window.FindName("Conversation");
        // Asked from the dispatcher, as the app does, so the answer resumes on the UI thread.
        Task<bool> Ask(System.Reflection.MethodInfo method, params object?[] with) => window.Dispatcher.InvokeAsync(() => (Task<bool>)method.Invoke(window, with)!).Task.Unwrap();
        static bool Wait(Task<bool> asked)
        {
            var frame = new DispatcherFrame();
            _ = asked.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            return asked.GetAwaiter().GetResult();
        }
        bool Answer(JsonObject args, Action<Border> act)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (content.Children.OfType<Border>().LastOrDefault() is not { } card) return;
                timer.Stop(); act(card);
            };
            timer.Start();
            return Wait(Ask(review, "Approve email send", "Review", args, "{}", CancellationToken.None));
        }
        static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
            LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T t ? [t] : Array.Empty<T>()).Concat(All<T>(c)));
        static void Press(Border card, string label) => All<Button>(card).First(b => b.Content as string == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var mail = new JsonObject { ["service"] = "email", ["action"] = "send", ["to"] = "a@example.com", ["subject"] = "Hi", ["text"] = "Draft", ["from_identity"] = "me@example.com" };
        var sent = Answer(mail, card =>
        {
            Require(All<TextBox>(card).Count() == 3, "The email draft card shows editable To, Subject and Body");
            All<TextBox>(card).Last().Text = "Edited body";
            Press(card, "Send");
        });
        Require(sent && mail["text"]!.ToString() == "Edited body" && !content.Children.OfType<Border>().Any(), "Send returns yes with the edited body, and the card leaves the chat");
        var discarded = Answer(new JsonObject { ["service"] = "email", ["to"] = "a@example.com", ["text"] = "x" }, card => Press(card, "Discard"));
        Require(!discarded, "Discard sends nothing");
        var download = Answer(new JsonObject { ["url"] = "https://example.com/a.pdf" }, card => Press(card, "Allow once"));
        Require(download, "Other approvals are an Allow once / Decline card in the chat");
        var first = Ask(review, "First action", "Review", new JsonObject(), "{}", CancellationToken.None);
        var second = Ask(review, "Second action", "Review", new JsonObject(), "{}", CancellationToken.None);
        var both = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        both.Tick += (_, _) =>
        {
            if (content.Children.OfType<Border>().ToArray() is not [var oldest, _]) return;
            both.Stop(); Press(oldest, "Allow once");
        };
        both.Start();
        Require(Wait(first) && !second.IsCompleted && content.Children.OfType<Border>().Count() == 1, "With two approval cards open, answering the first resumes it while the second still waits");
        Press(content.Children.OfType<Border>().Single(), "Decline");
        Require(!Wait(second), "The second card keeps its own answer");
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            Require(!Wait(Ask(review, "Stopped action", "Review", new JsonObject(), "{}", stop.Token)) && !content.Children.OfType<Border>().Any(), "Stopping the task denies its open card");
        var reviewCard = typeof(MainWindow).GetMethod("ReviewCard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var grant = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            if (content.Children.OfType<Border>().LastOrDefault() is not { } card) return;
            timer.Stop();
            Press(card, "Allow Gmail reads for this task");
        };
        timer.Start();
        var consent = Wait(Ask(reviewCard, "Read Gmail", "Read for this task?", new JsonObject(), "{}", CancellationToken.None, (Action)(() => grant = true), false));
        Require(consent && grant, "Gmail read access for this task has a separate explicit approval button");
        var gate = typeof(MainWindow).GetMethod("ReviewToolAction", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var huge = new JsonObject { ["text"] = new string('a', 33000) };
        Require(!Wait(Ask(gate, "Big action", "Review", huge, CancellationToken.None, null, false, false, false))
            && ((TextBlock)window.FindName("ComposerStatus")).Text.Contains("too large to review"), "An action too large to review is refused and the owner is told");
        // A stopped task answers no where a card would have been asked, so yes here means the approval was skipped.
        var stopped = new CancellationToken(true);
        WorkspaceSession.Current.Value = new WorkspaceSession { ProjectId = "safety", Goal = "post it", Needs = TaskNeeds.Analyze("post it", null, false), Invoke = (_, _, _) => Task.FromResult(""), SafetyOff = true };
        try
        {
            Require(Wait(Ask(gate, "Ordinary action", "Review", new JsonObject(), stopped, null, false, false, false)), "With safety off an ordinary action does not ask");
            Require(!Wait(Ask(gate, "Paid message", "Review", new JsonObject(), stopped, null, true, false, false)) && !Wait(Ask(gate, "Install a skill", "Review", new JsonObject(), stopped, null, false, true, false)),
                "With safety off, paid messages, requests from another computer, and skill or connector installs still ask");
        }
        finally { WorkspaceSession.Current.Value = null; }
        window.Close();
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
