#!/usr/bin/env bash
# Gets or renews the Let's Encrypt certificate of a FortiGate login address (DNS validation at Cloudflare)
# and writes the CLI script that loads it. Needs secrets/cloudflare_dns_token: an API token with Zone > DNS > Edit.
# Usage: scripts/gateway-cert.sh LOGIN_HOST [--test]     --test asks the staging server; nothing is saved.
set -euo pipefail
cd "$(dirname "$0")/.."
host="${1:?Usage: scripts/gateway-cert.sh LOGIN_HOST [--test]}"
[[ "$host" =~ ^[a-z0-9.-]+$ ]] || { echo "Invalid host: $host" >&2; exit 1; }
umask 077
state="$PWD/secrets/letsencrypt"; live="$state/live/$host"
token=$(tr -d '[:space:]' < secrets/cloudflare_dns_token 2>/dev/null) || true
[[ -n "$token" ]] || { echo "secrets/cloudflare_dns_token is missing or empty." >&2; exit 1; }
mkdir -p "$state" secrets/fortigate
printf 'dns_cloudflare_api_token = %s\n' "$token" > "$state/cloudflare.ini"
trap 'rm -f "$state/cloudflare.ini"' EXIT

extra=(--keep-until-expiring); [[ "${2:-}" == --test ]] && extra=(--dry-run)
# RSA, because older FortiGate settings and phones all accept it.
docker run --rm --user "$(id -u):$(id -g)" -v "$state:/le" certbot/dns-cloudflare:latest certonly \
  --config-dir /le --work-dir /le/work --logs-dir /le/logs --non-interactive --agree-tos --register-unsafely-without-email \
  --dns-cloudflare --dns-cloudflare-credentials /le/cloudflare.ini --dns-cloudflare-propagation-seconds 30 \
  --key-type rsa --rsa-key-size 2048 --cert-name "$host" -d "$host" "${extra[@]}"
[[ "${2:-}" == --test ]] && exit

# The portal's own name (docs/on-premise.md): the application reads it from here and reloads it by itself. Nothing for the FortiGate.
if [[ "$host" == "$(sed -n 's/^PORTAL_HOST=//p' .env)" ]]; then
  mkdir -p certs/portal; cp "$live/privkey.pem" certs/portal/tls.key; cp "$live/fullchain.pem" certs/portal/tls.crt
  openssl x509 -in "$live/cert.pem" -noout -subject -enddate; echo "Written: $PWD/certs/portal"; exit
fi

# A new name per certificate: FortiOS does not replace one that is in use.
name="giris-$(date -d "$(openssl x509 -in "$live/cert.pem" -noout -enddate | cut -d= -f2)" +%Y%m%d)"
out="secrets/fortigate/$host-sertifika.conf"
# One entry per certificate of the chain: FortiOS keeps only the first of an entry, and Android phones then warn.
{
  echo "config vpn certificate ca"
  awk '/BEGIN CERT/{n++} {print > (d "/chain-" n ".tmp")}' d="$state" <(sed '/^$/d' "$live/chain.pem")
  for c in "$state"/chain-*.tmp; do
    printf '    edit "le-%s"\n        set ca "%s"\n    next\n' "$(openssl x509 -in "$c" -noout -fingerprint -sha256 | cut -d= -f2 | tr -d : | cut -c1-12 | tr A-F a-f)" "$(cat "$c")"
  done
  echo end; rm -f "$state"/chain-*.tmp
} > "$out"
cat >> "$out" <<EOF
config vpn certificate local
    edit "$name"
        set private-key "$(cat "$live/privkey.pem")"
        set certificate "$(cat "$live/cert.pem")"
    next
end
EOF
# After a renewal this makes a FortiGate that is already set up use the new certificate.
cat > "secrets/fortigate/$host-sertifika-degistir.conf" <<EOF
config user saml
    edit "hotspot-portal"
        set cert "$name"
    next
end
config user setting
    set auth-cert "$name"
end
EOF
# The test gateway of this server (docs/gateway.md) reads its certificate from here after a restart.
if [[ "$host" == "$(sed -n 's/^GATEWAY_LOGIN_HOST=//p' .env)" ]]; then
  mkdir -p certs/gateway; cp "$live/fullchain.pem" certs/gateway/tls.crt; cp "$live/privkey.pem" certs/gateway/tls.key
  chmod 755 certs/gateway; chmod 644 certs/gateway/* # certs/ itself is 0700.
fi
openssl x509 -in "$live/cert.pem" -noout -subject -issuer -enddate
echo "Written: $PWD/$out  (certificate name on the FortiGate: $name)"
