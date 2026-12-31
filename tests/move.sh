#!/usr/bin/env bash
# Moves the running throwaway stack into a second one, as from the office to a rented server. Called by tests/run.sh in its directory.
set -euo pipefail
export MOVE_PASSPHRASE=deneme-parolasi-1; new=$(mktemp -u -d); file=$new.enc
stop() { (cd "$new" 2>/dev/null && COMPOSE_PROJECT_NAME=hotspot-move docker compose --profile radius down -v >/dev/null 2>&1); rm -rf "$new" "$file" "$file.sha256"; }
trap stop EXIT
fail() { echo "FAIL move: $*"; exit 1; }
COMPOSE_PROJECT_NAME=$1 docker compose exec -T db psql -U hotspot_owner hotspot -qc "INSERT INTO blocked_phones (phone, reason) VALUES ('905550000001', 'tasima testi')"
COMPOSE_PROJECT_NAME=$1 scripts/move.sh pack "$file" >/dev/null || fail pack
grep -qa -e hotspot_owner -e 'PRIVATE KEY' "$file" && fail "the file is readable"
MOVE_PASSPHRASE=yanlis-parola-12 scripts/move.sh unpack "$file" "$new" >/dev/null 2>&1 && fail "wrong passphrase accepted"; rm -rf "$new.partial"
scripts/move.sh unpack "$file" "$new" >/dev/null || fail unpack
cd "$new"; export COMPOSE_PROJECT_NAME=hotspot-move HOTSPOT_PORT=28096 GUEST_PORT=28444 GUEST_HTTP_PORT=28082 TRAFFIC_PORT=26514 RADSEC_PORT=22083
sed -i 's/11812:1812/21812:1812/; s/11813:1813/21813:1813/' compose.yaml
scripts/move.sh start >move.log 2>&1 || { tail -20 move.log; fail start; }
jar=$new/jar; req() { curl -sSf --cacert certs/tls.crt -b "$jar" -c "$jar" "$@"; }
req https://localhost:28096/admin/api/login -H 'Content-Type: application/json' -d "{\"password\":\"$(cat secrets/admin_password)\"}"
[[ "$(req https://localhost:28096/admin/api/blocked)" == *'tasima testi'* ]] || fail "data is missing"
echo "OK   move: packed encrypted, restored and running with its data and password"
[[ "$(scripts/move.sh start 2>&1)" == *missing* ]] && echo "OK   move: a second start changes nothing" || fail "second start"
