#!/usr/bin/env bash
set -euo pipefail
[[ $EUID == 0 && ${1:-} =~ ^(frontend|backend)$ ]]
component=$1
secret=$(sed -n 's/^ReverseProxy__IngressSecret=//p' /etc/myshoppinglist/backend.env)
[[ $secret =~ ^[a-f0-9]{64}$ ]]
api() {
  # Supply the credential through stdin, never process arguments or logs.
  printf 'header = "X-MyShoppingList-Ingress: %s"\nheader = "X-Forwarded-Proto: https"\nheader = "X-Forwarded-Host: api.myshoppinglist.win"\nheader = "X-Forwarded-For: 127.0.0.1"\n' "$secret" |
    curl --config - --fail --silent --show-error --max-time 5 "http://127.0.0.1:5001$1"
}
frontend_ready() {
  local html code
  html=$(curl -fsS --max-time 2 --resolve myshoppinglist.win:443:127.0.0.1 https://myshoppinglist.win/) || return 1
  [[ $html == *"<html"* ]] || return 1
  code=$(curl -sS --max-time 2 -o /dev/null -w '%{http_code}' --resolve myshoppinglist.win:443:127.0.0.1 https://myshoppinglist.win/api/auth/me) || return 1
  [[ $code == 401 ]]
}
check_frontend=false
if [[ $component == frontend ]] || systemctl is-active --quiet myshoppinglist-frontend; then check_frontend=true; fi
ready=false
for attempt in {1..30}; do
  if systemctl is-active --quiet "myshoppinglist-$component" && api /health/ready | grep -q '"ready"' \
      && { [[ $check_frontend == false ]] || frontend_ready; }; then ready=true; break; fi
  sleep 2
done
[[ $ready == true ]]
api /health/live | grep -q '"up"'
curl -fsS --max-time 15 --resolve api.myshoppinglist.win:443:127.0.0.1 https://api.myshoppinglist.win/health/ready | grep -q '"ready"'
curl -fsS --max-time 15 https://api.myshoppinglist.win/health/ready | grep -q '"ready"'
if [[ $component == frontend ]] || systemctl is-active --quiet myshoppinglist-frontend; then
  curl -fsS --max-time 15 --resolve myshoppinglist.win:443:127.0.0.1 https://myshoppinglist.win/ >/dev/null
  curl -fsS --max-time 15 https://myshoppinglist.win/ >/dev/null
  code=$(curl -sS --max-time 15 -o /dev/null -w '%{http_code}' --resolve myshoppinglist.win:443:127.0.0.1 https://myshoppinglist.win/api/auth/me)
  [[ $code == 401 ]]
fi
echo 'Service, schema and HTTPS checks passed.'
