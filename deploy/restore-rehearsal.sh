#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && $# == 1 && -f $1 ]]
backup=$(readlink -f "$1")
[[ $backup == /var/backups/myshoppinglist/*.dump ]]
name=msl_restore_$(date -u +%Y%m%d%H%M%S)_$RANDOM
[[ $name =~ ^msl_restore_[0-9]+_[0-9]+$ ]]
cleanup() { sudo -n -u postgres dropdb --if-exists "$name"; }
sudo -n -u postgres createdb "$name"
trap cleanup EXIT
# stdin avoids granting postgres read access to the backup directory.
sudo -n -u postgres pg_restore --exit-on-error --no-owner --no-privileges -d "$name" < "$backup"
sudo -n -u postgres psql -X -v ON_ERROR_STOP=1 -d "$name" -c 'BEGIN READ ONLY; SELECT count(*) AS accounts FROM "UserAccounts"; SELECT count(*) AS migrations FROM "__EFMigrationsHistory"; ROLLBACK;'
echo 'Disposable restore succeeded. Compare source/restore fingerprints separately for migration acceptance.'
