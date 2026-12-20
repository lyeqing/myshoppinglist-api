"""Backup/monitor safety checks. Synthetic data only; no live database or email."""
import datetime as dt
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import shlex
import sqlite3
import subprocess
import sys
import tempfile
import types
import unittest
from unittest.mock import patch, MagicMock

ROOT = Path(__file__).resolve().parent

def module(name):
    spec = importlib.util.spec_from_file_location('host_' + name, ROOT / (name + '.py'))
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result

def backup_module():
    source = (ROOT / 'backup.sh').read_text().split("<<'PY'\n", 1)[1].rsplit('\nPY', 1)[0]
    result = types.ModuleType('host_backup')
    result.__file__ = str(ROOT / 'backup.sh')
    exec(compile(source, 'backup.sh', 'exec'), result.__dict__)
    return result

def export_module():
    if os.name == 'nt':
        with patch.dict(sys.modules, {'fcntl': types.SimpleNamespace()}):
            return module('export-backup')
    return module('export-backup')

def fixture(root, stamp='20261129T120000Z'):
    p = root / 'sets' / stamp
    p.mkdir(parents=True)
    files = {'database.dump': b'synthetic dump', 'keys-config.tgz': b'synthetic keys', 'tables.jsonl': b'[]'}
    for name, data in files.items():
        (p / name).write_bytes(data)
    (p / 'manifest.json').write_text(json.dumps({'version': 1, 'stamp': stamp, 'files': {name: hashlib.sha256(data).hexdigest() for name, data in files.items()}}))
    return p

class BootstrapPermissionTests(unittest.TestCase):
    @unittest.skipIf(os.name == 'nt', 'Bootstrap install/umask permission semantics run on Linux.')
    def test_runtime_can_traverse_release_parents_with_restrictive_umask(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / 'myshoppinglist'
            commands = [line for line in (ROOT / 'bootstrap.sh').read_text().splitlines()
                        if line.startswith('install -d ') and '/srv/myshoppinglist' in line]
            self.assertTrue(commands, 'Exercise the actual bootstrap directory creation commands.')
            script = '\n'.join(commands).replace('/usr/local/libexec/myshoppinglist', shlex.quote(str(Path(temp) / 'libexec'))).replace('/srv/myshoppinglist', shlex.quote(str(root)))
            subprocess.run(['bash', '-c', 'umask 077\n' + script], check=True, capture_output=True)
            for directory in (root, root / 'frontend', root / 'backend', root / 'frontend/releases', root / 'backend/releases'):
                self.assertTrue(directory.is_dir())
                self.assertEqual(directory.stat().st_mode & 0o777, 0o755, str(directory))

@unittest.skipIf(os.name == 'nt', 'Real Bash readiness verifier runs on Linux.')
class DeploymentReadinessTests(unittest.TestCase):
    def invoke(self, component='frontend', never_ready=False):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); commands = root / 'bin'; commands.mkdir()
            settings = root / 'backend.env'
            settings.write_text('ReverseProxy__IngressSecret=' + 'a' * 64 + '\n')
            verifier = root / 'verify.sh'
            # All privileged/network commands are fixtures; CI need not run as root.
            source = (ROOT / 'verify-deployment.sh').read_text().replace('$EUID == 0 && ', '', 1)
            verifier.write_text(source.replace('/etc/myshoppinglist/backend.env', shlex.quote(str(settings))))
            (commands / 'systemctl').write_text('#!/bin/sh\nif [ "$MSL_TEST_COMPONENT" = backend ] && [ "$3" = myshoppinglist-frontend ]; then exit 3; fi\nexit 0\n')
            (commands / 'sleep').write_text('#!/bin/sh\nexit 0\n')
            (commands / 'curl').write_text('''#!/usr/bin/python3
import os,pathlib,sys
url=sys.argv[-1]
if url.endswith('/health/ready'): print('{"status":"ready"}')
elif url.endswith('/health/live'): print('{"status":"up"}')
elif url.endswith('/api/auth/me'): print('401')
elif url=='https://myshoppinglist.win/':
    state=pathlib.Path(os.environ['MSL_TEST_COUNTER'])
    count=int(state.read_text())+1 if state.exists() else 1
    state.write_text(str(count))
    if os.environ['MSL_TEST_NEVER_READY']=='1' or count<=3: sys.exit(22)
    print('<!doctype html><html><body>Ready fixture</body></html>')
else: sys.exit(1)
''')
            for path in commands.iterdir(): path.chmod(0o755)
            counter = root / 'counter'
            env = dict(os.environ, PATH=str(commands) + os.pathsep + os.environ['PATH'],
                       MSL_TEST_COUNTER=str(counter), MSL_TEST_NEVER_READY='1' if never_ready else '0', MSL_TEST_COMPONENT=component)
            result = subprocess.run(['bash', str(verifier), component], env=env, capture_output=True, text=True, timeout=20)
            return result, int(counter.read_text()) if counter.exists() else 0

    def test_waits_for_frontend_html_and_gateway_after_backend_is_ready(self):
        result, probes = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertGreaterEqual(probes, 4)
        self.assertIn('Service, schema and HTTPS checks passed.', result.stdout)

    def test_never_ready_frontend_fails_after_bounded_startup_attempts(self):
        result, probes = self.invoke(never_ready=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(probes, 30)
        self.assertNotIn('Service, schema and HTTPS checks passed.', result.stdout)

    def test_initial_backend_does_not_require_inactive_frontend(self):
        result, probes = self.invoke(component='backend')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(probes, 0)

class IntegrityTests(unittest.TestCase):
    def setUp(self):
        self.export = export_module()
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.path = fixture(self.root)

    def test_complete_set(self):
        self.assertEqual(self.export.validate(self.root, self.path.name), self.path)

    def test_corruption(self):
        (self.path / 'database.dump').write_bytes(b'corrupt')
        with self.assertRaises(ValueError): self.export.validate(self.root, self.path.name)

    def test_partial_set(self):
        (self.path / 'keys-config.tgz').unlink()
        with self.assertRaises(ValueError): self.export.validate(self.root, self.path.name)

    def test_manifest_path_injection(self):
        m = json.loads((self.path / 'manifest.json').read_text())
        m['files']['../../secret'] = '0' * 64
        (self.path / 'manifest.json').write_text(json.dumps(m))
        with self.assertRaises(ValueError): self.export.validate(self.root, self.path.name)

    def test_command_language(self):
        for args in [['list'], ['fetch', self.path.name], ['checksum', self.path.name]]:
            self.assertEqual(self.export.arguments(args), args)
        for args in [[], ['sh'], ['fetch', '../../etc/shadow'], ['fetch', self.path.name + ';id'], ['list', 'extra']]:
            with self.assertRaises(ValueError): self.export.arguments(args)

    @unittest.skipIf(os.name == 'nt', 'Real symlink/retention checks run on Linux; Windows does not grant symlink privilege.')
    def test_symlink_member(self):
        member = self.path / 'database.dump'
        member.unlink()
        member.symlink_to('/etc/passwd')
        with self.assertRaises(ValueError): self.export.validate(self.root, self.path.name)

    @unittest.skipIf(os.name == 'nt', 'Real symlink checks run on Linux.')
    def test_export_cache_cannot_point_outside_backup_root(self):
        (self.root / 'exports').symlink_to(self.root.parent, target_is_directory=True)
        cert=self.root/'cert.pem';cert.write_text('fixture')
        with self.assertRaises(ValueError): self.export.encrypted(self.root,self.path.name,cert)

class RetentionTests(unittest.TestCase):
    @unittest.skipIf(os.name == 'nt', 'Real symlink/retention checks run on Linux.')
    def test_seven_daily_four_weekly_and_legacy_preserved(self):
        backup = backup_module()
        with tempfile.TemporaryDirectory() as t:
            root = Path(t)
            legacy = root / '20260101T000000Z.dump'; legacy.write_text('historical')
            partial = root / '.backup-interrupted'; partial.mkdir()
            for days in range(40):
                date = dt.datetime(2026, 10, 20) + dt.timedelta(days=days)
                stamp = date.strftime('%Y%m%dT%H%M%SZ')
                from test_encrypted_backups import sealed_fixture
                sealed_fixture(root, stamp)
                backup.retain(root, stamp)
            self.assertEqual(len(list((root / 'daily').iterdir())), 7)
            self.assertEqual(len(list((root / 'weekly').iterdir())), 4)
            refs = {p.resolve() for c in ('daily', 'weekly') for p in (root / c).iterdir()}
            self.assertEqual(set((root / 'sets').iterdir()), refs)
            self.assertTrue(legacy.is_file())
            self.assertTrue(partial.is_dir())

    @unittest.skipIf(os.name == 'nt', 'Real symlink checks run on Linux.')
    def test_retention_refuses_outside_reference(self):
        backup = backup_module()
        with tempfile.TemporaryDirectory() as t:
            root = Path(t); fixture(root)
            (root / 'daily').mkdir(); (root / 'daily/2026-01-01').symlink_to('/etc')
            with self.assertRaises(RuntimeError): backup.retain(root, '20261129T120000Z')

    def test_failed_backup_does_not_advance_success_or_prune(self):
        backup = backup_module()
        with tempfile.TemporaryDirectory() as t:
            root = Path(t); old = root / 'last-success.json'; old.write_text('previous')
            fixture(root)
            with patch.object(backup, 'workspace', side_effect=RuntimeError('fixture failure')), patch.object(backup, 'formats'), patch.object(backup.subprocess, 'run'):
                with self.assertRaises(RuntimeError): backup.backup(root)
            self.assertEqual(old.read_text(), 'previous')
            self.assertEqual(len(list((root / 'sets').iterdir())), 1)
            self.assertEqual(list(root.glob('.backup-*')), [])

class NotificationTests(unittest.TestCase):
    def setUp(self):
        self.notify = module('notify')
        self.temp = tempfile.TemporaryDirectory(); self.addCleanup(self.temp.cleanup)
        self.path = Path(self.temp.name) / 'state.sqlite3'

    def test_dedup_and_recovery(self):
        n = self.notify
        n.observe({'disk': True}, self.path, 1)
        n.observe({'disk': False}, self.path, 2)
        n.observe({'disk': False}, self.path, 3)
        sent = []
        self.assertTrue(n.deliver(self.path, lambda *args: sent.append(args), 4))
        self.assertEqual(sent, [('disk', False)])
        n.observe({'disk': True}, self.path, 5)
        n.deliver(self.path, lambda *args: sent.append(args), 6)
        self.assertEqual(sent[-1], ('disk', True))

    def test_smtp_outage_retains_order_and_retries(self):
        n = self.notify
        n.observe({'api': False}, self.path, 1)
        n.observe({'api': True}, self.path, 2)
        def fail(*args): raise OSError('private fixture error')
        self.assertFalse(n.deliver(self.path, fail, 3))
        sent = []
        self.assertFalse(n.deliver(self.path, lambda *args: sent.append(args), 4))
        self.assertEqual(sent, [])
        self.assertTrue(n.deliver(self.path, lambda *args: sent.append(args), 904))
        self.assertEqual(sent, [('api', False), ('api', True)])

    def test_unknown_signal_and_tls_no_fallback(self):
        with self.assertRaises(ValueError): self.notify.observe({'customer data': False}, self.path)
        with patch.dict(os.environ, {'MSL_SMTP_HOST':'fixture.invalid','MSL_SMTP_USERNAME':'fixture','MSL_SMTP_PASSWORD':'fixture'}), patch.object(self.notify.smtplib, 'SMTP') as smtp:
            client = smtp.return_value.__enter__.return_value
            client.starttls.side_effect = OSError('TLS refused')
            with self.assertRaises(OSError): self.notify.smtp_send('api', False)
            client.login.assert_not_called(); client.send_message.assert_not_called()

    def test_flapping_during_smtp_outage_has_bounded_queue(self):
        for i in range(101):
            self.notify.observe({'api': bool(i % 2)}, self.path, i)
        with sqlite3.connect(self.path) as db:
            pending = db.execute('SELECT count(*) FROM outbox WHERE sent=0').fetchone()[0]
            self.assertLessEqual(pending, 20)
        db.close()

    def test_sender_recipient_fixed_and_no_customer_data(self):
        with patch.dict(os.environ, {'MSL_SMTP_HOST':'fixture.invalid','MSL_SMTP_USERNAME':'fixture','MSL_SMTP_PASSWORD':'fixture'}), patch.object(self.notify.smtplib, 'SMTP') as smtp:
            self.notify.smtp_send('notification_test', False)
            message = smtp.return_value.__enter__.return_value.send_message.call_args.args[0]
            self.assertEqual(message['From'], 'noreply@myshoppinglist.win')
            self.assertEqual(message['To'], 'dev@myshoppinglist.win')
            self.assertIn('preparation test', message.get_content())

class MonitorTests(unittest.TestCase):
    def test_database_probe_drops_identity_without_sudo_and_checks_query_result(self):
        m = module('monitor')
        def probe(args):
            if args[0] == 'systemctl':
                return subprocess.CompletedProcess(args, 1 if args[1] == 'is-failed' else 0, '', '')
            self.assertEqual(args[:5], ['runuser', '-u', 'postgres', '--', 'psql'])
            self.assertEqual(args[-1], 'BEGIN READ ONLY; SELECT 1; ROLLBACK;')
            return subprocess.CompletedProcess(args, result[0], result[1], '')
        with patch.object(m, 'locked_signals', return_value={}), patch.object(m, 'command', side_effect=probe), patch.object(m, 'https', return_value=True), patch.object(m, 'certificates_ok', return_value=True), patch.object(m, 'backup_ok', return_value=True), patch.object(m.Path, 'read_text', return_value='MemTotal: 1000 kB\nMemAvailable: 500 kB'):
            for result, healthy in [((0, '1\n'), True), ((1, ''), False), ((0, ''), False)]:
                self.assertEqual(m.collect()['database'], healthy)

    def test_memory_uses_available_not_free(self):
        m = module('monitor')
        self.assertTrue(m.memory_ok('MemTotal: 1000 kB\nMemAvailable: 100 kB\nMemFree: 1 kB'))
        self.assertFalse(m.memory_ok('MemTotal: 1000 kB\nMemAvailable: 99 kB'))

    def test_backup_freshness_and_missing_members(self):
        m = module('monitor')
        with tempfile.TemporaryDirectory() as t:
            root = Path(t); p = fixture(root)
            self.assertFalse(m.backup_ok(root, 100000))
            (root / 'last-success.json').write_text(json.dumps({'stamp':p.name,'completed_at':dt.datetime.fromtimestamp(100000, dt.timezone.utc).isoformat()}))
            self.assertTrue(m.backup_ok(root, 100000))
            self.assertFalse(m.backup_ok(root, 100000 + 26 * 3600 + 1))
            (p / 'database.dump').unlink()
            self.assertFalse(m.backup_ok(root, 100000))

    def test_locked_monitor_does_not_probe_or_send(self):
        m = module('monitor')
        with patch.object(m.sys, 'argv', ['monitor.py']), patch.object(m.Path, 'is_file', return_value=False), patch.object(m, 'collect') as collect, patch.object(m, 'load_notify') as notify:
            self.assertEqual(m.main(), 0)
            collect.assert_not_called(); notify.assert_not_called()

    def test_detected_outage_does_not_trigger_generic_check_failure_loop(self):
        m = module('monitor'); notify = MagicMock(); notify.deliver.return_value=False
        with patch.object(m.sys, 'argv', ['monitor.py']), patch.object(m.Path, 'is_file', return_value=True), patch.object(m, 'collect', return_value={'api':False}), patch.object(m, 'load_notify', return_value=notify):
            self.assertEqual(m.main(), 0)
            notify.observe.assert_called_once_with({'api':False})

    def test_https_redirect_and_wrong_ready_status(self):
        m = module('monitor')
        with patch.object(m.urllib.request, 'urlopen') as request:
            response = request.return_value.__enter__.return_value
            response.status=200; response.geturl.return_value='https://fixture/other'
            self.assertFalse(m.https('https://fixture/', 'ready'))
            response.geturl.return_value='https://fixture/'; response.read.return_value=b'{"status":"up"}'
            self.assertFalse(m.https('https://fixture/', 'ready'))
            response.read.return_value=b'{"status":"ready"}'
            self.assertTrue(m.https('https://fixture/', 'ready'))
            sent = request.call_args.args[0]
            self.assertEqual(sent.full_url, 'https://fixture/')
            self.assertEqual(sent.get_header('User-agent'), 'MyShoppingList-HealthMonitor/1.0')
            self.assertEqual(request.call_args.kwargs['timeout'], 10)

    def test_timed_out_database_command_is_failure_not_crashed_monitor(self):
        m = module('monitor')
        with patch.object(m.subprocess, 'run', side_effect=subprocess.TimeoutExpired('fixture', 20)):
            self.assertNotEqual(m.command(['fixture']).returncode, 0)

class LinuxCryptoTests(unittest.TestCase):
    @unittest.skipIf(os.name == 'nt', 'fcntl transport/retention test runs on Linux.')
    def test_network_copy_does_not_hold_backup_retention_lock(self):
        export = export_module()
        with tempfile.TemporaryDirectory() as t:
            path=Path(t)/'ciphertext';path.write_bytes(b'fixture')
            original_open=open
            def safe_open(name,*args,**kwargs):
                return original_open(str(Path(t)/'lock') if str(name)=='/run/lock/myshoppinglist-backup.lock' else name,*args,**kwargs)
            calls=[]
            def copy(*args): self.assertEqual(calls[-1],export.fcntl.LOCK_UN)
            with patch.object(export.os,'geteuid',return_value=0), patch.object(export.sys,'argv',['export','fetch','20261129T120000Z']), patch.object(export,'encrypted',return_value=path), patch('builtins.open',side_effect=safe_open), patch.object(export.fcntl,'flock',side_effect=lambda lock,mode:calls.append(mode)), patch.object(export.shutil,'copyfileobj',side_effect=copy):
                export.main()

    @unittest.skipIf(os.name == 'nt', 'OpenSSL/CMS round trip runs on Linux.')
    def test_encrypted_export_round_trip_and_cache(self):
        export = export_module()
        with tempfile.TemporaryDirectory() as t:
            root=Path(t); source=fixture(root); cert=root/'recipient.pem'; key=root/'key.pem'
            subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-noenc','-days','1','-subj','/CN=fixture','-keyout',str(key),'-out',str(cert)],check=True,capture_output=True)
            encrypted=export.encrypted(root,source.name,cert)
            before=encrypted.read_bytes()
            self.assertNotIn(b'synthetic dump',before)
            clear=root/'clear.tar'
            subprocess.run(['openssl','cms','-decrypt','-binary','-inform','DER','-in',str(encrypted),'-recip',str(cert),'-inkey',str(key),'-out',str(clear)],check=True,capture_output=True)
            import tarfile
            with tarfile.open(clear) as archive:
                self.assertEqual(archive.extractfile('database.dump').read(),b'synthetic dump')
            self.assertEqual(export.encrypted(root,source.name,cert).read_bytes(),before)

if __name__ == '__main__': unittest.main()
