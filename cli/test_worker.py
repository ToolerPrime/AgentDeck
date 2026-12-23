import os
import tempfile
import unittest
from unittest.mock import patch
from types import SimpleNamespace
import deck_worker as w


class WorkerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        env = patch.dict(os.environ, LOCALAPPDATA=temp.name)
        env.start()
        self.addCleanup(env.stop)

    def call(self, cmd, action=None, id=None):
        return w.dispatch(SimpleNamespace(cmd=cmd, action=action, id=id, task='hello'), None, None)

    def test_queue(self):
        task = self.call('enqueue')['id']
        db = w.connect()
        def rpc(command, method, params, timeout):
            self.assertTrue(w.running())
            self.assertTrue(params['arguments']['local_only'])
            self.call('service','stop')
            return {'content':['ok']}
        w.serve(db, [], rpc)
        self.assertEqual(self.call('jobs','get',task)['state'],'done')
        self.call('jobs','delete',task)
        self.assertEqual(self.call('jobs','list'),[])
        db.close()

    def test_recovery_and_failure(self):
        db = w.connect()
        old = self.call('enqueue')['id']
        db.execute("UPDATE jobs SET state='running'")
        other = self.call('enqueue')['id']
        def fail(*args):
            self.call('service','stop')
            raise OSError('test failure')
        w.serve(db, [], fail)
        self.assertEqual(self.call('jobs','get',old)['state'],'interrupted')
        self.assertEqual(self.call('jobs','get',other)['state'],'failed')
        db.close()

    def test_cancel(self):
        task = self.call('enqueue')['id']
        self.assertEqual(self.call('jobs','cancel',task)['state'],'cancelled')
        with self.assertRaises(ValueError):
            self.call('jobs','cancel',task)
