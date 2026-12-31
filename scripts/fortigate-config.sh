#!/usr/bin/env bash
# Writes a ready-to-paste CLI script for one FortiGate (FortiOS 7.2.14 and 7.4.14). Contains the event key: keep it private.
# Usage: scripts/fortigate-config.sh LOGIN_HOST GUEST_INTERFACE WAN_INTERFACE [LOGIN_CERTIFICATE_NAME] [OFFICE_NETWORK/BITS]
# OFFICE_NETWORK: only when the WAN port is in an office network that does not use private addresses.
set -euo pipefail
cd "$(dirname "$0")/.."
host="${1:?Usage: scripts/fortigate-config.sh LOGIN_HOST GUEST_INTERFACE WAN_INTERFACE [LOGIN_CERTIFICATE_NAME]}"; guest="${2:?guest interface}"; wan="${3:?WAN interface}"; cert="${4:-}"; office="${5:-}"
[[ -z "$office" || "$office" =~ ^[0-9.]+/[0-9]+$ ]] || { echo "Invalid network: $office" >&2; exit 1; }
# Default: the name that scripts/gateway-cert.sh gave the newest certificate of this address.
[[ -n "$cert" ]] || cert=$(sed -n 's/^    edit "\(giris-[0-9]*\)"$/\1/p' "secrets/fortigate/$host-sertifika.conf" 2>/dev/null) || true
[[ -n "$cert" ]] || { cert=giris-sertifikasi; echo "NOTE: no certificate from scripts/gateway-cert.sh yet; using the name $cert" >&2; }
for value in "$host" "$guest" "$wan" "$cert"; do [[ "$value" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "Invalid value: $value" >&2; exit 1; }; done
portal=$(sed -n 's/^PUBLIC_URL=//p' .env)
grep -q "^GATEWAY_ORIGINS=.*https://$host:1003" .env || echo "NOTE: add https://$host:1003|NAME to GATEWAY_ORIGINS in .env and run docker compose up -d" >&2
limits="30 60 120 240 480 720 1440" # As Grants.Limits in src/Users.cs.
# Speed and landing page as saved in the panel (Süre ve trafik). SAML cannot carry them, so they are written into the configuration.
read -r down redirect < <(docker compose exec -T db psql -U hotspot_owner hotspot -Atc "SELECT convert_from(value, 'UTF8') FROM settings WHERE key = 'policy'" 2>/dev/null \
  | python3 -c 'import json, sys; p = json.loads(sys.stdin.read() or "{}"); print(p.get("DownMbps", 0), p.get("Redirect", "") or "-")') || { down=0; redirect=-; }
[[ "$redirect" =~ [\"\ ] ]] && redirect=-
groups=$(printf '"misafir-%s" ' $limits)

umask 077; mkdir -p secrets/fortigate; out="secrets/fortigate/$host.conf"
{
cat <<EOF
config vpn certificate remote
    edit "hotspot-idp"
        set remote "$(cat certs/idp.crt)"
    next
end
config user saml
    edit "hotspot-portal"
        set cert "$cert"
        set entity-id "https://$host:1003/saml/metadata"
        set single-sign-on-url "https://$host:1003/saml/login"
        set single-logout-url "https://$host:1003/saml/logout"
        set idp-entity-id "$portal/saml/metadata"
        set idp-single-sign-on-url "$portal/saml/sso"
        set idp-single-logout-url "$portal/saml/slo"
        set idp-cert "hotspot-idp"
        set user-name "username"
        set group-name "group"
        set digest-method sha256
EOF
# Older releases, 7.2.11 for one, do not know this setting: FORTIOS=7.2.11 leaves it out.
[[ "${FORTIOS:-}" == 7.2.11 ]] || echo "        set require-signed-resp-and-asrt enable"
cat <<EOF
    next
end
config user group
EOF
for limit in $limits; do cat <<EOF
    edit "misafir-$limit"
        set authtimeout $limit
        set member "hotspot-portal"
        config match
            edit 1
                set server-name "hotspot-portal"
                set group-name "misafir-$limit"
            next
        end
    next
EOF
done
cat <<EOF
end
config user setting
    set auth-cert "$cert"
    set auth-secure-http enable
    set auth-type http
    set auth-timeout-type hard-timeout
end
config firewall auth-portal
    set portal-addr "$host"
end
config system interface
    edit "$guest"
        set security-mode captive-portal
        set security-groups $groups
EOF
[[ "$redirect" == - ]] || echo "        set security-redirect-url \"$redirect\""
cat <<EOF
    next
end
config firewall address
    edit "hotspot-portal"
        set type fqdn
        set fqdn "${portal#https://}"
    next
EOF
nets=(10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 $office); n=0
for net in "${nets[@]}"; do n=$((n + 1)); printf '    edit "misafir-yasak-%s"\n        set subnet %s\n    next\n' $n "$net"; done
cat <<EOF
end
config firewall policy
    edit 0
        set name "misafir-portal"
        set srcintf "$guest"
        set dstintf "$wan"
        set action accept
        set srcaddr "all"
        set dstaddr "hotspot-portal"
        set schedule "always"
        set service "HTTPS"
        set nat enable
        set captive-portal-exempt enable
    next
    edit 0
        set name "misafir-ic-ag-yasak"
        set srcintf "$guest"
        set dstintf "$wan"
        set action deny
        set srcaddr "all"
        set dstaddr $(for ((i = 1; i <= n; i++)); do printf '"misafir-yasak-%s" ' $i; done)
        set schedule "always"
        set service "ALL"
        set logtraffic all
    next
    edit 0
        set name "misafir-internet"
        set srcintf "$guest"
        set dstintf "$wan"
        set action accept
        set srcaddr "all"
        set dstaddr "all"
        set groups $groups
        set schedule "always"
        set service "ALL"
        set logtraffic all
        set nat enable
    next
end
EOF
[[ "$down" == 0 ]] || cat <<EOF
config firewall shaper per-ip-shaper
    edit "misafir-hiz"
        set bandwidth-unit mbps
        set max-bandwidth $down
    next
end
config firewall shaping-policy
    edit 0
        set name "misafir-hiz"
        set service "ALL"
        set srcintf "$guest"
        set dstintf "$wan"
        set srcaddr "all"
        set dstaddr "all"
        set per-ip-shaper "misafir-hiz"
    next
end
EOF
cat <<EOF
config system automation-trigger
    edit "hotspot-olay"
        set event-type event-log
        set logid 43039 43040 26001
    next
end
config system automation-action
    edit "hotspot-bildir"
        set action-type webhook
        set protocol https
        set uri "${portal#https://}/gateway/event"
        set port 443
        set http-body "%%log%%"
        set verify-host-cert enable
        config http-headers
            edit 1
                set key "X-Hotspot-Key"
                set value "$(cat secrets/webhook_secret)"
            next
            edit 2
                set key "X-Hotspot-Gateway"
                set value "$host"
            next
        end
    next
end
config system automation-stitch
    edit "hotspot"
        set trigger "hotspot-olay"
        config actions
            edit 1
                set action "hotspot-bildir"
                set required enable
            next
        end
    next
end
EOF
} > "$out"
echo "Written: $PWD/$out"
