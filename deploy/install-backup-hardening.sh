#!/usr/bin/env bash
# Run from a reviewed, root-only staging directory with the existing checksums.
set -euo pipefail
[[ $EUID == 0 && $# == 1 && ( $1 == --approved || $1 == --history-approved ) && $(stat -c %u:%a .) == 0:700 ]]
umask 077
lib=/usr/local/libexec/myshoppinglist
root=/var/backups/myshoppinglist
rule=/etc/sudoers.d/myshoppinglist-backup
state=/var/lib/myshoppinglist/monitor
exec 9>/run/lock/myshoppinglist-deploy.lock
flock -w 30 9
exec 8>/run/lock/myshoppinglist-backup.lock
flock -w 30 8
for unit in myshoppinglist-{backup,monitor}.service; do
  [[ $(systemctl show -p ActiveState --value "$unit") == inactive ]]
done
sha256sum -c previous.sha256
if [[ $1 == --history-approved ]]; then
  [[ -f $root/legacy.json && -f $lib/backup-format.py && -d $root/history ]]
  python3 -IB - <<'PY'
import runpy
from pathlib import Path
fmt = runpy.run_path('backup-format.py')
fmt['verify_history'](fmt['ROOT'])
for p in Path('.').glob('*.py'):
    compile(p.read_text(), str(p), 'exec')
PY
  bash -n backup.sh
  rollback=$(mktemp -d /root/myshoppinglist-backup-rollback-XXXXXXXX)
  echo "Protected history rollback $rollback"
  components=(backup-format.py audit-backup-history.py export-backup.py backup.sh monitor.py)
  for f in "${components[@]}"; do
    cp -a "$lib/$f" "$rollback/"
    install -o root -g root -m 0755 "$f" "$lib/.$f.new"
  done
  restore_previous() {
    for f in "${components[@]}"; do
      cp -a "$rollback/$f" "$lib/.$f.rollback"
      mv -T "$lib/.$f.rollback" "$lib/$f"
    done
  }
  trap restore_previous ERR
  for f in "${components[@]}"; do
    mv -T "$lib/.$f.new" "$lib/$f"
    cmp "$f" "$lib/$f"
  done
  trap - ERR
  exit 0
fi
[[ ! -e $root/legacy.json && ! -e $lib/backup-format.py ]]
visudo -cf sudoers/myshoppinglist-backup
visudo -c >/dev/null
for f in *.sh; do bash -n "$f"; done
rollback=$(mktemp -d /root/myshoppinglist-backup-rollback-XXXXXXXX)
echo "Protected rollback $rollback"
cp -a "$rule" "$root/last-success.json" "$root/daily" "$root/weekly" "$rollback/"
for f in backup.sh migrate.sh restore-rehearsal.sh export-backup.py monitor.py notify.py; do
  cp -a "$lib/$f" "$rollback/"
done
python3 -IB - "$rollback" <<'PY'
import sqlite3,sys,runpy
from pathlib import Path
from contextlib import closing
fmt = runpy.run_path('backup-format.py')
root = fmt['ROOT']
for p in Path('.').glob('*.py'):
    compile(p.read_text(),str(p),'exec')
with closing(sqlite3.connect('file:/var/lib/myshoppinglist/monitor/incidents.sqlite3?mode=ro',uri=True)) as db:
    with closing(sqlite3.connect(Path(sys.argv[1])/'incidents.sqlite3')) as copy:
        db.backup(copy)
    if db.execute('SELECT count(*) FROM outbox WHERE sent=0').fetchone()[0]:
        raise SystemExit('Pending mail')
legacy = {}
for stamp in fmt['timestamps'](root):
    path = fmt['validate'](root,stamp)
    if not (path/'manifest.json').is_file():
        raise SystemExit('Unexpected primary layout')
    export = root/'exports'/(stamp+'-'+fmt['digest'](fmt['CERTIFICATE'])+'.p7m')
    if export.is_symlink() or not export.is_file():
        raise SystemExit('Missing historic export')
    legacy[stamp] = fmt['digest'](export)
if legacy != __import__('json').loads(Path('verified.json').read_text()):
    raise SystemExit('Windows archive inventory differs')
fmt['atomic'](root/'legacy.json',legacy)
PY
for f in backup-format.py audit-backup-history.py export-backup.py restore-rehearsal.sh backup.sh migrate.sh notify.py monitor.py; do
  install -o root -g root -m 0755 "$f" "$lib/.$f.new"
  mv -T "$lib/.$f.new" "$lib/$f"
  cmp "$f" "$lib/$f"
done
install -o root -g root -m 0440 sudoers/myshoppinglist-backup "$rule.new"
mv -T "$rule.new" "$rule"
visudo -c >/dev/null
echo 'Installed. Run the encrypted backup and the Windows pull before the next monitor poll.'
