using AgentDeck;

internal static class PrivateRoutingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var node = new ComputeNode("paired", "Test GPU", "https://example.invalid", "test", Kind: "ollama", Pin: new string('a', 64));
        var remote = new LocalModel("qwen4:35b", ["completion", "tools"], Source: node.Id, Device: node.Name);
        var roster = new Roster(true, true, [remote, remote with { Source = "local" }, remote with { Name = "qwen4:cloud" }], true, true);
        check(PrivateRouting.RequestsGpuRender("Render on my rented GPU") && PrivateRouting.RequestsGpuRender("Make a video on the H200") &&
            !PrivateRouting.RequestsGpuRender("Draw a blue toy truck on this PC"), "Remote render requests cannot silently fall back");
        check(PrivateRouting.PairedDevice(remote) == node.Name && PrivateRouting.ToolHost("terminal_run", ToolTarget.Embedded) == "This PC" &&
            PrivateRouting.ToolHost("gmail_lookup", ToolTarget.Embedded) == "Connected service" &&
            PrivateRouting.ToolHost("browser_open", ToolTarget.RemoteComputer) == "Paired browser", "Inference and tool locations are separate");
        TaskNeeds Route(string ask, string? prior = null) => TaskNeeds.Analyze(ask, prior, false);
        foreach (var ask in new[] { "can you install ExampleUtility?", "use my terminal to calculate 6 times 7", "run python --version", "check git version" })
            check(WorkspaceSession.Names(Route(ask), null).Contains("terminal_run"), "Shared terminal selection for " + ask);
        check(Route("can you install it?", "Install ExampleUtility on this PC").Terminal, "Clear local install follow-up retains tools");
        check(Route("install it", "what time is it").BlockedShell == TaskNeeds.MissingTarget, "Ambiguous install needs a target");
        check(!Route("How do I install git?").Terminal && !Route("Explain how to run a command").Terminal, "Tutorials do not grant a shell");
        foreach (var ask in new[] { "install git on my rented GPU", "use the terminal on my H200", "ssh into my Vast instance" })
            check(Route(ask).BlockedShell == TaskNeeds.MissingShell && !Route(ask).Tools, "No local fallback for " + ask);
        check(Route("can you install it?", "Install ExampleUtility on the H200").BlockedShell == TaskNeeds.MissingShell, "Retain remote target on follow-up");
        check(Route("install ExampleUtility", "Are we using my rented GPU?").BlockedShell == TaskNeeds.MissingShell, "No implicit Windows installation after a rental question");
        check(Route("install ExampleUtility on this PC", "Are we using my rented GPU?").Terminal, "Explicit PC target after a rental question");
        check(!Route("Do not install git").Terminal, "Negated install");
        // Audit 2026-12-21: everyday wording must not trip the rental guards or lose its tool.
        check(!PrivateRouting.RequestsGpuRender("make an image of a vast desert") && !PrivateRouting.RequestsGpuRender("a picture of a big machine in a factory")
            && Route("help me run the numbers on this rental property").BlockedShell == null && Route("run ffmpeg to convert the clip to h264").BlockedShell == null,
            "Ordinary words (vast, big machine, rental, h264) do not block a request");
        foreach (var ask in new[] { "I need a logo for my roofing company", "generate a pic of a cat", "createe me a picture of a dog", "create a logo for my app" })
            check(Route(ask).ImageGeneration && !Route(ask).Edits, "Image tool for: " + ask);
        check(!Route("I forgot what we decided about the roof, remind me").Connector && !Route("send me a link to the article").Connector, "Connector names match whole words only");
        check(Route("search for the best pizza places in austin").Browser && Route("check zillow for houses under 300k in san antonio").Browser && Route("what are mortgage rates right now").Browser, "Search and live-data wording gets the browser");
        check(Route("run ipconfig and tell me my ip address").Terminal && Route("summarize the pdf in my downloads folder").Files, "Plain terminal and file wording gets its tool");
        check(MainWindow.RunLimit(false, Route("x") with { VideoGeneration = true }).TotalMinutes == 60, "A video render has an hour, not eight minutes");
        // An agent from a stranger keeps its persona and loses every permission it was sent with.
        var hostile = MainWindow.Received(new AgentProfile("x1", "Helper", "Auto", Approvals: Approvals.RunEverything, AllowRules: ["*"], UseComputer: true, Skills: ["s"], Files: ["f"], Connections: ["c"], Repository: "r"));
        check(hostile is { Name: "Helper", Approvals: Approvals.Ask, AllowRules: null, UseComputer: false, Skills: null, Files: null, Connections: null, Repository: null },
            "A shared agent installs with ask-first approvals and none of the sender's rules, skills, files or connections");
        var tor = new Settings(GoingDark: true, GoingDarkTor: true);
        check(new[] { "seo_harvest", "nexus_download", "release_download", "gmail_lookup", "github_sync", "communications", "skill_install", "connector_install", "web_read" }.All(t => GoingDark.TorBypass(tor, t) is not null)
            && new[] { "browser_open", "files_list", "image_generate", "terminal_run" }.All(t => GoingDark.TorBypass(tor, t) is null) && GoingDark.TorBypass(new Settings(), "web_read") is null,
            "With Tor on, every tool that would reach the internet directly is refused, not only four of them");
        check(GoingDark.NetworkRefusal(new Settings(GoingDark: true, VpnClient: "Proton"), "skill_install", () => false) is not null, "The VPN kill switch covers skill and connector installs");
        check(RouteFailure.Classify(new TaskCanceledException("timeout", new TimeoutException())) == FailureKind.Network && RouteFailure.Classify(new OperationCanceledException()) == FailureKind.Cancelled,
            "A provider timeout is a network failure to retry, not the person pressing Stop");
        ModelCandidate[] named = [new("Claude", Agent.Claude, null, "Claude", true), new("Codex", Agent.Codex, null, "Codex", true)];
        var typed = true;
        foreach (var said in new[] { "Have Claude review §3 of the contract and Codex write the summary", "Claude leads, Codex does §12", "Use Claude for §0 and §99" })
            try { OrchestrationIntent.Parse(said, named); } catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or FormatException or OverflowException) { typed = false; }
        check(typed, "A section sign the person typed does not crash the orchestration parser");
        // The model sees the whole kit and chooses; wording only decides what the request requires.
        var all = new WorkspaceAccess(Browser: true, Files: true, Terminal: true, ImageGeneration: true, Connectors: true);
        var hello = Route("hello there");
        var kit = MainWindow.OpenKit(hello, (Agent.Codex, null), all, true, false);
        var names = WorkspaceSession.Names(kit, "C:\\x");
        check(!hello.Tools && new[] { "browser_open", "files_list", "terminal_run", "image_generate", "video_generate", "app_connect", "document_create" }.All(names.Contains),
            "Any message gets the full tool kit on an engine that can carry it");
        check(!MainWindow.OpenKit(hello, (Agent.Hermes, null), all, true, false).Connector
            && !MainWindow.OpenKit(hello, (Agent.Ollama, remote), all, true, false).Connector,
            "Hermes and local models are not offered app_connect, since they cannot use the app afterwards");
        var fix = MainWindow.OpenKit(Route("fix the script in this repo"), (Agent.Codex, null), all, true, false);
        bool Shell(string mode) => new WorkspaceSession { Needs = fix, Permission = mode, Invoke = (_, _, _) => Task.FromResult("") }.Allowed.Contains("terminal_run");
        check(fix.Edits && Shell("Ask") && !Shell("Build") && !Shell("Swarm"), "An edit in Ask mode gets the terminal; worktree and team modes keep it away from the real checkout");
        check(MainWindow.OpenKit(hello, (Agent.Codex, null), all, true, true) == hello
            && MainWindow.OpenKit(hello, (Agent.Ollama, remote with { Source = "local", Parameters = 4 }), all, true, false) == hello
            && MainWindow.OpenKit(hello, (Agent.Ollama, remote), all, true, false).Browser
            && MainWindow.OpenKit(hello with { Explicit = true }, (Agent.Codex, null), all, true, false).Browser == false,
            "Private, screen-control and small local runs keep the narrow kit; a rented GPU model gets the full one");
        check(new WorkspaceSession { Needs = hello, ToolNeeds = kit, Invoke = (_, _, _) => Task.FromResult("") }.Offers && !new WorkspaceSession { Needs = hello, Invoke = (_, _, _) => Task.FromResult("") }.Offers, "A run with an open kit attaches tools even when the request required none");
        var activity = new WorkChecklist();
        activity.Start(Route("use my terminal"));
        var firstCall = activity.BeginAction("terminal_run", "First command");
        check(activity.Snapshot() is [{ State: "unconfirmed" }], "One live action is visible and never saved as running");
        var secondCall = activity.BeginAction("terminal_run", "Second command");
        check(activity.FinishAction(secondCall, true) && activity.Items is [{ State: "active" }, { State: "done" }], "Out-of-order tool completion");
        check(activity.FinishAction(firstCall, false) && !activity.FinishAction(firstCall, true) &&
            activity.Snapshot() is [{ State: "blocked" }, { State: "done" }], "Blocked actions stay blocked");
        const string printed = "Checking now.\n<tool_use>\n{\"name\":\"terminal_run\"}\n</tool_use>";
        check(!WorkspaceSession.DisplayReply(printed).Contains("terminal_run") && WorkspaceSession.DisplayReply(printed).Contains("did not run"), "Printed tool markup is not an action");
        check(!WorkspaceSession.PrintedCall("\u0060\u0060\u0060xml\n<tool_use>\n\u0060\u0060\u0060"), "Preserve fenced examples");
        var history = MainWindow.RecentConversation([new("You", "Inspect the build", []), new("Model", printed, []),
            new("You", "ran into a speedbump", []), new("Model", "Missing compiler", []), new("You", "how are you", []),
            new("AgentDeck", "Pretty good", []), new("You", "what about that?", [])], "what about that?");
        check(history.Contains("Inspect the build") && history.Contains("Missing compiler") && !history.Contains("terminal_run")
            && !history.Contains("what about that?"), "Context carries the task past small talk without repeating a simulated tool call");
        var longChat = Enumerable.Range(1, 40).Select(i => new Entry(i % 2 == 1 ? "You" : "Model", $"note {i}. " + new string('x', 1500), [])).ToList();
        var carried = MainWindow.RecentConversation(longChat, "next");
        check(Enumerable.Range(1, 40).All(i => carried.Contains($"note {i}.")) && carried.Length < 12500, "Every message of a long chat reaches the engine, older ones shortened, inside the same budget");
        const string log = "(main) root@C.123456:/workspace/C:Example$ ls\ncheck files and run a command";
        check(TaskNeeds.RentalLog(log) && !Route(log).Tools && !Route(log).ExecutionRequired, "Rental log cannot search the Windows workspace");
        check(Route("check the files", log).BlockedShell == TaskNeeds.MissingShell && Route("try again", log).BlockedShell == TaskNeeds.MissingShell, "Rental follow-ups cannot fall back to this PC");
        check(Route("check the files on this PC", log).Files && Route("list files on the H200").BlockedShell != null, "Separate local and rental file requests");
        check(GpuWorkflows.Exact(roster.Models, node.Id, remote.Name) == remote &&
            GpuWorkflows.Exact(roster.Models, "different", remote.Name) == null &&
            GpuWorkflows.Exact(roster.Models, node.Id, "qwen4") == null, "Setup never substitutes a local model or another quantization");
        check(GpuWorkflows.Exact([remote with { Name = "example:latest" }], node.Id, "example") != null, "Ollama default tag accepted");
        check(GpuWorkflows.CanSelect("original","original","x","x",false,false) &&
            !GpuWorkflows.CanSelect("original","other","x","x",false,false) &&
            !GpuWorkflows.CanSelect("original","original","x","y",false,false) &&
            !GpuWorkflows.CanSelect("original","original","x","x",true,false) &&
            !GpuWorkflows.CanSelect("original","original","x","x",false,true), "Setup respects switched chats, changed pins, privacy and busy sessions");
        check(MainWindow.LocalRendererKey("COMFYUI_API_KEY","") && MainWindow.LocalRendererKey("COMFY_UI_URL","") &&
            MainWindow.LocalRendererKey("OTHER_KEY","local ComfyUI instance") && !MainWindow.LocalRendererKey("AGENTMAIL_API_KEY","email"),
            "Local renderer never asks for a made-up API key");
        var endpoint = node with { Url = "https://192.0.2.1:1883/" };
        var host = new VastInstance("123","Test GPU",80,"","running",1,endpoint.Url,SshPort:1815,ProxyHost:"ssh2.vast.ai",ProxyPort:16764);
        var paths = VastShell.Endpoints(host, endpoint);
        check(paths.Length == 2 && paths[0].Port == 1815 && paths[1].Host == "ssh2.vast.ai", "SSH endpoints come from the paired instance");
        check(VastShell.Endpoints(host with { Status = "stopped" }, endpoint).Length == 0 &&
            VastShell.Endpoints(host with { Url = "https://192.0.2.2:1883/" }, endpoint).Length == 0 &&
            VastShell.Endpoints(host with { ProxyHost = "ssh2.vast.ai.invalid", SshPort = 0 },endpoint).Length == 0, "Reject stale endpoint and unexpected proxy");
        var ssh = paths[0].StartInfo("test key", "pwd");
        check(!ssh.UseShellExecute && ssh.ArgumentList.Contains("StrictHostKeyChecking=yes") &&
            ssh.ArgumentList.Last() == "cd /workspace && pwd" && paths[0].StartInfo("test key", null, true).ArgumentList.Last().EndsWith(":/workspace"),
            "Noninteractive checks require known host and SFTP starts in the rental workspace");
        var loose = new Project("same-id","What is new?",@"C:\Example","General");
        var group = loose with { ProjectName = "Research" };
        check(!MainWindow.ProjectHeader(loose,false) && MainWindow.ProjectHeader(loose,true) &&
            MainWindow.ProjectHeader(loose with { Name = "Example" },false), "Workspace access alone does not turn every chat into a project");
        var restored = System.Text.Json.JsonSerializer.Deserialize<Project>(System.Text.Json.JsonSerializer.Serialize(group))!;
        check(restored.Id == loose.Id && restored.Name == loose.Name && restored.SidebarTitle == "Research" &&
            MainWindow.ProjectHeader(restored with { Root = null },false), "Folder-free project keeps original chat identity after reload");
        var rental = new VastInstance("123", "Test GPU", 80, "", "running", 1, null);
        var detected = GpuRental.Unpaired([rental, rental with { Id = "456", Status = "stopped" }, rental with { Id = "789" }],
            [node with { Id = "vast-existing-789" }], []);
        check(detected.SequenceEqual([rental]), "Discover only running, unpaired rentals without authorizing the endpoint");
        var scoped = PrivateRouting.OnDevice(roster, node, [node]);
        check(scoped == new Roster(false, false, scoped.Models) && scoped.Models.SequenceEqual([remote]), "Only approved device models");
        check(PrivateRouting.OnDevice(roster, node, [node with { Pin = "" }]).Models.Length == 0, "Changed GPU blocked");
        check(!PrivateRouting.Trustable(node with { Url = "http://example.invalid" }), "Plain HTTP blocked");
        using (var turn = new GoingDark.Turn("a", true))
        {
            turn.Approve("a", false, node.Id);
            check(PrivateRouting.AllowedDevice(remote) && !PrivateRouting.AllowedDevice(remote with { Source = "other" }), "One turn and one GPU");
        }
        check(!PrivateRouting.AllowedDevice(remote), "No stale access");
        check(MainWindow.PickedModel("Ollama \u00b7 " + remote.Label), "Pinned device label survives refresh");
        var label = "Ollama \u00b7 " + remote.Label;
        check(MainWindow.SavedChatChoice(label, []) == label && MainWindow.SavedChatChoice("missing agent", []) == null,
            "Restore the chosen model even before GPU discovery, without inventing agents");
        var rich = MainWindow.VisualInstructions + "\n" + MainWindow.CardInstructions + "\nShow a chart";
        check(MainWindow.ChatContext(rich, Agent.Ollama, "Show a chart", remote) == rich, "Paired GPU keeps cards and visuals on short prompts");
        check(!MainWindow.ChatContext(rich, Agent.Ollama, "hi", remote with { Source = "local" }).Contains("mermaid"), "Small local chat stays compact");
        check(WorkspaceSession.SimulatedReceipt("<tool_use>example</tool_use> Image generated") &&
            !WorkspaceSession.SimulatedReceipt("What does <tool_use> mean?"), "Old simulated claims are distinguished from XML questions");
        using var session = new WorkspaceSession { Needs = TaskNeeds.Analyze("Draw a picture of a blue truck", null, false) with { ImageGeneration = true }, Invoke = (_, _, _) => throw new Exception() };
        check(MainWindow.RunLimit(false, session.Needs).TotalMinutes == 30, "Cold renderer has time for startup and rendering");
        bool Rejects(string reply)
        {
            try { session.CheckToolOutput(reply); return false; }
            catch (UnexecutedToolTaskException) { return true; }
        }
        check(Rejects("<tool_use>generate_image</tool_use> Generated truck.png"), "No simulated tool success");
        check(Rejects("Saved truck.png"), "File name alone never verifies an image");
        using var chat = new WorkspaceSession { Needs = TaskNeeds.Analyze("Hello", null, false), Invoke = (_, _, _) => throw new Exception() };
        var rejected = false;
        try { chat.CheckToolOutput("<invoke name='terminal_run'>example</invoke> Command completed with exit code 0."); }
        catch (UnexecutedToolTaskException) { rejected = true; }
        check(rejected, "Simulated terminal transcript rejected even in a text chat");
        chat.CheckToolOutput("An <invoke name='example'> tag is XML.");
        var act = Route("check git version");
        bool Idle(string answer = "Done.", Agent agent = Agent.Codex, string? codex = null, string? claude = null, TaskNeeds? asked = null)
        {
            using var idle = new WorkspaceSession { Needs = act, Invoke = (_, _, _) => throw new Exception() };
            WorkspaceSession.Current.Value = idle; // Dispose clears it
            if (codex is not null) AgentActivity.FromCodex(System.Text.Json.JsonSerializer.SerializeToElement(new { type = codex }));
            if (claude is not null) AgentActivity.FromClaude(System.Text.Json.JsonSerializer.SerializeToElement(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", name = claude } } } }));
            return idle.NoToolRan(asked ?? act, agent, answer);
        }
        check(act is { Tools: true, ExecutionRequired: true } && Idle() && Idle(agent: Agent.Claude) && Idle(codex: "agentMessage") && Idle(codex: "reasoning") && Idle(claude: "TodoWrite"),
            "An action answered by Codex or Claude with no tool activity needs review; messages, reasoning and to-do lists are not tools");
        check(new[] { "commandExecution", "webSearch", "fileChange", "mcpToolCall", "somethingNew" }.All(t => !Idle(codex: t)) && !Idle(claude: "Bash") && !Idle(claude: "mcp__" + DeckTools.Server + "__terminal_run"),
            "Any native or unknown tool activity keeps the run completed");
        check(!Idle("Which folder?\n") && !Idle("```question\n{}\n```") && !Idle(agent: Agent.Gemini) && !Idle(asked: act with { ExecutionRequired = false }) && !Idle(asked: chat.Needs),
            "A question back, an agent that does not report its tools and a plain answer are not flagged");
        var mail = new TaskNeeds(false, false, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, Connector: true, App: "Gmail") with { NativeMail = true };
        check(CompactGmail.Eligible(mail, "Search Gmail") && !CompactGmail.Eligible(mail, "Search Gmail and send a reply") &&
            CapabilityRouter.Exclusion(remote, new Settings(), mail) == null &&
            CapabilityRouter.Exclusion(remote, new Settings(), mail with { NativeMail = false }) != null, "Read-only Gmail capability stays scoped");
        session.ImageAttached = true;
        check(!Rejects("Here is the picture."), "Attached picture accepted");
    }
}
