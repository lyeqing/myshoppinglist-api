#!/usr/bin/env python3
"""One-time creation of a sealed recovery archive. Never modifies historical inputs."""
from pathlib import Path
import datetime as dt
import fcntl
import json
import os
import re
import runpy
import shutil
import subprocess
import sys
import tempfile
import importlib.util
spec = importlib.util.spec_from_file_location('backup_format', Path(__file__).with_name('backup-format.py'))
fmt = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fmt)

HERE = Path(__file__).resolve().parent

def capture(db, stage):
    if not re.fullmatch('msl_refresh_rehearsal_[0-9]{14}', db):
        raise ValueError('Rehearsal database required')
    psql = ['sudo','-n','-u','postgres','psql','-XqAtw','-v','ON_ERROR_STOP=1','-d',db]
    with subprocess.Popen(psql,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True) as session:
        session.stdin.write('BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY; SELECT pg_export_snapshot();\n')
        session.stdin.flush()
        token = session.stdout.readline().strip()
        if not re.fullmatch('[A-Fa-f0-9]+-[A-Fa-f0-9]+-[0-9]+',token):
            raise ValueError('Snapshot unavailable')
        with (stage/'rehearsal.dump').open('xb') as out:
            subprocess.run(['sudo','-n','-u','postgres','pg_dump','-w','-Fc','--no-owner','--no-privileges',
                            '--snapshot='+token,'-d',db],stdout=out,stderr=subprocess.DEVNULL,check=True,timeout=600)
        sql = r"""
SET LOCAL TIME ZONE 'UTC';
SELECT format('SELECT json_build_object(''schema'',%L,''table'',%L,''rows'',count(*),''hash'',md5(COALESCE(string_agg(md5(to_jsonb(t)::text),'''' ORDER BY md5(to_jsonb(t)::text) COLLATE "C"),''''))) FROM %I.%I t;',schemaname,tablename,schemaname,tablename)
FROM pg_tables WHERE schemaname !~ '^pg_' AND schemaname <> 'information_schema' ORDER BY schemaname COLLATE "C", tablename COLLATE "C"
\gexec
"""
        session.stdin.write(sql+'\nROLLBACK;\n')
        rows = session.communicate(timeout=180)[0]
        if session.returncode or not rows.strip():
            raise ValueError('Fingerprints unavailable')
        (stage/'rehearsal.jsonl').write_text(rows)
    subprocess.run(['pg_restore','--list',stage/'rehearsal.dump'],stdout=subprocess.DEVNULL,check=True)

def collect(root, stage, db):
    setup = root.with_name('myshoppinglist-setup')
    dumps = list(root.glob('cutover-*.dump'))
    if len(dumps)!=1 or dumps[0].is_symlink() or setup.is_symlink():
        raise ValueError('Ambiguous cutover')
    dump = dumps[0]
    if not re.fullmatch(r'cutover-[0-9]{8}T[0-9]{6}Z\.dump',dump.name):
        raise ValueError('Unknown stamp')
    sources = {dump.name:dump}
    for p in setup.rglob('*'):
        if p.is_symlink() or not (p.is_dir() or p.is_file()):
            raise ValueError('Unsafe setup member')
        if p.is_file():
            sources['setup/'+p.relative_to(setup).as_posix()] = p
    if len(sources)!=47 or len({n.split('/')[1] for n in sources if n.startswith('setup/')})!=8:
        raise ValueError('Setup inventory changed')
    if sum(p.stat().st_size for p in sources.values()) > 32*1024**2:
        raise ValueError('Oversized setup')
    for name, src in sources.items():
        dst = stage/name
        dst.parent.mkdir(mode=0o700,parents=True,exist_ok=True)
        shutil.copy2(src,dst)
        if fmt.digest(dst)!=fmt.digest(src):
            raise ValueError('Source changed')
    if fmt.digest(stage/dump.name)!=fmt.digest(stage/'setup'/dump.stem/'MyShoppingList.dump'):
        raise ValueError('Cutover mismatch')
    capture(db,stage)
    members = set(sources) | {'rehearsal.dump','rehearsal.jsonl'}
    manifest = dict(version=1,created=dt.datetime.now(dt.timezone.utc).isoformat(),database=db,
                    cutover=dump.name,files={name:fmt.digest(stage/name) for name in members})
    fmt.atomic(stage/'manifest.json',manifest)
    return members | {'manifest.json'}

def archive(root):
    history = root/'history'
    if root.is_symlink() or history.exists() or history.is_symlink() or (root/'exports').is_symlink():
        raise ValueError('Refusing replacement')
    audit = runpy.run_path(str(HERE/'audit-database-residue.py'))
    db = audit['rehearsal']()
    info = audit['query'](db,audit['INVENTORY'])[0]
    if info['other_clients'] or info['size']>64*1024**2 or shutil.disk_usage('/run').free < 256*1024**2:
        raise ValueError('Recheck database and workspace capacity')
    if subprocess.check_output(['findmnt','-n','-o','FSTYPE','-T','/run']).strip()!=b'tmpfs':
        raise ValueError('Missing tmpfs')
    cert = fmt.CERTIFICATE
    subprocess.run(['openssl','x509','-in',cert,'-noout','-checkend','0'],check=True,stdout=subprocess.DEVNULL)
    with tempfile.TemporaryDirectory(dir=root,prefix='.history-') as out, tempfile.TemporaryDirectory(dir='/run',prefix='myshoppinglist-history-') as work:
        folder,stage = Path(out),Path(work)
        legacy = json.loads((root/'legacy.json').read_text())
        if len(legacy)!=9:
            raise ValueError('Expected reviewed legacy inventory')
        for stamp,sha in legacy.items():
            fmt.validate(root,stamp)
            cache = root/'exports'/(stamp+'-'+fmt.digest(cert)+'.p7m')
            if cache.is_symlink() or fmt.digest(cache)!=sha:
                raise ValueError('Historic export mismatch')
            target = folder/(stamp+'.p7m')
            shutil.copyfile(cache,target)
            if fmt.digest(target)!=sha:
                raise ValueError('Archived copy mismatch')
        members = collect(root,stage,db)
        fmt.seal(stage,folder/'recovery.p7m',cert,members)
        fmt.atomic(folder/'index.json',dict(version=1,recipient=fmt.fingerprint(cert),
                                            files={p.name:fmt.digest(p) for p in folder.iterdir()}))
        folder.rename(history)
    print('Verified frozen packages:',len(fmt.verify_history(root)))

if __name__=='__main__':
    if os.geteuid()!=0 or sys.argv[1:]!=['--approved']:
        raise SystemExit('Explicit archival approval required')
    os.umask(0o077)
    with open('/run/lock/myshoppinglist-backup.lock','a') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
        archive(fmt.ROOT)
