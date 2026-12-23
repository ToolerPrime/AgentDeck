# AgentDeck CLI

Use Python 3.10+ and the standalone Windows MCP build. In a repository checkout run the following from PowerShell with the project's .NET SDK installed.

~~~powershell
./scripts/Publish-Mcp.ps1
$env:AGENTDECK_MCP = (Resolve-Path ./artifacts/mcp/AgentDeck.Mcp.exe).Path
python -m pip install ./cli
agentdeck doctor
agentdeck tools
agentdeck agents
agentdeck models
agentdeck run "Summarize the attached file" --file README.md
agentdeck run "Review this proposal" --target codex --allow-cloud
agentdeck call list_agents --confirm
agentdeck gpu status
~~~

Output is JSON. Doctor checks the MCP handshake, executable discovery and whether VAST_API_KEY is set. GPU status requires that variable and only reads Vast inventory. No automatic rental changes. Use a trusted absolute MCP path. Each invocation starts a new server and closes it after completion. Use --timeout before the command to change the 600-second client deadline. Timing out does not guarantee remote cancellation.

Run defaults to local-only delegation. Review files before allowing cloud use. Generic call accepts --file args.json and requires --confirm. It forwards the specified arguments directly, including for Jarvis actions with real-world effects. The local-only default applies to run only. Server permissions still apply. Review generated results. No persistent scheduler or desktop job queue is installed.

Run python -m unittest from this directory for offline tests.
