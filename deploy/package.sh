#!/usr/bin/env bash
set -euo pipefail
[[ ${GITHUB_SHA:-} =~ ^[a-f0-9]{40}$ ]]
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
dotnet publish myshoppinglist-api.csproj -c Release -r linux-x64 --self-contained false -o "$stage/app"
if find "$stage/app" \( -name 'appsettings.Local.json' -o -name '.env*' \) | grep -q .; then echo 'Private settings in publish output' >&2; exit 1; fi
printf '{"component":"backend","revision":"%s"}\n' "$GITHUB_SHA" > "$stage/app/release.json"
mkdir -p artifacts
tar --dereference --hard-dereference -czf artifacts/backend.tgz -C "$stage/app" .
(cd artifacts && sha256sum backend.tgz > backend.tgz.sha256)
# Review/apply independently; never execute the bundle from deployment hooks.
dotnet ef migrations bundle --project myshoppinglist-api.csproj --configuration Release --target-runtime linux-x64 --output artifacts/efbundle
dotnet ef migrations script --idempotent --project myshoppinglist-api.csproj --configuration Release --output artifacts/migrations.sql
