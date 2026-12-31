#!/usr/bin/env bash
# Writes the files for a MikroTik or pfSense gateway into secrets/connectors/. The MikroTik script contains the RADIUS secret: keep it private.
# Usage: scripts/connector-files.sh mikrotik LOGIN_HOST RADIUS_ADDRESS|radsec HOTSPOT_PROFILE CERTIFICATE_NAME
#        scripts/connector-files.sh pfsense
set -euo pipefail
cd "$(dirname "$0")/.."
kind="${1:-}"; portal=$(sed -n 's/^PUBLIC_URL=//p' .env); out=secrets/connectors; umask 077; mkdir -p "$out"
fill() { sed -e "s|@PORTAL@|$portal|g" -e "s|@PORTALHOST@|${portal#https://}|g" -e "s|@HOST@|${host:-}|g" -e "s|@RADIUS@|${radius:-}|g" \
  -e "s|@PROFILE@|${profile:-}|g" -e "s|@CERT@|${cert:-}|g" -e "s|@SECRET@|$(cat secrets/radius_secret)|g" "connectors/$1" > "$out/$2"; echo "Written: $PWD/$out/$2"; }
case "$kind" in
  mikrotik)
    [[ $# -eq 5 ]] || { sed -n 3,4p "$0" >&2; exit 1; }
    host=$2 radius=$3 profile=$4 cert=$5
    for value in "$@"; do [[ "$value" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "Invalid value: $value" >&2; exit 1; }; done
    grep -q "^GATEWAY_ORIGINS=.*https://$host|[^,]*|mikrotik" .env || echo "NOTE: add https://$host|NAME|mikrotik to GATEWAY_ORIGINS in .env and run docker compose up -d app" >&2
    fill mikrotik-login.html login.html; fill mikrotik.rsc "$host.rsc"
    # With RadSec the router's own script from scripts/radsec-cert.sh adds the server.
    [[ "$radius" != radsec ]] || sed -i '/^\/radius\/add/d' "$out/$host.rsc" ;;
  pfsense) fill pfsense-portal.html pfsense-portal.html; fill pfsense-error.html pfsense-error.html ;;
  *) sed -n 3,4p "$0" >&2; exit 1 ;;
esac
