import hashlib
import json
import os
from pathlib import Path
import tempfile
import unittest
from test_host_operations import module, backup_module, export_module, fixture
from test_encrypted_backups import sealed_fixture

class History(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.folder = self.root/'history'
        self.folder.mkdir()
        self.stamp = '20261220T010203Z'
        self.fmt = module('backup-format')
        self.data = b'synthetic'
        self.sha = hashlib.sha256(self.data).hexdigest()
        self.files = {self.stamp+'.p7m':self.sha, 'recovery.p7m':self.sha}
        for name in self.files:
            (self.folder/name).write_bytes(self.data)
        self.fmt.atomic(self.folder/'index.json',dict(version=1,files=self.files))
        self.fmt.atomic(self.root/'legacy.json',{self.stamp:self.sha})

    def test_verified_and_tampered(self):
        self.assertEqual(self.fmt.verify_history(self.root),self.files)
        (self.folder/'recovery.p7m').write_bytes(b'changed')
        with self.assertRaises(ValueError):
            self.fmt.verify_history(self.root)

    def test_unknown_or_missing(self):
        (self.folder/'other').touch()
        with self.assertRaises(ValueError):
            self.fmt.verify_history(self.root)
        (self.folder/'other').unlink()
        (self.folder/'recovery.p7m').unlink()
        with self.assertRaises(ValueError):
            self.fmt.verify_history(self.root)

    @unittest.skipIf(os.name=='nt','Linux-only archive lock')
    def test_no_overwrite_or_primary_dump(self):
        archive = module('archive-backup-history')
        with self.assertRaises(ValueError):
            archive.archive(self.root)
        with self.assertRaises(ValueError):
            archive.capture('MyShoppingList', self.folder)

    @unittest.skipIf(os.name=='nt','Linux retention links')
    def test_same_day_receipt(self):
        monitor = module('monitor')
        backup = backup_module()
        first = sealed_fixture(self.root,self.stamp)
        backup.retain(self.root,self.stamp)
        epoch = self.fmt.epoch(self.stamp)
        receipt = dict(stamp=self.stamp,received=epoch+10,sha256=self.fmt.digest(first/'backup.p7m'))
        self.fmt.atomic(self.root/'windows-download.json',receipt)
        # Make a second daily set that is not the weekly anchor.
        second = '20261220T020000Z'
        item = sealed_fixture(self.root,second)
        backup.retain(self.root,second)
        receipt.update(stamp=second,received=epoch+4000)
        self.fmt.atomic(self.root/'windows-download.json',receipt)
        latest = '20261220T040000Z'
        sealed_fixture(self.root,latest)
        backup.retain(self.root,latest)
        self.assertFalse(item.exists())
        self.assertEqual(monitor.windows_status(self.root,self.root,epoch+12000),'OK')
        self.assertEqual(monitor.windows_status(self.root,self.root,epoch+80*3600),'CRITICAL')
        self.assertEqual(self.fmt.verify_history(self.root),self.files)
        (self.root/'superseded.json').unlink()
        self.assertEqual(monitor.windows_status(self.root,self.root,epoch+12000),'CRITICAL')

    def test_legacy_fetch_serves_verified_history(self):
        fixture(self.root,self.stamp)
        cert = self.root/'recipient.pem'
        cert.write_bytes(b'fixture')
        exports = self.root/'exports'
        exports.mkdir()
        cache = exports/(self.stamp+'-'+self.fmt.digest(cert)+'.p7m')
        cache.write_bytes(self.data)
        export = export_module()
        self.assertEqual(export.encrypted(self.root,self.stamp,cert),self.folder/(self.stamp+'.p7m'))
        (self.folder/(self.stamp+'.p7m')).write_bytes(b'wrong')
        with self.assertRaises(ValueError):
            export.encrypted(self.root,self.stamp,cert)

    def test_no_path_escape(self):
        index = self.folder/'index.json'
        catalog = json.loads(index.read_text())
        catalog['files']['../other'] = self.sha
        self.fmt.atomic(index,catalog)
        with self.assertRaises(ValueError):
            self.fmt.verify_history(self.root)

    @unittest.skipIf(os.name=='nt','Linux archive lock')
    def test_missing_setup_refused_before_database_access(self):
        archive = module('archive-backup-history')
        base = self.root/'myshoppinglist'
        base.mkdir()
        (base/'cutover-20261220T010203Z.dump').write_bytes(self.data)
        with self.assertRaises(ValueError):
            archive.collect(base,self.folder,'MyShoppingList')
