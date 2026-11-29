#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && $# == 1 && -f $1 ]]
backup=$(readlink -f "$1")
[[ $backup == /var/backups/myshoppinglist/*.dump || $backup == /var/backups/myshoppinglist/sets/*/database.dump ]]
# New sets require full integrity evidence; legacy flat dumps retain the old restore-only behavior.
if [[ $backup == /var/backups/myshoppinglist/sets/*/database.dump ]]; then
  python3 - "$backup" <<'PY'
import importlib.util,pathlib,sys
p=pathlib.Path('/usr/local/libexec/myshoppinglist/export-backup.py')
spec=importlib.util.spec_from_file_location('backup_export',p);m=importlib.util.module_from_spec(spec);spec.loader.exec_module(m)
path=pathlib.Path(sys.argv[1]);m.validate(path.parents[2],path.parent.name)
PY
fi
name=msl_restore_$(date -u +%Y%m%d%H%M%S)_$RANDOM
[[ $name =~ ^msl_restore_[0-9]+_[0-9]+$ ]]
cleanup() { sudo -n -u postgres dropdb --if-exists "$name"; }
sudo -n -u postgres createdb "$name"
trap cleanup EXIT
sudo -n -u postgres pg_restore --exit-on-error --no-owner --no-privileges -d "$name" < "$backup"
if [[ $backup == /var/backups/myshoppinglist/sets/*/database.dump ]]; then
  python3 - "$backup" "$name" <<'PY'
import json,pathlib,subprocess,sys
source=pathlib.Path('/usr/local/libexec/myshoppinglist/backup.sh').read_text().split("<<'PY'\n",1)[1].rsplit('\nPY',1)[0]
scope={'__name__':'backup_rehearsal'};exec(compile(source,'backup.sh','exec'),scope)
sql='BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;\n'+scope['FINGERPRINT_SQL']+'\nCOMMIT;'
r=subprocess.run(['sudo','-n','-u','postgres','psql','-XqAt','-v','ON_ERROR_STOP=1','-d',sys.argv[2]],input=sql,text=True,capture_output=True,check=True,timeout=300)
actual=[json.loads(line) for line in r.stdout.splitlines() if line.strip()]
expected=[json.loads(line) for line in pathlib.Path(sys.argv[1]).with_name('tables.jsonl').read_text().splitlines()]
if actual!=expected:raise SystemExit('Restored table fingerprints differ; source database untouched.')
print('All restored public-table fingerprints match the backup snapshot.')
PY
else
  echo 'Legacy dump restored; no stored fingerprints available. Compare source evidence separately.'
fi
echo 'Disposable restore succeeded; key recovery and application journeys require separate verification.'
