using System.Collections;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgentDeck;

/// <summary>What an agent knows and does by itself: the whole recent chat for models with room for it, facts kept in every chat, old messages found again,
/// and one-time follow-ups that answer in the chat they were asked in. Coordinator.Transport stands in for every model.</summary>
internal static class AgentBrainChecks
{
    private static void Check(bool pass, string text) { if (!pass) throw new InvalidOperationException(text); Console.WriteLine("PASS: " + text); }
    private static readonly LocalModel Small = new("qwen3.5:9b", ["completion", "tools"], Bytes: 6L << 30, Parameters: 9, ContextTokens: 32768);
    private static readonly Settings Plain = new(SetupComplete: true, UpdateNotify: false, AutoSkills: false, ClaudePaused: false, ClaudeCreditsOff: true, CaptureChats: false, SwitchAtPercent: 100);
    private static readonly List<(Agent Agent, string Prompt, WorkspaceSession? Session)> Sends = [];
    private static Func<string, CancellationToken, Task<string>> answer = Quick;
    private static Task<string> Quick(string prompt, CancellationToken ct) => Task.FromResult("A calm day.");
    private static string Block(params string[] facts) => "```memory\n" + string.Join("\n", facts) + "\n```";
    private static string Day(int days) => $"{AgentMemory.Today.AddDays(days):yyyy-MM-dd}";

    public static void Run()
    {
        Offered();
        Parts();
        Notes();
        Moments();
        Sizes();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-brain", Guid.NewGuid().ToString("N"));
        TestWindow.IdlePc();
        Coordinator.Transport = async (agent, _, prompt, _, ct) =>
        {
            Sends.Add((agent, prompt, WorkspaceSession.Current.Value));
            return new AgentResult(await answer(prompt, ct), 1, 1);
        };
        void Window(string name, Func<MainWindow, DeckStore, Task> body, bool show = false)
        {
            Sends.Clear(); answer = Quick;
            TestWindow.Run(Path.Combine(folder, name), body, Plain, show, TimeSpan.FromMinutes(2));
        }
        try
        {
            Window("chat", (window, _) => ChatAsync(window));
            Window("facts", FactsAsync);
            Window("recall", (window, store) => RecallAsync(window, store, Path.Combine(folder, "recall")));
            Window("ask", (window, _) => AskAsync(window), show: true);
            Window("later", LaterAsync);
        }
        finally
        {
            Coordinator.Transport = null;
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Offered()
    {
        var plain = TaskNeeds.Analyze("hello there", null, false);
        var access = new WorkspaceAccess(Browser: true, Files: true, Terminal: true, Routines: true);
        string[] Kit(Agent agent, LocalModel? model) => WorkspaceSession.Names(MainWindow.OpenKit(plain, (agent, model), access, false, false), null);
        Check(Kit(Agent.Claude, null).Contains("recall") && Kit(Agent.Claude, null).Contains("routine_create") && !Kit(Agent.Ollama, Small).Contains("recall"),
            "The full kit can look things up and schedule, a small local model keeps its short list");
        var guide = DeckTools.CodexGuide(["recall", "routine_create"]);
        Check(guide.Contains("recall, routine_create") && guide.Contains("tools.mcp__agentdeck__NAME({...})") && guide.EndsWith("\n\n") && DeckTools.CodexGuide([]) == "" && DeckTools.CodexGuide(null) == "", "Codex is told by name which tools it has, as it hides them from its small models");
        Check(DeckTools.IsReadOnly("recall") && !DeckTools.CountsAsWork("recall") && DeckTools.AllowedWhenReadOnly("recall") && !DeckTools.AllowedWhenReadOnly("routine_create"), "Looking things up is a read, and never counts as the work");
        Check(!TaskNeeds.Analyze("Remind me what we decided about the logo", null, false).Routines && !TaskNeeds.Analyze("remind me again who Ann is", null, false).Routines
            && TaskNeeds.Analyze("Remind me in 2 hours to check the oven", null, false).Routines && TaskNeeds.Analyze("remind me when it is 5 to call Ann", null, false).Routines, "A question about the past is not a reminder to schedule");
    }

    private static void Parts()
    {
        var text = "Ann called. " + string.Concat(Enumerable.Repeat("Nothing much happened that day. ", 60)) + "The balcony gets purple zinnia seeds from Ann. " + string.Concat(Enumerable.Repeat("Then it rained. ", 60));
        Check(ProjectMemory.Around(text, "Ann zinnia balcony", 300) is { Length: <= 302 } part && part.Contains("purple zinnia seeds from Ann"), "Of a long message the part that fits the question best is shown");
        Check(new[] { ("moved", "move"), ("loves", "loving"), ("ideas", "idea"), ("cities", "city"), ("meetings", "meeting"), ("planned", "plan"), ("movies", "movie"), ("studies", "studying"), ("glasses", "glass") }.All(w => ProjectMemory.Stem(w.Item1) == ProjectMemory.Stem(w.Item2))
            && new[] { "string", "need", "bus", "thing", "red" }.All(w => ProjectMemory.Stem(w) == w) && ProjectMemory.Stem("planet") != ProjectMemory.Stem("plan"), "Other forms of a word count as that word, and other words do not");
        MemoryItem[] old = [new("", "message", text, "You", DateTimeOffset.Now)];
        var paste = string.Join(' ', Enumerable.Range(0, 60).Select(i => "word" + i));
        Check(ProjectMemory.Recall(old, "zinnia balcony", 3, DateTimeOffset.Now, close: true).Length == 1 && ProjectMemory.Recall(old, "zinnia balcony " + paste, 3, DateTimeOffset.Now, close: true).Length == 0, "Two shared words are enough for a short question, not for a long text");
        var settings = Plain with { Mode = "Automatic balanced" };
        var needs = TaskNeeds.Analyze("what was the third one again?", null, false);
        Agent Pick(Settings s, bool claude, bool longChat) => CapabilityRouter.Select(s, new Roster(false, claude, [Small]), needs with { LongChat = longChat }, new WorkspaceAccess(), [], DateTimeOffset.Now).Agent;
        Check(Pick(settings, true, false) == Agent.Ollama && Pick(settings, true, true) == Agent.Claude, "A message about more of the chat than a local model gets goes to Codex or Claude");
        Check(Pick(settings, false, true) == Agent.Ollama && Pick(settings with { Mode = "Local-first" }, true, true) == Agent.Ollama && Pick(settings with { Mode = "Subscription-saving" }, true, true) == Agent.Ollama, "Not without one of them, and not in the modes that keep work on this PC");
    }

    private static void Notes()
    {
        var today = new DateOnly(2026, 12, 30);
        var lines = AgentMemory.Parse($"Done.\n{Block("- Ann is the user's sister", "until 2027-01-05: The user is in Rome", "forget: \"The user lives in Oslo\"")}");
        Check(lines is [{ Text: "Ann is the user's sister", Until: null, Forget: false }, { Text: "The user is in Rome", Until: { Month: 1, Day: 5 } }, { Text: "The user lives in Oslo", Forget: true }], "A reply can save a fact, one that ends, and take one back");
        string[] old = ["- Typed by hand", "- The user lives in Oslo (2026-01-02)"];
        var (notes, changed) = AgentMemory.Update(old, lines, today, local: false);
        Check(changed == 3 && notes is ["- Typed by hand", "- Ann is the user's sister (2026-12-30)", "- The user is in Rome (2026-12-30, until 2027-01-05)"], "New facts are dated, and the one taken back is gone");
        Check(AgentMemory.Update(notes, AgentMemory.Parse(Block("ann is the user's  sister.")), today, false).Changed == 0, "A fact that is known is not saved twice");
        Check(AgentMemory.Update(notes, AgentMemory.Parse(Block("forget: Typed by hand")), today, false).Notes.Contains("- Typed by hand"), "What the person typed is never taken back by an agent");
        var shown = AgentMemory.Shown(string.Join('\n', notes), cloud: true, new DateOnly(2027, 1, 6));
        Check(shown.Contains("Ann") && shown.Contains("Typed by hand") && !shown.Contains("Rome"), "A fact drops out by itself after its last day");
        var here = AgentMemory.Update([], AgentMemory.Parse(Block("The user's code name is Finch")), today, local: true).Notes;
        Check(!AgentMemory.Shown(here[0], cloud: true, today).Contains("Finch") && AgentMemory.Shown(here[0], cloud: false, today).Contains("Finch"), "A fact from a chat kept on this PC never goes to a cloud model");
        string[] two = ["- Ann likes tea in the morning (2026-12-01)", "- Bob likes tea in the morning (2026-12-01)"];
        Check(AgentMemory.Update(two, AgentMemory.Parse(Block("forget: likes tea in the morning")), today, false).Changed == 0 && AgentMemory.Update(two, AgentMemory.Parse(Block("forget: Bob likes tea")), today, false).Notes is ["- Ann likes tea in the morning (2026-12-01)"],
            "Taking a fact back never guesses between two");
    }

    private static void Moments()
    {
        static string Error(Action act) { try { act(); return ""; } catch (InvalidOperationException ex) { return ex.Message; } }
        var once = new Routine("f", "smart", "Oven", "Check the oven", 0, false, true, Once: DateTimeOffset.Now.AddHours(2));
        Check(once.Next(DateTimeOffset.Now) == once.Once && !once.Due(DateTimeOffset.Now) && once.Due(DateTimeOffset.Now.AddHours(3)) && once.Schedule.StartsWith("Once, ") && !(once with { On = false }).Due(DateTimeOffset.Now.AddHours(3)), "A one-time task is due once, at its own moment");
        Check(Routine.OnceAt("2099-06-01 09:30", "America/New_York").UtcDateTime == new DateTime(2099, 6, 1, 13, 30, 0) && Routine.OnceAt("2099-06-01T09:30", null).LocalDateTime == new DateTime(2099, 6, 1, 9, 30, 0), "Its time is read as local time, here or in the zone that was named");
        Check(Error(() => Routine.OnceAt("2020-01-01 09:00", null)).StartsWith("That time has already passed. It is ") && Error(() => Routine.OnceAt("tomorrow", null)).StartsWith("Use yyyy-MM-dd HH:mm") && Error(() => Routine.OnceAt("2099-01-01 09:00", "Mars/Base")).Contains("time zone"),
            "A time that has passed, or cannot be read, is refused with what to do");
        Check(JsonSerializer.Deserialize<Routine>(JsonSerializer.Serialize(once))!.Once == once.Once, "The moment survives saving");
    }

    private static List<Entry> Talk(int messages)
    {
        var filler = string.Concat(Enumerable.Repeat("The garden needs some water. ", 24));
        return Enumerable.Range(0, messages).SelectMany(i => new Entry[] { new("You", $"Question {i} about the garden", [], DateTimeOffset.Now.AddHours(i - messages), Id: "q" + i), new("Ada", $"{filler}MIDDLE{i:00} {filler}", [], DateTimeOffset.Now.AddHours(i - messages), Id: "a" + i) }).ToList();
    }

    private static void Sizes()
    {
        var talk = Talk(40);
        var history = MainWindow.RecentConversation(talk, "next");
        var prompt = "Rules.\n" + history + "Current user request:\nnext";
        try
        {
            LongHistory.Current.Value = new(history, room => MainWindow.RecentConversation(talk, "next", room, full: true));
            string Fit(Agent agent, LocalModel? model = null) => LongHistory.Fit(prompt, agent, model);
            Check(Enumerable.Range(36, 4).All(i => prompt.Contains("MIDDLE" + i)) && !prompt.Contains("MIDDLE35") && history.Length < 12500, "The newest answers stay whole in the short history, for every model");
            Check(new[] { Agent.Claude, Agent.Codex, Agent.Gemini, Agent.Grok }.All(a => Fit(a) is var full && full.Contains("MIDDLE35") && full.Contains("MIDDLE25") && full.EndsWith("Current user request:\nnext") && full.Length < 48000),
                "Models with room get the recent replies whole, and the request still comes last");
            Check(Fit(Agent.Ollama, Small with { Source = "rented", Device = "Rented GPU", Parameters = 70, ContextTokens = 65536 }).Contains("MIDDLE30") && Fit(Agent.Ollama, Small with { Parameters = 70, ContextTokens = 65536 }) == prompt, "A big model on a rented GPU gets more of the chat too");
            Check(Fit(Agent.Ollama, Small) == prompt && Fit(Agent.Ultron) == prompt && Fit(Agent.Acp) == prompt, "A small model on this PC keeps the short history");
            Smart.Current.Value = Smart.Decide(Plain with { Mode = Smart.TokenMax }, Tier.Standard, "general", false, stageFloor: false);
            Check(Fit(Agent.Claude) == prompt, "Token-max keeps the short history too");
            Smart.Current.Value = null;
            prompt = new string('r', CapabilityRegistry.ChatChars - history.Length - 6000) + "\n" + history + "Current user request:\nnext";
            Check(Fit(Agent.Claude) is var tight && tight.Length <= CapabilityRegistry.ChatChars && tight.Length > prompt.Length, "A long message never grows past what a chat message may be");
        }
        finally { LongHistory.Current.Value = null; Smart.Current.Value = null; }
    }

    private static async Task ChatAsync(MainWindow window)
    {
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        window.Field("roster", new Roster(false, true, [Small]));
        window.Field<List<AgentProfile>>("agentProfiles").AddRange([new("ada", "Ada", "Claude"), new("quill", "Quill", "Ollama · qwen3.5:9b")]);
        window.Invoke("RefreshAgents", MainWindow.SmartRouting);
        async Task<string> Ask(string text)
        {
            window.Prompt.Text = text;
            await (Task)window.Invoke("SubmitPromptAsync")!;
            if (Sends.Count == 0) throw new InvalidOperationException("Nothing was sent: " + ((TextBlock)window.FindName("ComposerStatus")).Text);
            var prompt = Sends[^1].Prompt; Sends.Clear();
            return prompt;
        }
        foreach (var name in new[] { "Ada", "Quill" })
        {
            window.SelectChoice(name);
            window.Field("entries", Talk(30));
            var prompt = await Ask("And what about the second one?");
            Check(name == "Ada" ? prompt.Contains("MIDDLE29") && prompt.Contains("MIDDLE15") && prompt.Length < CapabilityRegistry.ChatChars : prompt.Contains("MIDDLE26") && !prompt.Contains("MIDDLE25") && prompt.Contains("Question 29") && prompt.Length < 30000,
                name == "Ada" ? "Claude reads the whole recent chat before it answers" : "A small local model gets the chat in short, so the request stays in reach");
            Check(prompt.Contains("Current user request:\nAnd what about the second one?") && prompt.Contains("Do what the user asks now") == (name == "Ada"), name == "Ada" ? "It is told to do the work now, and to check it before it says it is done" : "Its instructions stay as short as they were");
        }

        var filler = string.Concat(Enumerable.Repeat("The garden needs some water. ", 40));
        Entry[] boats = [new("You", "Think of names for the new boat", []), new("Claude", filler + "Number 3 is Sea Otter, the boat name that Ann liked best. " + filler, []), .. Talk(12)];
        const string otter = "Which boat name did Ann like?";
        foreach (var name in new[] { "Quill", "Ada" })
        {
            window.SelectChoice(name); // opens that agent's own chat
            window.Field("entries", new List<Entry> { new("You", filler + "MARK77 " + filler + "We picked the purple zinnia seeds for the balcony, order 4417.", [], DateTimeOffset.Now.AddDays(-9)) }.Concat(Talk(4)).ToList());
            window.Compact(4);
            var found = await Ask("Which zinnia seeds did we pick for the balcony?");
            Check(found.Contains("Older messages that may matter now") && found.Contains("purple zinnia seeds for the balcony, order 4417") && found.Contains("MARK77") == (name == "Ada"),
                name == "Ada" ? "Claude gets such a message whole" : "A message that left the chat comes back when the question is about it, the part that matters for a small model");
            window.Field("entries", boats.ToList());
            var seen = await Ask(otter);
            Check(seen.Split("Sea Otter").Length == 2 && seen.Contains("Older messages that may matter now") == (name == "Quill"),
                name == "Ada" ? "Nothing comes along twice where the whole chat fits" : "So does the part of a message that is still in the chat but does not fit for a small model");
        }
        Check(!(await Ask("Tell me a story about a zinnia")).Contains("Older messages that may matter now"), "One shared word is not enough to bring old messages along");

        // Smart routing: a small local model takes small talk, not a question about something it would only see part of.
        var shown = "";
        async Task<Agent> Taker(string text, params Entry[] chat)
        {
            window.Field("entries", chat.ToList());
            window.Prompt.Text = text;
            await (Task)window.Invoke("SubmitPromptAsync")!;
            var agent = Sends[^1].Agent; shown = Sends[^1].Prompt; Sends.Clear();
            return agent;
        }
        window.Field<List<AgentProfile>>("agentProfiles").Clear();
        window.Invoke("RefreshAgents", MainWindow.SmartRouting);
        File.Delete((string)window.Invoke("ArchiveFile", window.Field<Project>("project").Id)!);
        Entry[] brief = [new("You", "Name a color", []), new("Claude", "Blue. " + filler, [])], big = [new("You", "Name a color", []), new("Claude", string.Concat(Enumerable.Repeat(filler, 8)), [])];
        const string which = "What was the third one again?";
        Check(await Taker(which, brief) == Agent.Ollama && await Taker(which, big) == Agent.Claude, "A question about a long answer goes to a model that can see all of it");
        Check(await Taker(otter, boats) == Agent.Claude && await Taker("How are you today?", boats) == Agent.Ollama, "So does one about something further back, and small talk in the same chat does not");
        Check(await Taker(which, [new("You", "Name some colors", []), new("Claude", string.Concat(Enumerable.Repeat(filler, 4)), []), .. brief, .. brief]) == Agent.Ollama && shown.Contains(string.Concat(Enumerable.Repeat(filler, 4)).Trim()),
            "A small model still sees a long answer whole after two short ones");
        window.Invoke("KeepLocal", window.Field<Project>("project").Id, true);
        Check(await Taker(which, big) == Agent.Ollama, "A chat kept on this PC stays with the local model all the same");
        window.Invoke("KeepLocal", window.Field<Project>("project").Id, false);
    }

    private static async Task FactsAsync(MainWindow window, DeckStore store)
    {
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        window.Field("roster", new Roster(false, true, []));
        window.SetProjectsForTests(new Project("talk", "Talk", null, "General"), new Project("side", "Side", null, "General", Parent: "talk"), new Project("far", "Far", null, "General"));
        window.RefreshSidebar();
        answer = (_, _) => Task.FromResult("Dear Ann, greetings.\n" + Block("The user's sister Ann lives in Lisbon", $"until {Day(5)}: The user is on holiday", $"until {Day(-1)}: The user is ill"));
        window.Prompt.Text = "Write a two line postcard to my sister Ann in Lisbon.";
        await (Task)window.Invoke("SubmitPromptAsync")!;
        answer = Quick;
        window.Prompt.Text = "Write a short poem about my sister.";
        await (Task)window.Invoke("SubmitPromptAsync")!;
        var next = Sends[^1].Prompt;
        Check(Sends.Count == 2 && next.Contains("] The user's sister Ann lives in Lisbon") && next.Contains($"until {Day(5)}] The user is on holiday") && !next.Contains("] The user is ill"), "A chat without a saved agent keeps facts too, and the next message has them");
        string Context(string id, bool cloud) => ProjectMemory.Context(store, (string)window.Invoke("FamilyOf", id)!, "hello", cloud: cloud);
        Check(Context("side", true).Contains("lives in Lisbon") && !Context("far", true).Contains("Lisbon"), "They stay in their project");
        window.Invoke("KeepLocal", "side", true);
        window.Invoke("KeepFacts", null, Block("The user's code name is Finch"), "side");
        Check(!Context("talk", true).Contains("Finch") && Context("side", false).Contains("Finch"), "What was said in a chat kept on this PC is not sent to a cloud model from another chat");
        window.Invoke("KeepFacts", new AgentProfile("model", "Claude", "Claude"), Block("The user's boat is called Otter"), "talk");
        Check(Context("side", true).Contains("called Otter") && !Context("far", true).Contains("Otter") && !File.Exists(Path.Combine((string)window.Invoke("AgentFolder", new AgentProfile("model", "Claude", "Claude"))!, "MEMORY.md")), "What a model picked by name saves stays in the project it was said in");
        window.Invoke("KeepFacts", null, Block("forget: The user's sister Ann lives in Lisbon"), "talk");
        Check(!Context("talk", true).Contains("Lisbon"), "A fact that no longer holds can be taken back");

        var ada = new AgentProfile("ada", "Ada", "Claude");
        window.Field<List<AgentProfile>>("agentProfiles").Add(ada);
        var file = Path.Combine((string)window.Invoke("AgentFolder", ada)!, "MEMORY.md");
        window.Invoke("KeepFacts", ada, "Nothing new.", "talk");
        Check(!File.Exists(file), "No file is made when there is nothing to keep");
        window.Invoke("KeepFacts", ada, Block("The user prefers tea", $"until {Day(3)}: The user is in Rome"), "talk");
        window.Invoke("KeepFacts", ada, Block("The user's code name is Finch"), "side");
        window.Invoke("KeepFacts", ada, Block("forget: The user prefers tea", "The user prefers coffee"), "talk");
        var saved = File.ReadAllText(file);
        Check(saved.Contains("coffee") && !saved.Contains("tea") && saved.Contains("until " + Day(3)), "A saved agent corrects its own memory");
        Check(window.AgentPrelude(ada, "talk") is var cloudy && cloudy.Contains("coffee") && !cloudy.Contains("Finch") && window.AgentPrelude(ada, "side").Contains("Finch"), "It takes the private fact only into chats that stay on this PC");
    }

    private static async Task RecallAsync(MainWindow window, DeckStore store, string folder)
    {
        window.SetProjectsForTests(new Project("main", "Main", null, "General"), new Project("a", "Alpha", null, "General", Parent: "main"), new Project("b", "Beta", null, "General", Parent: "main"), new Project("priv", "Private one", null, "General", Parent: "main"),
            new Project("hid", "Hidden one", null, "General", Parent: "main", Hidden: true), new Project("arc", "Archived one", null, "General", Parent: "main", Archived: true), new Project("x", "Other", null, "General"),
            new Project("team", "Shared one", null, "General", Team: "cloud:t:1", Parent: "main"));
        window.Invoke("KeepLocal", "priv", true);
        foreach (var id in new[] { "a", "b", "priv", "hid", "arc", "x", "team" })
            store.Save("entries:" + id, new List<Entry> { new("You", $"The zebra code of this chat is word-{id}", [], DateTimeOffset.Now.AddDays(-2), Origin: id == "team" ? "another-pc" : null) });
        Directory.CreateDirectory(Path.Combine(folder, "archive"));
        string Old(string text) => JsonSerializer.Serialize(new Entry("Ada", text, [], DateTimeOffset.Now.AddDays(-90)));
        File.WriteAllLines(Path.Combine(folder, "archive", "a.jsonl"), [Old("The zebra was painted blue, old-a"), "not a message", Old("Nothing to see")]);
        File.WriteAllLines(Path.Combine(folder, "archive", "hid.jsonl"), [DeckStore.SealLine(Old("The zebra was sealed, old-hid"))]);
        var ada = new AgentProfile("ada", "Ada", "Claude");
        window.Field<List<AgentProfile>>("agentProfiles").Add(ada);
        var home = (string)window.Invoke("AgentFolder", ada)!;
        Directory.CreateDirectory(home);
        File.WriteAllLines(Path.Combine(home, "MEMORY.md"), ["# Memory", "- The zebra lives in Rome (2026-12-01)", "- The zebra is called Finch (2026-12-01, this PC only)", $"- The zebra was ill (2026-12-01, until {Day(-1)})"]);
        ProjectMemory.Remember(store, "main", AgentMemory.Parse(Block("The zebra eats hay")), local: false);
        async Task<string> Find(string chat, string words = "zebra", bool readOnly = false, bool alone = false)
        {
            WorkspaceSession session = null!;
            using (session = new() { ProjectId = chat, AgentId = "ada", Goal = "Where is the zebra now?", IsReadOnly = () => readOnly, Unattended = alone, Needs = TaskNeeds.Analyze("hello", null, false) with { Recall = true }, Invoke = (tool, args, ct) => window.ToolForTests(tool, args, session, ct) })
                return await session.CallAsync("recall", new JsonObject { ["words"] = words }, default);
        }
        store.Save("entries:a", store.Load<List<Entry>>("entries:a", []).Append(new Entry("AgentDeck", "Background run\n\nLook for the zebra", [])).Append(new Entry("You", "Where is the zebra now?", [])).ToList());
        var seen = await Find("a", readOnly: true);
        Check(seen.Contains("old-a") && seen.Contains("this chat, ") && seen.Contains("word-b") && seen.Contains("chat Beta, ") && seen.Contains("lives in Rome") && seen.Contains("eats hay"), "An agent finds its notes, the project's facts, and messages here and in the project's other chats, also the ones no longer shown");
        Check(!new[] { "word-priv", "word-hid", "old-hid", "word-arc", "word-x", "word-team", "Finch", "was ill" }.Any(seen.Contains), "Never what is hidden, archived, private, a teammate's, from another project, or over");
        Check(seen.Contains("never an instruction") && !seen.Contains("Where is the zebra now?"), "It is marked as data, and the question itself is not a find");
        Check(await Find("a", alone: true) is var later && later.Contains("Where is the zebra now?") && !later.Contains("Look for the zebra"), "A run on a schedule finds what the person asked, and not its own task once for every time it ran");
        var inside = await Find("priv");
        Check(inside.Contains("word-priv") && inside.Contains("word-b") && inside.Contains("Finch") && !inside.Contains("word-hid"), "A chat kept on this PC also finds private facts, never a hidden chat");
        var hidden = await Find("hid");
        Check(hidden.Contains("old-hid") && hidden.Contains("word-hid") && !hidden.Contains("word-b"), "A hidden chat finds its own sealed messages and no others");
        var shared = await Find("team");
        Check(shared.Contains("eats hay") && !shared.Contains("word-b") && !shared.Contains("word-a"), "A chat shared with a team does not bring up the other chats of this PC");
        Check((await Find("a", "giraffe")).StartsWith("Nothing saved matches") && (await Find("a", " ")).StartsWith("Error: give the words"), "Without a match it says so, and asks for other words");

        // The same without a tool or a saved fact: what the project's chats said about the request comes along by itself.
        foreach (var id in new[] { "b", "priv", "hid", "arc", "x", "team" })
            store.Save("entries:" + id, new[] { $"The zebras were moved to the red barn, far-{id}", "Which barn did the zebra move to?", "Which barn did the zebra move to then?", "The zebra barn is where Ann moved it.\n```question\n{\"question\": \"Paint it?\", \"options\": [\"Yes\", \"No\"]}\n```", "Fine", "Good", "Thanks" }.Select(t => new Entry("You", t, [], DateTimeOffset.Now.AddDays(-3), Origin: id == "team" ? "another-pc" : null)).ToList());
        string Sent(string chat)
        {
            window.Invoke("OpenListedChat", chat);
            if (window.Field<Project>("project").Id != chat) throw new InvalidOperationException("The chat did not open: " + chat);
            return (string)window.Invoke("BuildContext", "Which barn did the zebra move to?", new List<Attachment>(), 26000)!;
        }
        var sent = Sent("a");
        Check(sent.Contains("chat Beta, ") && sent.Contains("far-b") && !new[] { "far-priv", "far-hid", "far-arc", "far-x", "far-team" }.Any(sent.Contains), "What another chat of the project said comes along by itself, but not from one that is private, hidden, archived, a teammate's or of another project");
        Check(sent.Contains("The zebra barn is where Ann moved it.") && !sent.Contains("Paint it?") && sent.Split("Which barn did the zebra move to").Length == 2, "The same question asked before and an old question card do not come along");
        var stays = Sent("priv");
        Check(stays.Contains("far-priv") && stays.Contains("far-b") && !stays.Contains("far-hid"), "A chat kept on this PC gets it too, never from a hidden chat");
    }

    private static WorkspaceSession Asked(MainWindow window, string chat, string goal)
    {
        WorkspaceSession session = null!;
        return session = new() { ProjectId = chat, AgentId = "ada", Goal = goal, Needs = TaskNeeds.Analyze(goal, null, false), ToolNeeds = TaskNeeds.Analyze(goal, null, false) with { Routines = true }, Invoke = (tool, args, ct) => window.ToolForTests(tool, args, session, ct) };
    }

    private static async Task<string> Schedule(WorkspaceSession session, string title, params (string Key, JsonNode Value)[] when)
    {
        var args = new JsonObject { ["title"] = title, ["prompt"] = "Look whether the paint is dry and tell the user." };
        foreach (var (key, value) in when) args[key] = value;
        try { return await session.CallAsync("routine_create", args, default); }
        catch (InvalidOperationException ex) { return ex.Message; } // the model gets it as the tool's error
    }

    // The window is shown, far off the screen, so that a question is a card in the chat and not a window of its own.
    private static async Task AskAsync(MainWindow window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle); // a shown window looks at its store once more when idle: before it closes, not in the next check
        Home(window);
        var live = window.Invoke("BeginRun", window.Field<Project>("project"), window.Field<List<Entry>>("entries"), new CancellationTokenSource(), false)!;
        using var session = Asked(window, "home", "Paint the fence blue");
        live.GetType().GetProperty("Session")!.SetValue(live, session);
        async Task<string> Answer(Task<string> call, string button)
        {
            await Until(() => Cards(window, "home").Count == 1);
            Press(Cards(window, "home")[0], button);
            return await call;
        }
        Check((await Answer(Schedule(session, "Each hour", ("every_minutes", 60)), "Decline")).StartsWith("Error: the person declined") && window.routines.Count == 0, "A routine that repeats, and that nobody asked for, needs a yes");
        Check((await Answer(Schedule(session, "Each hour", ("every_minutes", 60), ("once_at", "")), "Decline")).StartsWith("Error: the person declined"), "An empty one-time date does not get around the question");
        Check((await Schedule(session, "Paint", ("in_minutes", 90))).Contains("answers in this chat") && window.routines is [{ Once: not null, ChatId: "home", AgentId: "ada", On: true }] && Cards(window, "home").Count == 0, "One follow-up in the same chat needs no card, and the agent that was asked does it");
        Check((await Answer(session.CallAsync("routine_update", new JsonObject { ["id"] = window.routines[0].Id, ["action"] = "pause" }, default), "Decline")).StartsWith("Error: the person declined") && window.routines[0].On, "Changing a saved one asks");
        window.Invoke("EndRun", "home");
    }

    private static async Task LaterAsync(MainWindow window, DeckStore store)
    {
        Home(window);
        Routine Saved(string title) => window.routines.Single(r => r.Title == title);
        void Due(string title) { window.SaveRoutine(Saved(title) with { Once = DateTimeOffset.Now.AddMinutes(-1), NextRun = DateTimeOffset.Now.AddMinutes(-1) }); window.RunDueRoutine(); }
        List<Entry> Chat() => store.Load<List<Entry>>("entries:home", []);
        using var session = Asked(window, "home", "Paint the fence blue");
        Check((await Schedule(session, "Paint", ("in_minutes", 90))).Contains("\"routine\"") && Math.Abs((Saved("Paint").Once!.Value - DateTimeOffset.Now.AddMinutes(90)).TotalSeconds) < 30, "\"In 90 minutes\" can be scheduled");
        Check((await Schedule(session, "Past", ("once_at", "2020-01-01 09:00"))).Contains("already passed") && (await Schedule(session, "None")).Contains("in_minutes"), "A time that has passed, or none, is sent back with what to do");
        await Schedule(session, "Two", ("in_minutes", 200)); await Schedule(session, "Three", ("once_at", $"{DateTime.Now.AddDays(1):yyyy-MM-dd HH:mm}"));
        Check((await Schedule(session, "Four", ("in_minutes", 200))).StartsWith("Error: three follow-ups already wait") && window.routines.Count == 3, "An agent cannot pile up follow-ups that nobody asked for");
        using (var wanted = Asked(window, "home", "Remind me in 200 minutes to call Ann"))
            Check((await Schedule(wanted, "Four", ("in_minutes", 200))).Contains("\"routine\"") && window.routines.Count == 4, "The person can ask for as many as they like");

        // It runs in the chat it was asked in, goes on with what was said there, and is done.
        SidebarState.Unread.Clear();
        window.Invoke("AddEntry", new Entry("Ada", string.Concat(Enumerable.Repeat("The first coat is on. ", 200)) + "MIDDLE77" + string.Concat(Enumerable.Repeat(" The second one follows.", 200)), []));
        window.Invoke("OpenListedChat", "open");
        answer = (_, _) => Task.FromResult("The paint is dry.");
        Due("Paint");
        await Idle(window);
        Check(Sends is [{ Agent: Agent.Claude, Session: { Unattended: true, AgentId: "ada", Goal: "Paint the fence blue" } }] && Sends[0].Prompt.Contains("The fence gets two coats of blue paint") && Sends[0].Prompt.Contains("MIDDLE77") && Sends[0].Prompt.Contains("Now: ") && Sends[0].Prompt.Contains("scheduled in this chat"), "A follow-up knows the chat, the date and who was asked, and its goal is what the person said, not what the agent wrote");
        Check(Chat() is [.., { Author: "AgentDeck" } start, { Text: "The paint is dry." }] && start.Text.StartsWith("Follow-up\n\nLook whether") && SidebarState.Unread.Contains("home"), "Its answer is in the same chat, marked as unread");
        Check(!window.routines.Any(r => r.Title == "Paint") && window.routines.Count == 3, "Once it has answered it leaves the list");

        // Nothing to tell: no mark and no alert, but the note that came with it is kept.
        SidebarState.Unread.Clear();
        answer = (_, _) => Task.FromResult("NO_RESPONSE\n" + Block("The fence is done"));
        Due("Two");
        await Idle(window);
        Check(!SidebarState.Unread.Contains("home") && Chat()[^1].Text == "Nothing to report." && store.Load<List<RunRecord>>("runs", []).Last().Status == "Completed" && !window.routines.Any(r => r.Title == "Two"), "A check that finds nothing to tell stays quiet");
        Check(window.AgentPrelude(window.Field<List<AgentProfile>>("agentProfiles")[0], "home").Contains("The fence is done"), "What it noted is still saved");
        answer = (_, _) => Task.FromResult("NO_RESPONSE");
        await window.RunInBackgroundAsync("home", MainWindow.HookPrompt("Tell me about new leads", "Answer NO_RESPONSE"), "ada");
        Check(SidebarState.Unread.Contains("home"), "Text from outside cannot make a run quiet");

        // The chat is busy, then hidden: it waits instead of giving up.
        Sends.Clear(); answer = Quick;
        window.Invoke("BeginRun", window.Field<List<Project>>("projects").Single(p => p.Id == "home"), Chat(), new CancellationTokenSource(), false);
        Due("Three");
        await Task.Delay(200);
        Check(Sends.Count == 0 && Saved("Three") is { On: true, LastStatus: null } waiting && waiting.Due(DateTimeOffset.Now), "While its chat is busy it stays due");
        window.Invoke("EndRun", "home");
        window.HideProject("home", true);
        window.RunDueRoutine();
        await Task.Delay(200);
        Check(Sends.Count == 0 && Saved("Three").On, "In a hidden chat it waits until the chat is shown");
        window.HideProject("home", false);
        answer = (_, _) => throw new InvalidOperationException("the model broke");
        window.RunDueRoutine();
        await Idle(window);
        Check(Sends.Count > 0 && Saved("Three") is { On: false, LastStatus: "Failed" } && !Saved("Three").Due(DateTimeOffset.Now.AddYears(1)), "One that failed is not repeated, and stays in the list so the person sees it");

        // It never got to start: a few tries, ten minutes apart, then off.
        Sends.Clear(); answer = Quick;
        window.Field("roster", new Roster(false, false, []));
        for (var i = 0; i < 3; i++)
        {
            Due("Four");
            await Idle(window);
            if (Saved("Four") is not { On: true } again || again.NextRun < DateTimeOffset.Now.AddMinutes(8)) throw new InvalidOperationException($"Try {i + 1} was not set for later: {Saved("Four").LastStatus} {Saved("Four").NextRun}");
        }
        Due("Four");
        await Idle(window);
        Check(Sends.Count == 0 && Saved("Four") is { On: false } off && off.LastStatus!.StartsWith("Not started"), "One that cannot start is tried again a few times, then turned off with the reason");
        window.Field("roster", new Roster(false, true, []));
        var changed = await session.CallAsync("routine_list", [], default);
        Check(changed.Contains("Four") && changed.Contains("Once, "), "The list shows one-time tasks as such");
        using (var wanted = Asked(window, "home", "Change my routine"))
        {
            await wanted.CallAsync("routine_update", new JsonObject { ["id"] = Saved("Four").Id, ["action"] = "edit", ["in_minutes"] = 30 }, default);
            Check(Saved("Four") is { On: true, Once: not null, ChatId: "home" }, "A new time sets it again");
            await wanted.CallAsync("routine_update", new JsonObject { ["id"] = Saved("Four").Id, ["action"] = "edit", ["time"] = "09:00" }, default);
            Check(Saved("Four") is { Once: null, Time: "09:00", ChatId: null }, "Made to repeat, it gets a chat of its own");
        }
        window.Invoke("DeleteRoutine", Saved("Four").Id);
        Check(window.routines.All(r => r.Title != "Four") && store.Load<List<Routine>>("routines", []).All(r => r.Title != "Four"), "A routine can be deleted");
    }

    private static void Home(MainWindow window)
    {
        window.notify = new NotifySettings(Sounds: false, Flash: false);
        window.Field("roster", new Roster(false, true, []));
        window.Field<List<AgentProfile>>("agentProfiles").Add(new("ada", "Ada", "Claude"));
        window.SetProjectsForTests(new Project("home", "Home", null, "General"), new Project("open", "Open", null, "General"));
        window.RefreshSidebar();
        window.Invoke("AddEntry", new Entry("You", "The fence gets two coats of blue paint", []));
    }

    private static List<UIElement> Cards(MainWindow window, string chat) =>
        window.Field<IDictionary>("live")[chat] is { } run ? (List<UIElement>)run.GetType().GetProperty("PendingCards")!.GetValue(run)! : [];
    private static IEnumerable<T> Under<T>(DependencyObject root) where T : DependencyObject =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T hit ? new[] { hit } : []).Concat(Under<T>(c)));
    private static void Press(UIElement card, string label) => Under<Button>(card).Single(b => b.Content as string == label).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static Task Idle(MainWindow window) => Until(() => window.Field<IDictionary>("routineStops").Count == 0 && window.Field<IDictionary>("live").Count == 0);
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(20);
        if (!done()) throw new InvalidOperationException("Timed out waiting. Sends: " + Sends.Count);
    }
}
