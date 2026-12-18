"""A stand-in houseCARL MCP server for host_test.py: one read-only tool and one that writes."""

import json
import sys

TOOLS = [
    {"name": "hc_read", "description": "Read the load order.", "inputSchema": {"type": "object", "properties": {}}, "annotations": {"readOnlyHint": True}},
    {"name": "hc_write", "description": "Write a patch plugin.", "inputSchema": {"type": "object", "properties": {"x": {"type": "integer"}}}},
]
for line in sys.stdin:
    message = json.loads(line)
    if "id" not in message:
        continue
    method = message["method"]
    result = ({"protocolVersion": "2025-06-18", "capabilities": {"tools": {}}, "serverInfo": {"name": "fake"}, "instructions": "FAKE-RULES"} if method == "initialize"
              else {"tools": TOOLS} if method == "tools/list"
              else {"content": [{"type": "text", "text": "READ-OK" if message["params"]["name"] == "hc_read" else "WROTE"}]})
    print(json.dumps({"jsonrpc": "2.0", "id": message["id"], "result": result}), flush=True)
