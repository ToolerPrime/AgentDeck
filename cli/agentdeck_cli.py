"""Headless client for AgentDeck's standalone MCP server."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from urllib.request import build_opener, HTTPRedirectHandler, Request


def server():
    path = os.getenv('AGENTDECK_MCP') or shutil.which('AgentDeck.Mcp.exe')
    if not path or not Path(path).is_file():
        raise ValueError('Set AGENTDECK_MCP to the full path of AgentDeck.Mcp.exe.')
    return [str(Path(path).resolve())]


def rpc(command, method, params, timeout):
    # AgentDeck drains pending calls at stdin EOF. Each invocation owns its child.
    messages = [
        dict(id=1, method='initialize', params=dict(protocolVersion='2025-06-18',
             capabilities={}, clientInfo=dict(name='agentdeck-cli', version='0.1.0'))),
        dict(method='notifications/initialized'),
        dict(id=2, method=method, params=params)]
    payload = ''.join(json.dumps(dict(jsonrpc='2.0', **m)) + '\n' for m in messages)
    proc = subprocess.run(command, input=payload, encoding='utf-8', stdout=subprocess.PIPE,
                          check=True, timeout=timeout)
    replies = {}
    for line in proc.stdout.splitlines():
        if not line.strip():
            continue
        msg = json.loads(line)
        if 'error' in msg:
            raise ValueError(str(msg['error']))
        if 'id' in msg:
            replies[msg['id']] = msg.get('result')
    if not all(isinstance(replies.get(i), dict) for i in (1, 2)):
        raise ValueError('Incomplete AgentDeck MCP response.')
    return replies[2]


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def rentals():
    key = os.environ.get('VAST_API_KEY')
    if not key:
        raise ValueError('Set VAST_API_KEY for read-only rental inventory.')
    req = Request('https://console.vast.ai/api/v1/instances/?owner=me',
                  headers={'Authorization': 'Bearer ' + key})
    with build_opener(NoRedirect).open(req, timeout=20) as response:
        items = json.load(response)['instances']
    return [{k: item.get(k) for k in ('id', 'gpu_name', 'num_gpus', 'actual_status',
                                      'dph_total')} for item in items]


def run(argv):
    p = argparse.ArgumentParser(prog='agentdeck')
    p.add_argument('--timeout', type=int, default=600)
    subs = p.add_subparsers(dest='cmd', required=True)
    for name in ['doctor', 'tools', 'models', 'agents']:
        subs.add_parser(name)
    subs.add_parser('gpu').add_argument('action', choices=['status'])
    task = subs.add_parser('run')
    task.add_argument('task')
    task.add_argument('--target', default='local')
    task.add_argument('--file', action='append', default=[], type=Path)
    task.add_argument('--allow-cloud', action='store_true')
    call = subs.add_parser('call', help='Use an MCP tool, including tools with side effects')
    call.add_argument('name')
    call.add_argument('--file', type=Path)
    call.add_argument('--confirm', action='store_true')
    subs.add_parser('serve', help='Run the queue worker in the foreground')
    subs.add_parser('service').add_argument('action', choices=['start','status','stop'])
    subs.add_parser('enqueue').add_argument('task')
    jobs = subs.add_parser('jobs')
    jobs.add_argument('action', choices=['list','get','cancel','delete'])
    jobs.add_argument('id', nargs='?')
    a = p.parse_args(argv)
    if a.cmd in ('serve','service','enqueue','jobs'):
        import deck_worker
        import sqlite3
        try:
            result = deck_worker.dispatch(a, server, rpc)
        except (RuntimeError, sqlite3.Error) as exc:
            raise ValueError(str(exc)) from exc
        if result is not None:
            print(json.dumps(result))
        return
    if a.cmd == 'gpu':
        print(json.dumps(rentals()))
        return
    method = 'tools/call'
    if a.cmd in ['tools', 'doctor']:
        method, params = 'tools/list', {}
    elif a.cmd == 'run':
        root = Path.cwd().resolve()
        files = [f.resolve(strict=True) for f in a.file]
        if len(files) > 6 or any(not f.is_relative_to(root) or not f.is_file() for f in files):
            raise ValueError('Use up to six files under the working directory.')
        params = dict(name='delegate_task', arguments=dict(task=a.task, target=a.target,
                      project_root=str(root), files=list(map(str, files)), local_only=not a.allow_cloud))
    elif a.cmd == 'call':
        if not a.confirm:
            raise ValueError('Review tool arguments and pass --confirm to allow execution.')
        args = json.loads(a.file.read_text(encoding='utf-8-sig')) if a.file else {}
        if not isinstance(args, dict):
            raise ValueError('Expected a JSON object.')
        params = dict(name=a.name, arguments=args)
    else:
        params = dict(name={'agents': 'list_agents', 'models': 'list_local_models'}[a.cmd], arguments={})
    result = rpc(server(), method, params, a.timeout)
    if a.cmd == 'doctor':
        result = dict(mcp_tools=[t['name'] for t in result['tools']],
                      on_path={x: bool(shutil.which(x)) for x in ['codex', 'claude', 'ollama', 'blender']},
                      vast_key_configured=bool(os.getenv('VAST_API_KEY')))
    print(json.dumps(result))
    if result.get('isError'):
        raise SystemExit(1)


def main():
    try:
        run(sys.argv[1:])
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as exc:
        sys.exit(str(exc))


if __name__ == '__main__':
    main()
