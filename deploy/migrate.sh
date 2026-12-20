#!/usr/bin/env bash
set -euo pipefail
# Deliberately unavailable to deployment accounts and never invoked by CI activation.
if [[ ${1:-} == --initialize ]]; then
  [[ $EUID == 0 && $# == 4 && $4 == --approved && $3 =~ ^[a-f0-9]{64}$ ]]
  backup=$(readlink -f "$2")
  [[ $backup == /var/backups/myshoppinglist/*.dump && -f $backup ]]
  [[ $(sha256sum "$backup" | cut -d ' ' -f1) == "$3" ]]
  [[ ! -e /etc/myshoppinglist/migration.env ]]
  grep -q 'Password=REPLACE_ON_HOST' /etc/myshoppinglist/backend.env
  exec 9>/run/lock/myshoppinglist-deploy.lock
  flock -w 300 9
  [[ $(sudo -n -u postgres psql -XAt -d postgres -c "SELECT count(*) FROM pg_database WHERE datname='MyShoppingList'") == 0 ]]
  [[ $(sudo -n -u postgres psql -XAt -d postgres -c "SELECT count(*) FROM pg_roles WHERE rolname IN ('msl_migrate','msl_runtime')") == 0 ]]
  pg_restore --list "$backup" >/dev/null
  umask 077
  owner_password=$(openssl rand -hex 32)
  runtime_password=$(openssl rand -hex 32)
  # Secrets travel only through stdin. Never enable shell tracing here.
  sudo -n -u postgres psql -X -v ON_ERROR_STOP=1 -d postgres >/dev/null <<SQL
CREATE ROLE msl_migrate LOGIN PASSWORD '$owner_password' NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE msl_runtime LOGIN PASSWORD '$runtime_password' NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE DATABASE "MyShoppingList" OWNER msl_migrate;
REVOKE ALL ON DATABASE "MyShoppingList" FROM PUBLIC;
GRANT CONNECT ON DATABASE "MyShoppingList" TO msl_runtime;
SQL
  # Preserve credentials even if restore fails; never reset or overwrite a partial database.
  printf 'ConnectionStrings__MyShoppingList="Host=127.0.0.1;Port=5432;Database=MyShoppingList;Username=msl_migrate;Password=%s"\n' "$owner_password" > /etc/myshoppinglist/migration.env
  printf '%s' "$runtime_password" | python3 -c 'import pathlib,sys; p=pathlib.Path("/etc/myshoppinglist/backend.env"); p.write_text(p.read_text().replace("Password=REPLACE_ON_HOST", "Password="+sys.stdin.read()))'
  unset owner_password runtime_password
  sudo -n -u postgres pg_restore --exit-on-error --no-owner --no-privileges --role=msl_migrate -d MyShoppingList < "$backup"
  sudo -n -u postgres psql -X -v ON_ERROR_STOP=1 -d MyShoppingList >/dev/null <<'SQL'
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO msl_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO msl_runtime;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO msl_runtime;
REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM msl_runtime;
ALTER DEFAULT PRIVILEGES FOR ROLE msl_migrate IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO msl_runtime;
ALTER DEFAULT PRIVILEGES FOR ROLE msl_migrate IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO msl_runtime;
SQL
  echo 'Initial database restored. Verify data and runtime permissions before activation.'
  exit 0
fi
[[ $EUID == 0 && $# == 3 && $3 == --approved && $2 =~ ^[a-f0-9]{64}$ && -f $1 ]]
bundle=$(readlink -f "$1")
[[ $bundle == /var/lib/myshoppinglist/migrations/* && ! -L $1 ]]
[[ $(stat -c %U "$bundle") == root && $(stat -c %G "$bundle") == msl-api && $(stat -c %a "$bundle") == 750 ]]
[[ $(sha256sum "$bundle" | cut -d ' ' -f1) == "$2" ]]
exec 9>/run/lock/myshoppinglist-deploy.lock
flock -w 300 9
[[ -f /etc/myshoppinglist/migration.env ]]
sealed=$(/usr/local/libexec/myshoppinglist/backup.sh)
python3 -I -B /usr/local/libexec/myshoppinglist/backup-format.py "$sealed"
# Load systemd-compatible environment without executing it as shell code.
# Owner/migration connection is provided privately, not as a command argument.
systemd-run --quiet --wait --collect --service-type=exec --uid=msl-api --gid=msl-api \
  --property=EnvironmentFile=/etc/myshoppinglist/migration.env \
  --property=WorkingDirectory=/var/lib/myshoppinglist/migrations \
  --property=NoNewPrivileges=yes --property=PrivateTmp=yes --property=ProtectSystem=strict \
  --property=ReadWritePaths=/var/log/myshoppinglist/backend \
  --setenv=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/msl-ef-bundle "$bundle"
echo 'Migration completed. Verify grants/readiness before code deployment.'
