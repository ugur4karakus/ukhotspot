#!/usr/bin/env bash
# Writes the CLI script that makes one FortiGate send its traffic log to this server (docs/trafik-kaydi.md). Contains a private key.
# Usage: scripts/fortigate-traffic.sh NAME GUEST_INTERFACE [syslogd|syslogd2|syslogd3|syslogd4]
# NAME: shown in the records, for example merkez. GUEST_INTERFACE: only its traffic is sent; put it in TRAFFIC_INTERFACES in .env too.
# Take another number when "show log syslogd setting" on the FortiGate shows that the first one is in use.
set -euo pipefail
cd "$(dirname "$0")/.."
usage="Usage: scripts/fortigate-traffic.sh NAME GUEST_INTERFACE [syslogd2]"; name="${1:?$usage}"; port_in="${2:?$usage}"; slot="${3:-syslogd}"
[[ "$port_in" =~ ^[A-Za-z0-9._-]{1,15}$ && "$port_in" != syslogd* ]] || { echo "Invalid interface: $port_in" >&2; exit 1; }
[[ "$slot" =~ ^syslogd[234]?$ ]] || { echo "Invalid: $slot" >&2; exit 1; }
[[ -f secrets/radsec-ca/address ]] || { echo "Run first: scripts/radsec-cert.sh server ADDRESS" >&2; exit 1; }
dir="secrets/radsec/$name"; [[ -d "$dir" ]] || scripts/radsec-cert.sh router "$name" >/dev/null
umask 077; mkdir -p secrets/fortigate; out="secrets/fortigate/$name-trafik.conf"; port=$(sed -n 's/^TRAFFIC_PORT=//p' .env 2>/dev/null || true)
cat > "$out" <<EOF
config vpn certificate ca
    edit "hotspot-kayit-ca"
        set ca "$(cat "$dir/hotspot-ca.crt")"
    next
end
config vpn certificate local
    edit "hotspot-kayit"
        set private-key "$(cat "$dir/$name.key")"
        set certificate "$(cat "$dir/$name.crt")"
    next
end
config log $slot setting
    set status enable
    set server "$(cat secrets/radsec-ca/address)"
    set mode reliable
    set port ${port:-6514}
    set enc-algorithm high
    set ssl-min-proto-version TLSv1-2
    set certificate "hotspot-kayit"
    set format default
end
config log $slot filter
    set severity information
    set forward-traffic enable
    set local-traffic disable
    set multicast-traffic disable
    set sniffer-traffic disable
    config free-style
        edit 1
            set category traffic
            set filter "srcintf $port_in"
            set filter-type include
        next
    end
end
EOF
echo "Written: $PWD/$out"
