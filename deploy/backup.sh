#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 ]]
umask 077
root=/var/backups/myshoppinglist
mkdir -p "$root"
stamp=$(date -u +%Y%m%dT%H%M%SZ)
[[ ! -e $root/$stamp.dump ]]
stage=$(mktemp -d "$root/.backup.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
sudo -n -u postgres pg_dump -w -Fc --no-owner --no-privileges -d MyShoppingList > "$stage/$stamp.dump"
pg_restore --list "$stage/$stamp.dump" >/dev/null
# Contains encryption keys and secrets: root-only, off-site copies must be encrypted.
tar -czf "$stage/$stamp-keys-config.tgz" -C / etc/myshoppinglist var/lib/myshoppinglist/keys
(cd "$stage" && sha256sum "$stamp.dump" "$stamp-keys-config.tgz" > "$stamp.sha256")
mv "$stage/"* "$root/"
# Preserve 14 days locally; no release/configuration files are removed.
find "$root" -maxdepth 1 -type f \( -name '????????T??????Z.dump' -o -name '????????T??????Z-keys-config.tgz' -o -name '????????T??????Z.sha256' \) -mtime +14 -delete
logger -t myshoppinglist-backup "Completed $stamp"
echo "$root/$stamp.dump"
