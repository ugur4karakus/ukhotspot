#!/usr/bin/env bash
# Builds a throwaway copy of the stack, runs the end-to-end test and removes it again.
set -euo pipefail
cd "$(dirname "$0")/.."
dir=$(mktemp -d)
trap 'cd "$dir" && docker compose -p hotspot-e2e -f compose.yaml -f tests/gateway.yaml --profile test --profile gateway down -v >/dev/null 2>&1; rm -rf "$dir"' EXIT
cp -r compose.yaml .dockerignore db deploy gateway radius scripts src tests "$dir"
cd "$dir"
# The throwaway network can get any private range.
export RADIUS_CLIENT=0.0.0.0/0 HOTSPOT_PORT=18096 SIM_PORT=18097 GATEWAY_ORIGINS='https://localhost:18097|Merkez,https://giris-test.example.com:1003|Sunucu,https://localhost:18097|Otel|mikrotik,https://localhost:18097|Okul|pfsense,http://10.0.3.1:4106|Kafe|watchguard' PUBLIC_URL=https://localhost:18096 SMS_MOCK_URL=http://gateway-sim:8080/mock
export LAN_HOST=$(ip -4 route get 1.1.1.1 | sed -n 's/.* src \([0-9.]*\).*/\1/p') GUEST_IF=guest0 GUEST_ADDRESS=10.50.0.1/24 GATEWAY_LOGIN_HOST=giris-test.example.com
export GATEWAY_BLOCKED_NETS=$LAN_HOST/32
export RADIUS_DISCONNECT=gateway-sim:3799 RADIUS_BIND=127.0.0.1
mkdir kopya; export BACKUP_COPY=$dir/kopya
export GUEST_PORT=18444 GUEST_HTTP_PORT=18082 RADSEC_PORT=12083 TRAFFIC_PORT=16514 TRAFFIC_INTERFACES=misafir,lan3 TSA_URL=http://gateway-sim:8080/tsa
# A typing error in the panel script would leave the whole panel blank.
docker run --rm --network none -v "$dir/src/wwwroot:/w:ro" node:22-alpine sh -c "node --check /w/admin.js && node --check /w/portal.js"
scripts/init.sh >/dev/null; printf 'relay-deneme-anahtari-0123456789abcdef' > secrets/sms_relay_key
printf '{"url":"https://gateway-sim:8443","token":"api-anahtari","sha256":"%s"}' "$(openssl x509 -in certs/tls.crt -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :)" > secrets/fortigate_api
scripts/radsec-cert.sh server localhost 127.0.0.1 >/dev/null; for r in otel eski; do scripts/radsec-cert.sh router $r >/dev/null; done
cp -r secrets/radsec/eski eski-kopya; scripts/radsec-cert.sh revoke eski >/dev/null
# The portal's certificate for local guests: root, intermediate, leaf. Clients of the test know the root only.
mkdir certs/portal; (cd certs/portal
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=Test Root" -addext "keyUsage=critical,keyCertSign,cRLSign" -keyout root.key -out root.crt; openssl req -new -newkey rsa:2048 -nodes -subj "/CN=Test Intermediate" -keyout mid.key -out mid.csr
openssl x509 -req -in mid.csr -CA root.crt -CAkey root.key -days 30 -extfile <(printf 'basicConstraints=critical,CA:true\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\nauthorityKeyIdentifier=keyid') -out mid.crt
openssl req -new -newkey rsa:2048 -nodes -subj "/CN=localhost" -keyout tls.key -out leaf.csr
openssl x509 -req -in leaf.csr -CA mid.crt -CAkey mid.key -days 30 -extfile <(printf 'subjectAltName=DNS:localhost\nauthorityKeyIdentifier=keyid') -out leaf.crt; cat leaf.crt mid.crt > tls.crt) 2>/dev/null
# A time stamp authority of our own; the simulator answers with it.
mkdir certs/tsa; (cd certs/tsa; echo 01 > serial
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=Test TSA CA" -keyout ca.key -out ca.crt; openssl req -new -newkey rsa:2048 -nodes -subj "/CN=Test TSA" -keyout tsa.key -out tsa.csr
openssl x509 -req -in tsa.csr -CA ca.crt -CAkey ca.key -days 30 -extfile <(echo "extendedKeyUsage=critical,timeStamping") -out tsa.crt) 2>/dev/null
printf '[tsa]\ndefault_tsa=t\n[t]\nserial=/tmp/tsa-serial\nsigner_cert=/certs/tsa/tsa.crt\nsigner_key=/certs/tsa/tsa.key\ncerts=/certs/tsa/ca.crt\nsigner_digest=sha256\ndefault_policy=1.2.3.4\ndigests=sha256\ness_cert_id_alg=sha256\n' > certs/tsa/tsa.cnf
sed -i 's/1812:1812/11812:1812/; s/1813:1813/11813:1813/; s/image: hotspot-app/image: hotspot-app-e2e/; s/image: hotspot-radius/image: hotspot-radius-e2e/; s/image: hotspot-gateway/image: hotspot-gateway-e2e/' compose.yaml
dc=(docker compose -p hotspot-e2e -f compose.yaml -f tests/gateway.yaml --profile test --profile gateway)
"${dc[@]}" build -q app radius gateway-port
"${dc[@]}" up -d --wait --quiet-pull || { "${dc[@]}" logs --tail 40; exit 1; }
# Both tests use the same stack at the same time; they share no accounts or devices.
(trap 'touch gateway.done' EXIT; tests/radsec.py hotspot-e2e > radsec.log 2>&1 & r=$!; tests/traffic.py > traffic.log 2>&1 & t=$!; tests/move.sh hotspot-e2e > move.log 2>&1 & m=$!; tests/gateway.sh hotspot-e2e; g=$?; for p in $r $t $m; do wait $p || g=1; done; exit $g) > gateway.log 2>&1 & gateway=$!
ok=0
WAIT_GATEWAY=1 tests/e2e.py hotspot-e2e || { "${dc[@]}" logs --tail 400 app radius gateway-sim; ok=1; }
wait $gateway || ok=1
cat gateway.log radsec.log traffic.log move.log
exit $ok
