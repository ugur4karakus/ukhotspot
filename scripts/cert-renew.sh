#!/usr/bin/env bash
# Renews every login certificate that scripts/gateway-cert.sh has made, 30 days before its end. Runs daily from the user's crontab:
#   scripts/cert-renew.sh --install    adds the crontab line      --remove    takes it out
# The test gateway picks the new certificate up by itself. A FortiGate has to be given the new files by hand (docs/fortigate.md).
set -uo pipefail
cd "$(dirname "$0")/.."; dir=$PWD; line="23 4 * * * $dir/scripts/cert-renew.sh >/dev/null 2>&1"
others() { crontab -l 2>/dev/null | grep -vF "$dir/scripts/cert-renew.sh"; }
case "${1:-}" in
  --install) { others; echo "$line"; } | crontab - && echo "Installed: $line"; exit ;;
  --remove) others | crontab -; echo "Removed."; exit ;;
esac
log=logs/sertifika-yenileme.log; result=0
[[ -f $log ]] && tail -n 300 "$log" > "$log.tmp" && mv "$log.tmp" "$log"
for path in secrets/letsencrypt/live/*/; do
  host=$(basename "$path"); [[ -f "$path/cert.pem" ]] || continue
  if openssl x509 -in "$path/cert.pem" -noout -checkend 2592000 >/dev/null; then echo "$(date '+%F %T') $host: geçerli, $(openssl x509 -in "$path/cert.pem" -noout -enddate | cut -d= -f2)" >> "$log"; continue; fi
  if out=$(scripts/gateway-cert.sh "$host" 2>&1) && openssl x509 -in "$path/cert.pem" -noout -checkend 2592000 >/dev/null; then echo "$(date '+%F %T') $host: YENİLENDİ" >> "$log"
  else result=1; printf '%s %s: YENİLENEMEDİ\n%s\n' "$(date '+%F %T')" "$host" "$(tail -5 <<<"$out")" >> "$log"; fi
done
exit $result
