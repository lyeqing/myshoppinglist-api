#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && ${1:-} =~ ^(frontend|backend)$ && ${2:-} == --approved ]]
component=$1
exec 9>/run/lock/myshoppinglist-deploy.lock
flock -w 300 9
base=/srv/myshoppinglist/$component
previous=$(readlink -f "$base/previous")
current=$(readlink -f "$base/current")
[[ $previous == "$base/releases/"* && -d $previous && $current == "$base/releases/"* ]]
ln -s "$previous" "$base/.rollback"
mv -Tf "$base/.rollback" "$base/current"
systemctl reset-failed "myshoppinglist-$component"
if systemctl restart "myshoppinglist-$component" && /usr/local/libexec/myshoppinglist/verify-deployment.sh "$component"; then
  ln -sfn "$current" "$base/previous"
else
  ln -s "$current" "$base/.rollback"
  mv -Tf "$base/.rollback" "$base/current"
  systemctl reset-failed "myshoppinglist-$component"
  systemctl restart "myshoppinglist-$component"
  exit 1
fi
