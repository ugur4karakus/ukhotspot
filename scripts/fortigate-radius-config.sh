#!/usr/bin/env bash
# External captive portal with RADIUS, for a FortiGate in the same network as this server. Run it after the script of
# fortigate-config.sh is on the device: it adds a RADIUS server and one group beside the SAML ones. The interface
# gets this group only; the undo script puts the SAML groups back.
# Usage: scripts/fortigate-radius-config.sh LOGIN_HOST GUEST_INTERFACE POLICY_ID_OF_misafir-internet SERVER_ADDRESS
set -euo pipefail
cd "$(dirname "$0")/.."
usage="Usage: scripts/fortigate-radius-config.sh LOGIN_HOST GUEST_INTERFACE POLICY_ID SERVER_ADDRESS"
host="${1:?$usage}"; guest="${2:?$usage}"; policy="${3:?$usage}"; server="${4:?$usage}"
for value in "$host" "$guest"; do [[ "$value" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "Invalid value: $value" >&2; exit 1; }; done
[[ "$policy" =~ ^[0-9]+$ && "$server" =~ ^[0-9.]+$ ]] || { echo "$usage" >&2; exit 1; }
portal=$(sed -n 's/^PUBLIC_URL=//p' .env); secret=$(cat secrets/radius_secret)
[[ "$secret" =~ ^[A-Za-z0-9]+$ ]] || { echo "Invalid RADIUS secret" >&2; exit 1; }
grep -q '^RADIUS_FORTIGATE=[0-9]' .env || echo "NOTE: set RADIUS_FORTIGATE, RADIUS_BIND and RADIUS_DISCONNECT in .env (docs/fortigate.md)" >&2
# With a SAML group on the interface the FortiGate shows its own login form instead of the external portal (seen on 7.2.11).
saml=$(printf '"misafir-%s" ' 30 60 120 240 480 720 1440) # As in fortigate-config.sh.
umask 077; mkdir -p secrets/fortigate; out="secrets/fortigate/$host-radius.conf"; undo="secrets/fortigate/$host-radius-geri-al.conf"
cat > "$out" <<EOF
config user radius
    edit "hotspot-radius"
        set server "$server"
        set secret $secret
        set auth-type pap
        set timeout 5
        set radius-coa enable
        set acct-interim-interval 600
        config accounting-server
            edit 1
                set status enable
                set server "$server"
                set secret $secret
                set port 1813
            next
        end
    next
end
config user group
    edit "misafir-radius"
        set authtimeout 1440
        set member "hotspot-radius"
        config match
            edit 1
                set server-name "hotspot-radius"
                set group-name "misafir"
            next
        end
    next
end
config user setting
    set radius-ses-timeout-act hard-timeout
end
config firewall policy
    edit $policy
        append groups "misafir-radius"
    next
end
config system interface
    edit "$guest"
        set security-groups "misafir-radius"
        set security-external-web "$portal/"
    next
end
EOF
cat > "$undo" <<EOF
config system interface
    edit "$guest"
        unset security-external-web
        set security-groups $saml
    next
end
config firewall policy
    edit $policy
        unselect groups "misafir-radius"
    next
end
config user group
    delete "misafir-radius"
end
config user radius
    delete "hotspot-radius"
end
EOF
echo "Written: $PWD/$out"; echo "Undo:    $PWD/$undo"
