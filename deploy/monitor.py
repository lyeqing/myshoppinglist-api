#!/usr/bin/env python3
"""Small host checks; runs independently of the application database."""
import datetime as dt
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import socket
import ssl
import subprocess
import sys
import time
import urllib.request

def load_notify():
    spec = importlib.util.spec_from_file_location('msl_notify', Path(__file__).with_name('notify.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

def command(args):
    try:
        return subprocess.run(args, capture_output=True, text=True, timeout=20)
    except (subprocess.TimeoutExpired, OSError):
        return subprocess.CompletedProcess(args, 1, '', '')

def https(url, status=None):
    try:
        request = urllib.request.Request(url, headers={'User-Agent': 'MyShoppingList-HealthMonitor/1.0'})
        with urllib.request.urlopen(request, timeout=10) as response:
            if response.status != 200 or response.geturl() != url:
                return False
            body = response.read(65536)
            return json.loads(body).get('status') == status if status else b'<html' in body.lower() or b'<!doctype html' in body.lower()
    except Exception:
        return False

def memory_ok(text):
    values = {line.split(':')[0]: int(line.split()[1]) for line in text.splitlines() if line.startswith(('MemTotal:', 'MemAvailable:'))}
    return values['MemAvailable'] / values['MemTotal'] >= 0.10

def backup_ok(root, now=None):
    now = time.time() if now is None else now
    try:
        success = json.loads((root / 'last-success.json').read_text())
        if not re.fullmatch(r'[0-9]{8}T[0-9]{6}Z', success['stamp']):
            return False
        completed = dt.datetime.fromisoformat(success['completed_at']).timestamp()
        if not 0 <= now - completed <= 26 * 3600:
            return False
        path = root / 'sets' / success['stamp']
        if not (path.is_dir() and not path.is_symlink() and all((path / n).is_file() and not (path / n).is_symlink() for n in ('database.dump', 'keys-config.tgz', 'tables.jsonl', 'manifest.json'))):
            return False
        manifest = json.loads((path / 'manifest.json').read_text())
        return manifest.get('version') == 1 and manifest.get('stamp') == success['stamp'] and set(manifest.get('files', {})) == {'database.dump', 'keys-config.tgz', 'tables.jsonl'} and all(re.fullmatch(r'[a-f0-9]{64}', v) for v in manifest['files'].values())
    except Exception:
        return False

def certificates_ok():
    try:
        origin = command(['openssl', 'x509', '-in', '/etc/letsencrypt/live/myshoppinglist.win/fullchain.pem', '-noout', '-checkend', str(30 * 86400)])
        if origin.returncode:
            return False
        context = ssl.create_default_context()
        for name in ('myshoppinglist.win', 'api.myshoppinglist.win'):
            with socket.create_connection((name, 443), timeout=10) as raw:
                with context.wrap_socket(raw, server_hostname=name) as connection:
                    expiry = ssl.cert_time_to_seconds(connection.getpeercert()['notAfter'])
                    if expiry - time.time() < 30 * 86400:
                        return False
        return True
    except Exception:
        return False

def collect():
    usage = shutil.disk_usage('/')
    services = command(['systemctl', 'is-active', 'myshoppinglist-frontend.service', 'myshoppinglist-backend.service', 'postgresql.service', 'nginx.service'])
    # The root service retains NoNewPrivileges; sudo refuses that environment.
    database = command(['runuser', '-u', 'postgres', '--', 'psql', '-XqAt', '-v', 'ON_ERROR_STOP=1', '-d', 'MyShoppingList', '-c', 'BEGIN READ ONLY; SELECT 1; ROLLBACK;'])
    failed_backup = command(['systemctl', 'is-failed', 'myshoppinglist-backup.service']).returncode == 0
    return {'website': https('https://myshoppinglist.win/'),
            'api': https('https://api.myshoppinglist.win/health/ready', 'ready'),
            'database': database.returncode == 0 and database.stdout.strip() == '1',
            'disk': usage.used / usage.total < 0.85,
            'memory': memory_ok(Path('/proc/meminfo').read_text()),
            'services': services.returncode == 0,
            'certificate': certificates_ok(),
            'backup': backup_ok(Path('/var/backups/myshoppinglist')),
            'backup_job': not failed_backup, 'monitor_job': True}

def main():
    os.umask(0o077)
    if sys.argv[1:]:
        raise ValueError('No arguments supported')
    if not Path('/etc/myshoppinglist/deployment-enabled').is_file():
        print('Production locked; application monitoring not activated.')
        return 0
    states = collect()
    notify = load_notify()
    notify.observe(states)
    delivered = notify.deliver()
    print(json.dumps({'checks': states, 'notificationsAccepted': delivered}, sort_keys=True))
    # A detected outage is a successfully executed check, with a durable alert.
    # Reserve OnFailure for a crashed check, avoiding failure/recovery mail on every poll.
    return 0

if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception:
        raise SystemExit('Monitoring failed; no private diagnostics logged.')
