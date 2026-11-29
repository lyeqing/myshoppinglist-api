#!/usr/bin/env python3
"""Forced SSH command: export only completed, verified, CMS-encrypted backup sets."""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile

ROOT = Path('/var/backups/myshoppinglist')
CERTIFICATE = Path('/etc/myshoppinglist/backup-recipient.pem')
STAMP = re.compile(r'[0-9]{8}T[0-9]{6}Z')
FILES = {'database.dump', 'keys-config.tgz', 'tables.jsonl'}

def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for block in iter(lambda: f.read(1024 * 1024), b''):
            h.update(block)
    return h.hexdigest()

def arguments(args):
    if args == ['list']:
        return args
    if len(args) == 2 and args[0] in ('fetch', 'checksum') and STAMP.fullmatch(args[1]):
        return args
    raise ValueError('Only list, fetch STAMP and checksum STAMP are permitted')

def validate(root, stamp):
    if not STAMP.fullmatch(stamp):
        raise ValueError('Invalid set identity')
    directory = root / 'sets' / stamp
    if root.is_symlink() or (root / 'sets').is_symlink() or directory.is_symlink() or not directory.is_dir() or directory.resolve().parent != (root / 'sets').resolve():
        raise ValueError('Unsafe set path')
    if {p.name for p in directory.iterdir()} != FILES | {'manifest.json'}:
        raise ValueError('Incomplete set')
    for name in FILES | {'manifest.json'}:
        p = directory / name
        if p.is_symlink() or not p.is_file():
            raise ValueError('Unsafe set member')
    manifest = json.loads((directory / 'manifest.json').read_text())
    if manifest.get('version') != 1 or manifest.get('stamp') != stamp or set(manifest.get('files', {})) != FILES:
        raise ValueError('Invalid set manifest')
    for name, value in manifest['files'].items():
        if not re.fullmatch(r'[a-f0-9]{64}', value) or digest(directory / name) != value:
            raise ValueError('Backup checksum mismatch')
    return directory

def encrypted(root, stamp, certificate):
    directory = validate(root, stamp)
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
        return output
    with tempfile.TemporaryDirectory(prefix='.encrypt-', dir=root) as temp:
        archive, sealed = Path(temp) / 'backup.tar', Path(temp) / 'sealed.p7m'
        with tarfile.open(archive, 'w') as tar:
            for name in sorted(FILES | {'manifest.json'}):
                tar.add(directory / name, arcname=name, recursive=False)
        subprocess.run(['openssl', 'cms', '-encrypt', '-binary', '-stream', '-aes256', '-outform', 'DER', '-in', str(archive), '-out', str(sealed), str(certificate)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=300)
        sealed.replace(output)
    return output

def main():
    os.umask(0o077)
    if os.geteuid() != 0:
        # Parse an exact language, not shell syntax. sudo may only invoke this helper.
        if len(sys.argv) != 1:
            raise ValueError('Forced command only')
        original = os.environ.get('SSH_ORIGINAL_COMMAND', '')
        if not re.fullmatch(r'list|(?:fetch|checksum) [0-9]{8}T[0-9]{6}Z', original):
            raise ValueError('Invalid backup command')
        args = arguments(original.split(' '))
        os.execvp('sudo', ['sudo', '-n', str(Path(__file__).resolve()), *args])
    args = arguments(sys.argv[1:])
    # Same lock as retention: no pruning/partial publication while exporting.
    with open('/run/lock/myshoppinglist-backup.lock', 'a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args[0] == 'list':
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
