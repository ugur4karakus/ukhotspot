#!/bin/sh
# Writes one verified dump per day and keeps the newest BACKUP_KEEP. With BACKUP_COPY it also keeps a second copy of the dumps and of
# the log files in another place, every hour. Runs in the "backup" container; the panel shows the result (src/Trail.cs).
set -u
umask 077
export PGPASSWORD="$(cat /run/secrets/db_owner_password)" PGHOST=db PGUSER=hotspot_owner PGDATABASE=hotspot
trap 'exit 0' TERM INT
MARK=/copy/.hotspot-yedek # Written by scripts/backup-copy.sh. Missing: the other disk is not there, and the copy would land on this one.

backup() {
  partial=/backups/.partial
  target="/backups/hotspot-$(date -u +%Y%m%d-%H%M%S).dump"
  # Listing reads the archive's directory; a truncated dump does not get the final name.
  if pg_dump -Fc -f "$partial" && pg_restore -l "$partial" >/dev/null; then
    mv "$partial" "$target" && echo "Backup written: $target"
    ls -1 /backups/hotspot-*.dump | sort -r | tail -n "+$((BACKUP_KEEP + 1))" | xargs -r rm -f
  else
    rm -f "$partial"
    echo "Backup FAILED; retrying in an hour." >&2
  fi
}

# put FILE FOLDER: a file under its final name is always complete.
put() { cp -p "$1" "$2/.partial" 2>/dev/null || cp "$1" "$2/.partial" || return 1; cmp -s "$1" "$2/.partial" && mv "$2/.partial" "$2/${1##*/}"; }

# copy [full]: "full" compares contents, otherwise sizes only. Prints what went wrong.
copy() {
  [ -f "$MARK" ] || { echo "İkinci kopyanın diski bağlı değil."; return; }
  mkdir -p /copy/veritabani /copy/kayitlar 2>/dev/null || { echo "İkinci kopyanın yerine yazılamıyor."; return; }
  failed=0 changed=
  for f in /backups/hotspot-*.dump; do
    [ ! -f "$f" ] || [ -f "/copy/veritabani/${f##*/}" ] || put "$f" /copy/veritabani || failed=$((failed + 1))
  done
  for f in /logs/hotspot-* /logs/trafik-*; do
    old="/copy/kayitlar/${f##*/}"
    case "$f" in *.tmp) continue ;; esac
    [ -f "$f" ] || continue
    if [ -f "$old" ]; then
      [ "$(stat -c %s "$f")" = "$(stat -c %s "$old")" ] && { [ "${1:-}" != full ] || cmp -s "$f" "$old"; } && continue
      # Only an open traffic file grows. A closed day never changes; if it does, the copy is the evidence and stays.
      case "$f" in /logs/trafik-*.csv) ;; *) changed="$changed ${f##*/}"; continue ;; esac
    fi
    put "$f" /copy/kayitlar || { [ ! -e "$f" ] || failed=$((failed + 1)); }
  done
  # Changes that only the full comparison sees are reported until the next one.
  if [ "${1:-}" = full ]; then echo "$changed" > /copy/.degisen; elif [ -s /copy/.degisen ]; then changed=$(echo "$changed $(cat /copy/.degisen)" | tr ' ' '\n' | sort -u | tr '\n' ' '); fi
  # Packed days replace the open file; days past the retention period go here too.
  for f in /copy/kayitlar/trafik-*.csv; do [ ! -f "$f.gz" ] || rm -f "$f"; done
  limit=$(date -u -d "@$(($(date +%s) - (LOG_RETENTION_DAYS + 1) * 86400))" +%Y%m%d)
  for f in /copy/kayitlar/hotspot-* /copy/kayitlar/trafik-*; do
    day=$(echo "${f##*/}" | sed -n 's/^[a-z]*-\([0-9]\{4\}\)-\([0-9][0-9]\)-\([0-9][0-9]\)\..*/\1\2\3/p')
    [ -z "$day" ] || [ "$day" -ge "$limit" ] || rm -f "$f"
  done
  ls -1 /copy/veritabani/hotspot-*.dump 2>/dev/null | sort -r | tail -n "+$((BACKUP_KEEP + 1))" | xargs -r rm -f
  [ "$failed" = 0 ] || echo "$failed dosya ikinci yere kopyalanamadı; yer ve yazma iznini kontrol edin."
  [ -z "$(echo $changed)" ] || echo "Kapatılmış kayıt dosyası sonradan değişmiş, ilk hâli kopyada duruyor: $(echo $changed)"
}

save() { # KEY TEXT UNIXTIME
  printf '%s\n' "INSERT INTO settings (key, value, updated_at) VALUES (:'k', convert_to(:'v', 'UTF8'), to_timestamp(:t)) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;" |
    psql -qX -v ON_ERROR_STOP=1 -v k="$1" -v v="$2" -v t="$3" >/dev/null
}
forget() { psql -qXc "DELETE FROM settings WHERE key IN ($1)" >/dev/null; }

round() {
  full=
  [ -n "$(find /backups -name 'hotspot-*.dump' -mmin -1440)" ] && [ "${1:-}" != once ] || { backup; full=full; }
  newest=$(ls -1t /backups/hotspot-*.dump 2>/dev/null | head -1)
  [ -z "$newest" ] || save backup "${newest##*/}" "$(stat -c %Y "$newest")"
  [ -n "${BACKUP_COPY:-}" ] || { forget "'backup_copy', 'backup_problem'"; return; }
  problem=$(copy $full 2>/tmp/copy.err | tr '\n' ' '); [ ! -s /tmp/copy.err ] || head -5 /tmp/copy.err >&2
  if [ -n "$problem" ]; then echo "Second copy: $problem" >&2; save backup_problem "$problem" "$(date +%s)"
  else save backup_copy ok "$(date +%s)"; forget "'backup_problem'"; fi
}

[ "${1:-}" = once ] && { round once; exit; }
while true; do
  round
  sleep 3600 & wait $!
done
