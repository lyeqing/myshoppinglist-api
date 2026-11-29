#!/usr/bin/env bash
set -euo pipefail
umask 027
[[ $EUID == 0 && $# == 3 ]]
component=$1 revision=$2 digest=$3
[[ $component =~ ^(frontend|backend)$ && $revision =~ ^[a-f0-9]{40}$ && $digest =~ ^[a-f0-9]{64}$ ]]
# Installed during preparation, but only a separately approved initial cutover
# may create this root-owned sentinel. CI keys cannot create it.
[[ -f /etc/myshoppinglist/deployment-enabled ]] || { echo 'Initial production activation has not been approved.' >&2; exit 78; }
exec 9>/run/lock/myshoppinglist-deploy.lock
flock -w 300 9
base=/srv/myshoppinglist/$component
release=$base/releases/$revision
[[ -d $base/releases ]]
stage=$(mktemp -d "$base/releases/.incoming.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
head -c 268435457 > "$stage/release.tgz"
[[ $(stat -c %s "$stage/release.tgz") -le 268435456 ]]
[[ $(sha256sum "$stage/release.tgz" | cut -d ' ' -f1) == "$digest" ]]
if [[ -e $release ]]; then
  [[ -d $release && ! -L $release && $(cat "$release/release.sha256") == "$digest" ]]
fi
mkdir "$stage/app"
# Refuse traversal, symlinks, devices, duplicate names and decompression bombs.
python3 - "$stage/release.tgz" "$stage/app" "$component" "$revision" <<'PY'
import json, pathlib, sys, tarfile
archive, destination, component, revision = sys.argv[1:]
with tarfile.open(archive, 'r:gz') as tar:
    members = tar.getmembers()
    if len(members) > 150000 or sum(m.size for m in members) > 1024**3:
        raise SystemExit('Archive exceeds release limits')
    seen = set()
    for m in members:
        p = pathlib.PurePosixPath(m.name)
        if p.is_absolute() or '..' in p.parts or m.name in seen or not (m.isfile() or m.isdir()):
            raise SystemExit('Unsafe archive member')
        if p.name.startswith('.env') or p.name == 'appsettings.Local.json':
            raise SystemExit('Private configuration in release')
        seen.add(m.name)
    tar.extractall(destination, members=members, filter='data')
root = pathlib.Path(destination)
manifest = json.loads((root / 'release.json').read_text())
if manifest != {'component': component, 'revision': revision}:
    raise SystemExit('Release identity mismatch')
entry = 'server.js' if component == 'frontend' else 'myshoppinglist-api.dll'
if not (root / entry).is_file(): raise SystemExit('Missing entry point')
PY
chown -R root:root "$stage/app"
chmod -R u=rwX,go=rX "$stage/app"
if [[ $component == frontend ]]; then
  mkdir -p "$stage/app/.next/cache"
  chown -R msl-web:msl-web "$stage/app/.next/cache"
else
  ln -s /var/log/myshoppinglist/backend "$stage/app/logs"
fi
printf '%s\n' "$digest" > "$stage/app/release.sha256"
if [[ ! -e $release ]]; then mv "$stage/app" "$release"; fi
old=''
if [[ -L $base/current ]]; then
  old=$(readlink -e "$base/current")
  [[ $old == "$base/releases/"* && -d $old ]]
elif [[ -e $base/current ]]; then
  echo 'Refusing to replace a non-link current path.' >&2; exit 1
fi
ln -s "$release" "$base/.current-new"
mv -Tf "$base/.current-new" "$base/current"
failed() {
  trap - ERR
  if [[ -n $old && -d $old ]]; then
    ln -s "$old" "$base/.current-rollback"
    mv -Tf "$base/.current-rollback" "$base/current"
    systemctl reset-failed "myshoppinglist-$component.service"
    systemctl restart "myshoppinglist-$component.service"
    /usr/local/libexec/myshoppinglist/verify-deployment.sh "$component" || true
    echo 'Deployment failed; previous code restored. Database unchanged.' >&2
  else
    systemctl stop "myshoppinglist-$component.service" || true
    rm -f "$base/current"
    echo 'Initial deployment failed; service stopped. Database unchanged.' >&2
  fi
  exit 1
}
trap failed ERR
systemctl reset-failed "myshoppinglist-$component.service"
systemctl restart "myshoppinglist-$component.service"
/usr/local/libexec/myshoppinglist/verify-deployment.sh "$component"
if [[ -n $old && $old != "$release" ]]; then ln -sfn "$old" "$base/previous"; fi
trap - ERR
frontend=$(basename "$(readlink -e /srv/myshoppinglist/frontend/current || echo absent)")
backend=$(basename "$(readlink -e /srv/myshoppinglist/backend/current || echo absent)")
logger -t myshoppinglist-deploy "Activated $component $revision; frontend=$frontend backend=$backend"
echo "Activated $component $revision"
