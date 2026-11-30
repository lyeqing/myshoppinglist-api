#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && ${1:-} == --approved ]] || { echo 'Requires root and separately approved --approved installation.' >&2; exit 1; }
cd -- "$(dirname -- "$(readlink -f "$0")")"
bash preflight.sh
umask 077
for name in msl-web msl-api; do
  if ! getent passwd "$name" >/dev/null; then useradd --system --user-group --no-create-home --shell /usr/sbin/nologin "$name"; fi
done
for name in msl-deploy-web msl-deploy-api; do
  if ! getent passwd "$name" >/dev/null; then useradd --create-home --user-group --shell /bin/bash "$name"; fi
  chown root:root "/home/$name"
  chmod 0755 "/home/$name"
  install -d -m 0755 -o root -g root "/home/$name/.ssh"
done
# install applies -m only to named directories; implicit parents inherit umask 077.
# Runtime accounts must traverse every parent of their root-owned release tree.
install -d -m 0755 /srv/myshoppinglist /srv/myshoppinglist/frontend /srv/myshoppinglist/backend
install -d -m 0755 /usr/local/libexec/myshoppinglist /srv/myshoppinglist/{frontend,backend}/releases
install -d -m 0711 /etc/myshoppinglist
install -d -m 0700 /var/backups/myshoppinglist
install -d -m 0700 -o msl-api -g msl-api /var/lib/myshoppinglist/keys
install -d -m 0750 -o root -g msl-api /var/lib/myshoppinglist/migrations
install -d -m 0750 -o msl-api -g msl-api /var/log/myshoppinglist/backend
[[ -e /var/lib/myshoppinglist/migrations/logs ]] || ln -s /var/log/myshoppinglist/backend /var/lib/myshoppinglist/migrations/logs
for script in receive-release activate-release rollback verify-deployment backup restore-rehearsal migrate; do
  install -m 0755 "$script.sh" "/usr/local/libexec/myshoppinglist/$script.sh"
done
# Credentials/configuration are never overwritten on a subsequent installation.
for component in frontend backend; do
  [[ -e /etc/myshoppinglist/$component.env ]] || install -m 0600 "env/$component.env.example" "/etc/myshoppinglist/$component.env"
done
python3 - <<'PY'
import pathlib, secrets
root = pathlib.Path('/etc/myshoppinglist')
web, api = root / 'frontend.env', root / 'backend.env'
if not (root / 'nginx-ingress.conf').exists():
    if 'MYSHOPPINGLIST_INGRESS_SECRET=REPLACE_ON_HOST' not in web.read_text() or 'ReverseProxy__IngressSecret=REPLACE_ON_HOST' not in api.read_text():
        raise SystemExit('Partial ingress configuration requires manual review')
    secret = secrets.token_hex(32)
    web.write_text(web.read_text().replace('MYSHOPPINGLIST_INGRESS_SECRET=REPLACE_ON_HOST', 'MYSHOPPINGLIST_INGRESS_SECRET='+secret))
    api.write_text(api.read_text().replace('ReverseProxy__IngressSecret=REPLACE_ON_HOST', 'ReverseProxy__IngressSecret='+secret))
    (root / 'nginx-ingress.conf').write_text('proxy_set_header X-MyShoppingList-Ingress "'+secret+'";\n')
PY
if [[ ! -e /etc/myshoppinglist/key-encryption.pfx ]]; then
  certstage=$(mktemp -d /etc/myshoppinglist/.certificate.XXXXXXXX)
  trap 'rm -rf -- "$certstage"' EXIT
  openssl rand -hex 32 > "$certstage/password"
  openssl req -x509 -newkey rsa:3072 -noenc -days 3650 -subj /CN=MyShoppingList-DataProtection \
    -keyout "$certstage/key.pem" -out "$certstage/cert.pem" 2>/dev/null
  openssl pkcs12 -export -inkey "$certstage/key.pem" -in "$certstage/cert.pem" \
    -passout "file:$certstage/password" -out /etc/myshoppinglist/key-encryption.pfx
  chown root:msl-api /etc/myshoppinglist/key-encryption.pfx
  chmod 0640 /etc/myshoppinglist/key-encryption.pfx
  python3 - "$certstage/password" <<'PY'
import pathlib,sys
p=pathlib.Path('/etc/myshoppinglist/backend.env')
p.write_text(p.read_text().replace('AccountSecurity__KeyCertificatePassword=REPLACE_ON_HOST', 'AccountSecurity__KeyCertificatePassword='+pathlib.Path(sys.argv[1]).read_text().strip()))
PY
  rm -rf -- "$certstage"
  trap - EXIT
fi
visudo -cf sudoers/myshoppinglist-deploy
[[ ! -e /etc/sudoers.d/myshoppinglist-deploy ]] || { echo 'Existing sudoers file needs manual review.' >&2; exit 1; }
install -m 0440 sudoers/myshoppinglist-deploy /etc/sudoers.d/myshoppinglist-deploy
for unit in systemd/*; do
  [[ ! -e /etc/systemd/system/$(basename "$unit") ]] || { echo 'Existing unit needs manual review.' >&2; exit 1; }
done
install -m 0644 systemd/* /etc/systemd/system/
systemctl daemon-reload
echo 'Installed disabled units/templates. Configure secrets, reviewed keys/database and Nginx before activation.'
