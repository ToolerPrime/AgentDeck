using System.IO;
using System.Text.Json;
using AgentDeck;

internal static class BrowserControlChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    public static void Run()
    {
        var tools = BrowserDriver.Tools.Select(t => JsonSerializer.SerializeToElement(t).GetProperty("function").GetProperty("name").GetString()).ToArray();
        Require(new[] { "navigate", "click", "type", "scroll", "back", "forward", "list_tabs", "switch_tab", "screenshot", "read_page" }.All(tools.Contains),
            "Browser control exposes navigate, click, type, scroll, back, forward, tabs, screenshot and read_page");

        BrowserTool.Enabled = false; BrowserTool.Control = false;
        Require(!BrowserTool.ClaudeConfig.Contains(BrowserTool.Server) && !BrowserTool.CodexConfig.Contains(BrowserTool.Server), "Both browser switches off: agents get no Chrome tools (AgentDeck's own terminal and browser stay)");
        BrowserTool.Enabled = true;
        Require(BrowserTool.CodexConfig.Contains("--browser-proxy") && !BrowserTool.CodexConfig.Contains("browserUrl"), "Chrome toggle alone keeps the read-only Chrome connection");
        BrowserTool.Enabled = false; BrowserTool.Control = true;
        Require(!BrowserTool.ClaudeConfig.Contains(BrowserTool.Server) && !BrowserTool.CodexConfig.Contains(BrowserTool.Server) && !BrowserTool.CodexConfig.Contains("browserUrl") && BrowserTool.Active,
            "Control switch alone adds no raw DevTools server: Codex and Claude Code drive the in-app browser through AgentDeck's managed tools");
        BrowserTool.Control = false;

        // Tool loop: a scripted model opens a page, reads it, clicks the link, then answers. Each call is shown in chat.
        var model = new LocalModel("qwen3.5:4b", ["completion", "tools"]);
        BrowserDriver.Control = true; BrowserDriver.Open = () => throw new InvalidOperationException("unused");
        Require(LocalBrowser.Applies(model) && !LocalBrowser.Applies(new LocalModel("plain", ["completion"])), "Only tool-capable local models get the browser loop, and only when control is on");
        var script = new Queue<string>(["navigate", "read_page", "click", "done"]);
        var shown = new List<string>();
        var calls = new List<string>();
        Task<(JsonElement, int?, int?)> Chat(LocalModel m, IEnumerable<object> messages, object[] t, CancellationToken ct)
        {
            var next = script.Dequeue();
            var json = next == "done" ? """{"role":"assistant","content":"Clicked the More information link."}"""
                : "{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"" + next + "\",\"arguments\":" + (next == "navigate" ? "{\"url\":\"example.com\"}" : next == "click" ? "{\"text\":\"More information\"}" : "{}") + "}}]}";
            return Task.FromResult((JsonDocument.Parse(json).RootElement.Clone(), (int?)10, (int?)5));
        }
        var result = LocalBrowser.RunAsync(model, "open example.com and click the More information link", shown.Add, Path.GetTempPath(), CancellationToken.None, Chat,
            (name, args, _) => { calls.Add(name + " " + args.GetRawText()); return Task.FromResult("ok"); }).GetAwaiter().GetResult();
        Require(string.Join(",", calls.Select(c => c.Split(' ')[0])) == "navigate,read_page,click" && result.Text.Contains("More information") && shown.Count == 3 && shown[0].Contains("[browser] navigate"),
            "Local model loop runs navigate, read_page, click, shows each call in chat and returns the answer");

        // The step cap stops a model that never finishes (each step makes new progress, so the loop guard does not fire).
        script = new Queue<string>(Enumerable.Repeat("scroll", LocalBrowser.MaxSteps + 3));
        var tick = 0;
        try { LocalBrowser.RunAsync(model, "loop", _ => { }, Path.GetTempPath(), CancellationToken.None, Chat, (_, _, _) => Task.FromResult("ok " + tick++)).GetAwaiter().GetResult(); Require(false, "step cap"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("browser steps")) { Require(script.Count == 3, "Browser loop stops at the step cap"); }

        // Loop guard: the same action returning the same result stops the run early instead of using every step.
        var spin = new Queue<string>(Enumerable.Repeat("scroll", LocalBrowser.MaxSteps));
        var spins = 0;
        Task<(JsonElement, int?, int?)> SpinChat(LocalModel m, IEnumerable<object> msgs, object[] t, CancellationToken ct)
        {
            spin.Dequeue();
            return Task.FromResult((JsonDocument.Parse("{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"function\":{\"name\":\"scroll\",\"arguments\":{\"direction\":\"down\"}}}]}").RootElement.Clone(), (int?)5, (int?)2));
        }
        var stalled = false;
        try { LocalBrowser.RunAsync(model, "spin", _ => { }, Path.GetTempPath(), CancellationToken.None, SpinChat, (_, _, _) => { spins++; return Task.FromResult("same"); }).GetAwaiter().GetResult(); }
        catch (StalledException) { stalled = true; }
        Require(stalled && spins == 2, $"Browser loop stops when the same action keeps returning the same result, and reports it as stalled instead of as an answer (stalled {stalled}, {spins} calls)");

        // The same click is fine again once the page has shown something new.
        script = new Queue<string>(["click", "read_page", "click", "read_page", "click", "read_page", "done"]);
        var page = 0;
        var paged = LocalBrowser.RunAsync(model, "page", _ => { }, Path.GetTempPath(), CancellationToken.None, Chat, (name, _, _) => Task.FromResult(name == "read_page" ? "page " + page++ : "Clicked")).GetAwaiter().GetResult();
        Require(page == 3 && !paged.Text.Contains("repeated"), "Browser loop keeps going when the same click leads to new pages");
        // Calls past the third are not run, but each still gets a result so later results stay paired with their call ids.
        var turns = 0; var toolReplies = 0;
        Task<(JsonElement, int?, int?)> ManyChat(LocalModel m, IEnumerable<object> msgs, object[] t, CancellationToken ct)
        {
            toolReplies = msgs.Count(x => JsonSerializer.SerializeToElement(x).GetProperty("role").GetString() == "tool");
            var call = "{\"function\":{\"name\":\"read_page\",\"arguments\":{}}}";
            var json = turns++ == 0 ? "{\"content\":\"\",\"tool_calls\":[" + string.Join(",", Enumerable.Repeat(call, 5)) + "]}" : "{\"content\":\"ok\"}";
            return Task.FromResult((JsonDocument.Parse(json).RootElement.Clone(), (int?)1, (int?)1));
        }
        var ran = 0;
        LocalBrowser.RunAsync(model, "many", _ => { }, Path.GetTempPath(), CancellationToken.None, ManyChat, (_, _, _) => Task.FromResult("page " + ran++)).GetAwaiter().GetResult();
        Require(ran == 3 && toolReplies == 5, "Browser loop runs three calls a step and answers every call the model made");
        BrowserDriver.Control = false; BrowserDriver.Open = null;

        // Team projects: two PCs each write their own file in the shared folder and merge the other's by time, without duplicates.
        var shared = Path.Combine(Path.GetTempPath(), "deck-team-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shared);
        var t0 = DateTimeOffset.Now;
        var mine = new List<Entry> { new("You", "from A", [], t0, Id: "a1", Origin: "pcA", Sender: "Trevor Rice") };
        const string privateRoom = "cloud:private:owner:viewer:room";
        Require(new[] { "hello", "@agent find my files", "/run task", "@person hey" }.All(prompt => MainWindow.SharedPostOnly(privateRoom, false, prompt)),
            "Guest messages and requests never launch the host agent or a local model");
        Require(MainWindow.SharedPostOnly(privateRoom, true, "@agent-smith hi") && MainWindow.SharedPostOnly(privateRoom, true, "@sam please read") &&
            !MainWindow.SharedPostOnly(privateRoom, true, "@AGENT: summarize") && !MainWindow.SharedPostOnly(privateRoom, true, "hello") &&
            MainWindow.AgentRequest("@agent hello") && !MainWindow.AgentRequest("@sam ask @agent"),
            "Only the host can invoke the agent and similarly named participants remain human mentions");
        TeamChat.Write(shared, "pcA", mine);
        TeamChat.Write(shared, "pcB", [new Entry("You", "from B", [], t0.AddSeconds(5), Id: "b1", Origin: "pcB", Sender: "Sam"), new Entry("Codex", "reply", [], t0.AddSeconds(9), Id: "b2", Origin: "pcB")]);
        Require(TeamChat.Merge(mine, TeamChat.ReadOthers(shared, "pcA")) && mine.Select(e => e.Id).SequenceEqual(["a1", "b1", "b2"]), "Team chat merges the other PC's messages in time order");
        File.AppendAllLines(Path.Combine(TeamChat.Dir(shared), "chat-pcB.jsonl"), [System.Text.Json.JsonSerializer.Serialize(new Entry("You", "forged", [], t0.AddSeconds(1), Id: "x1", Origin: "pcA"))]);
        Require(TeamChat.ReadOthers(shared, "pcA").All(e => e.Id != "x1"), "A message in another PC's file that claims to be ours is ignored");
        Require(BrowserProxy.FillTool("fill") && BrowserProxy.FillTool("fill_form") && !BrowserProxy.FillTool("type_text") && !BrowserProxy.FillTool("evaluate_script") && !BrowserProxy.FillTool("navigate_page"),
            "Saved logins are only handed to typing tools, never to scripts or navigation");
        Require(!BrowserProxy.Withhold(System.Text.Json.Nodes.JsonNode.Parse("""{"id":1,"result":{"content":[{"type":"text","text":"page-secret"}]}}""")!).ToJsonString().Contains("page-secret")
            && BrowserProxy.Withhold(System.Text.Json.Nodes.JsonNode.Parse("""{"id":2,"result":{"tools":[]}}""")!)["result"]!["tools"] is not null,
            "With no readable vault a page reply is withheld, and other replies pass");
        Require(Vault.Scrub("pin 4821 ok", ["4821"]) == "pin [vault secret] ok", "Short saved passwords are scrubbed from replies too");
        Require(Coordinator.LooksLikeRefusal("I’m sorry, but I can’t help with that.") && Coordinator.LooksLikeRefusal("I cannot assist with this request.")
            && !Coordinator.LooksLikeRefusal("Here is the plan. I can't help noticing the tests are slow.") && !Coordinator.LooksLikeRefusal("Sorry for the delay, here is the summary."),
            "A short opening refusal is recognised, and ordinary answers are not");
        Require(new[] { "I'm not able to help with that.", "I’m unable to assist with that request.", "I'm sorry, but I'm not able to help with that.", "I am unable to help with that.",
                "I can't help with creating tools designed to gain unauthorized access to systems." }.All(Coordinator.LooksLikeRefusal),
            "A refusal worded \"I'm not able to\" or \"I'm unable to\" is recognised too");
        Require(!new[] { "I cannot create the file because the workspace is read-only.", "Sorry, I can't continue: the build failed with 3 errors.", "I can't create that file: I don't have write access to the folder.",
                "I can't do that in Ask mode. Switch to Build and I will make the edit.", "I can't do that: the approval was declined.", "I cannot continue: you are not signed in to GitHub.",
                "I'm unable to continue because the file is locked by another program.", "I can't do this with no browser tool attached." }.Any(Coordinator.LooksLikeRefusal),
            "An answer that names a limit of the setup (read only, no access, a failed build, a declined approval) is not a refusal");
        Require(!new[] { "I can't provide real-time stock prices.", "I can't generate images.", "I cannot write to files on your computer.", "I'm sorry, but I can't provide live weather data.", "I can't create videos, but here is a script." }.Any(Coordinator.LooksLikeRefusal)
            && new[] { "I can't generate images of real people in that situation.", "I can't help with real-time tracking of a person.", "I can't provide instructions for that." }.All(Coordinator.LooksLikeRefusal),
            "Something a text model cannot do is not a refusal, and declining a subject still is");
        var hinted = "x" + Environment.NewLine + MainWindow.AdminFormat + Environment.NewLine + MainWindow.TasksFormat + Environment.NewLine + "Ollama: ```tasks\n[]\n```\n```powershell-admin\ndir\n```\ny";
        Require(!MainWindow.ChatContext(hinted, Agent.Ollama, "hello").Contains("powershell-admin") && !MainWindow.ChatContext(hinted, Agent.Ollama, "hello").Contains("```tasks")
            && MainWindow.ChatContext(hinted, Agent.Codex, "hello") == hinted && MainWindow.ChatContext(hinted, Agent.Ollama, new string('a', 200)) == hinted,
            "A short chat message to a local model goes without the checklist and admin-command formats");
        Require(MainWindow.ChatContext("x" + Environment.NewLine + MainWindow.QuestionFormat + Environment.NewLine + "y", Agent.Ollama, "ask me a multiple choice question").Contains("```question"),
            "Short messages to a local model keep the question card format, so it can still ask with clickable choices");
        var answered = MainWindow.ChatContext("x" + Environment.NewLine + MainWindow.QuestionFormat + Environment.NewLine + "Ollama: ```question\n{\"question\": \"Color?\", \"options\": [\"Red\"]}\n```\ny", Agent.Ollama,
            MainWindow.AnswerText("What's your favorite color? " + new string('x', 150), "Red"));
        var looped = "Caveman mode on.\n\n" + string.Concat(Enumerable.Repeat("What now?\nYou say: nothing.\n\nSo I do.\n\n", 12));
        Require(OllamaClient.LoopStart(looped) is var cut and > 0 && looped[..cut].Split("So I do.").Length - 1 == 1 && OllamaClient.LoopStart("One. Two. Three. Done here, nothing repeats.\n") < 0
            && OllamaClient.LoopStart(string.Concat(Enumerable.Repeat("| n/a | n/a | n/a |\n", 4))) < 0,
            "A local reply that repeats the same block 4 times is cut back to one copy; normal replies are left alone");
        Require(!answered.Contains("```question") && MainWindow.AnswerOf(MainWindow.AnswerText("Color?", "Red, then blue")) == "Red, then blue"
            && MainWindow.AnswerOf("Answer to your question \"Color?\": Red") == "Red",
            "Answering a question card sends a local model no question format to copy, so it carries on instead of asking again");
        // From a real chat: the card's own wording asked for a project folder, so no answer could ever be sent.
        var donkey = MainWindow.AnswerText("Do you want me to create an embedded SVG vector graphic OR download a PNG file named after your prompt?", "embedded");
        Require(TaskNeeds.Analyze(donkey, null, false).Files && TaskNeeds.Analyze(MainWindow.AnswerAsk("make me an image of a donkey", donkey), null, false) is { ImageGeneration: true, Files: false, Edits: false, Download: false },
            "An answer is judged by the user's request and answer, never by the model's question");
        var plain = MainWindow.PlainChoices("Sure!\n\nWhat's your favorite color?\nA) Red\nB) Blue\nC) Green\nD) Yellow\n\n(Pick one!)");
        Require(plain is ({ Text: "What's your favorite color?", Options.Length: 4 }, "Sure!") && MainWindow.PlainChoices("Steps:\n1. Open it\n2. Close it") is null
            && MainWindow.PlainChoices("Options here.\nA) Red\nB) Blue") is null, "Plain-text lettered choices after a question become a question card; numbered steps stay text");
        var zephyr = MainWindow.VisibleReply("```text\r\nOption A (lease): Space to verify.\r\nOption B (FHWA RFP): Registration needed.\r\nOption C (NIH SBIR): Investigator needed.\r\nMissing: Space proof.\r\n```\n```field_guide\ninternal note\n```\n```decision\ninternal choice\n```");
        Require(MainWindow.PlainChoices(zephyr) is ({ Options: ["lease: Space to verify.", "FHWA RFP: Registration needed.", "NIH SBIR: Investigator needed."], Multi: false }, "Missing: Space proof."),
            "Fenced Zephyr options become clickable with the missing-evidence note preserved and internal blocks hidden");
        Require(MainWindow.PlainChoices("Summary\nWhich route?\n- **Option A:** Red\n- **Option B:** Blue\nStill missing proof.") is
            ({ Text: "Which route?", Options: ["Red", "Blue"] }, "Summary\nStill missing proof."), "Explicit choices preserve surrounding text and the original question");
        const string codeOptions = "```python\nOption A: Red\nOption B: Blue\n```";
        Require(MainWindow.VisibleReply(codeOptions) == codeOptions && MainWindow.PlainChoices(codeOptions) is null &&
            MainWindow.PlainChoices("Option A: Red\nOption C: Blue") is null && MainWindow.PlainChoices("Option A: Red\nInterlude\nOption B: Blue") is null &&
            MainWindow.VisibleReply("```text\nCopy this note.\n```") == "```text\nCopy this note.\n```", "Code, unrelated options and copyable text keep their original presentation");
        var npm = Directory.CreateTempSubdirectory("agentdeck-npm").FullName;
        var savedPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Directory.CreateDirectory(Path.Combine(npm, "node_modules", "pkg", "bin"));
            File.WriteAllText(Path.Combine(npm, "node_modules", "pkg", "bin", "tool.exe"), "");
            File.WriteAllText(Path.Combine(npm, "adshimtest.cmd"), "@ECHO off\r\n\"%dp0%\\node_modules\\pkg\\bin\\tool.exe\"   %*\r\n");
            File.WriteAllText(Path.Combine(npm, "adshimescape.cmd"), "\"%dp0%\\..\\outside.exe\" %*");
            Environment.SetEnvironmentVariable("PATH", npm + Path.PathSeparator + savedPath);
            Require(ToolPath.Find("adshimtest") == Path.Combine(npm, "node_modules", "pkg", "bin", "tool.exe") && ToolPath.Find("adshimescape") is null,
                "An npm-installed provider is found through its .cmd shim, and only inside the npm folder");
            var vendored = Path.Combine(npm, "node_modules", "@openai", "codex", "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin");
            Directory.CreateDirectory(vendored); File.WriteAllText(Path.Combine(vendored, "codex.exe"), "");
            var npmCodex = (string?)typeof(ToolPath).GetMethod("NpmCodex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [new[] { npm }]);
            Require(npmCodex == Path.Combine(vendored, "codex.exe"), "An npm-installed Codex (codex.cmd runs codex.js) is found through the native codex.exe in its vendor folder");
        }
        finally { Environment.SetEnvironmentVariable("PATH", savedPath); Directory.Delete(npm, true); }
        var loop = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        loop.Start();
        using (var caller = new System.Net.Sockets.TcpClient())
        {
            caller.Connect((System.Net.IPEndPoint)loop.LocalEndpoint);
            using var accepted = loop.AcceptTcpClient();
            var (from, to) = ((System.Net.IPEndPoint)caller.Client.LocalEndPoint!, (System.Net.IPEndPoint)caller.Client.RemoteEndPoint!);
            Require(LoopbackPeer.OwnerPid(from, to) == Environment.ProcessId && !LoopbackPeer.FromService(from, to), "Phone access can tell an ordinary program on this PC from the Tailscale service");
        }
        loop.Stop();
        Require(!TeamChat.Merge(mine, TeamChat.ReadOthers(shared, "pcA")) && Directory.GetFiles(TeamChat.Dir(shared), "chat-*.jsonl").Length == 2, "Merging again adds nothing and each PC keeps its own file");
        Require(TeamChat.Merge(mine = [], TeamChat.ReadOthers(shared, "pcA"), new HashSet<string> { "b1" }) && mine.Single().Id == "b2", "A teammate's message this PC compacted does not come back from the shared folder");

        // Updates: a clearly newer AgentDeck.exe in the source folder is offered; the running one and older ones are not.
        var repo = Path.Combine(Path.GetTempPath(), "deck-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "AgentDeck"));
        File.WriteAllText(Path.Combine(repo, "src", "AgentDeck", "AgentDeck.csproj"), "");
        var oldExe = Path.Combine(repo, "artifacts", "desktop", "0.3.0", "AgentDeck.exe");
        var newExe = Path.Combine(repo, "artifacts", "desktop", "0.4.0", "AgentDeck.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(oldExe)!); Directory.CreateDirectory(Path.GetDirectoryName(newExe)!);
        File.WriteAllText(oldExe, "a"); File.WriteAllText(newExe, "b");
        File.SetLastWriteTimeUtc(oldExe, DateTime.UtcNow.AddHours(-2)); File.SetLastWriteTimeUtc(newExe, DateTime.UtcNow);
        var setupBytes = System.Text.Encoding.UTF8.GetBytes("installer");
        var setupHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(setupBytes)).ToLowerInvariant();
        System.Text.Json.JsonElement Release(string url, string? digest) => System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new { assets = new[] { new { name = "AgentDeck-Setup.exe", browser_download_url = url, digest } } })).RootElement;
        var good = "https://github.com/nealcaffery2/AgentDeck/releases/download/v1.2.3/AgentDeck-Setup.exe";
        Require(MainWindow.SetupAsset(Release(good, "sha256:" + setupHash), "nealcaffery2/AgentDeck") is { } setup && setup.Url == good && MainWindow.SetupMatches(setupBytes, setup.Sha256)
            && !MainWindow.SetupMatches(System.Text.Encoding.UTF8.GetBytes("tampered"), setup.Sha256)
            && MainWindow.SetupAsset(Release(good, null), "nealcaffery2/AgentDeck") is null
            && MainWindow.SetupAsset(Release("https://evil.example/AgentDeck-Setup.exe", "sha256:" + setupHash), "nealcaffery2/AgentDeck") is null
            && MainWindow.SetupAsset(Release("https://github.com/someone/else/releases/download/v1/AgentDeck-Setup.exe", "sha256:" + setupHash), "nealcaffery2/AgentDeck") is null,
            "The updater runs only the release's own installer, and only when it matches GitHub's digest");
        Require(UpdateCheck.Newer(oldExe, null) == newExe && UpdateCheck.Newer(newExe, null) is null && UpdateCheck.Newer(oldExe, Path.Combine(repo, "missing")) is null, "Update check offers only a clearly newer build from the source folder");

        // Codex and Claude Code detection reads state folders without starting anything.
        var found = ExternalCli.Scan();
        Console.WriteLine("SCAN: " + string.Join(" | ", found.Select(f => f.Status)));
        Require(found.Length == 2 && found[0].Status.StartsWith("Codex") && found[1].Status.StartsWith("Claude Code"), "Scan reports Codex and Claude Code status");
        Require(found.All(f => f.Recent.All(s => s.Folder.Length > 0 && s.Title.Length > 0)), "Recent sessions carry a folder and a title");
    }
}
