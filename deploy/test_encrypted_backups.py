import os
import hashlib
import json
import tempfile
import unittest
from pathlib import Path
from test_host_operations import fixture, export_module, backup_module

def sealed_fixture(root, stamp):
    directory = root / 'sets' / stamp
    directory.mkdir(parents=True)
    data = b'synthetic ciphertext'
    sha = hashlib.sha256(data).hexdigest()
    (directory/'backup.p7m').write_bytes(data)
    (directory/'metadata.json').write_text(json.dumps(dict(version=2,stamp=stamp,sha256=sha,recipient='f'*64)))
    (directory/'SHA256SUMS').write_text(sha+'  backup.p7m\n')
    return directory

class Encrypted(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.export = export_module()
        self.path = sealed_fixture(self.root, '20261220T010203Z')
        self.stamp = self.path.name
        self.sha = self.export.digest(self.path/'backup.p7m')
        (self.root/'last-success.json').write_text(json.dumps(dict(stamp=self.stamp)))

    @unittest.skipIf(os.name == 'nt', 'Linux symlink retention test')
    def test_mixed_history(self):
        old = fixture(self.root)
        cache = self.root / 'exports'
        cache.mkdir()
        frozen = cache / (old.name + '-' + 'a'*64 + '.p7m')
        frozen.write_bytes(b'old')
        backup_module().retain(self.root, self.stamp)
        self.assertEqual(frozen.read_bytes(), b'old')
        self.assertEqual(self.export.validate(self.root,old.name),old)

    def test_installed_stdin_loader(self):
        backup = backup_module()
        backup.__file__ = '<stdin>'
        from unittest.mock import patch
        import importlib.util
        with patch.object(importlib.util, 'spec_from_file_location', side_effect=RuntimeError) as load:
            with self.assertRaises(RuntimeError):
                backup.formats()
            self.assertEqual(load.call_args.args[1].as_posix(),'/usr/local/libexec/myshoppinglist/backup-format.py')

    def test_tamper(self):
        self.assertEqual(self.export.validate(self.root,self.stamp), self.path)
        with self.assertRaises(ValueError):
            self.export.fmt.validate_sealed(self.path,self.stamp,'e'*64)
        (self.path/'backup.p7m').write_bytes(b'changed')
        with self.assertRaises(ValueError):
            self.export.validate(self.root,self.stamp)

    def test_exact_receipt(self):
        args = ['ack', self.stamp, self.sha]
        self.assertEqual(self.export.arguments(args),args)
        for invalid in (args+['extra'], ['ack','../',self.sha], ['ack',self.stamp,'a'*65]):
            with self.assertRaises(ValueError):
                self.export.arguments(invalid)
        ack = self.export.acknowledge
        with self.assertRaises(ValueError):
            ack(self.root,self.root,self.stamp,'c'*64)
        ack(self.root,self.root,self.stamp,self.sha)
        sealed_fixture(self.root,'20261220T030000Z')
        with self.assertRaises(ValueError):
            ack(self.root,self.root,self.stamp,self.sha)

    def test_unknown_member(self):
        (self.path/'stray').touch()
        with self.assertRaises(ValueError):
            self.export.validate(self.root,self.stamp)
