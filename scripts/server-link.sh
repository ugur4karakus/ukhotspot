#!/usr/bin/env bash
# Gives the network port with the cable to the FortiGate a fixed address (docs/on-premise.md). Touches no other port.
# Usage: sudo scripts/server-link.sh PORT          for example eno3
#        sudo scripts/server-link.sh --undo PORT
set -euo pipefail
undo=0; [[ "${1:-}" == --undo ]] && { undo=1; shift; }
port="${1:?Usage: sudo scripts/server-link.sh [--undo] PORT}"
[[ "$port" =~ ^[a-z0-9]+$ && -d "/sys/class/net/$port" ]] || { echo "No such port: $port" >&2; exit 1; }
[[ $EUID -eq 0 ]] || { echo "Run it with sudo." >&2; exit 1; }
[[ "$(ip -4 route show default)" != *"dev $port "* ]] || { echo "$port carries the default route; nothing was changed." >&2; exit 1; }
plan=/etc/netplan/60-hotspot-fortigate.yaml; kernel=/etc/sysctl.d/60-hotspot.conf
umask 022
used() { networkctl status "$1" --no-pager 2>/dev/null | sed -n 's/^ *Network File: //p'; }
main=$(ip -4 route show default | sed -n 's/.* dev \([^ ]*\).*/\1/p' | head -1)
apply() {
  netplan generate || return 1
  # systemd-networkd is not root: a file it cannot read makes it give EVERY port its default settings.
  local file; for file in /run/systemd/network/*.network; do
    runuser -u systemd-network -- test -r "$file" || { echo "systemd-networkd cannot read $file; the network was not reloaded." >&2; return 1; }
  done
  networkctl reload && networkctl reconfigure "$port"
  # Repairs a main port that has lost its own settings.
  if [[ -n "$main" && -e "/run/systemd/network/10-netplan-$main.network" && "$(used "$main")" != *"10-netplan-$main.network" ]]; then networkctl reconfigure "$main"; fi
}
if ((undo)); then rm -f "$plan" "$kernel"; sysctl -qw net.ipv4.ip_nonlocal_bind=0; apply; echo "Removed."; exit; fi
install -m 600 /dev/null "$plan"
cat > "$plan" <<YAML
network:
  version: 2
  ethernets:
    $port:
      dhcp4: false
      dhcp6: false
      accept-ra: false
      link-local: []
      optional: true
      addresses: [10.61.0.2/24]
      routes:
        - to: 10.60.0.0/24
          via: 10.61.0.1
YAML
# Containers may listen on 10.61.0.2 while the cable is out; without this they would not start after a reboot.
echo 'net.ipv4.ip_nonlocal_bind = 1' > "$kernel"; chmod 644 "$kernel"
apply || { rm -f "$plan" "$kernel"; netplan generate; echo "Failed; the files were removed again." >&2; exit 1; }
sysctl -qp "$kernel"
for _ in $(seq 20); do sleep 1; [[ "$(ip -4 addr show dev "$port")" == *10.61.0.2/24* && -n "$(ip -4 route show default)" ]] && break; done
ip -br -4 addr show dev "$port"; [[ -z "$main" ]] || { ip -br -4 addr show dev "$main"; echo "$main: $(used "$main")"; }; ip route show 10.60.0.0/24; ip route show default
