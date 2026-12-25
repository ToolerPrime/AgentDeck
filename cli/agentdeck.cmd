@echo off
setlocal
set "AGENTDECK_MCP=%~dp0mcp\AgentDeck.Mcp.exe"
python "%~dp0agentdeck_cli.py" %*
exit /b %ERRORLEVEL%
