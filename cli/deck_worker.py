"""A per-user, serial AgentDeck queue. No network listener or shell commands."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time
import uuid


def home():
    path = Path(os.environ.get('LOCALAPPDATA') or Path.home()) / '.agentdeck-cli'
    path.mkdir(mode=0o700, parents=True, exist_ok=True)
    return path


def connect():
    db = sqlite3.connect(home() / 'queue.sqlite', timeout=10, isolation_level=None)
    db.row_factory = sqlite3.Row
    db.executescript("""
        CREATE TABLE IF NOT EXISTS jobs (
          id TEXT PRIMARY KEY, task TEXT, created REAL, state TEXT, result TEXT);
        CREATE TABLE IF NOT EXISTS worker (
          id INTEGER PRIMARY KEY, pid INTEGER, stopping INTEGER);
        INSERT OR IGNORE INTO worker VALUES (1,0,0);
    """)
    return db


@contextmanager
def lock():
    with (home() / 'worker.lock').open('a+b') as f:
        f.seek(0)
        try:
            if os.name == 'nt':
                import msvcrt
                msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as exc:
            raise RuntimeError('AgentDeck worker already running or lock unavailable') from exc
        yield


def running():
    try:
        with lock():
            return False
    except RuntimeError:
        return True


def serve(db, command, rpc):
    with lock():
        db.execute("UPDATE jobs SET state='interrupted' WHERE state='running'")
        db.execute('UPDATE worker SET pid=?, stopping=0', (os.getpid(),))
        try:
            while not db.execute('SELECT stopping FROM worker').fetchone()[0]:
                job = db.execute("SELECT * FROM jobs WHERE state='queued' ORDER BY created LIMIT 1").fetchone()
                if job is None:
                    time.sleep(.25)
                    continue
                if not db.execute("UPDATE jobs SET state='running' WHERE id=? AND state='queued'", (job['id'],)).rowcount:
                    continue
                try:
                    params = dict(name='delegate_task', arguments=dict(
                        task=job['task'], target='local', local_only=True))
                    result = rpc(command, 'tools/call', params, 600)
                    state = 'failed' if result.get('isError') else 'done'
                except Exception as exc:
                    state, result = 'failed', {'error': str(exc)}
                db.execute('UPDATE jobs SET state=?,result=? WHERE id=?',
                           (state, json.dumps(result), job['id']))
        finally:
            db.execute('UPDATE worker SET pid=0, stopping=0')


def dispatch(a, server, rpc):
    db = connect()
    try:
        if a.cmd == 'serve':
            return serve(db, server(), rpc)
        if a.cmd == 'service':
            if a.action == 'start' and not running():
                server()
                opts = {'creationflags': subprocess.CREATE_NO_WINDOW} if os.name == 'nt' else {'start_new_session': True}
                with (home() / 'worker.log').open('ab') as log:
                    process = subprocess.Popen([sys.executable, str(Path(__file__).with_name('agentdeck_cli.py')), 'serve'],
                        cwd=home(), stdin=subprocess.DEVNULL, stdout=log, stderr=log, **opts)
                for _ in range(100):
                    if running() and db.execute('SELECT pid FROM worker').fetchone()[0] == process.pid:
                        break
                    if process.poll() is not None:
                        raise RuntimeError('Worker exited. Check worker.log in ' + str(home()))
                    time.sleep(.05)
                else:
                    raise RuntimeError('Worker start has not been confirmed')
            if a.action == 'stop' and running():
                db.execute('UPDATE worker SET stopping=1')
            active = running()
            row = db.execute('SELECT * FROM worker').fetchone()
            return dict(running=active, pid=row['pid'] if active else None,
                        stopping=bool(active and row['stopping']))
        if a.cmd == 'enqueue':
            if not a.task.strip() or len(a.task) >= 12000:
                raise ValueError('Use a nonempty task under 12000 characters.')
            key = uuid.uuid4().hex
            db.execute("INSERT INTO jobs VALUES (?,?,?,'queued',NULL)", (key,a.task,time.time()))
            return dict(id=key, worker_running=running())
        if a.action == 'list':
            return [dict(r) for r in db.execute('SELECT id,created,state FROM jobs ORDER BY created DESC LIMIT 100')]
        if not a.id:
            raise ValueError('Specify a job ID.')
        if a.action == 'cancel':
            if not db.execute("UPDATE jobs SET state='cancelled' WHERE id=? AND state='queued'", (a.id,)).rowcount:
                raise ValueError('Only queued jobs can be cancelled.')
        if a.action == 'delete':
            if not db.execute("DELETE FROM jobs WHERE id=? AND state NOT IN ('running','queued')",(a.id,)).rowcount:
                raise ValueError('Only finished jobs can be removed.')
            return dict(deleted=a.id)
        row = db.execute('SELECT id,state,created,result FROM jobs WHERE id=?', (a.id,)).fetchone()
        if row is None:
            raise ValueError('Unknown job ID')
        return dict(dict(row), result=json.loads(row['result'] or 'null'))
    finally:
        db.close()
