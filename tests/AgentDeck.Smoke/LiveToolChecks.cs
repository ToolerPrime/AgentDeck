using System.IO;
using AgentDeck;

// Opt-in. Never point this at the user's project, terminal or browser profile.
internal static class LiveToolChecks
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetStdHandle(int handle, IntPtr value);

    internal static void Run(string engine, string modelName, string task)
    {
        // Match the desktop app. An inherited console steals the PowerShell child from ConPTY.
        if (task == "terminal")
        {
            _ = Console.Out;
            _ = Console.Error;
            FreeConsole();
            foreach (var handle in new[] { -10, -11, -12 }) SetStdHandle(handle, IntPtr.Zero);
        }
        var folder = Path.Combine(Path.GetTempPath(), "deck-live-" + Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(Path.Combine(folder, "fixture")).FullName;
        var marker = "mint" + Random.Shared.Next(10000,99999);
        File.WriteAllText(Path.Combine(root, "probe.txt"), marker);
        TestWindow.Run(folder, async (window, store) =>
        {
            GitHubLink? link = null;
            if (task == "github")
            {
                link = new GitHubLink("test", "example", "example/fixture", root);
                await GitHubChecks.Git(root, "init", "-b", marker);
                await GitHubChecks.Git(root, "remote", "add", "origin", link.Url);
                store.Save("github-repositories", new[] { link });
            }
            window.SetProjectsForTests(new Project("check", "Test", root, "General", Repository: link?.Id));
            if (engine == "pty")
            {
                var output = await window.RunTerminalForAgent("Get-Content probe.txt", TimeSpan.FromSeconds(10));
                if (!output.Contains(marker)) throw new InvalidOperationException("Terminal failed, log chars " + window.TerminalText.Length);
                Console.WriteLine("PASS: terminal marker");
                return;
            }
            if (task == "image")
            {
                if (engine != "hermes") throw new ArgumentException("Image callback probe requires Hermes.");
                store.Save("image-provider", new ImageProvider(true, "http://127.0.0.1:8188/", "sdxl"));
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(task == "image" ? 600 : 180));
            var ct = timeout.Token;
            var model = (await OllamaClient.DiscoverAsync(ct)).First(m => m.Name == modelName);
            if (model.Source != "local" || !model.ViaOllama) throw new InvalidOperationException("Local Ollama only.");
            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "runtimes", "hermes");
            var hermes = new HermesOptions(true, Path.Combine(home,"source"), Path.Combine(home,"python","Scripts","python.exe"),model.Name);
            const string scene = "A red brick ranch house with a new roof and a white garage in Texas";
            var (tool, goal, expected) = task switch
            {
                "image" => ("image_generate", $"Generate an image using local ComfyUI. Call image_generate once with only this exact prompt and no other arguments: {scene}. Return the PNG filename with extension.", ".png"),
                "github" => ("github_status", "Use github_status once to check the current GitHub branch. Return only the branch name.", marker),
                "terminal" => ("terminal_run", "Use terminal_run exactly once. Run this exact PowerShell command: Get-Content probe.txt . Omit the trailing period. Return the file content.", marker),
                "browser" => ("browser_open", "Use browser_open once with url https://example.com/ then return the page title.", "Example Domain"),
                "brain" => ("brain_search", "Use brain_search once with query agentdeck to search my Second Brain. Return the first matching qmd path.", "qmd://"),
                _ => throw new ArgumentException("Unknown fixture")
            };
            if (engine == "jarvis")
            {
                using var audio = new MemoryStream();
                using (var voice = new System.Speech.Synthesis.SpeechSynthesizer())
                {
                    voice.SetOutputToAudioStream(audio, new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000,
                        System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
                    voice.Speak(task switch {
                        "github" => "Jarvis, in this project, use GitHub status to tell me the current branch name.",
                        "terminal" => "Jarvis, in this project, run the PowerShell command P W D in the terminal and return the complete folder path.",
                        "brain" => "Jarvis, in this chat, search my second brain for marketing. Tell me the exact title of the first note. Read the whole title word for word.",
                        _ => "Jarvis, in this chat, open example dot com in the browser and return the page title."
                    });
                }
                goal = MainWindow.SpokenCommand(await MainWindow.Transcribe(audio.ToArray()));
                Console.WriteLine("Whisper: " + goal);
                if (!MainWindow.MeansOpenChat(goal)) throw new InvalidOperationException("Speech lost the project scope");
                if (task == "terminal") expected = Path.GetFileName(folder);
            }
            WorkspaceSession? active = null;
            bool verified = false;
            using var session = active = new WorkspaceSession
            {
                ToolPipe = window.Field<string>("taskToolPipe"), Root = root, ProjectId = "check", Repository = link, Goal = goal, Stop = ct,
                Permission = "Build", Hermes = hermes, HermesHome = Path.Combine(folder,"profile"), RestrictTools = [tool],
                Needs = TaskNeeds.Analyze(goal, null, false) with { Terminal = task == "terminal", Browser = task == "browser" },
                Invoke = async (name,args,token) =>
                {
                    if (name != tool || name == "terminal_run" && !(engine == "jarvis"
                            ? new[] { "pwd", "get-location", "(get-location).path" }.Contains(args["command"]?.ToString().Trim().ToLowerInvariant())
                            : args["command"]?.ToString().Trim() == "Get-Content probe.txt")
                        || name == "browser_open" && args["url"]?.ToString().TrimEnd('/') != "https://example.com"
                        || name == "brain_search" && args["query"]?.ToString().Trim().ToLowerInvariant() != (engine == "jarvis" ? "marketing" : "agentdeck"))
                        return "Error: only the exact fixture input is permitted.";
                    if (name == "image_generate")
                    {
                        if (!active!.HermesHoldsInference || args["prompt"]?.ToString().Trim().TrimEnd('.') != scene)
                            return "Error: use the exact fixture prompt while running local Hermes.";
                        args.Remove("negative_prompt"); // exercise a call with no negative prompt
                        args["model"] = "sdxl";
                    }
                    if (name == "terminal_run") args["timeout_seconds"] = 15;
                    var value = await window.Dispatcher.InvokeAsync(() => window.ToolForTests(name,args,active!,token)).Task.Unwrap();
                    if (value.StartsWith("Error:")) Console.WriteLine(value[..Math.Min(value.Length,160)]);
                    if (task == "image" && !value.StartsWith("Error:"))
                    {
                        var path = System.Text.Json.JsonDocument.Parse(value).RootElement.GetProperty("path").GetString()!;
                        if (!File.Exists(path) || new FileInfo(path).Length < 100000) throw new InvalidOperationException("Missing rendered image");
                        expected = Path.GetFileName(path);
                        Console.WriteLine($"Local image: {path}");
                    }
                    if (task == "brain")
                    {
                        if (!value.StartsWith("qmd://", StringComparison.Ordinal)) return value;
                        var fields = value.Split(" | ", 3);
                        expected = engine == "jarvis" ? fields[1].Trim() : Path.GetFileName(fields[0]);
                        if (string.IsNullOrWhiteSpace(expected)) throw new InvalidOperationException("Missing note name or title");
                    }
                    verified = value.Contains(expected,StringComparison.OrdinalIgnoreCase);
                    Console.WriteLine($"Tool {name} verified={verified}");
                    return value;
                }
            };
            if (engine == "jarvis")
            {
                window.Field("roster", new Roster(false, false, [model]));
                window.Field<HashSet<string>>("localOnlyChats").Add("check");
                window.Field("jarvisWorking", true);
                window.Invoke("OpenJarvisChat", goal);
                ((System.Windows.Controls.TextBox)window.FindName("Prompt")).Text = goal;
                Coordinator.Transport = async (agent, pick, prompt, _, token) =>
                {
                    var routed = WorkspaceSession.Current.Value!;
                    if (agent != Agent.Ollama || pick?.Name != modelName || !routed.Allowed.Contains(tool))
                        throw new InvalidOperationException($"Unexpected route: {agent} {routed.Needs.Describe()}");
                    // Keep the real route and prompt, confine execution to the same fixture as the other engines.
                    WorkspaceSession.Current.Value = session;
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
                    try { return await LocalWorkspace.RunAsync(model, prompt, [], _ => {}, linked.Token); }
                    finally { WorkspaceSession.Current.Value = routed; }
                };
                try
                {
                    await ((Task)window.Invoke("SubmitAsync")!).WaitAsync(ct);
                    var entries = window.Field<List<Entry>>("entries");
                    var reply = entries.LastOrDefault(e => e.Author != "You")?.Text ?? "";
                    static string Words(string s) => string.Join(" ", System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0));
                    var matches = task == "brain" ? Words(expected).Length > 0 && Words(reply).Contains(Words(expected)) : reply.Contains(expected, StringComparison.OrdinalIgnoreCase);
                    if (!verified || session.SuccessfulCalls < 1 || !matches)
                        throw new InvalidOperationException($"Unverified Jarvis {task}: {session.SuccessfulCalls} calls, " + ((System.Windows.Controls.TextBlock)window.FindName("ComposerStatus")).Text);
                    Console.WriteLine($"PASS: Jarvis {model.Name} verified {task} and final answer.");
                }
                finally { Coordinator.Transport = null; window.Field("jarvisWorking", false); }
                return;
            }
            window.Field("workspaceSession", session); WorkspaceSession.Current.Value = session;
            try
            {
                if (!session.Allowed.Contains(tool)) throw new InvalidOperationException("Fixture tool not offered");
                var result = engine switch
                {
                    "hermes" => await HermesClient.RunAsync(goal, _ => {}, ct),
                    "local" => await LocalWorkspace.RunAsync(model,goal,[],_ => {},ct),
                    _ => throw new ArgumentException("Unknown engine")
                };
                if (!verified || session.SuccessfulCalls < 1 || !result.Text.Contains(expected,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Unverified {engine} {task}: {session.SuccessfulCalls} successful calls");
                Console.WriteLine($"PASS: {engine} {model.Name} verified {task} and final answer.");
            }
            finally { window.Field("workspaceSession", null); WorkspaceSession.Current.Value = null; }
        }, new Settings(SetupComplete:true, UpdateNotify:false, ClaudePaused:true, CodexPaused:true, AutoSkills:false, ComputerUse:"never"), show:true);
    }
}
