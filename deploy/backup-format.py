"""Validate immutable backup sets before publication, export, retention and monitoring."""
import datetime as dt
import hashlib
import json
import re
import subprocess
import tarfile
from pathlib import Path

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


SEALED = {'backup.p7m', 'SHA256SUMS', 'metadata.json'}
STATE = Path('/var/lib/myshoppinglist/monitor')
LIMIT = 256 * 1024 * 1024

def fingerprint(cert):
    if cert.is_symlink() or not cert.is_file():
        raise ValueError('Missing recipient')
    raw = subprocess.check_output(['openssl', 'x509', '-in', str(cert), '-outform', 'DER'], timeout=10)
    return hashlib.sha256(raw).hexdigest()

def seal(directory, output, cert, members=None):
    # Only a pipe carries the unencrypted outer tar. Check both producers.
    with subprocess.Popen(['openssl', 'cms', '-encrypt', '-binary', '-stream', '-aes256',
                           '-outform', 'DER', '-out', str(output), str(cert)],
                          stdin=subprocess.PIPE, stderr=subprocess.DEVNULL) as cms:
        with tarfile.open(fileobj=cms.stdin, mode='w|', format=tarfile.USTAR_FORMAT) as tar:
            for name in sorted(members if members is not None else FILES | {'manifest.json'}):
                if Path(name).is_absolute() or '..' in Path(name).parts or (directory/name).is_symlink():
                    raise ValueError('Unsafe archive path')
                tar.add(directory / name, arcname=name, recursive=False)
        cms.stdin.close()
        if cms.wait(timeout=300) or not 0 < output.stat().st_size <= LIMIT:
            raise ValueError('CMS publication failed')
    subprocess.run(['openssl','cms','-cmsout','-noout','-inform','DER','-in',str(output)],
                   check=True, timeout=60, stderr=subprocess.DEVNULL)

def validate_sealed(directory, stamp, recipient=None):
    if directory.is_symlink() or {p.name for p in directory.iterdir()} != SEALED:
        raise ValueError('Incomplete encrypted set')
    for p in directory.iterdir():
        if p.is_symlink() or not p.is_file() or not 0 < p.stat().st_size <= (LIMIT if p.name == 'backup.p7m' else 4096):
            raise ValueError('Unsafe encrypted member')
    meta = json.loads((directory / 'metadata.json').read_text())
    sha = digest(directory / 'backup.p7m')
    if (meta.get('version') != 2 or meta.get('stamp') != stamp or meta.get('sha256') != sha
            or not re.fullmatch('[a-f0-9]{64}', meta.get('recipient', ''))
            or (recipient and meta['recipient'] != recipient)
            or (directory / 'SHA256SUMS').read_text() != sha + '  backup.p7m\n'):
        raise ValueError('Invalid encrypted backup')
    return directory

def verify_history(root):
    """Independent frozen inventory. No fallback to a missing or partial archive."""
    folder = root/'history'
    index = folder/'index.json'
    if folder.is_symlink() or index.is_symlink() or not index.is_file() or index.stat().st_size > 65536:
        raise ValueError('Invalid history index')
    catalog = json.loads(index.read_text())
    expected = catalog['files']
    if (catalog.get('version') != 1 or 'recovery.p7m' not in expected
            or set(p.name for p in folder.iterdir()) != set(expected) | {'index.json'}):
        raise ValueError('Incomplete archive')
    for name, sha in expected.items():
        p = folder/name
        if (not re.fullmatch(r'(?:recovery|[0-9]{8}T[0-9]{6}Z)\.p7m',name)
                or p.is_symlink() or not p.is_file() or not 0 < p.stat().st_size <= LIMIT or digest(p) != sha):
            raise ValueError('History integrity failure')
    legacy = json.loads((root/'legacy.json').read_text())
    if set(expected) != {'recovery.p7m'} | {s+'.p7m' for s in legacy}:
        raise ValueError('Unexpected archive member')
    if not legacy or any(expected.get(s+'.p7m') != h for s,h in legacy.items()):
        raise ValueError('Historical timestamp mismatch')
    return expected

def timestamps(root):
    return sorted(p.name for p in (root / 'sets').iterdir() if STAMP.fullmatch(p.name))

def epoch(stamp):
    return dt.datetime.strptime(stamp, '%Y%m%dT%H%M%SZ').replace(tzinfo=dt.timezone.utc).timestamp()

def atomic(path, obj):
    tmp = path.with_suffix('.new')
    with tmp.open('x') as stream:
        json.dump(obj, stream, sort_keys=True)
    tmp.replace(path)

def validate(root, stamp):
    if not STAMP.fullmatch(stamp):
        raise ValueError('Invalid set identity')
    directory = root / 'sets' / stamp
    if root.is_symlink() or (root / 'sets').is_symlink() or directory.is_symlink() or not directory.is_dir() or directory.resolve().parent != (root / 'sets').resolve():
        raise ValueError('Unsafe set path')
    if (directory / 'metadata.json').exists():
        return validate_sealed(directory, stamp)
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


if __name__ == '__main__':
    import sys
    stamp = json.loads((ROOT / 'last-success.json').read_text())['stamp']
    if not STAMP.fullmatch(stamp) or timestamps(ROOT)[-1] != stamp:
        raise SystemExit('Missing latest backup')
    directory = validate_sealed(validate(ROOT, stamp), stamp, fingerprint(CERTIFICATE))
    if sys.argv[1:] != [str(directory / 'backup.p7m')]:
        raise SystemExit('Backup path mismatch')
