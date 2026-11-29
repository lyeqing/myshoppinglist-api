"""Release boundary tests; no SSH, database or live provider access."""
import contextlib
import io
import json
import os
from pathlib import Path
import sys
import tarfile
import tempfile
import textwrap
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]

class ArchiveTests(unittest.TestCase):
    def run_archive(self, member=None, manifest=None):
        script = (ROOT / 'deploy/activate-release.sh').read_text().split("<<'PY'\n", 1)[1].split('\nPY\n', 1)[0]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); archive = root / 'release.tgz'; output = root / 'output'; output.mkdir()
            with tarfile.open(archive, 'w:gz') as tar:
                for name, data in [('release.json', json.dumps(manifest or {'component':'frontend','revision':'a'*40}).encode()), ('server.js',b'fixture')]:
                    item = tarfile.TarInfo(name); item.size = len(data); tar.addfile(item, io.BytesIO(data))
                if member:
                    tar.addfile(member, io.BytesIO(b'') if member.isfile() else None)
            with patch.object(sys, 'argv', ['validator',str(archive),str(output),'frontend','a'*40]):
                exec(compile(script,'archive-validator','exec'), {})
            self.assertTrue((output / 'server.js').is_file())

    def test_valid_package(self): self.run_archive()
    def test_traversal(self):
        with self.assertRaises(SystemExit): self.run_archive(tarfile.TarInfo('../outside'))
    def test_absolute(self):
        with self.assertRaises(SystemExit): self.run_archive(tarfile.TarInfo('/outside'))
    def test_symlink(self):
        item=tarfile.TarInfo('link'); item.type=tarfile.SYMTYPE; item.linkname='/etc/passwd'
        with self.assertRaises(SystemExit): self.run_archive(item)
    def test_device(self):
        item=tarfile.TarInfo('device'); item.type=tarfile.CHRTYPE
        with self.assertRaises(SystemExit): self.run_archive(item)
    def test_environment(self):
        with self.assertRaises(SystemExit): self.run_archive(tarfile.TarInfo('.env.production'))
    def test_private_api_config(self):
        with self.assertRaises(SystemExit): self.run_archive(tarfile.TarInfo('appsettings.Local.json'))
    def test_wrong_release(self):
        with self.assertRaises(SystemExit): self.run_archive(manifest={'component':'backend','revision':'a'*40})

class SelectionTests(unittest.TestCase):
    def fixture(self):
        run={'repository':{'full_name':'fixture/repo'},'head_repository':{'full_name':'fixture/repo'},'head_branch':'main','event':'push','workflow_id':7,'status':'completed','conclusion':'success','head_sha':'a'*40,'run_attempt':1}
        artifact={'id':9,'name':'backend-'+('a'*40)+'-1','expired':False,'digest':'sha256:'+('b'*64),'workflow_run':{'id':123,'head_sha':'a'*40}}
        return run,artifact
    def select(self,run,artifact,run_id='123'):
        import importlib.util
        path=ROOT/'deploy/select-build.py'
        spec=importlib.util.spec_from_file_location('select_build',path); module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)
        def api(path):
            if '/artifacts?' in path: return {'artifacts':[artifact]}
            if '/workflows/' in path: return {'id':7}
            return run
        with patch.object(module,'api',side_effect=api): return module.select('fixture/repo',run_id,'backend')
    def test_successful_main_build(self):
        run,artifact=self.fixture();self.assertEqual(self.select(run,artifact)[1]['id'],9)
    def test_failed_cancelled_or_running(self):
        for field,value in [('conclusion','failure'),('conclusion','cancelled'),('status','in_progress')]:
            run,artifact=self.fixture();run[field]=value
            with self.assertRaises(ValueError):self.select(run,artifact)
    def test_pr_wrong_branch_or_workflow(self):
        for field,value in [('event','pull_request'),('head_branch','feature'),('workflow_id',8)]:
            run,artifact=self.fixture();run[field]=value
            with self.assertRaises(ValueError):self.select(run,artifact)
    def test_foreign_run(self):
        run,artifact=self.fixture();run['head_repository']['full_name']='foreign/repo'
        with self.assertRaises(ValueError):self.select(run,artifact)
    def test_expired_or_wrong_artifact(self):
        for field,value in [('expired',True),('name','other'),('digest',''),('workflow_run',{'id':321,'head_sha':'a'*40})]:
            run,artifact=self.fixture();artifact[field]=value
            with self.assertRaises(ValueError):self.select(run,artifact)
    def test_injection_run_id(self):
        run,artifact=self.fixture()
        with self.assertRaises(ValueError):self.select(run,artifact,run_id='123;echo bad')
    def test_non_main_dispatch_fails_before_network_access(self):
        import importlib.util
        spec=importlib.util.spec_from_file_location('dispatch_guard',ROOT/'deploy/select-build.py');module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)
        with patch.dict(os.environ,{'GITHUB_REF':'refs/heads/feature'}), patch.object(module,'api') as network:
            with self.assertRaises(SystemExit): module.main()
            network.assert_not_called()

if __name__ == '__main__': unittest.main()
