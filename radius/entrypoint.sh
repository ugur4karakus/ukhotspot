#!/bin/sh
set -eu
DB_RADIUS_PASSWORD=$(cat /run/secrets/db_radius_password)
RADIUS_SECRET=$(cat /run/secrets/radius_secret)
export DB_RADIUS_PASSWORD RADIUS_SECRET
# TLS only when scripts/radsec-cert.sh has made certificates.
if [ -r /radsec/server.key ]; then cp /etc/freeradius/sites-available/radsec /tmp/radsec; else : > /tmp/radsec; fi
# The FortiGate in the office network, next to the gateways in RADIUS_CLIENT: this one address only.
: > /tmp/fortigate.conf
if [ -n "${RADIUS_FORTIGATE:-}" ]; then
  case "$RADIUS_FORTIGATE" in *[!0-9.]*) echo "Invalid RADIUS_FORTIGATE" >&2; exit 1;; esac
  printf 'client fortigate {\n\tipaddr = %s\n\tsecret = "$ENV{RADIUS_SECRET}"\n\trequire_message_authenticator = yes\n\tlimit_proxy_state = yes\n\tnas_type = other\n}\n' "$RADIUS_FORTIGATE" > /tmp/fortigate.conf
fi
exec freeradius -f -l stdout
