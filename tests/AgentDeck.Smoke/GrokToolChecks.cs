using AgentDeck;

/// <summary>Grok Build with AgentDeck's tools: only behind the Settings toggle, only for embedded tool work, and only AgentDeck's own MCP tools allowed.</summary>
internal static class GrokToolChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    public static void Run()
    {
        TaskNeeds Needs(string prompt, bool images = false) => TaskNeeds.Analyze(prompt, null, images);
        var off = new Settings();
        var on = off with { GrokTools = true };
        Require(!off.GrokTools, "Grok tools are off until turned on in Settings");
        var browse = Needs("go to amazon and find a usb-c hub");
        Require(!CapabilityRouter.GrokCanTool(off, browse) && CapabilityRouter.GrokCanTool(on, browse), "A browser task reaches Grok Build only with the toggle on");
        Require(CapabilityRouter.GrokCanTool(on, Needs("list the files in my project folder")), "A files task reaches Grok Build with the toggle on");
        Require(!CapabilityRouter.GrokCanTool(on, Needs("what is the capital of France")), "A plain question needs no tools, so it stays a read-only Grok run");
        Require(!CapabilityRouter.GrokCanTool(on, Needs("make me a photo of a red car")), "Image generation never goes to Grok Build");
        Require(!CapabilityRouter.GrokCanTool(on, Needs("go to amazon and find this item", images: true)), "Vision never goes to Grok Build");
        Require(!CapabilityRouter.GrokCanTool(on, browse with { Pdf = true }) && !CapabilityRouter.GrokCanTool(on, browse with { Explicit = true }), "PDFs and uncensored work never go to Grok Build");
        Require(!CapabilityRouter.GrokCanTool(on, browse with { Connector = true }), "Connected apps never go to Grok Build (their tools skip the approval gate)");
        Require(CapabilityRouter.GrokCanTool(on, browse with { Target = ToolTarget.PersonalBrowser }) && !CapabilityRouter.GrokCanTool(on, browse with { Target = ToolTarget.RemoteComputer }) && !CapabilityRouter.GrokCanTool(on, browse with { Globe = true }),
            "Grok Build can work in the person's own browser through AgentDeck's tools, and gets no paired computer and no globe");
        var plain = CliAgent.GrokPermissions;
        Require(plain.Contains("\"Bash(*)\"") && plain.Contains("\"Edit(**)\"") && plain.Contains("\"Read(**)\"") && plain.Contains("MCPTool(agentdeck__*)")
            && !plain.Contains("agentdeck_chrome") && !plain.Contains("gods-eye"), "Grok's own shell, edit and read tools are denied; only AgentDeck's tools are allowed");
        var (scope, enabled) = (WorkspaceSession.Current.Value, BrowserTool.Enabled);
        try
        {
            BrowserTool.Enabled = true;
            using var task = new WorkspaceSession { Needs = browse with { Target = ToolTarget.PersonalBrowser, Globe = true }, Invoke = (_, _, _) => Task.FromResult("") };
            WorkspaceSession.Current.Value = task;
            using var config = System.Text.Json.JsonDocument.Parse(BrowserTool.GrokConfig);
            Require(BrowserTool.AttachChrome && config.RootElement.GetProperty("mcpServers").EnumerateObject().Select(s => s.Name).SequenceEqual([DeckTools.Server]),
                "Grok gets AgentDeck's server and no other, even for a task in the person's own browser or on the globe");
        }
        finally { (WorkspaceSession.Current.Value, BrowserTool.Enabled) = (scope, enabled); }
        Require(!CliAgent.Grok.Args.Contains("--always-approve") && !CliAgent.Grok.Args.Contains("--yolo") && CliAgent.Grok.Args.Contains("plan"), "Grok Build's default run stays in plan mode and never auto-approves");
        Require(!BrowserTool.GrokConfig.Contains("composio", StringComparison.OrdinalIgnoreCase) && BrowserTool.GrokConfig.Contains("\"" + DeckTools.Server + "\""), "Grok's MCP config carries AgentDeck's server and no connectors");
    }
}
