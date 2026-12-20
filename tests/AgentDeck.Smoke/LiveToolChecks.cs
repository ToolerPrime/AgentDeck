using System.IO;
using AgentDeck;

// Opt-in. Never point this at the user's project, terminal or browser profile.
internal static class LiveToolChecks
{
    internal static void Run(string engine, string modelName, string task)
    {
        var folder = Path.Combine(Path.GetTempPath(), "deck-live-" + Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(Path.Combine(folder, "fixture")).FullName;
        var marker = "mint" + Random.Shared.Next(10000,99999);
        File.WriteAllText(Path.Combine(root, "probe.txt"), marker);
        TestWindow.Run(folder, async (window, store) =>
        {
            window.SetProjectsForTests(new Project("check", "Test", root, "General"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(125));
            var ct = timeout.Token;
            var model = (await OllamaClient.DiscoverAsync(ct)).First(m => m.Name == modelName);
            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "runtimes", "hermes");
            var hermes = new HermesOptions(true, Path.Combine(home,"source"), Path.Combine(home,"python","Scripts","python.exe"),model.Name);
            var (tool, goal, expected) = task switch
            {
                "terminal" => ("terminal_run", "Use terminal_run exactly once. Run this exact PowerShell command: Get-Content probe.txt . Omit the trailing period. Return the file content.", marker),
                "browser" => ("browser_open", "Use browser_open once with url https://example.com/ then return the page title.", "Example Domain"),
                "brain" => ("brain_search", "Use brain_search once with query agentdeck to search my Second Brain. Return the first matching qmd path.", "qmd://"),
                _ => throw new ArgumentException("Unknown fixture")
            };
            WorkspaceSession? active = null;
            bool verified = false;
            using var session = active = new WorkspaceSession
            {
                ToolPipe = window.Field<string>("taskToolPipe"), Root = root, ProjectId = "check", Goal = goal, Stop = ct,
                Permission = "Build", Hermes = hermes, HermesHome = Path.Combine(folder,"profile"), RestrictTools = [tool],
                Needs = TaskNeeds.Analyze(goal, null, false) with { Terminal = task == "terminal", Browser = task == "browser" },
                Invoke = async (name,args,token) =>
                {
                    if (name != tool || name == "terminal_run" && args["command"]?.ToString().Trim() != "Get-Content probe.txt"
                        || name == "browser_open" && args["url"]?.ToString().TrimEnd('/') != "https://example.com"
                        || name == "brain_search" && args["query"]?.ToString() != "agentdeck")
                        return "Error: only the exact fixture input is permitted.";
                    var value = await window.ToolForTests(name,args,active!,token);
                    verified = value.Contains(expected,StringComparison.OrdinalIgnoreCase);
                    Console.WriteLine($"Tool {name} verified={verified}");
                    return value;
                }
            };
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
        }, new Settings(SetupComplete:true, UpdateNotify:false, ClaudePaused:true, CodexPaused:true, AutoSkills:false), show:true);
    }
}
