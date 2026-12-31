#!/usr/bin/env bash
# Moves the whole installation to another server, for example from the office to a rented one (docs/bulut.md).
# Usage: scripts/move.sh pack FILE         here: database, settings, secrets, certificates, logs and program in one encrypted file
#        scripts/move.sh unpack FILE DIR   there: into a new directory
#        scripts/move.sh start             there, inside that directory: builds, restores the database and starts without the tunnel
# The passphrase is asked for, or read from MOVE_PASSPHRASE. Without it the file is worthless.
set -euo pipefail
cipher=(openssl enc -aes-256-cbc -pbkdf2 -iter 600000 -pass env:MOVE_PASSPHRASE)
ask() { [[ -n "${MOVE_PASSPHRASE:-}" ]] || { read -rsp "Parola (en az 12 karakter): " MOVE_PASSPHRASE; echo; }; ((${#MOVE_PASSPHRASE} >= 12)) || { echo "Too short." >&2; exit 1; }; export MOVE_PASSPHRASE; }
case "${1:-}" in
  pack)
    out=$(realpath -m "${2:?file}"); [[ ! -e "$out" ]] || { echo "$out exists." >&2; exit 1; }
    cd "$(dirname "$0")/.."; ask; umask 077; trap 'rm -f backups/move.dump' EXIT
    docker compose exec -T db pg_dump -Fc -U hotspot_owner hotspot > backups/move.dump
    # Files of the running log may grow while they are read; tar reports that as 1.
    { tar -czf - --exclude=./.git --exclude='./backups/hotspot-*' --exclude='./backups/before-*' --exclude='*/bin' --exclude='*/obj' . || [[ $? -eq 1 ]]; } | "${cipher[@]}" -salt -out "$out"
    (cd "$(dirname "$out")" && sha256sum "$(basename "$out")" > "$(basename "$out").sha256"); ls -lh "$out" ;;
  unpack)
    in=$(realpath "${2:?file}"); dir="${3:?directory}"; [[ ! -e "$dir" ]] || { echo "$dir exists." >&2; exit 1; }
    (cd "$(dirname "$in")" && sha256sum -c "$(basename "$in").sha256"); ask; umask 077; mkdir -p "$dir.partial"
    # -p: containers read some files as other users, so the modes matter.
    "${cipher[@]}" -d -in "$in" | tar -xpzf - -C "$dir.partial"; mv "$dir.partial" "$dir"
    sed -i "s/^HOTSPOT_UID=.*/HOTSPOT_UID=$(id -u)/; s/^HOTSPOT_GID=.*/HOTSPOT_GID=$(id -g)/" "$dir/.env"
    echo "Next: cd $dir && scripts/move.sh start" ;;
  start)
    cd "$(dirname "$0")/.."; [[ -f backups/move.dump ]] || { echo "backups/move.dump is missing." >&2; exit 1; }
    docker compose up -d --wait db
    [[ "$(docker compose exec -T db psql -U hotspot_owner hotspot -Atc "SELECT count(*) FROM pg_tables WHERE schemaname = 'public'")" == 0 ]] || { echo "The database here is not empty; nothing was changed." >&2; exit 1; }
    docker compose exec -T db psql -U hotspot_owner hotspot -qc 'CREATE ROLE hotspot_app LOGIN; CREATE ROLE hotspot_radius LOGIN'
    docker compose exec -T db pg_restore --exit-on-error --single-transaction -U hotspot_owner -d hotspot < backups/move.dump
    docker compose --profile radius up -d --build --wait db app backup radius; rm backups/move.dump
    echo "Running. The tunnel is not started: see docs/bulut.md." ;;
  *) sed -n 3,6p "$0" >&2; exit 1 ;;
esac
