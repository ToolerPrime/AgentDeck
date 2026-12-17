"""houseCARL (Skyrim SE modding MCP server) for Ultron, sized for a local model.

houseCARL lists 31 tools whose schemas total ~210K characters, far more than a local model's whole context. Ultron gets three
small tools instead: find a houseCARL tool, read one tool's arguments, call it. Read-only tools (the server's readOnlyHint) run
at once; everything else asks AgentDeck first, through the host's gate.
"""

import json
import os
import subprocess
import sys
import threading

EXE = os.environ.get("AGENTDECK_HOUSECARL") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "houseCARL", "server", "housecarl-mcp.exe")
TIMEOUT = 300  # houseCARL sweeps of a big load order take minutes
RESULT_CHARS = 12000  # about 3K tokens of a tool result

NAMES = {"skyrim_find", "skyrim_tool_help", "skyrim_call"}
TOOLS = [
    {"type": "function", "function": {
        "name": "skyrim_find",
        "description": "Skyrim SE modding through houseCARL (the user's MO2 load order, plugins, records, conflicts, meshes, scripts, "
                       "Nexus lookups). Lists houseCARL tools that match what you need. Use it first for any Skyrim mod task.",
        "parameters": {"type": "object", "properties": {"need": {"type": "string", "description": "What you want to do, in a few words"}},
                       "required": ["need"]}}},
    {"type": "function", "function": {
        "name": "skyrim_tool_help",
        "description": "The arguments one houseCARL tool takes. Call before skyrim_call unless you already know them.",
        "parameters": {"type": "object", "properties": {"tool": {"type": "string", "description": "Tool name from skyrim_find"}},
                       "required": ["tool"]}}},
    {"type": "function", "function": {
        "name": "skyrim_call",
        "description": "Run one houseCARL tool. Writes go to a new patch plugin or mod folder and only take effect once the user enables it in MO2.",
        "parameters": {"type": "object", "properties": {
            "tool": {"type": "string", "description": "Tool name from skyrim_find"},
            "args": {"type": "object", "description": "Arguments as skyrim_tool_help describes"}},
            "required": ["tool"]}}},
]


class Server:
    """One houseCARL process over stdio JSON-RPC, started on first use and kept for the worker's life."""

    def __init__(self, exe=EXE):
        self.exe, self.proc, self.tools, self.guide, self.next_id = exe, None, {}, "", 0
        self.lock = threading.Lock()

    @staticmethod
    def available(exe=EXE):
        return bool(exe) and os.path.isfile(exe)

    def _start(self):
        if self.proc and self.proc.poll() is None:
            return
        command = [sys.executable, self.exe] if self.exe.endswith(".py") else [self.exe]  # .py: the test stand-in
        self.proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                     text=True, encoding="utf-8", creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        init = self._rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "agentdeck-ultron", "version": "1"}})
        self.guide = init.get("instructions") or ""
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        self.tools = {t["name"]: t for t in self._rpc("tools/list").get("tools", [])}

    def _send(self, message):
        self.proc.stdin.write(json.dumps(message) + "\n")
        self.proc.stdin.flush()

    def _rpc(self, method, params=None):
        self.next_id += 1
        wanted = self.next_id
        self._send({"jsonrpc": "2.0", "id": wanted, "method": method, "params": params or {}})
        box = {}

        def read():
            while True:
                line = self.proc.stdout.readline()
                if not line:
                    box["error"] = "houseCARL stopped."
                    return
                try:
                    message = json.loads(line)
                except ValueError:
                    continue
                if message.get("id") == wanted:
                    box.update(message)
                    return

        reader = threading.Thread(target=read, daemon=True)
        reader.start()
        reader.join(TIMEOUT)
        if reader.is_alive() or "error" in box and isinstance(box["error"], str):
            self.close()  # a stuck or dead server is restarted on the next call
            raise RuntimeError(box.get("error") or f"houseCARL did not answer {method} within {TIMEOUT} seconds.")
        if "error" in box:
            raise RuntimeError(f"houseCARL: {box['error'].get('message', box['error'])}")
        return box.get("result") or {}

    def close(self):
        if self.proc:
            self.proc.kill()
            self.proc = None

    def list(self):
        with self.lock:
            self._start()
            return self.tools

    def call(self, name, args):
        with self.lock:
            self._start()
            result = self._rpc("tools/call", {"name": name, "arguments": args})
        text = "\n".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
        if not text and result.get("structuredContent") is not None:
            text = json.dumps(result["structuredContent"], ensure_ascii=False)
        if len(text) > RESULT_CHARS:
            text = text[:RESULT_CHARS] + f"\n[cut: {len(text) - RESULT_CHARS} more characters. Ask for less, e.g. a narrower filter or limit.]"
        return ("Error: " if result.get("isError") else "") + text

    def read_only(self, name):
        return bool((self.list().get(name, {}).get("annotations") or {}).get("readOnlyHint"))


def _brief(schema, depth=0):
    """A tool's input schema without long prose, so one tool's arguments fit a small model's context."""
    if isinstance(schema, dict):
        out = {}
        for key, value in schema.items():
            if key in ("examples", "$schema", "additionalProperties", "title"):
                continue
            if key == "description" and isinstance(value, str):
                out[key] = value if len(value) <= 160 else value[:157] + "..."
            else:
                out[key] = _brief(value, depth + 1)
        return out
    if isinstance(schema, list):
        return [_brief(v, depth + 1) for v in schema]
    return schema


def find(server, need):
    words = {w for w in str(need).lower().replace("_", " ").split() if len(w) > 2}
    tools = server.list()

    def score(item):
        name, tool = item
        text = (name.replace("_", " ") + " " + (tool.get("description") or "")).lower()
        return sum(text.count(w) for w in words)

    ranked = sorted(tools.items(), key=score, reverse=True)
    picked = [(n, t) for n, t in ranked if score((n, t)) > 0][:8] or ranked
    lines = [f"- {n}{' (read-only)' if (t.get('annotations') or {}).get('readOnlyHint') else ' (writes, asks the user)'}: "
             f"{(t.get('description') or '').split('. ')[0][:220]}" for n, t in picked]
    return "houseCARL tools for this:\n" + "\n".join(lines) + "\n\nhouseCARL rules:\n" + server.guide[:1800]


def tool_help(server, name):
    tool = server.list().get(name)
    if tool is None:
        return f"Error: houseCARL has no tool named {name}. Use skyrim_find."
    text = json.dumps(_brief(tool.get("inputSchema") or {}), ensure_ascii=False)
    if len(text) > 7000:
        text = text[:7000] + " ...[cut]"
    return f"{name}: {(tool.get('description') or '')[:600]}\nArguments (JSON schema): {text}"
