using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AgentDeck;

/// <summary>The board: what needs the person, what is working, what is done. Off-screen window on a temp folder.</summary>
internal static class BoardChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS: " + label);
    }

    private static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var deeper in All<T>(child)) yield return deeper;
        }
    }

    internal static void Run()
    {
        var old = JsonSerializer.Deserialize<RunRecord>("""{"Id":"a","Project":"p","Objective":"o","Status":"Failed","Updated":"2026-01-01T00:00:00+00:00"}""")!;
        var card = BoardRules.Ended(old, true, "Chat");
        Check(card is { Column: BoardColumn.NeedsYou, Line: "Failed", Agent: "" }, "A run saved before the board loads and says Failed until opened");
        Check(BoardRules.Ended(old, false, "Chat") is { Column: BoardColumn.Done, Line: "Failed" }, "An opened failed run is Done and still says Failed");
        Check(BoardRules.Ended(old with { Status = "Running" }, false, "Chat") is { Column: not BoardColumn.Working, Line: "Stopped early" }, "A saved Running run is never shown as working");
        Check(BoardRules.Ended(old with { Status = "Completed", Did = "Used Files", Proof = new(false, "3 files changed, nothing tested them") }, false, "Chat").Line == "Finished · Used Files · Not proven: 3 files changed, nothing tested them"
            && BoardRules.Ended(old with { Status = "Needs review: not proven", Proof = new(false, "no file was saved") }, true, "Chat").Line == "Needs review · Not proven: no file was saved",
            "A finished card says what was proven, once");
        Check(BoardRules.Did([new("Files", "Reading taxes-2025.pdf"), new("Browser", "Opening private.example.org"), new("my-server", "Using my-server")]) == "Used Files, Browser",
            "What it did keeps only fixed names, never a file, address or server name");

        var folder = Directory.CreateTempSubdirectory("agentdeck-board-").FullName;
        TestWindow.Run(folder, async (w, store) =>
        {
            w.SetProjectsForTests(new Project("one", "First chat", null, "General"), new Project("two", "Second chat", null, "General"), new Project("three", "Third chat", null, "General"));
            bool Has(BoardColumn column, string? chat = null) => w.BoardItems().Any(i => i.Column == column && (chat is null || i.ChatId == chat));

            var posted = Task.Run(() => w.board.Set("routine:1", new(BoardColumn.Working, "Nightly", "Working")));
            var handle = await posted;
            await Settle();
            Check(Has(BoardColumn.Working), "Work on another thread can post a card");
            Check(!store.Load<List<BoardItem>>("board-items", []).Any(), "A working card is never saved");
            handle.Dispose();
            await Settle();
            Check(w.BoardItems().Single(i => i.Id == "routine:1") is { Column: BoardColumn.NeedsYou, Line: "Stopped early" }, "A working card dropped without a result says Stopped early");
            using (w.board.Set("routine:2", new(BoardColumn.Working, "Other", "Working"))) w.board.Set("routine:2", new(BoardColumn.Done, "Other", "Finished"));
            Check(w.BoardItems().Single(i => i.Id == "routine:2").Column == BoardColumn.Done, "A finished card stays Done when its handle closes");
            w.board.Set("routine:1", null); w.board.Set("routine:2", null);

            // A real approval card in a running chat.
            using var stop = new CancellationTokenSource();
            w.Invoke("BeginRun", w.Field<System.Collections.IList>("projects")[1], new List<Entry>(), stop, false);
            Check(Has(BoardColumn.Working, "two"), "A running chat is Working");
            using var session = new WorkspaceSession { ProjectId = "two", Stop = stop.Token, Needs = TaskNeeds.Analyze("hello", null, false), Invoke = (_, _, _) => Task.FromResult("") };
            WorkspaceSession.Current.Value = session;
            var first = w.AskInChatAsync("Run a command?", "echo hello");
            var ask = w.BoardItems().Single(i => i.ChatId == "two");
            Check(ask is { Column: BoardColumn.NeedsYou, Line: "Run a command?", Detail: "echo hello", Answer: not null }, "An approval moves its chat to Needs you with the full text kept for one place only");
            Check(ask.Answer!(false) && !await first && !ask.Answer!(true), "The card is answered once; a second answer is refused");
            Check(!Has(BoardColumn.NeedsYou, "two") && Has(BoardColumn.Working, "two"), "An answered approval leaves Needs you");
            var release = w.HoldRunClock("two", "An agent needs a key from you");
            Check(w.BoardItems().Single(i => i.ChatId == "two") is { Column: BoardColumn.NeedsYou, Answer: null }, "Any other wait shows in Needs you and cannot be answered from the board");
            release();
            Check(!Has(BoardColumn.NeedsYou, "two"), "The wait leaves when it is over");
            var third = w.AskInChatAsync("Delete a file?", "a.txt");
            var stale = w.BoardItems().Single(i => i.ChatId == "two");
            w.Invoke("EndRun", "two");
            Check(!Has(BoardColumn.NeedsYou, "two") && !stale.Answer!(true) && !third.IsCompleted, "An ended run drops its approval and cannot be allowed afterwards");
            var picture = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, new byte[4], 4);
            w.Invoke("BeginRun", w.Field<System.Collections.IList>("projects")[1], new List<Entry>(), stop, false);
            _ = w.AskInChatAsync("Press here?", "a button", picture: picture);
            Check(w.BoardItems().Single(i => i.ChatId == "two").Answer is null, "A picture approval can only be answered in the chat");
            stop.Cancel();
            await Settle();
            Check(!Has(BoardColumn.NeedsYou, "two"), "Stop removes the approval");
            w.Invoke("EndRun", "two");
            WorkspaceSession.Current.Value = null;

            // Ended runs: unopened, opened, hidden.
            var now = DateTimeOffset.Now;
            w.Invoke("UpdateRun", new RunRecord("r2", "two", "private words", "Failed", now, "Team", now));
            w.Invoke("MarkUnread", "two", null, true);
            w.Invoke("UpdateRun", new RunRecord("r3", "three", "more", "Completed", now));
            w.Invoke("MarkUnread", "three", null, false);
            w.ShowTool("Mission", animate: false);
            await Settle();
            var view = w.Field<StackPanel>("boardView");
            List<string> Names() => All<Button>(view).Select(System.Windows.Automation.AutomationProperties.GetName).ToList();
            Check(Names().Any(n => n.StartsWith("Needs you: Second chat. Failed", StringComparison.Ordinal)) && Names().Count == 2, "Cards are named for a screen reader");
            Check((string)w.Field<Button>("BoardTab").Content == "Board (2)", "The tab counts what needs you");
            foreach (var width in new[] { 520.0, 900.0 })
            {
                view.Measure(new Size(width, double.PositiveInfinity));
                view.Arrange(new Rect(view.DesiredSize));
                Check(All<Button>(view).All(b => b.ActualWidth > 0 && b.ActualWidth <= width / 3 + 1), $"Three columns fit a {width:0} wide panel");
            }
            var target = w.BoardItems().Single(i => i.ChatId == "two");
            Check(target.Tool == "Mission", "A team result opens Mission Control");
            w.Invoke("OpenBoardItem", target);
            await Settle();
            Check(w.Field<Project>("project").Id == "two" && w.Field<string>("tool") == "Mission", "One click opens the chat and the place");
            Check(w.BoardItems().Single(i => i.ChatId == "two") is { Column: BoardColumn.Done, Line: "Failed" }, "Opened moves to Done and keeps the word Failed");

            w.board.Set("checks:x#1", new(BoardColumn.NeedsYou, "Checks", "Failed", ChatId: "three"));
            w.Invoke("HideProject", "three", true);
            await Settle();
            Check(!w.BoardItems().Any(i => i.ChatId == "three") && !store.Load<List<BoardItem>>("board-items", []).Any(i => i.ChatId == "three")
                && !store.Load<string[]>("unread-chats", []).Contains("three"), "A hidden chat is off the board and off the board's saved files");
            w.Invoke("HideProject", "three", false);
            w.Invoke("MarkUnread", "three", null, false);
            w.board.Set("routine:3", new(BoardColumn.Done, "Kept", "Finished"));
            store.Save("projects", w.Field<System.Collections.IList>("projects").Cast<Project>().ToList());
            store.Save("selected-project", "one");
            await Settle();
        });
        SidebarState.Unread.Clear(); // static: the next window must read it from disk

        TestWindow.Run(folder, async (w, store) =>
        {
            await Settle();
            var cards = w.BoardItems();
            Check(cards.Single(i => i.ChatId == "two").Column == BoardColumn.Done, "An opened result is still Done after a restart");
            Check(cards.Any(i => i.ChatId == "three" && i.Id.StartsWith("run:", StringComparison.Ordinal) && i.Column == BoardColumn.NeedsYou) && cards.Any(i => i.Id == "routine:3"), "Unopened results and posted cards survive a restart");
            w.Field("project", null);
            foreach (var item in cards) w.board.Set(item.Id, null);
            foreach (var id in new[] { "one", "two", "three" }) w.Invoke("SeenChat", id);
            w.ShowTool("Mission", animate: false);
            await Settle();
            Check(All<TextBlock>(w.Field<StackPanel>("boardView")).Any(t => t.Text == "Nothing is waiting for you."), "With no project open the board still shows and says nothing is waiting");
        });

        Saves();

        var damaged = Directory.CreateTempSubdirectory("agentdeck-board-bad-").FullName;
        using (var store = new DeckStore(Path.Combine(damaged, "window.db")))
        {
            store.Save("board-items", "not a list");
            store.Save("unread-chats", 7);
        }
        TestWindow.Run(damaged, async (w, store) =>
        {
            await Settle();
            Check(w.BoardItems().Length == 0, "Damaged board records start empty and the app still opens");
        });
    }

    // Team runs, direct downloads, what a run used, and waiting plans. No model and no network: the team run stops at its first save,
    // and the download is refused at its card.
    private static void Saves()
    {
        var folder = Directory.CreateTempSubdirectory("agentdeck-board-save-").FullName;
        TestWindow.Run(folder, async (w, store) =>
        {
            w.SetProjectsForTests(new Project("one", "First chat", null, "General"), new Project("two", "Second chat", null, "General"));
            var live = w.Field<System.Collections.IDictionary>("live");
            var runs = w.Field<List<RunRecord>>("runs");
            var sealedBefore = store.Sealed;
            string[] broken = [];
            var failures = 0;
            store.Sealed = key =>
            {
                if (!broken.Any(b => key.StartsWith(b, StringComparison.Ordinal))) return sealedBefore?.Invoke(key) == true;
                failures++;
                throw new InvalidOperationException("disk full");
            };
            Task Team() => (Task)w.Invoke("RunObjectiveAsync", w.Field<Project>("project"), "say hello", null)!;
            w.Field("roster", new Roster(true, true, []));
            w.Field<TextBox>("Prompt").Text = "say hello";

            // The chat's save fails before any model is asked.
            // Every team run here must fail to save before the engine starts: a later key stays broken too, so no change can let it reach a model.
            broken = ["entries:one", "objective:"];
            await Team();
            Check(failures > 0 && live.Count == 0, "A team run whose chat cannot be saved still ends");
            Check(runs.Single() is { Project: "one", Agent: "Team", Objective: "say hello" }, "A team run is saved as a run");

            broken = ["runs", "entries:one", "objective:"];
            failures = 0;
            await Team();
            Check(failures > 0 && live.Count == 0 && w.Field<ListBox>("ProjectsList").IsEnabled, "A team run whose record cannot be saved still ends and unlocks the chat list");

            async Task Download()
            {
                using var session = new WorkspaceSession { ProjectId = "one", Needs = TaskNeeds.Analyze("hello", null, false), Invoke = (_, _, _) => Task.FromResult("") };
                WorkspaceSession.Current.Value = session;
                w.Field("routeTrace", new RouteTrace("download"));
                var running = (Task<bool>)w.Invoke("TryNativeDownloadAsync", "download https://127.0.0.1:9/a.zip", new Uri("https://127.0.0.1:9/a.zip"))!;
                await Settle();
                w.BoardItems().Single(i => i.Answer is not null).Answer!(false);
                await running;
                WorkspaceSession.Current.Value = null;
            }
            broken = [];
            var before = runs.Count;
            await Download();
            Check(runs.Count == before + 1 && runs[^1].Status == "Not approved" && live.Count == 0, "A direct download is saved as a run");
            broken = ["runs"];
            await Download();
            Check(live.Count == 0 && w.Field<List<Entry>>("entries")[^1].Text.StartsWith("Nothing was downloaded", StringComparison.Ordinal),
                "A download whose record cannot be saved still ends and keeps its reply");
            broken = [];

            using var stop = new CancellationTokenSource();
            var chat = w.Invoke("BeginRun", w.Field<Project>("project"), new List<Entry>(), stop, false)!;
            w.Invoke("Track", "one", new ToolProgress("Files", "Reading a file"));
            ((List<ToolProgress>)chat.GetType().GetProperty("Steps")!.GetValue(chat)!).Clear(); // what storing a reply does
            var used = (List<ToolProgress>)chat.GetType().GetProperty("Used")!.GetValue(chat)!;
            Check(BoardRules.Did(used) == "Used Files", "What a run used is kept after its reply is stored");
            Check(File.ReadAllText(RoutingIntentChecks.SourceFile("MainWindow.Runtime.cs")).Contains("Did = BoardRules.Did(chat.Used)"), "A finished run records what it used from that list");
            w.Invoke("EndRun", "one");

            // A plan waits, opened or not, until it is approved, replaced or dismissed.
            var now = DateTimeOffset.Now;
            runs.Clear();
            w.Invoke("UpdateRun", new RunRecord("p1", "two", "plan it", "Awaiting approval", now, "Team", now));
            w.Invoke("UpdateRun", new RunRecord("n1", "two", "a later question", "Completed", now.AddMinutes(1), "", now, Proof: new(true, "2 files changed, project check passed (the change also edits the check's own files: secret.test.ts)")));
            BoardItem? Plan() => w.BoardItems().FirstOrDefault(i => i.Id == "run:p1");
            w.Invoke("SeenChat", "two");
            Check(Plan() is { Column: BoardColumn.NeedsYou, Line: "Awaiting approval" }, "A waiting plan stays in Needs you when opened and after later messages");
            w.ShowTool("Mission", animate: false);
            await Settle();
            var card = All<Button>(w.Field<StackPanel>("boardView")).Single(b => (string)b.Tag == "run:p1");
            ((MenuItem)card.ContextMenu.Items[0]!).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(Plan() is null && runs.Single(r => r.Id == "p1").Status == "Plan dismissed", "A dismissed plan leaves Needs you");
            w.Invoke("ForgetRunText", "two");
            Check(runs.Count == 2 && runs.All(r => r is { Objective: "", Proof: null }) && store.Load<List<RunRecord>>("runs", []).All(r => r is { Objective: "", Proof: null }),
                "A deleted chat's words leave the run records, which stay");
            w.board.Set("routine:a", new(BoardColumn.NeedsYou, "Old", "Failed", ChatId: "two"));
            w.Invoke("ArchiveProject", "two", true);
            Check(!w.BoardItems().Any(i => i.ChatId == "two"), "An archived chat's cards are off the board");
            store.Sealed = sealedBefore;
        });
        SidebarState.Unread.Clear();
    }
}
