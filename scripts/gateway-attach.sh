#!/usr/bin/env bash
# Gives one unused network port of this server to the test gateway. Needs root for that one step.
# Usage: sudo scripts/gateway-attach.sh            shows the ports and which of them have a cable
#        sudo scripts/gateway-attach.sh PORT       moves the port into the gateway container
# Undo: docker compose --profile gateway stop gateway gateway-port   (the port returns to the server by itself)
# The port stays with the small container gateway-port, so restarting or updating the gateway itself does not need this script again.
set -euo pipefail
cd "$(dirname "$0")/.."
port="${1:-}"
in_use() { ip route show default | grep -qw "dev $1" || [[ -n "$(ip -4 -o address show dev "$1")" ]] || [[ -e "/sys/class/net/$1/master" ]]; }
if [[ -z "$port" ]]; then
  for path in /sys/class/net/*; do
    name=${path##*/}; [[ -e "$path/device" ]] || continue
    cable=$([[ "$(cat "$path/carrier" 2>/dev/null)" == 1 ]] && echo "cable connected" || echo "no cable")
    in_use "$name" && cable+=", IN USE BY THE SERVER"
    printf '%-10s %s\n' "$name" "$cable"
  done
  exit
fi
[[ "$port" =~ ^[A-Za-z0-9._-]+$ && -e "/sys/class/net/$port/device" ]] || { echo "No such physical port: $port" >&2; exit 1; }
if in_use "$port"; then echo "$port is in use by the server; it is not touched." >&2; exit 1; fi
[[ $EUID -eq 0 ]] || { echo "Run with sudo." >&2; exit 1; }
want=$(sed -n 's/^GUEST_IF=//p' .env)
[[ "$want" == "$port" ]] || { echo "Set GUEST_IF=$port in .env and run: docker compose --profile gateway up -d gateway" >&2; exit 1; }
pid=$(docker inspect -f '{{.State.Pid}}' hotspot-gateway-port-1 2>/dev/null) || pid=0
[[ "$pid" != 0 ]] || { echo "The gateway is not running: docker compose --profile gateway up -d gateway" >&2; exit 1; }
ip link set "$port" netns "$pid"
for _ in $(seq 20); do
  docker exec hotspot-gateway-1 test -e /tmp/ready && { echo "$port now belongs to the test gateway."; exit; }
  sleep 1
done
docker logs --tail 20 hotspot-gateway-1; exit 1
