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
        bool Answer(JsonObject args, Action<Border> act)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                if (content.Children.OfType<Border>().LastOrDefault() is not { } card) return;
                timer.Stop(); act(card);
            };
            timer.Start();
            return (bool)review.Invoke(window, ["Approve email send", "Review", args, "{}", CancellationToken.None])!;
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
        var consent = (bool)reviewCard.Invoke(window, ["Read Gmail", "Read for this task?", new JsonObject(), "{}", CancellationToken.None, (Action)(() => grant = true)])!;
        Require(consent && grant, "Gmail read access for this task has a separate explicit approval button");
        var gate = typeof(MainWindow).GetMethod("ReviewToolAction", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var huge = new JsonObject { ["text"] = new string('a', 33000) };
        Require(!(bool)gate.Invoke(window, ["Big action", "Review", huge, CancellationToken.None, null, false])!
            && ((TextBlock)window.FindName("ComposerStatus")).Text.Contains("too large to review"), "An action too large to review is refused and the owner is told");
        window.Close();
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
