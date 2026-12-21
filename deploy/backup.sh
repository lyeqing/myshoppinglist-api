#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && $# == 0 ]]
umask 077
exec 8>/run/lock/myshoppinglist-backup.lock
flock -w 300 8
python3 -I -B - <<'PY'
import datetime as dt
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

STAMP = re.compile(r'[0-9]{8}T[0-9]{6}Z')
FILES = ('database.dump', 'keys-config.tgz', 'tables.jsonl')
FINGERPRINT_SQL = r"""
SET LOCAL TIME ZONE 'UTC';
SELECT format('SELECT json_build_object(''schema'',%L,''table'',%L,''rows'',count(*),''hash'',md5(COALESCE(string_agg(md5(to_jsonb(t)::text),'''' ORDER BY md5(to_jsonb(t)::text) COLLATE "C"),''''))) FROM %I.%I t;',schemaname,tablename,schemaname,tablename)
FROM pg_tables WHERE schemaname !~ '^pg_' AND schemaname <> 'information_schema' ORDER BY schemaname COLLATE "C", tablename COLLATE "C"
\gexec
"""

def checksum(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for block in iter(lambda: f.read(1024 * 1024), b''):
            h.update(block)
    return h.hexdigest()

def retain(root, stamp):
    """Latest daily success; first success each ISO week. Shared sets save space."""
    for directory in (root, root / 'sets', root / 'daily', root / 'weekly', root / 'exports'):
        if directory.is_symlink() or (directory.exists() and not directory.is_dir()):
            raise RuntimeError('Unsafe retention directory')
    date = dt.datetime.strptime(stamp, '%Y%m%dT%H%M%SZ').date()
    iso = date.isocalendar()
    for category, key, count in [('daily', date.isoformat(), 7), ('weekly', f'{iso.year}-W{iso.week:02}', 4)]:
        directory = root / category
        directory.mkdir(exist_ok=True, mode=0o700)
        link = directory / key
        if category == 'daily' or not link.exists():
            temporary = directory / '.new'
            temporary.unlink(missing_ok=True)
            temporary.symlink_to('../sets/' + stamp, target_is_directory=True)
            temporary.replace(link)
        pattern = r'[0-9]{4}-[0-9]{2}-[0-9]{2}' if category == 'daily' else r'[0-9]{4}-W[0-9]{2}'
        entries = sorted((p for p in directory.iterdir() if re.fullmatch(pattern, p.name)), reverse=True)
        for entry in entries:
            if not entry.is_symlink() or not STAMP.fullmatch(entry.readlink().name) or str(entry.readlink()) != '../sets/' + entry.readlink().name:
                raise RuntimeError('Unexpected retention reference; refusing cleanup')
        for old in entries[count:]:
            old.unlink()
    referenced = {p.readlink().name for c in ('daily', 'weekly') for p in (root / c).iterdir() if p.is_symlink()}
    for old in (root / 'sets').iterdir():
        if STAMP.fullmatch(old.name) and old.name not in referenced:
            if old.is_symlink() or not old.is_dir():
                raise RuntimeError('Unexpected backup set; refusing cleanup')
            # Legacy sets and cached exports are preserved even after reference expiry.
            if (old / 'metadata.json').is_file():
                formats().validate_sealed(old, old.name)
                if old.name[:8] == stamp[:8] and old.name < stamp:
                    fmt = formats()
                    # Preserve evidence for a valid Windows receipt across same-day rotation.
                    receipt = (fmt.STATE if root == fmt.ROOT else root) / 'windows-download.json'
                    if receipt.is_file() and json.loads(receipt.read_text()).get('stamp') == old.name:
                        fmt.atomic(root/'superseded.json', dict(stamp=old.name,sha256=fmt.digest(old/'backup.p7m')))
                shutil.rmtree(old)

def formats():
    import importlib.util
    path = Path('/usr/local/libexec/myshoppinglist/backup-format.py')
    if globals().get('__file__') not in (None, '<stdin>'):
        path = Path(__file__).with_name('backup-format.py')
    spec = importlib.util.spec_from_file_location('backup_format', path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

def workspace():
    if subprocess.check_output(['findmnt','-n','-o','FSTYPE','-T','/run'], timeout=10).strip() != b'tmpfs':
        raise RuntimeError('Volatile staging unavailable')
    size = int(subprocess.check_output(['sudo','-n','-u','postgres','psql','-XAtd','MyShoppingList',
                                        '-c','SELECT pg_database_size(current_database())'], timeout=30))
    config = sum(p.stat().st_size for base in ('/etc/myshoppinglist','/var/lib/myshoppinglist/keys')
                 for p in Path(base).rglob('*') if p.is_file())
    if shutil.disk_usage('/run').free < 2 * (size + config) + 64 * 1024**2:
        raise RuntimeError('Insufficient staging space')
    return Path(tempfile.mkdtemp(prefix='myshoppinglist-backup-', dir='/run'))

def backup(root=Path('/var/backups/myshoppinglist')):
    if root.is_symlink() or (root / 'sets').is_symlink():
        raise RuntimeError('Unsafe backup directory')
    root.mkdir(mode=0o700, parents=True, exist_ok=True)
    (root / 'sets').mkdir(mode=0o700, exist_ok=True)
    stamp = dt.datetime.now(dt.timezone.utc).strftime('%Y%m%dT%H%M%SZ')
    destination = root / 'sets' / stamp
    if destination.exists():
        raise RuntimeError('Backup set already exists')
    fmt = formats()
    recipient = fmt.fingerprint(fmt.CERTIFICATE)
    subprocess.run(['openssl','x509','-in',str(fmt.CERTIFICATE),'-noout','-checkend','0'],
                   check=True, timeout=10, stdout=subprocess.DEVNULL)
    stage = workspace()
    keeper = None
    try:
        # Both dump and fingerprints use the same exported MVCC snapshot.
        keeper = subprocess.Popen(['sudo', '-n', '-u', 'postgres', 'psql', '-XqAt', '-v', 'ON_ERROR_STOP=1', '-d', 'MyShoppingList'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        keeper.stdin.write('BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY; SELECT pg_export_snapshot();\n')
        keeper.stdin.flush()
        snapshot = keeper.stdout.readline().strip()
        if not re.fullmatch(r'[0-9A-Fa-f]+-[0-9A-Fa-f]+-[0-9]+', snapshot):
            raise RuntimeError('Cannot establish backup snapshot')
        with (stage / 'database.dump').open('wb') as out:
            subprocess.run(['sudo', '-n', '-u', 'postgres', 'pg_dump', '-w', '-Fc', '--no-owner', '--no-privileges', '--snapshot=' + snapshot, '-d', 'MyShoppingList'], stdout=out, stderr=subprocess.DEVNULL, check=True, timeout=1500)
        sql = "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY; SET TRANSACTION SNAPSHOT '" + snapshot + "';\n" + FINGERPRINT_SQL + '\nCOMMIT;'
        result = subprocess.run(['sudo', '-n', '-u', 'postgres', 'psql', '-XqAt', '-v', 'ON_ERROR_STOP=1', '-d', 'MyShoppingList'], input=sql, text=True, capture_output=True, check=True, timeout=300)
        rows = [json.loads(line) for line in result.stdout.splitlines() if line.strip()]
        if not rows:
            raise RuntimeError('No public table fingerprints captured')
        (stage / 'tables.jsonl').write_text(''.join(json.dumps(row, sort_keys=True) + '\n' for row in rows))
        keeper.communicate('ROLLBACK;\n', timeout=15)
        if keeper.returncode:
            raise RuntimeError('Backup snapshot session failed')
        with (stage / 'database.dump').open('rb') as data:
            subprocess.run(['pg_restore', '--list'], stdin=data, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=60)
        subprocess.run(['tar', '-czf', str(stage / 'keys-config.tgz'), '-C', '/', 'etc/myshoppinglist', 'var/lib/myshoppinglist/keys'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=120)
        manifest = {'version': 1, 'stamp': stamp, 'files': {name: checksum(stage / name) for name in FILES}}
        (stage / 'manifest.json').write_text(json.dumps(manifest, sort_keys=True, indent=2) + '\n')
        with tempfile.TemporaryDirectory(prefix='.sealed-', dir=root) as temp:
            sealed = Path(temp)
            package = sealed / 'backup.p7m'
            fmt.seal(stage, package, fmt.CERTIFICATE)
            sha = checksum(package)
            fmt.atomic(sealed / 'metadata.json', {'version': 2, 'stamp': stamp, 'recipient': recipient, 'sha256': sha})
            (sealed / 'SHA256SUMS').write_text(sha + '  backup.p7m\n')
            fmt.validate_sealed(sealed, stamp, fmt.fingerprint(fmt.CERTIFICATE))
            sealed.rename(destination)
        retain(root, stamp)
        success = root / '.last-success-new'
        success.write_text(json.dumps({'stamp': stamp, 'completed_at': dt.datetime.now(dt.timezone.utc).isoformat()}) + '\n')
        success.replace(root / 'last-success.json')
        print(destination / 'backup.p7m', flush=True)
    finally:
        if keeper and keeper.poll() is None:
            keeper.kill()
            keeper.communicate()
        if stage.exists():
            shutil.rmtree(stage)

if __name__ == '__main__':
    try:
        backup()
    except Exception:
        raise SystemExit('Backup failed; previous completed sets retained. Check protected host diagnostics.')
PY
