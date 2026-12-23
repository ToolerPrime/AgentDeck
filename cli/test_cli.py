import io
import json
import sys
import unittest
from unittest.mock import patch
import agentdeck_cli as c


class TestDeck(unittest.TestCase):
    def test_transport(self):
        child = """import sys,json
a,b,c=map(json.loads,sys.stdin)
assert a['method']=='initialize' and b['method']=='notifications/initialized'
for i in (a,c): print(json.dumps(dict(id=i['id'],result=i['params'])))"""
        self.assertEqual(c.rpc([sys.executable, '-c', child], 'tools/call', {'name':'test'}, 5), {'name':'test'})

    @patch('sys.stdout', new_callable=io.StringIO)
    @patch.object(c, 'server', return_value=['fake'])
    @patch.object(c, 'rpc', return_value={'tools':[]})
    def test_actions(self, rpc, server, out):
        c.run(['run', 'test'])
        self.assertTrue(rpc.call_args.args[2]['arguments']['local_only'])
        c.run(['doctor'])
        self.assertIn('mcp_tools', out.getvalue())
        for cmd, name in [('models','list_local_models'), ('agents','list_agents')]:
            c.run([cmd])
            self.assertEqual(rpc.call_args.args[2]['name'], name)
        with self.assertRaises(ValueError):
            c.run(['call','jarvis_api'])
        rpc.return_value = {'isError': True}
        with self.assertRaises(SystemExit):
            c.run(['call','delegate_local','--confirm'])
