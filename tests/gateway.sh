#!/usr/bin/env bash
# Tests the gateway in a running throwaway stack. Usage: tests/gateway.sh PROJECT (called by tests/run.sh)
set -euo pipefail
cd "$(dirname "$0")/.."
dc=(docker compose -p "$1" -f compose.yaml -f tests/gateway.yaml --profile gateway)
sql() { "${dc[@]}" exec -T db psql -U hotspot_owner hotspot -Atc "$1"; }
api="https://localhost:$HOTSPOT_PORT/admin/api"; jar=$(mktemp); trap 'rm -f "$jar"' EXIT
req() { curl -sSf --cacert certs/tls.crt -b "$jar" -c "$jar" -H 'Content-Type: application/json' "$@"; }
req "$api/login" -d "{\"password\":\"$(cat secrets/admin_password)\"}"
req "$api/users" -d '{"username":"telefon","fullName":"Telefon Deneme","password":"telefon-parola"}' >/dev/null
"${dc[@]}" exec -T -e LAN_HOST="$LAN_HOST" phone python3 /phone.py telefon telefon-parola || { "${dc[@]}" logs --tail 30 gateway radius; exit 1; }
rules() { req -X PUT "$api/policy" -d "{\"site\":\"Sunucu\",\"minutes\":480,\"redirect\":\"$1\",\"downMbps\":$2,\"upMbps\":0,\"quotaMb\":$3}"; }
again() { "${dc[@]}" exec -T phone python3 /phone.py telefon telefon-parola "$1" || { "${dc[@]}" logs --tail 30 gateway radius; exit 1; }; }
rules https://www.ornek.com/ 16 15; again kurallar; rules "" 0 0; again tekrar
left=$("${dc[@]}" exec -T gateway nft list table inet hotspot | grep -cE '^\s*limit (up|down)_' || true)
[[ "$left" == 0 ]] && echo "OK   gateway: speed limits are gone with their sessions" || { echo "FAIL gateway: $left speed limits left"; exit 1; }
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -subj "/CN=yenilendi" -addext "subjectAltName=DNS:$GATEWAY_LOGIN_HOST" -keyout yeni.key -out yeni.crt 2>/dev/null; cp yeni.crt certs/gateway/tls.crt; cp yeni.key certs/gateway/tls.key
for _ in $(seq 25); do sleep 1; "${dc[@]}" exec -T phone python3 -c 'import ssl; print(ssl.get_server_certificate(("10.50.0.1", 1003)))' 2>/dev/null | grep -qF "$(sed -n 2p yeni.crt)" && { renewed=1; break; }; done
[[ "${renewed:-}" ]] && echo "OK   gateway: a renewed certificate is used without a restart" || { echo "FAIL gateway: certificate not reloaded"; "${dc[@]}" logs --tail 10 gateway; exit 1; }
"${dc[@]}" stop -t 20 gateway >/dev/null 2>&1
got=$(sql "SELECT count(*)||' '||count(*) FILTER (WHERE acctstoptime IS NOT NULL)||' '||(max(acctinputoctets)>0 AND max(acctoutputoctets)>0)||' '||string_agg(acctterminatecause, ',' ORDER BY acctstarttime) FROM radacct WHERE framedipaddress << '10.50.0.0/24'")
[[ "$got" == "4 4 true User-Request,User-Request,NAS-Request,NAS-Reboot" ]] && echo "OK   gateway: all sessions recorded with traffic and end" || { echo "FAIL gateway: records: $got"; exit 1; }
