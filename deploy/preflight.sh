#!/usr/bin/env bash
set -euo pipefail
for tool in node dotnet psql pg_dump pg_restore python3 nginx curl tar flock openssl; do command -v "$tool" >/dev/null; done
[[ $(node --version) == v26.* ]]
dotnet --list-runtimes | grep -q 'Microsoft.AspNetCore.App 10\.'
psql --version | grep -q ' 18\.'
for port in 3001 5001; do
  if ss -H -lnt "sport = :$port" | grep -q .; then
    echo "Port $port is occupied; inspect ownership before installation." >&2; exit 1
  fi
done
[[ $(sudo -n -u postgres psql -XAt -d postgres -c 'SHOW listen_addresses') == localhost ]]
echo 'Preflight passed. No changes made.'
