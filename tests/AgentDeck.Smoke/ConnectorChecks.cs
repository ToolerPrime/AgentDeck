using AgentDeck;
using System.IO;
using System.Text.Json;

internal static class ConnectorChecks
{
    public static async Task LiveComposioAsync()
    {
        try
        {
            Connectors.Apply([]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var count = await Connectors.VerifyCodexAsync("composio", "https://connect.composio.dev/mcp", Path.Combine(Path.GetTempPath(), "AgentDeck-connector-check"), timeout.Token);
            Console.WriteLine($"PASS: LIVE Composio authenticated tool discovery via Codex ({count} tools; no tool executed)");
        }
        finally { Connectors.Apply([]); }
    }

    // AGENTDECK_LIVE_COMPOSIO_KEY: a Composio Connect key (ck_). Reads the public catalog and this account's connections; connects nothing.
    public static async Task LiveComposioKeyAsync(string key)
    {
        try
        {
            Connectors.Apply([new("composio", true, Connectors.Protect(key))]);
            if (!Connectors.Personal || !Connectors.CodexServers.Contains("x-consumer-api-key") || !Connectors.ClaudeServers.Contains("connect.composio.dev")) throw new InvalidOperationException("A saved ck_ key turns on personal Connect apps and reaches Codex and Claude");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var catalog = await Connectors.CatalogAsync(timeout.Token);
            if (catalog.Count < 1000 || catalog[0].Name != "Gmail" || !catalog.Any(a => a.Slug == "pandadoc") || catalog.Count(a => a.Categories.Length > 0) < 1000) throw new InvalidOperationException($"Catalog parsed badly: {catalog.Count} apps, first {catalog.FirstOrDefault()?.Name}");
            var connected = await Connectors.RefreshConnectedAsync(timeout.Token);
            Console.WriteLine($"PASS: LIVE Connect apps on a personal Composio key: {catalog.Count} apps, {catalog.SelectMany(a => a.Categories).Distinct().Count()} categories, {connected.Count} connected ({string.Join(", ", Connectors.ConnectedNames)})");
        }
        finally { Connectors.Apply([]); }
    }

    public static void Run()
    {
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            Console.WriteLine("PASS: " + message);
        }
        var driveReply = MainWindow.ConnectorReplyHint(TaskNeeds.Analyze("try again", "Find the videos in my Google Drive for the VSL", false));
        Check(driveReply.Contains("confirmed files") && driveReply.Contains("at most five") && driveReply.Contains("partial page")
            && MainWindow.ConnectorReplyHint(TaskNeeds.Analyze("Write a blog", null, false)) == "", "A Drive retry prioritizes verified files and concise links without adding instructions to ordinary chat");
        try
        {
            Connectors.Apply([new("composio", true, null, SignedIn: true, OAuthProviders: ["Codex"])]);
            Check(Connectors.CodexIds.Contains("composio") && !Connectors.ClaudeAllowed.Contains("composio"), "OAuth connector permissions follow the provider that actually signed in");
            if (Cloud.Session is null)
                Check(Connectors.Covers("Google Drive") && Connectors.AvailableTo("Codex", null, "Google Drive")
                    && !Connectors.AvailableTo("Claude", null, "Google Drive") && !Connectors.Dedicated("Google Drive", null),
                    "CLI-only Composio keeps the authenticated provider eligible without claiming a dedicated server");
            Connectors.Apply([
                new("one", true, null, "https://example.invalid/mcp", SignedIn: true, Name: "Team Google-Drive MCP", OAuthProviders: ["Codex"]),
                new("two", true, null, "https://example.invalid/mcp?name=googledrive", Name: "Other"),
                new("three", true, null, "https://example.invalid/google_calendar/mcp", Name: "Events")]);
            Check(Connectors.AvailableTo("Codex", ["one"], "Google Drive") && !Connectors.AvailableTo("Claude", null, "Google Drive")
                && !Connectors.AvailableTo("Codex", ["two"], "Google Drive") && !Connectors.Dedicated("Google Drive", null, "Claude")
                && Connectors.Dedicated("Google Calendar", ["three"], "Claude") && Connectors.AvailableTo("Claude", ["two"]),
                "Named apps require matching MCP access for the selected provider and agent, even with unrelated servers enabled");
            Connectors.Apply([new("composio", true, null, SignedIn: true)]);
            Check(Connectors.CodexServers.Contains("composio") && Connectors.ClaudeServers.Contains("composio"), "Existing OAuth connection records remain compatible");
            Connectors.Apply([new("custom", true, null, "https://example.invalid/mcp", new() { ["Authorization"] = Connectors.Protect("Bearer fixture") }, Name: "Custom")]);
            var configText = CodexClient.McpConfig(["custom", "composio", "user.with.dots"]);
            Check(configText.Contains("custom = { url") && !configText.Contains("\"custom\" = { enabled = false }") && configText.Contains("\"composio\" = { enabled = false }") && configText.Contains("\"user.with.dots\" = { enabled = false }"),
                "Codex keeps active custom servers and disables inactive built-ins and quoted user server names");
            Check(Connectors.CodexServers.Contains("enabled = true"), "Enabled connectors override a disabled user configuration");
            using var config = JsonDocument.Parse(BrowserTool.ClaudeConfig);
            Check(config.RootElement.GetProperty("mcpServers").GetProperty("custom").GetProperty("headers").GetProperty("Authorization").GetString() == "${AGENTDECK_MCP_CUSTOM_0}", "Custom connector headers remain environment references");
            // Connector and Chrome tools do not pass WorkspaceSession.CallAsync: a read-only agent gets none, and only Codex (which asks before each call) loads them for the open kit.
            var plain = TaskNeeds.Analyze("hello there", null, false);
            WorkspaceSession Turn(bool wants, bool kit, bool readOnly) => new() { Needs = plain with { Connector = wants, Target = ToolTarget.PersonalBrowser }, ToolNeeds = kit ? plain with { Connector = true } : null, IsReadOnly = () => readOnly, Invoke = (_, _, _) => Task.FromResult("ok") };
            bool ClaudeHas() => BrowserTool.ClaudeConfig.Contains("\"custom\":{") || BrowserTool.ClaudeAllowed.Contains("mcp__custom");
            bool CodexHas() => BrowserTool.CodexConfig.Contains("custom = { url");
            try
            {
                using (var asked = Turn(true, false, false))
                {
                    WorkspaceSession.Current.Value = asked;
                    Check(ClaudeHas() && CodexHas() && MainWindow.CodexMayReach(asked, "custom", "send", false) && MainWindow.CodexMayReach(asked, BrowserTool.Server, "click", true) && !MainWindow.CodexMayReach(asked, BrowserTool.Server, "click", false),
                        "A request for a connected app loads its servers for Claude and Codex, and Codex may ask to call them");
                }
                using (var reader = Turn(true, true, true))
                {
                    WorkspaceSession.Current.Value = reader;
                    Check(!ClaudeHas() && !CodexHas() && CodexClient.McpConfig(["custom"]).Contains("\"custom\" = { enabled = false }")
                        && !MainWindow.CodexMayReach(reader, "custom", "send", true) && !MainWindow.CodexMayReach(reader, BrowserTool.Server, "click", true),
                        "A read-only agent gets no connector servers on Claude or Codex, and a Codex connector or Chrome call is refused before any approval");
                }
                using (var open = Turn(false, true, false))
                {
                    WorkspaceSession.Current.Value = open;
                    Check(CodexHas() && MainWindow.CodexMayReach(open, "custom", "send", false) && !ClaudeHas(),
                        "When the open kit offers app_connect, Codex loads the connector servers and still asks before each call; Claude Code loads them only for a request that asks for an app");
                }
            }
            finally { WorkspaceSession.Current.Value = null; }
            // AgentPhone signed in through the browser reaches agents like Orgo; an AgentPhone or AgentMail key stays with the built-in email and phone tool.
            Connectors.Apply(Connectors.ForAgents([new("agentphone", true, null, SignedIn: true, OAuthProviders: ["Codex"]), new("agentmail", true, Connectors.Protect("am_fixture"))]));
            Check(Connectors.CodexIds.Contains("agentphone") && !Connectors.CodexIds.Contains("agentmail"), "AgentPhone browser sign-in reaches agents; mail and phone keys stay with the email and phone tool");
            Connectors.Apply(Connectors.ForAgents([new("agentphone", true, Connectors.Protect("ap_fixture"))]));
            Check(!Connectors.CodexIds.Contains("agentphone"), "A keyed AgentPhone account is not also added as a connector");
            Connectors.Apply([new("agentmail", true, "damaged-base64")]);
            Check(Connectors.Active.Count == 0 && Environment.GetEnvironmentVariable("AGENTDECK_MCP_CUSTOM_0") is null, "Damaged saved credentials do not crash startup and removed headers are cleared");
            // The agent's terminal is a child of AgentDeck: it must not inherit the keys held for the MCP clients, and a key that still shows up in a tool reply is scrubbed.
            Connectors.Apply([new("custom", true, null, "https://example.invalid/mcp", new() { ["Authorization"] = Connectors.Protect("Bearer fixture-key-123") }, Name: "Custom")]);
            var shellEnvironment = Pty.EnvironmentBlock();
            Check(Environment.GetEnvironmentVariable("AGENTDECK_MCP_CUSTOM_0") == "Bearer fixture-key-123" && !shellEnvironment.Contains("AGENTDECK_MCP_", StringComparison.OrdinalIgnoreCase) && !shellEnvironment.Contains("fixture-key-123")
                && shellEnvironment.Contains("PATH=", StringComparison.OrdinalIgnoreCase) && shellEnvironment.EndsWith("\0\0", StringComparison.Ordinal),
                "The agent terminal starts without the connector keys and keeps the rest of the environment");
            var connectorKeys = Connectors.Secrets().ToArray();
            Check(connectorKeys.Contains("Bearer fixture-key-123") && connectorKeys.Contains("fixture-key-123") && Vault.Scrub("key fixture-key-123 and Bearer fixture-key-123", connectorKeys) == "key [vault secret] and [vault secret]"
                && File.ReadAllText(RoutingIntentChecks.SourceFile("Vault.cs")).Contains("found.AddRange(Connectors.Secrets());"),
                "A connector key in a tool reply is scrubbed, with or without its Bearer word");
            Connectors.Apply([]);
            Check(!Connectors.Secrets().Any(), "A connector that is turned off leaves no key in the scrub list");
        }
        finally { Connectors.Apply([]); }
    }
}
