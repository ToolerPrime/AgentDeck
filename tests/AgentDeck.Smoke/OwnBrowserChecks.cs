using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

// The person's own browser: Chrome, Brave or Edge. No real browser is attached and no package is fetched: npx is a stand-in batch file.
internal static class OwnBrowserChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    public static void Run()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        OwnBrowser chrome = OwnBrowser.Find("chrome")!, brave = OwnBrowser.Find("brave")!, edge = OwnBrowser.Find("edge")!;
        var testUrl = Environment.GetEnvironmentVariable("AGENTDECK_BROWSER_URL");
        var (enabled, own, logins, session) = (BrowserTool.Enabled, BrowserTool.Own, BrowserTool.VaultEntries, WorkspaceSession.Current.Value);
        var temp = Directory.CreateTempSubdirectory("agentdeck own browser ").FullName;
        try
        {
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", null);

            // Arguments
            string[] npx = ["/c", "npx", "-y", "chrome-devtools-mcp@1.15.0"];
            Require(BrowserProxy.Command(chrome).ArgumentList.SequenceEqual([.. npx, "--autoConnect"]), "Chrome keeps exactly --autoConnect in the proxy");
            Require(brave.Folder == Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data") && edge.Folder == Path.Combine(local, @"Microsoft\Edge\User Data")
                && BrowserProxy.Command(brave).ArgumentList.SequenceEqual([.. npx, "--autoConnect", "--userDataDir=" + brave.Folder])
                && BrowserProxy.Command(edge).ArgumentList.SequenceEqual([.. npx, "--autoConnect", "--userDataDir=" + edge.Folder]), "Brave and Edge attach through their own fixed profile folders");

            // Only a known id
            Require(BrowserProxy.Pick([]) == chrome && BrowserProxy.Pick(["brave"]) == brave && BrowserProxy.Pick(["edge"]) == edge
                && BrowserProxy.Pick(["firefox"]) is null && BrowserProxy.Pick([brave.Folder!]) is null && BrowserProxy.Pick(["brave", "--userDataDir=C:\\x"]) is null, "The proxy takes one known browser id and refuses a folder or anything extra");
            Require(Task.Run(() => BrowserProxy.RunAsync([@"C:\somewhere"])).GetAwaiter().GetResult() == 2, "An unknown browser stops the proxy before it starts anything");

            // A test address must be on this PC
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", "http://192.0.2.10:9222");
            Require(BrowserProxy.Command(brave).ArgumentList.SequenceEqual([.. npx, .. brave.Args]), "A browser address on another PC is ignored");
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", "http://127.0.0.1:9222/x");
            Require(BrowserProxy.Command(chrome).ArgumentList.SequenceEqual([.. npx, "--browserUrl", "http://127.0.0.1:9222"]), "A loopback test address still works as before");
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", null);

            // The folder has a space in it: it must reach npx in one piece through cmd.
            File.WriteAllText(Path.Combine(temp, "npx.cmd"), "@echo off\r\necho [%~3] [%~4] [%~5]\r\n");
            var start = BrowserProxy.Command(brave);
            start.WorkingDirectory = temp;
            start.Environment["PATH"] = temp + ";" + Environment.GetEnvironmentVariable("PATH");
            using (var process = Process.Start(start)!)
            {
                process.StandardInput.Close();
                var line = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit();
                Require(line == $"[--autoConnect] [--userDataDir={brave.Folder}] []", "The profile folder reaches npx whole, space included");
            }

            // Remote debugging off
            var off = new OwnBrowser("brave", "Brave", temp);
            Require(off.NotReady is { } why && why.Contains("Brave") && why.Contains("brave://inspect/#remote-debugging") && chrome.NotReady is null, "With no port file the message names the browser and the page to open");
            File.WriteAllText(Path.Combine(temp, "DevToolsActivePort"), "9222\n/devtools/browser/x");
            Require(off.NotReady is null, "Once the port file is there the browser counts as ready");
            var refusal = JsonNode.Parse(BrowserProxy.Refusal(JsonValue.Create(7), "why \"not\""))!;
            Require(refusal["id"]!.GetValue<int>() == 7 && refusal["result"]!["isError"]!.GetValue<bool>() && refusal["result"]!["content"]![0]!["text"]!.GetValue<string>() == "why \"not\"", "A refused call is answered as a tool error for the same request");

            // What Claude and Codex are given
            WorkspaceSession.Current.Value = null;
            BrowserTool.Enabled = true; BrowserTool.VaultEntries = 0; BrowserTool.Own = chrome;
            foreach (var pick in new[] { chrome, brave, edge })
            {
                BrowserTool.Own = pick;
                using var config = JsonDocument.Parse(BrowserTool.ClaudeConfig);
                var server = config.RootElement.GetProperty("mcpServers").GetProperty(BrowserTool.Server);
                Require(server.GetProperty("command").GetString() == Path.Combine(AppContext.BaseDirectory, "AgentDeck.exe") && server.GetProperty("args").EnumerateArray().Select(a => a.GetString()).SequenceEqual(["--browser-proxy", pick.Id])
                    && server.GetProperty("env").GetProperty("AGENTDECK_TOOL_OWNER").GetString() == Environment.ProcessId.ToString()
                    && BrowserTool.CodexConfig.Contains($"args = [\"--browser-proxy\", \"{pick.Id}\"], env = {{ AGENTDECK_TOOL_PIPE = ") && BrowserTool.CodexConfig.Contains("startup_timeout_sec = 60, tool_timeout_sec = 3600"), $"Claude and Codex reach {pick.Name} only through the proxy that keeps them in their own tabs, with or without saved logins");
            }

            // The choice is the person's
            var saved = new Settings(OwnBrowser: "edge");
            var changed = MainWindow.ChangeSetting(saved, "OwnBrowser", "brave", null);
            Require(changed.Next is null && changed.Error is not null && !MainWindow.SettingsList(saved).Contains("OwnBrowser"), "An agent can neither see nor change which browser is attached");
            Require(!JsonSerializer.Deserialize<Settings>("{}")!.OwnBrowserFirst && !new Settings().OwnBrowserFirst && MainWindow.ChangeSetting(saved, "OwnBrowserFirst", "true", null).Next is null && !MainWindow.SettingsList(saved).Contains("OwnBrowserFirst"),
                "Tasks stay in AgentDeck's browser until the person picks otherwise, and an agent cannot change that");
            Decisions(off, new OwnBrowser("brave", "Brave", Directory.CreateDirectory(Path.Combine(temp, "off")).FullName));
            Require(MainWindow.ChangeSetting(saved, "BrowserAccess", "true", null).Next is { BrowserAccess: true, OwnBrowser: "edge" }, "Changing another setting keeps the person's browser");
            Require(OwnBrowser.Saved(JsonSerializer.Deserialize<Settings>("{}")!.OwnBrowser) == chrome && OwnBrowser.Saved("other") == chrome, "Older or unknown saved settings mean Chrome");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTDECK_BROWSER_URL", testUrl);
            (BrowserTool.Enabled, BrowserTool.Own, BrowserTool.VaultEntries, WorkspaceSession.Current.Value) = (enabled, own, logins, session);
            Directory.Delete(temp, true);
        }
    }

    // Which browser a request gets. ready is Brave with remote debugging on, off is Brave with it off.
    private static void Decisions(OwnBrowser ready, OwnBrowser off)
    {
        var first = new BrowserFacts(ready, Access: true, ByDefault: true, Engine: Agent.Codex);
        BrowserDecision For(string words, BrowserFacts facts, string? goal = null) => BrowserChoice.Decide(TaskNeeds.Analyze(words, goal, false), TaskNeeds.Asked(words, goal), facts);
        bool Mine(BrowserDecision d) => d.Needs.Target == ToolTarget.PersonalBrowser && d.Refusal is null;
        bool BuiltIn(BrowserDecision d) => d.Needs.Target == ToolTarget.Embedded && d.Refusal is null;
        string[] tasks = ["open facebook.com", "pull up YouTube", "log in to my zillow account and check my saved homes", "book a table for two tonight", "go to amazon and add a usb-c cable to my cart", "can you go to reddit and open the top post"];
        foreach (var ask in tasks)
        {
            Require(Mine(For(ask, first)) && For(ask, first).ByDefault && BuiltIn(For(ask, first with { ByDefault = false })) && BuiltIn(For(ask, first with { Engine = null })),
                "With the default on, a page task goes to the person's browser, only once the engine is known: " + ask);
        }
        foreach (var ask in new[] { "what's the weather tomorrow", "pizza near me", "find the cheapest airpods", "Find current real estate YouTube videos", "how do I log in to facebook", "fix the login page so it opens in Chrome", "open localhost:3000 and debug the css", "Translate hello into Spanish", "write a function that opens a browser tab" })
            Require(!Mine(For(ask, first)) && For(ask, first).Note is null, "A lookup, a question or coding talk does not open the person's browser: " + ask);
        foreach (var ask in new[] { "open facebook.com in the AgentDeck browser", "can you open up Facebook in your browser", "open youtube.com in the in-app browser", "use our agentdeck browser to put on a justin bieber song", "open facebook.com but not in my browser", "don't use my Brave, open reddit.com", "open facebook.com in your browser, not in Brave" })
            Require(BuiltIn(For(ask, first)) && For(ask, first).Note is null, "Naming AgentDeck's browser, or ruling out their own, always wins: " + ask);
        foreach (var ask in new[] { "open facebook.com in Brave", "use my browser to check my orders on amazon", "go to reddit.com in my Brave", "in my brave browser, find a plumber" })
            Require(Mine(For(ask, first with { ByDefault = false })) && Mine(For(ask, first with { ByDefault = false, Engine = null })) && !For(ask, first).ByDefault, "Asking for their own browser gets it with the default off: " + ask);
        Require(BuiltIn(For("open an article about a brave new world on wikipedia.org", first with { ByDefault = false })), "The word brave alone is not a browser");
        Require(Mine(For("try again", first with { ByDefault = false }, "open facebook.com in Brave")) && BuiltIn(For("try again", first, "open facebook.com in the AgentDeck browser")), "A follow-up keeps the browser the task asked for");

        var wrong = For("open facebook.com in Chrome", first);
        Require(wrong.Refusal is { } said && said.Contains("Chrome") && said.Contains("Brave") && said.Contains("Settings, Computer and browser, My own browser"), "Naming a browser that is not the selected one says so and names the setting");
        foreach (var (ask, name) in new[] { ("open https://youtube.com in Chrome real quick", "Chrome"), ("open https://youtube.com in Firefox", "Firefox"), ("go to reddit.com in Safari real quick", "Safari"), ("open facebook.com using Google Chrome today", "Chrome"), ("open facebook.com in Edge if you can", "Edge") })
            Require(For(ask, first).Refusal is { } no && no.Contains(name) && no.Contains("Settings, Computer and browser, My own browser") && no.Contains("Brave"), "A browser named as the place for the work is never swapped for the default: " + ask);
        Require(Mine(For("open https://youtube.com in Brave real quick", first)) && !For("open https://youtube.com in Brave real quick", first).ByDefault, "The chosen browser named that way is used");
        foreach (var ask in new[] { "fix the CSS in Chrome", "is Firefox faster", "is Firefox faster than Chrome", "what changed in Chrome this week", "open an article about edge functions on wikipedia.org", "open facebook.com but not in Firefox", "find tickets to the opera tonight" })
            Require(For(ask, first).Refusal is null, "Talk about a browser is not a request for it: " + ask);
        Require(For("open facebook.com in Brave", first with { Own = off }).Refusal is { } how && how.Contains("brave://inspect/#remote-debugging") && For("open facebook.com in Brave", first with { Own = off, ReadOnly = true }) is { Refusal: null, Note: not null },
            "Asked for by name with remote debugging off, nothing is sent and the fix is shown; a read-only agent gets the built-in browser and a note");
        var closed = For("open facebook.com in Brave", first with { Access = false });
        var stopped = false;
        try { CapabilityRouter.CheckAccess(closed.Needs, new WorkspaceAccess(Browser: true)); } catch (InvalidOperationException) { stopped = true; }
        Require(Mine(closed) && stopped, "Asked for by name with access off, the run stops with the setting to turn on");

        foreach (var (facts, why) in new[] { (first with { ReadOnly = true }, "a read-only agent"), (first with { BuiltInOnly = true }, "a routine, team or local-only chat"), (first with { Dark = true }, "Going Dark") })
            Require(tasks.All(ask => BuiltIn(For(ask, facts)) && For(ask, facts).Note is null), "The default never applies to " + why);
        foreach (var (facts, word) in new[] { (first with { Access = false }, "off in Settings"), (first with { Own = off }, "brave://inspect"), (first with { Engine = Agent.Gemini, HasTools = false }, "Gemini CLI") })
            Require(BuiltIn(For(tasks[0], facts)) && For(tasks[0], facts).Note is { } note && note.Contains(word) && !note.Contains('\n'), "When the default cannot be used, the built-in browser runs with one line saying why: " + word);
        foreach (var engine in new[] { Agent.Codex, Agent.Claude, Agent.Ollama, Agent.Hermes, Agent.Ultron, Agent.Grok })
            Require(Mine(For(tasks[0], first with { Engine = engine })), $"The default reaches {engine}");
        var allowed = BrowserChoice.OwnBrowserDefaultForClaude;
        try
        {
            BrowserChoice.OwnBrowserDefaultForClaude = false;
            Require(BuiltIn(For(tasks[0], first with { Engine = Agent.Claude })) && For(tasks[0], first with { Engine = Agent.Claude }).Note is not null && Mine(For("open facebook.com in Brave", first with { Engine = Agent.Claude })) && Mine(For(tasks[0], first)),
                "With the Claude switch off, only the default is held back from Claude, not the person's own words");
            BrowserChoice.OwnBrowserDefaultForClaude = true;
            Require(Mine(For(tasks[0], first with { Engine = Agent.Claude })), "With the Claude switch on, the default reaches Claude");
        }
        finally { BrowserChoice.OwnBrowserDefaultForClaude = allowed; }

        var song = "put on a justin bieber song";
        Require(Mine(For(song, first with { ByDefault = false, Own = off })) && For(song, first with { ByDefault = false, Own = off, Engine = Agent.Ollama }) is { Needs.Target: ToolTarget.Embedded, Note: not null },
            "Music goes to the person's browser as before, and a local model falls back to the built-in one when remote debugging is off");

        var tooled = new LocalModel("tools:8b", ["completion", "tools"], ContextTokens: 65536);
        Require(BrowserChoice.HasTools(Agent.Ollama, tooled, new(), TaskNeeds.Analyze(tasks[0], null, false)) && !BrowserChoice.HasTools(Agent.Ollama, tooled with { Capabilities = ["completion"] }, new(), TaskNeeds.Analyze(tasks[0], null, false))
            && !BrowserChoice.HasTools(Agent.Gemini, null, new(), TaskNeeds.Analyze(tasks[0], null, false)), "A model without tools, and Gemini CLI, cannot be given the browser");
        var personal = TaskNeeds.Analyze("open facebook.com in my browser", null, false);
        Require(HermesClient.Supports(personal) && CapabilityRouter.Exclusion(tooled, new(), personal) is null && CapabilityRouter.Exclusion(tooled with { Capabilities = ["completion"] }, new(), personal) is not null,
            "Routing lets Hermes and a local model with tools take a task in the person's own browser, and no model without tools");
        Require(BrowserChoice.Context(personal, Agent.Ollama).Contains("browser_") && BrowserChoice.Context(personal, Agent.Codex).Contains(BrowserTool.Server) && BrowserChoice.Context(personal with { Target = ToolTarget.Embedded }, Agent.Ollama) == "", "Each engine is told which tools reach that browser");
    }
}
