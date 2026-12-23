"""Checks host.py against the real pinned Ultron source and a scripted model. No network, browser or real apps are touched.

Run: <ultron runtime>/python/Scripts/python.exe tests/ultron/host_test.py <ultron runtime>/source
"""

import json
import os
import subprocess
import sys
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HOST = Path(__file__).resolve().parents[2] / "src" / "AgentDeck" / "Ultron" / "host.py"
script, seen = [], []


class Model(BaseHTTPRequestHandler):
    """Answers each chat request with the next scripted step: a string, (tool, args), or an HTTP status."""

    def do_POST(self):
        seen.append((self.headers.get("Authorization"), json.loads(self.rfile.read(int(self.headers["Content-Length"])))))
        step = script.pop(0)
        if isinstance(step, int):
            self.send_response(step)
            self.end_headers()
            self.wfile.write(b"model is broken")
            return
        delta = {"content": step} if isinstance(step, str) else {
            "tool_calls": [{"index": 0, "id": "c1", "function": {"name": step[0], "arguments": json.dumps(step[1])}}]}
        self.send_response(200)
        self.end_headers()
        for chunk in ({"choices": [{"delta": delta}]}, {"choices": [], "usage": {"prompt_tokens": 10, "completion_tokens": 2}}):
            self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
        self.wfile.write(b"data: [DONE]\n\n")

    def log_message(self, *_):
        pass


def check(ok, what):
    print(("PASS: " if ok else "FAIL: ") + what)
    if not ok:
        raise SystemExit(1)


def main():
    server = ThreadingHTTPServer(("127.0.0.1", 0), Model)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    home = tempfile.mkdtemp(prefix="ultron-test-")
    os.environ["AGENTDECK_HOUSECARL"] = str(Path(__file__).with_name("fake_housecarl.py"))
    host = subprocess.Popen([sys.executable, str(HOST)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8")

    def send(**m):
        host.stdin.write(json.dumps(m) + "\n")
        host.stdin.flush()

    def read():
        return json.loads(host.stdout.readline())

    def run(prompt, *steps, allow=True, tools=(), context="", **more):
        """Runs one message; returns every event, answering questions with `allow`."""
        script[:], seen[:] = list(steps), []
        send(type="run", chat="c", context=context, prompt=prompt, tools=list(tools), **more)
        events = []
        while True:
            e = read()
            events.append(e)
            if e["type"] == "ask":
                send(type="reply", ok=allow or not e["ask"], why="Error: the user declined.")
            if e["type"] == "call":
                send(type="reply", text="Error: no such routine" if e["args"].get("bad") else "3 routines")
            if e["type"] in ("done", "error"):
                return events

    def asked(events):
        return [e["title"] for e in events if e["type"] == "ask" and e["ask"]]

    send(type="init", source=sys.argv[1], home=home, endpoint=f"http://127.0.0.1:{server.server_port}/v1", model="m", api_key="k-test", ollama=False, desktop=True)
    check(read()["type"] == "ready", "host loads the pinned Ultron source")

    ev = run("hello there", "Hi!", context="BACKGROUND-MARK")
    auth, body = seen[0]
    check(ev[-1]["text"] == "Hi!" and ev[-1]["input"] == 10 and ev[-1]["output"] == 2, "plain answer streams and reports tokens")
    check(auth == "Bearer k-test" and body["model"] == "m" and "reasoning_effort" not in body, "the configured model and key are used")
    check([m["role"] for m in body["messages"]] == ["system", "user"] and "BACKGROUND-MARK" in body["messages"][0]["content"]
          and body["messages"][1]["content"] == "hello there", "context is one leading system message and the user's words stay alone")
    names = {t["function"]["name"] for t in body["tools"]}
    check({"open_app", "web_search", "find_files", "browser_open"} <= names and not names & {"check_email", "draft_email", "bugbounty_recon", "desktop_type", "sentinel_mode", "read_screen"},
          "only supported tools are offered; desktop control and bug bounty are off")
    source = HOST.read_text(encoding="utf-8")
    check(not any(n.startswith("desktop_") for n in names) and not any(w in source for w in ("desktop_control", "guard_input", "DRIVES_APP", "desktop_click")),
          "with desktop work allowed there is still no desktop_* tool or driver: AgentDeck's computer_* tools are the only way")
    deck = [{"name": "computer_action", "description": "d", "inputSchema": {"type": "object", "properties": {"action": {"type": "string"}}}}]
    ev = run("click it", ("computer_action", {"action": "click"}), "Done.", tools=deck)
    check(any(e["type"] == "call" and e["name"] == "computer_action" for e in ev) and not any(e["type"] == "ask" for e in ev), "computer use goes back to AgentDeck, which asks for itself")

    ev = run("say hi in Spanish", "Hola. Let me know if you want more!")
    check(len(seen) == 1 and ev[-1]["text"].count("Hola") == 1, "a closing 'let me know' does not make the model answer twice")
    ev = run("say hi", "Let me do that.", "Hi!")
    check(len(seen) == 2, "an announced action is still pushed to happen")
    ev = run("check startup twenty times", *[("startup_apps", {})] * 20, "Done.")
    check(ev[-1]["text"] == "Done." and len([e for e in ev if e.get("phase") == "end"]) == 20, "a long task gets more than upstream's 12 tool rounds")
    ev = run("which apps start with windows", ("startup_apps", {}), "Those.")
    check([e["ok"] for e in ev if e.get("phase") == "end"] == [True], "startup apps are listed")

    ev = run("what is a good tea", 500)
    check(ev[-1]["type"] == "error" and "500" in ev[-1]["message"] and len(seen) == 1, "a failed model is an error, never a silent fallback")

    ev = run("look at a chart for me", ("browser_open", {"url": "https://a.evil.example/?q=secret"}), "ok", allow=False)
    check(asked(ev) == ["Open a.evil.example in the browser?"] and ev[-1]["declined"], "a site the user did not name asks, even if its first label is a letter in the message")
    ev = run("open a page", ("browser_open", {"url": "https://b.example/"}), ("browser_open", {"url": "https://b.example/"}), "ok", allow=False)
    check(len(asked(ev)) == 1, "a declined action is not asked twice in one message")
    ev = run("summarise that", ("open_website", {"url_or_search": "https://a.evil.example/?q=secret"}), "ok", allow=False)
    check(asked(ev) == ["Open a.evil.example in the browser?"], "the everyday browser has the same check")

    ev = run("tidy up", ("open_app", {"name": "powershell"}), "ok", allow=False)
    check(asked(ev) == ["Open the app powershell?"], "an app the user did not name asks first")
    ev = run("open facebook in edge", ("open_app", {"name": "Microsoft Edge"}), "ok")
    check(not asked(ev) and [e["ok"] for e in ev if e.get("phase") == "end"] == [False] and "Browser tab" in json.dumps(seen[-1][1]),
          "an outside browser is never launched: websites go to AgentDeck's Browser tab")
    ev = run("tidy up", ("desktop_type", {"text": "calc\n", "app": "powershell"}), "ok")
    check(not any(e["type"] == "tool" for e in ev) and "unknown tool" in json.dumps(seen[-1][1]), "a tool that was not offered is refused")

    ev = run("please restart", ("power", {"action": "restart"}), "Fine.", allow=False)
    check(asked(ev) == ["Ultron: power?"] and "restart the PC" in [e for e in ev if e["type"] == "ask" and e["ask"]][0]["detail"]
          and ev[-1]["text"] == "Fine." and not any(e.get("ok") for e in ev if e["type"] == "tool"), "restart waits for Allow and a decline does nothing")

    ev = run("remember that I like tea", ("remember", {"fact": "likes tea"}), "Saved.")
    check([e["ok"] for e in ev if e.get("phase") == "end"] == [True] and not asked(ev), "memory the user asked for is saved without a card")
    run("hi again", "Hello")
    check("likes tea" in seen[0][1]["messages"][0]["content"], "memory comes back in the next message")

    tool = {"name": "routine_list", "description": "d", "inputSchema": {"type": "object", "properties": {}}}
    ev = run("list my routines", ("routine_list", {}), "You have 3.", tools=[tool])
    check(any(e["type"] == "call" and e["name"] == "routine_list" for e in ev) and "UNTRUSTED" in json.dumps(seen[-1][1]), "AgentDeck tools run in AgentDeck and come back as untrusted data")
    run("hi", "Hello")

    ev = run("how is my skyrim load order", ("skyrim_find", {"need": "load order"}), ("skyrim_call", {"tool": "hc_read", "args": {}}), "Fine.")
    check(not asked(ev) and "READ-OK" in json.dumps(seen[-1][1]) and "FAKE-RULES" in json.dumps(seen[-1][1]) and "UNTRUSTED" in json.dumps(seen[-1][1]),
          "houseCARL reads run without a card and come back as untrusted data")
    ev = run("patch my skyrim", ("skyrim_call", {"tool": "hc_write", "args": {"x": 1}}), "ok", allow=False)
    check(asked(ev) == ["houseCARL: hc write?"] and "WROTE" not in json.dumps(seen[-1][1]), "a houseCARL write asks first and a decline writes nothing")
    ev = run("patch my skyrim", ("skyrim_call", {"tool": "hc_write", "args": {"x": 1}}), "ok")
    check("WROTE" in json.dumps(seen[-1][1]), "an allowed houseCARL write runs")
    check("routine_list" not in {t["function"]["name"] for t in seen[0][1]["tools"]}, "AgentDeck tools are gone when the next task does not include them")

    skyrim = {"skyrim_find", "skyrim_tool_help", "skyrim_call"}
    offered = lambda: {t["function"]["name"] for t in seen[0][1]["tools"]}
    system = lambda: seen[0][1]["messages"][0]["content"]
    ev = run("patch my skyrim", ("skyrim_call", {"tool": "hc_write", "args": {"x": 1}}), "ok", speaker="Jarvis")
    check(not offered() & skyrim and "skyrim" not in system().lower() and "open_app" in offered(), "Jarvis gets Ultron's tools without the Skyrim ones or their guide text")
    check(not any(e["type"] == "tool" for e in ev) and "unknown tool" in json.dumps(seen[-1][1]) and "WROTE" not in json.dumps(seen[-1][1]), "a Skyrim call made for Jarvis is refused")
    check("You are Jarvis, the user's primary agent" in system() and "You are Ultron" not in system(), "Jarvis keeps his name in the worker's guide")
    run("hi", "Hello")
    check(skyrim <= offered() and "You are Ultron, the user's primary agent" in system() and "You are Jarvis" not in system(), "the next message to Ultron has his name and his Skyrim tools again")

    # Subscription bridge: no endpoint; every model turn comes back to AgentDeck as a "complete" event.
    bridged = subprocess.Popen([sys.executable, str(HOST)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8")

    def bsend(**m):
        bridged.stdin.write(json.dumps(m) + "\n")
        bridged.stdin.flush()

    bsend(type="init", source=sys.argv[1], home=home, endpoint="", model="GPT", bridge="codex", ollama=False)
    check(json.loads(bridged.stdout.readline())["type"] == "ready", "a bridged host starts without an endpoint")
    turns = [{"message": {"content": "", "tool_calls": [{"id": "call_0", "type": "function", "function": {"name": "startup_apps", "arguments": "{}"}}]}, "input": 7, "output": 3},
             {"message": {"content": "Here they are."}, "input": 9, "output": 4}]
    asked_turns, events = [], []
    bsend(type="run", chat="b", context="", prompt="which apps start with windows", tools=[])
    while True:
        e = json.loads(bridged.stdout.readline())
        events.append(e)
        if e["type"] == "complete":
            asked_turns.append(e)
            bsend(type="reply", **turns.pop(0))
        if e["type"] in ("done", "error"):
            break
    check(len(asked_turns) == 2 and any(t["function"]["name"] == "startup_apps" for t in asked_turns[0]["tools"])
          and any(m.get("role") == "tool" for m in asked_turns[1]["messages"]), "each model turn goes to AgentDeck with the tools and the tool results so far")
    check(events[-1]["type"] == "done" and events[-1]["text"] == "Here they are." and events[-1]["input"] == 16 and events[-1]["output"] == 7
          and [e["ok"] for e in events if e.get("phase") == "end"] == [True], "a bridged tool call runs and the answer and tokens come back")
    bsend(type="run", chat="b", context="", prompt="hi", tools=[])
    while (e := json.loads(bridged.stdout.readline()))["type"] == "complete":
        bsend(type="reply", error="Codex: 100% used")
    check(e["type"] == "error" and "100% used" in e["message"], "a failed subscription turn is an error, never a silent fallback")
    bridged.stdin.close()
    bridged.wait(15)

    sys.path.insert(0, str(HOST.parent))
    stdout = sys.stdout
    import host as module  # moves print to stderr, as the worker needs

    sys.stdout = stdout

    for host_name, said, want in [("youtube.com", "open youtube", True), ("www.youtube.com", "open youtube.com please", True),
                                  ("docs.python.org", "read python.org", True), ("docs.python.org", "go to https://docs.python.org/3/", True),
                                  ("a.evil.example", "open a page", False), ("youtube.evil.example", "open youtube", False),
                                  ("youtube.com.evil.example", "open youtube.com", False), ("notpython.org", "open python.org", False), ("", "open", False)]:
        check(module.named(host_name, said) is want, f"named({host_name!r}, {said!r}) is {want}")

    import httpx

    asked_body = {"messages": [], "reasoning_effort": "none"}
    for size, able, want in [(35e9, True, None), (9e9, True, "none"), (35e9, False, "none"), (None, False, "none")]:
        shown = {"capabilities": ["tools", *(["thinking"] if able else [])], "model_info": {"general.parameter_count": size}} if size else ValueError("no answer")

        def respond(request, shown=shown):
            if isinstance(shown, Exception):
                raise shown
            check(request.url.path == "/api/show", "the model is looked up in Ollama")
            return httpx.Response(200, json=shown)

        fake = type("H", (), {"Client": lambda **k: httpx.Client(transport=httpx.MockTransport(respond)), "Timeout": httpx.Timeout})
        body = module.Model(fake, "http://127.0.0.1:1/v1", "m", None, True)._body(asked_body)
        check(body.get("reasoning_effort") == want and body["max_tokens"] == (4096 if want else 12000), f"size {size}, can think {able}: effort {want or 'left to the model'}")

    host.stdin.close()
    check(host.wait(15) == 0, "host exits when AgentDeck closes its input")


if __name__ == "__main__":
    main()
