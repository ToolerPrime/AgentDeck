using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using AgentDeck;

/// <summary>Plan cards keep their buttons through a redraw and a reopen, on this PC only, and nothing but Build starts a run. Also: a closed window's health check stops.</summary>
internal static class PlanCardChecks
{
    private const string Author = "AgentDeck · Plan for review";

    public static void Run()
    {
        WorkTask[] tasks = [new("a", "First", "Do A", "A works", []), new("b", "Second", "Do B", "B works", ["a"]), new("c", "Third", "Do C", "C works", ["b"])];
        var shorter = MainWindow.WithoutTask(tasks, "b");
        TaskGraph.Validate(shorter);
        Check(shorter.Length == 2 && shorter[1].DependsOn is ["a"], "Removing a task leaves a valid plan: what waited for it waits for its own dependency");

        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-plans", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var settings = new Settings(SetupComplete: true, CodexPaused: true, ClaudePaused: true, LocalPaused: true, UpdateNotify: false, AutoSkills: false);
        TestWindow.IdlePc();
        try
        {
            TestWindow.Run(folder, (w, store) =>
            {
                var chat = new Project("plan-chat", "Plans", folder, "General");
                var other = new Project("other-chat", "Other", folder, "General");
                w.SetProjectsForTests(chat, other);
                w.RefreshSidebar();
                Open(w, chat);
                var started = w.Field<int>("runsStarted");

                w.Invoke("AddPlanCard", "build it", tasks);
                var entry = Entries(w).Single();
                Check(Labels(w).SequenceEqual(["Build this plan in a worktree", "Edit plan"]), "A new plan card offers Build and Edit");
                w.Invoke("RenderAll");
                Check(Labels(w).Length == 2, "A redraw keeps the plan's buttons");
                Open(w, other);
                Check(Labels(w).Length == 0, "Another chat shows no plan buttons");
                Open(w, chat);
                Check(Labels(w).Length == 2, "Coming back to the chat reloads the plan with its buttons");
                Check(!System.Text.Json.JsonSerializer.Serialize(entry).Contains("build it"), "The request behind the buttons never goes into the message that syncs");

                Check(store.Sealed!("plan-cards:plan-chat"), "Saved plans are encrypted for this Windows account, so hiding a chat leaves none in plain text");

                Entries(w).Add(entry with { Id = "from-a-teammate", Origin = "elsewhere" });
                Entries(w).Add(entry with { Text = "a · Something else\nDo X\nDone when: X" });
                w.Invoke("RenderAll");
                Check(Labels(w).Length == 2, "A synced plan, or one whose text is not the saved plan, gets no buttons");
                Entries(w).RemoveRange(1, 2);

                Refused(w, chat.Id, entry.Id!, [tasks[0] with { Objective = " " }], "An edited plan with an empty objective is refused");
                Refused(w, chat.Id, entry.Id!, [tasks[1]], "An edited plan that waits for a missing task is refused");
                Refused(w, chat.Id, entry.Id!, [tasks[0] with { Title = "" }], "An edited plan needs task titles");
                Check(Entries(w).Count == 1, "A refused edit changes nothing");

                w.Invoke("ReplacePlan", chat.Id, entry.Id!, shorter);
                Check(Entries(w).Count == 2 && Entries(w)[0].Text == entry.Text && Entries(w)[1].Author == Author && Entries(w)[1].Text == MainWindow.PlanText(shorter),
                    "Saving an edit adds a new plan message and leaves the old one as it was");
                Check(Labels(w).Length == 2 && Cards(store).Select(c => c.State).SequenceEqual([PlanCard.Replaced, PlanCard.Open]), "Only the edited plan can be built");
                w.Invoke("RenderAll");
                Check(Labels(w).Length == 2, "The replaced plan stays without buttons after a redraw");
                Refused(w, chat.Id, entry.Id!, tasks, "A replaced plan cannot be edited again");
                Check(w.Field<int>("runsStarted") == started && w.Prompt.Text.Length == 0 && typeof(MainWindow).GetField("approvedPlan", Any)!.GetValue(w) is null,
                    "Showing, reloading and editing a plan starts and approves nothing");

                // Build refuses before it approves anything when the chat no longer has the plan's folder.
                var edited = Entries(w)[1].Id!;
                w.Field("project", chat with { Root = Path.Combine(folder, "moved") });
                Check(((Task)w.Invoke("BuildPlanAsync", chat.Id, edited)!).IsCompletedSuccessfully && typeof(MainWindow).GetField("approvedPlan", Any)!.GetValue(w) is null
                    && w.ComposerStatus.Text.Contains("folder changed"), "A plan is not built in a different folder");
                w.Field("project", chat);
                w.Field("preparing", true);
                w.Invoke("BuildPlanAsync", chat.Id, edited);
                w.Field("preparing", false);
                Check(w.Prompt.Text.Length == 0 && w.ComposerStatus.Text.Contains("busy") && Cards(store)[1].State == PlanCard.Open, "A plan is not built or queued while the chat is busy");

                for (var i = 0; i < 5; i++) w.Invoke("AddPlanCard", "build it", tasks);
                Check(Cards(store).Length == 5, "A chat keeps its last five plans");
                Check(Labels(w).Length == 10, "A plan that drops out of the last five loses its buttons at once");
                store.DeleteFor(chat.Id);
                Check(Cards(store).Length == 0, "Deleting a chat's data deletes its plans");
                return Task.CompletedTask;
            }, settings);

            TestWindow.Run(Path.Combine(folder, "build"), BuildAsync, settings with { LocalPaused = false }, show: true);

            TestWindow.Run(Path.Combine(folder, "closed"), async (w, _) =>
            {
                // A paired device that takes the connection and never answers keeps the check waiting while the window closes.
                using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                silent.Start();
                w.Field<List<ComputeNode>>("computeNodes").Add(new("silent", "Silent", $"http://127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndpoint).Port}", Connectors.Protect("test")));
                var roster = w.Field<Roster>("roster");
                w.Invoke("UpdateHealth");
                Check(ReferenceEquals(roster, w.Field<Roster>("roster")), "The health check is still waiting when the window closes");
                w.Close();
                Check(w.Field<bool>("closed"), "Closing the window is recorded");
                var generation = w.Field<int>("healthGeneration");
                w.CodexHealth.Text = "closed";
                w.Invoke("UpdateHealth");
                silent.Stop(); // the first check's wait ends now
                await Task.Delay(6000); // past the 5 second probe limit too
                Check(ReferenceEquals(roster, w.Field<Roster>("roster")) && w.CodexHealth.Text == "closed" && w.Field<int>("healthGeneration") == generation,
                    "A health check stops when the window closes, and a later one does not start");
            }, settings);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Build runs the edited tasks once, in a worktree of a throwaway repository. The worker is a stand-in server on 127.0.0.1.
    private static async Task BuildAsync(MainWindow w, DeckStore store)
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentDeck-plan-repo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "readme.txt"), "one");
        await GitHubChecks.Git(root, "init", "-b", "main"); await GitHubChecks.Git(root, "add", ".");
        await GitHubChecks.Git(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "first");
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start(); var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var server = new System.Net.HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var asked = new List<string>();
        PlanCard[] during = [];
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                System.Net.HttpListenerContext context;
                try { context = await server.GetContextAsync(); } catch { return; }
                using var reader = new StreamReader(context.Request.InputStream);
                var sent = await reader.ReadToEndAsync();
                if (context.Request.Url!.AbsolutePath.EndsWith("/chat/completions")) { lock (asked) asked.Add(sent); during = Cards(store); }
                var body = System.Text.Encoding.UTF8.GetBytes("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Did it"}}]}""");
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        });
        // This PC's own models stay out of it: the first use of a local server unloads Ollama's, and the window's first health check would put them in the list.
        var runtime = typeof(OllamaClient).GetField("residentRuntime", BindingFlags.Static | BindingFlags.NonPublic)!;
        var resident = runtime.GetValue(null);
        runtime.SetValue(null, "server");
        w.Field("healthGeneration", w.Field<int>("healthGeneration") + 1);
        try
        {
            var chat = new Project("plan-chat", "Plans", root, "General");
            w.SetProjectsForTests(chat);
            w.Field("roster", new Roster(false, false, [new LocalModel("stub", ["completion", "tools"]) { ContextTokens = 65536, Server = new OpenAiServer("llama.cpp", new Uri($"http://127.0.0.1:{port}/v1/"), "stub") }]));
            w.Invoke("AddPlanCard", "Change the readme", new WorkTask[] { new("a", "First", "Do A", "A works", []) });
            w.Invoke("ReplacePlan", chat.Id, Entries(w).Single().Id!, new WorkTask[] { new("a", "First", "Do the edited A", "A works", []), new("b", "Second", "Do B", "B works", ["a"]) });
            var id = Entries(w).Last().Id!;
            var started = w.Field<int>("runsStarted");
            var build = (Task)w.Invoke("BuildPlanAsync", chat.Id, id)!;
            for (var i = 0; i < 400 && !build.IsCompleted; i++)
            {
                if (Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x.IsLoaded && x.Title == "Approve worktree run") is { } ask)
                    Buttons(ask).Single(b => b.Content as string == "OK").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Task.Delay(50);
            }
            Check(build.IsCompletedSuccessfully && w.Field<int>("runsStarted") == started + 1, "Build starts one run: " + w.ComposerStatus.Text);
            Check(asked.Count == 2 && asked[0].Contains("Do the edited A") && asked[1].Contains("Do B"), "It runs the edited tasks in order and plans nothing again");
            Check(during.LastOrDefault()?.State == PlanCard.Used && Cards(store).Last().State == PlanCard.Used, "The plan counts as built from the moment its run starts");
            w.Invoke("RenderAll");
            Check(Labels(w).Length == 0, "A built plan has no buttons, also after a redraw");
            await (Task)w.Invoke("BuildPlanAsync", chat.Id, id)!;
            Check(w.Field<int>("runsStarted") == started + 1, "A built plan cannot be built again");
        }
        finally { server.Stop(); runtime.SetValue(null, resident); }
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    private static List<Entry> Entries(MainWindow w) => w.Field<List<Entry>>("entries");
    private static PlanCard[] Cards(DeckStore store) => store.Load<PlanCard[]>("plan-cards:plan-chat", []);

    private static void Open(MainWindow w, Project chat)
    {
        w.ProjectsList.SelectedItem = null;
        w.ProjectsList.SelectedItem = chat;
        if (w.Field<Project>("project").Id != chat.Id) throw new InvalidOperationException("The test chat did not open.");
    }

    private static string[] Labels(MainWindow w) => Buttons(w.Conversation).Select(b => b.Content as string).OfType<string>()
        .Where(t => t is "Build this plan in a worktree" or "Edit plan").ToArray();

    private static IEnumerable<Button> Buttons(DependencyObject root) => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
        .SelectMany(c => c is Button b ? [b] : Buttons(c));

    private static void Refused(MainWindow w, string chat, string id, WorkTask[] tasks, string message)
    {
        try { w.Invoke("ReplacePlan", chat, id, tasks); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { Check(true, message); return; }
        Check(false, message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
