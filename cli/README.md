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

Run defaults to local-only delegation. Review files before allowing cloud use. Generic call accepts --file args.json and requires --confirm. It forwards the specified arguments directly, including for Jarvis actions with real-world effects. The local-only default applies to run only. Server permissions still apply. Review generated results. The CLI queue is separate from desktop routines.

Run python -m unittest from this directory for offline tests.

## Background worker

With the Windows release extracted, run .\agentdeck.cmd doctor first. Use the same launcher in place of agentdeck below if you have not installed the Python package. The launcher sets AGENTDECK_MCP for this bundle. Requires Python 3.10+ on PATH.

~~~powershell
agentdeck service start
agentdeck enqueue "Summarize the pros and cons of batch processing"
agentdeck jobs list
agentdeck jobs get JOB_ID
agentdeck jobs cancel JOB_ID
agentdeck jobs delete JOB_ID
agentdeck service status
agentdeck service stop
~~~

This is a per-user process that continues after the terminal and desktop app close. It does not auto-start after logout or reboot. Use agentdeck serve for foreground supervision. Stop drains the current job and leaves queued work for the next start. An interrupted job is flagged on restart and will not automatically rerun. Only pending work can be cancelled. Job execution is serial, local-only and text-only. No remote commands, GPU rentals or cloud fallback. CLI jobs are separate from desktop routines. Tasks and results persist as plaintext under %LOCALAPPDATA%\.agentdeck-cli until deleted. Avoid sensitive material. The worker log is worker.log in that directory.
