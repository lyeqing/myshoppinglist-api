#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && $# == 1 && -f $1 ]]
if [[ $1 == *.p7m ]]; then
  echo 'Use verify_backup_restore.ps1 -Package on the protected Windows recovery computer.' >&2
  exit 2
fi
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
# Historical sets fingerprint only public tables, without the schema field.
sql=r"""BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;

SET LOCAL TIME ZONE 'UTC';
SELECT format('SELECT json_build_object(''table'',%L,''rows'',count(*),''hash'',md5(COALESCE(string_agg(md5(to_jsonb(t)::text),'''' ORDER BY md5(to_jsonb(t)::text) COLLATE "C"),''''))) FROM %I.%I t;',tablename,schemaname,tablename)
FROM pg_tables WHERE schemaname='public' ORDER BY tablename COLLATE "C"
\gexec

COMMIT;"""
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
