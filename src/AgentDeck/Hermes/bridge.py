"""AgentDeck's one-task host for the installed upstream Hermes Python library."""
import contextlib
import json
import os
import sys

source, home, root = sys.argv[1:4]
sys.path.insert(0, source)
os.environ["HERMES_HOME"] = home
os.chdir(root)

def emit(event):
    print(json.dumps(event, ensure_ascii=True), flush=True)

try:
    options = json.loads(sys.stdin.read())
    # Diagnostics must not corrupt the JSONL protocol. Only our callbacks use stdout.
    wire = sys.stdout
    def emit(event):
        wire.write(json.dumps(event, ensure_ascii=True) + "\n")
        wire.flush()
    with contextlib.redirect_stdout(sys.stderr):
        from run_agent import AIAgent
        from tools.mcp.manager import discover_mcp_tools, shutdown_all_managers
        discovered = discover_mcp_tools(allowed_mcp_names=["agentdeck"])
        if options["required_tools"] and not discovered:
            # Retry only discovery, before any model or tool can act.
            import time
            time.sleep(0.5)
            discovered = discover_mcp_tools(allowed_mcp_names=["agentdeck"])
            if not discovered:
                raise RuntimeError("Hermes did not discover AgentDeck's task-scoped MCP tools after two attempts. No task was run.")
        def progress(kind, tool_name=None, preview=None, args=None, **kwargs):
            if kind in ("tool.started", "tool.completed"):
                emit({"type": "activity", "name": tool_name, "stage": kind})
        agent = AIAgent(model=options["model"], provider="custom", base_url=options["base_url"],
            api_key=options.get("api_key") or "ollama", enabled_toolsets=["mcp-agentdeck"],
            max_iterations=24, quiet_mode=True, skip_context_files=True, skip_background_review=True,
            skip_memory=False, cwd=root, gateway_session_key=options["memory_scope"],
            stream_delta_callback=lambda value: emit({"type": "text", "text": value}) if value else None,
            tool_progress_callback=progress, max_tokens=4096)
        if set(agent.valid_tool_names) - set(discovered):
            raise RuntimeError("Hermes exposed extra tools: " + ", ".join(sorted(set(agent.valid_tool_names) - set(discovered))))
        try:
            result = agent.run_conversation(options["prompt"])
            emit({"type": "result", "text": result.get("final_response", ""),
                "exit_code": 1 if result.get("failed") else 0,
                "input": result.get("input_tokens"), "output": result.get("output_tokens")})
        finally:
            shutdown_all_managers(timeout=5)
except Exception as error:
    emit({"type": "error", "message": str(error)[:700]})
    sys.exit(1)
