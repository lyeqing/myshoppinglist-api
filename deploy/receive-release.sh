#!/usr/bin/env bash
set -euo pipefail
# Installed root-owned; selected by forced-command authorized_keys entries.
case $(id -un) in
  msl-deploy-web) component=frontend ;;
  msl-deploy-api) component=backend ;;
  *) exit 1 ;;
esac
[[ ${SSH_ORIGINAL_COMMAND:-} =~ ^deploy\ ([a-f0-9]{40})\ ([a-f0-9]{64})$ ]] || exit 1
exec sudo -n /usr/local/libexec/myshoppinglist/activate-release.sh "$component" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
