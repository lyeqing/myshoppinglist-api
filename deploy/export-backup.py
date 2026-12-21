#!/usr/bin/env python3
"""Forced SSH command: export only completed, verified, CMS-encrypted backup sets."""
import fcntl
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile

import importlib.util
spec = importlib.util.spec_from_file_location('backup_format', Path(__file__).with_name('backup-format.py'))
fmt = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fmt)

ROOT, CERTIFICATE, STAMP = fmt.ROOT, fmt.CERTIFICATE, fmt.STAMP
digest, validate = fmt.digest, fmt.validate

def arguments(args):
    if args == ['list']:
        return args
    if len(args) == 2 and args[0] in ('fetch', 'checksum') and STAMP.fullmatch(args[1]):
        return args
    if len(args) == 3 and args[0] == 'ack' and STAMP.fullmatch(args[1]) and re.fullmatch('[a-f0-9]{64}', args[2]):
        return args
    raise ValueError('Invalid backup command')

def encrypted(root, stamp, certificate):
    directory = validate(root, stamp)
    if (directory / 'backup.p7m').exists():
        fmt.validate_sealed(directory, stamp, fmt.fingerprint(certificate))
        return directory / 'backup.p7m'
    if not certificate.is_file() or certificate.is_symlink():
        raise ValueError('Backup recipient not installed')
    exports = root / 'exports'
    if exports.is_symlink() or (exports.exists() and not exports.is_dir()):
        raise ValueError('Unsafe export directory')
    exports.mkdir(mode=0o700, exist_ok=True)
    output = exports / (stamp + '-' + digest(certificate) + '.p7m')
    if output.exists():
        if output.is_symlink() or not output.is_file():
            raise ValueError('Unsafe export cache')
        history = root / 'legacy.json'
        if history.exists() and json.loads(history.read_text()).get(stamp) != digest(output):
            raise ValueError('Legacy export changed')
        # Frozen copies use the same stamp, checksum and restricted fetch protocol.
        if (root/'history').exists():
            if fmt.verify_history(root)[stamp+'.p7m'] != digest(output):
                raise ValueError('Frozen copy mismatch')
            return root/'history'/(stamp+'.p7m')
        return output
    if (root / 'legacy.json').exists():
        raise ValueError('Missing frozen export')
    with tempfile.TemporaryDirectory(prefix='.encrypt-', dir=root) as temp:
        sealed = Path(temp) / 'sealed.p7m'
        fmt.seal(directory, sealed, certificate)
        sealed.replace(output)
    return output

def acknowledge(root, state, stamp, sha):
    import time
    if stamp != fmt.timestamps(root)[-1] or stamp != json.loads((root / 'last-success.json').read_text())['stamp']:
        raise ValueError('Catalog changed')
    path = validate(root, stamp) / 'backup.p7m'
    if digest(path) != sha:
        raise ValueError('Invalid receipt')
    fmt.atomic(state / 'windows-download.json', {'stamp': stamp, 'sha256': sha, 'received': time.time()})

def main():
    os.umask(0o077)
    if os.geteuid() != 0:
        # Parse an exact language, not shell syntax. sudo may only invoke this helper.
        if len(sys.argv) != 1:
            raise ValueError('Forced command only')
        original = os.environ.get('SSH_ORIGINAL_COMMAND', '')
        if not re.fullmatch(r'list|ack [0-9]{8}T[0-9]{6}Z [a-f0-9]{64}|(?:fetch|checksum) [0-9]{8}T[0-9]{6}Z', original):
            raise ValueError('Invalid backup command')
        args = arguments(original.split(' '))
        command = ['sudo', '-n', str(Path(__file__).resolve())]
        if args[0] == 'ack':
            import subprocess
            subprocess.run(command + ['ack'], input=original.encode('ascii'), check=True, timeout=60)
            return
        os.execvp('sudo', command + args)
    if sys.argv[1:] == ['ack']:
        args = arguments(sys.stdin.buffer.read(86).decode('ascii').split(' '))
        if args[0] != 'ack':
            raise ValueError('Expected receipt')
    else:
        args = arguments(sys.argv[1:])
        if args[0] == 'ack':
            raise ValueError('Receipt requires stdin')
    # Same lock as retention: no pruning/partial publication while exporting.
    with open('/run/lock/myshoppinglist-backup.lock', 'a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args[0] == 'ack':
            acknowledge(ROOT, fmt.STATE, *args[1:])
            print('ok')
        elif args[0] == 'list':
            sets = ROOT / 'sets'
            stamps = sorted(p.name for p in sets.iterdir() if STAMP.fullmatch(p.name)) if sets.exists() else []
            for stamp in stamps:
                validate(ROOT, stamp)
            print(json.dumps({'version': 1, 'sets': stamps}))
        else:
            path = encrypted(ROOT, args[1], CERTIFICATE)
            if args[0] == 'checksum':
                print(digest(path))
            else:
                with path.open('rb') as data:
                    # Pin the open inode, then release retention before any network I/O.
                    # A sleeping/disconnected Windows client must never hold up daily backups.
                    fcntl.flock(lock, fcntl.LOCK_UN)
                    shutil.copyfileobj(data, sys.stdout.buffer, 1024 * 1024)

if __name__ == '__main__':
    try:
        main()
    except Exception:
        raise SystemExit('Backup export refused or failed; no private diagnostics logged.')
