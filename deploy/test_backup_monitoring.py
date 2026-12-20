import tempfile
import unittest
import sqlite3
from pathlib import Path
from test_host_operations import module
from test_encrypted_backups import sealed_fixture

class Monitoring(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_repeat_receipt_does_not_refresh_age(self):
        m = module('monitor')
        stamp = '20261220T010203Z'
        path = sealed_fixture(self.root, stamp)
        now = m.fmt.epoch(stamp)
        for hours, status in [(47,'OK'),(48,'WARNING'),(72,'CRITICAL')]:
            t = now + hours*3600
            m.fmt.atomic(self.root/'windows-download.json',dict(stamp=stamp,received=t,sha256=m.fmt.digest(path/'backup.p7m')))
            self.assertEqual(m.windows_status(self.root,self.root,t),status)

    def test_escalate_remind_recover(self):
        n = module('notify')
        db = self.root/'alerts'
        with sqlite3.connect(db) as con:
            con.execute('CREATE TABLE incidents(name TEXT PRIMARY KEY,healthy INTEGER,changed REAL)')
            con.execute("INSERT INTO incidents VALUES('api',1,0)")
        con.close()
        sent = []
        for t, level in [(1,'WARNING'),(2,'WARNING'),(3,'CRITICAL'),(86402,'CRITICAL'),(86403,'CRITICAL'),(86404,'OK')]:
            n.observe({'windows':level},db,t)
            n.deliver(db,lambda *args:sent.append(args),t)
        self.assertEqual(sent,[('windows',False,'WARNING'),('windows',False),('windows',False),('windows',True)])
        with sqlite3.connect(db) as con:
            self.assertEqual(con.execute("SELECT severity FROM incidents WHERE name='api'").fetchone(),('OK',))
        con.close()
