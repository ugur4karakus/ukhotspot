#!/usr/bin/env bash
# Local path from the guests to this server over its own cable (docs/on-premise.md). For a FortiGate that already runs
# the output of fortigate-radius-config.sh. Writes three files and changes nothing by itself:
#   -yerel-hazirlik.conf  port, address, policy and DNS name; the present login goes on as before
#   -yerel-gecis.conf     guests and RADIUS use the new path
#   -yerel-geri-al.conf   back to the present path; the cable and the DNS name stay
# New installation (PRESENT_SERVER_ADDRESS is "-"): only the first file; paste it before the other scripts' output.
# Usage: scripts/fortigate-onpremise-config.sh LOGIN_HOST GUEST_INTERFACE SERVER_PORT PORTAL_HOST PRESENT_SERVER_ADDRESS|- [FREE_POLICY_ID]
set -euo pipefail
cd "$(dirname "$0")/.."
usage="Usage: scripts/fortigate-onpremise-config.sh LOGIN_HOST GUEST_INTERFACE SERVER_PORT PORTAL_HOST PRESENT_SERVER_ADDRESS [FREE_POLICY_ID]"
host="${1:?$usage}"; guest="${2:?$usage}"; port="${3:?$usage}"; name="${4:?$usage}"; old="${5:?$usage}"; policy="${6:-20}"
for value in "$host" "$guest" "$port" "$name"; do [[ "$value" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "Invalid value: $value" >&2; exit 1; }; done
[[ "$policy" =~ ^[0-9]+$ && "$old" =~ ^([0-9.]+|-)$ && "$guest" != "$port" ]] || { echo "$usage" >&2; exit 1; }
present=$(sed -n 's/^PUBLIC_URL=//p' .env)
[[ "$old" == - || "$present" != "https://$name" ]] || { echo "PUBLIC_URL is already https://$name: the way back would be wrong." >&2; exit 1; }
umask 077; mkdir -p secrets/fortigate; out="secrets/fortigate/$host-yerel"
cat > "$out-hazirlik.conf" <<CONF
config system virtual-switch
    edit "internal"
        config port
            delete "$port"
        end
    next
end
config system interface
    edit "$port"
        set vdom "root"
        set mode static
        set ip 10.61.0.1 255.255.255.0
        set allowaccess ping
        set alias "SUNUCU"
        set role lan
    next
end
config firewall address
    edit "hotspot-sunucu"
        set subnet 10.61.0.2 255.255.255.255
    next
end
config firewall policy
    edit $policy
        set name "misafir-yerel-portal"
        set srcintf "$guest"
        set dstintf "$port"
        set action accept
        set srcaddr "all"
        set dstaddr "hotspot-sunucu"
        set schedule "always"
        set service "HTTPS"
        set nat disable
        set captive-portal-exempt enable
        set logtraffic all
    next
end
config system dns-database
    edit "misafir-portal"
        set domain "$name"
        set type primary
        set view shadow
        set authoritative enable
        config dns-entry
            edit 1
                set type A
                set hostname "@"
                set ip 10.61.0.2
            next
        end
    next
end
CONF
[[ "$old" != - ]] || { echo "Written: $PWD/$out-hazirlik.conf  (policy ID $policy must be free)"; exit; }
way() { cat <<CONF
config user radius
    edit "hotspot-radius"
        set server "$1"
        config accounting-server
            edit 1
                set server "$1"
            next
        end
    next
end
config system interface
    edit "$guest"
        set security-external-web "$2/"
    next
end
CONF
}
way 10.61.0.2 "https://$name" > "$out-gecis.conf"; way "$old" "$present" > "$out-geri-al.conf"
echo "Written: $PWD/$out-{hazirlik,gecis,geri-al}.conf  (policy ID $policy must be free)"
