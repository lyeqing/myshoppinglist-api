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

import importlib.util
spec = importlib.util.spec_from_file_location('backup_format', Path(__file__).with_name('backup-format.py'))
fmt = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fmt)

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
        fmt.validate(root, success['stamp'])
        return True
    except Exception:
        return False

def retention_ok(root, stamps):
    refs = set()
    for category, limit, pattern in [('daily',7,'%Y-%m-%d'), ('weekly',4,'%G-W%V')]:
        folder = root / category
        links = list(folder.iterdir())
        if folder.is_symlink() or not 0 < len(links) <= limit:
            return False
        for link in links:
            stamp = link.readlink().name
            if stamp not in stamps or link.readlink().as_posix() != '../sets/' + stamp:
                return False
            date = dt.datetime.strptime(stamp, '%Y%m%dT%H%M%SZ')
            if date.strftime(pattern) != link.name:
                return False
            refs.add(stamp)
    return all(s in refs for s in stamps if (root / 'sets' / s / 'metadata.json').exists())

def windows_status(root, state, now):
    try:
        receipt = json.loads((state / 'windows-download.json').read_text())
        stamp = receipt['stamp']
        age = now - fmt.epoch(stamp)
        directory = root/'sets'/stamp
        if directory.exists() or directory.is_symlink():
            digest = fmt.digest(fmt.validate(root,stamp)/'backup.p7m')
        else:
            # Only normal same-day supersession can preserve a missing receipt target.
            marker = json.loads((root/'superseded.json').read_text())
            day = dt.datetime.strptime(stamp,'%Y%m%dT%H%M%SZ').date()
            link = (root/'daily'/day.isoformat()).readlink()
            if (marker['stamp'] != stamp or link.as_posix() != '../sets/'+link.name
                    or link.name[:8]!=stamp[:8] or link.name<=stamp):
                return 'CRITICAL'
            fmt.validate_sealed(fmt.validate(root,link.name),link.name)
            digest = marker['sha256']
        if not fmt.epoch(stamp) <= receipt['received'] <= now or digest != receipt['sha256']:
            return 'CRITICAL'
        return 'CRITICAL' if age >= 72*3600 else 'WARNING' if age >= 48*3600 else 'OK'
    except Exception:
        return 'CRITICAL'

def backup_signals(root=fmt.ROOT, state=fmt.STATE):
    result = dict(backup=False, integrity=False, retention=False, recipient=False, windows='CRITICAL')
    try:
        now = time.time()
        result['recipient'] = command(['openssl','x509','-in',str(fmt.CERTIFICATE),'-noout','-checkend',str(30*86400)]).returncode == 0
        result['windows'] = windows_status(root, state, now)
        stamps = fmt.timestamps(root)
        latest = json.loads((root / 'last-success.json').read_text())['stamp']
        result['backup'] = (latest == stamps[-1] and backup_ok(root, now)
                            and 0 <= now - fmt.epoch(latest) <= 26*3600
                            and (root / 'sets' / latest / 'backup.p7m').is_file())
        result['retention'] = retention_ok(root, stamps)
        recipient = fmt.fingerprint(fmt.CERTIFICATE)
        legacy = json.loads((root / 'legacy.json').read_text())
        if not set(legacy) <= set(stamps):
            return result
        for stamp in stamps:
            directory = fmt.validate(root, stamp)
            if stamp in legacy:
                cached = root / 'exports' / (stamp + '-' + fmt.digest(fmt.CERTIFICATE) + '.p7m')
                if cached.is_symlink() or fmt.digest(cached) != legacy[stamp]:
                    return result
            else:
                fmt.validate_sealed(directory, stamp, recipient)
        if root == fmt.ROOT or (root/'history').exists():
            fmt.verify_history(root)
        fmt.atomic(state / 'integrity.json', {'verified': now, 'latest': latest, 'sets': len(stamps)})
        result['integrity'] = True
    except Exception:
        pass
    return result

def locked_signals():
    if os.name != 'posix':
        return backup_signals()
    import fcntl
    lockfile = Path('/run/lock/myshoppinglist-backup.lock')
    if not lockfile.exists():  # /run is cleared on boot.
        return backup_signals()
    with lockfile.open('rb') as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_SH | fcntl.LOCK_NB)
        except BlockingIOError:
            return {}  # Keep existing incident state during publication.
        return backup_signals()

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
            **locked_signals(),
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
