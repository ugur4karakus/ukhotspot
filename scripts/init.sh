#!/usr/bin/env bash
# Creates .env, random secrets and a local test certificate. Safe to re-run: existing files are kept.
set -euo pipefail
cd "$(dirname "$0")/.."

[[ -f .env ]] || cat > .env <<EOF
SITE_NAME=Misafir WiFi
HOTSPOT_PORT=8096
SIM_PORT=8097
# Origins the portal may send credentials to. Live: https://giris.example.com:1003
GATEWAY_ORIGINS=https://localhost:8097
# Address or network of the FortiGate, and the address RADIUS listens on.
RADIUS_CLIENT=172.16.0.0/12
RADIUS_BIND=127.0.0.1
# Public address of the guest portal.
PUBLIC_URL=https://portal.example.com
SESSION_MINUTES=480
SMS_DAILY_LIMIT=500
HOTSPOT_UID=$(id -u)
HOTSPOT_GID=$(id -g)
EOF

# Containers read these as different users: files are world-readable, the 0700 directory protects them.
mkdir -p secrets backups logs certs certs/radsec
chmod 700 secrets backups logs certs; chmod 755 certs/radsec
create() { [[ -e "secrets/$1" ]] || printf '%s' "$2" > "secrets/$1"; chmod 644 "secrets/$1"; }
create db_owner_password "$(openssl rand -hex 32)"
create db_app_password "$(openssl rand -hex 32)"
create db_radius_password "$(openssl rand -hex 32)"
create radius_secret "$(openssl rand -hex 24)"
create encryption_key "$(openssl rand -hex 32)"
create webhook_secret "$(openssl rand -hex 32)"
create watchguard_secret "$(openssl rand -hex 16)" # At most 32 characters on the Firebox.
create otp_key "$(openssl rand -hex 32)"
create admin_password "$(openssl rand -hex 12)"
create cloudflare_tunnel_token ""
create sms_relay_key "" # Lets a portal on Cloudflare Workers send through this server to Netgsm (src/SmsRelay.cs). Empty: off.
create fortigate_api "" # Lets that portal end guest sessions on the FortiGate (src/GuestDisconnect.cs). Empty: off.
create tsa_login "" # USER:PASSWORD of the time stamp authority, if it wants one.

if [[ ! -f certs/tls.crt ]]; then
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 397 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost,IP:127.0.0.1" -keyout certs/tls.key -out certs/tls.crt 2>/dev/null
  chmod 600 certs/tls.key
fi
# Login address of the test gateway (docs/gateway.md); scripts/gateway-cert.sh replaces it with a real one.
if [[ ! -f certs/gateway/tls.crt ]]; then
  mkdir -p certs/gateway; host=${GATEWAY_LOGIN_HOST:-giris-test.example.com}
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 397 -subj "/CN=$host" \
    -addext "subjectAltName=DNS:$host" -keyout certs/gateway/tls.key -out certs/gateway/tls.crt 2>/dev/null
  chmod 755 certs/gateway; chmod 644 certs/gateway/* # The container reads it as another user; certs/ itself is 0700.
fi
# Signs the SAML responses; idp.crt is imported into the FortiGate.
if [[ ! -f certs/idp.crt ]]; then
  openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=hotspot-portal" -keyout certs/idp.key -out certs/idp.crt 2>/dev/null
  chmod 600 certs/idp.key
fi
echo "Ready. Test: docker compose --profile test up -d --build --wait"
echo "The panel password is in secrets/admin_password."
