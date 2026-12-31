#!/usr/bin/env bash
# Checks everything a guest login needs and says what to do about each gap. Changes nothing. Usage: scripts/status.sh
set -uo pipefail
cd "$(dirname "$0")/.."
bad=0
ok() { printf 'TAMAM  %s\n' "$1"; }
no() { printf 'EKSİK  %s\n       -> %s\n' "$1" "$2"; bad=$((bad + 1)); }
setting() { sed -n "s/^$1=//p" .env | tail -1; }
state() { docker inspect -f '{{.State.Status}}{{if .State.Health}} {{.State.Health.Status}}{{end}}' "hotspot-$1-1" 2>/dev/null || echo yok; }

# Local: guests reach the portal over the cable to the FortiGate (docs/on-premise.md). Otherwise they come through the tunnel.
public=$(setting PUBLIC_URL) name=$(setting PUBLIC_URL | sed 's|^https://||; s|[:/].*||') bind=$(setting GUEST_BIND) local=
[[ -n "$bind" && "$bind" != 127.* && "$name" == "$(setting PORTAL_HOST)" ]] && local=1

for s in db app radius backup $([[ $local ]] || echo cloudflared); do
  case "$(state $s)" in "running healthy"|running) ok "servis: $s" ;; *) no "servis: $s ($(state $s))" "docker logs --tail 30 hotspot-$s-1" ;; esac
done

code() { curl -s -m 10 -o /dev/null -w '%{http_code}' "$@"; }
if [[ $local ]]; then
  port=$(setting GUEST_PORT) plain=$(setting GUEST_HTTP_PORT) forti=$(setting RADIUS_FORTIGATE) at=(--resolve "$name:$(setting GUEST_PORT):$(setting GUEST_BIND)")
  ip -4 -o address | grep -qF " $bind/" && ok "FortiGate kablosunun adresi sunucuda: $bind" || no "sunucuda $bind adresi yok" "sudo scripts/server-link.sh (docs/on-premise.md)"
  ping -c 1 -W 2 "$forti" >/dev/null 2>&1 && ok "FortiGate yanıt veriyor: $forti" || no "FortiGate yanıt vermiyor: $forti" "kabloyu ve FortiGate'in elektriğini kontrol edin"
  [[ "$(code "${at[@]}" "https://$name:$port/health")" == 200 ]] && ok "portal yerel ağda açılıyor, sertifika geçerli: $public" || no "portal yerel ağda açılmıyor: $public" "docker logs --tail 30 hotspot-app-1; sertifika: scripts/gateway-cert.sh $name"
  [[ "$(code "${at[@]}" "https://$name:$port/admin")" == 404 && "$(code "http://$bind:$plain/admin")" == 404 ]] && ok "panel misafirlere kapalı" || no "panel misafir kapısında 404 dönmüyor" "compose.yaml içindeki GUEST_BIND kapılarını kontrol edin"
  case "$(code "http://$bind:$plain/")" in
    307) ok "misafir girişi HTTPS" ;;
    200) no "misafir girişi HTTP: parolalar WiFi'da şifresiz" "panel > Hotspot ayarları > HTTPS" ;;
    *) no "FortiGate'in misafiri gönderdiği adres yanıt vermiyor: http://$bind:$plain/" "docker logs --tail 30 hotspot-app-1" ;;
  esac
  openssl x509 -in certs/portal/tls.crt -noout -checkend 1209600 >/dev/null 2>&1 && ok "portal sertifikası 14 günden uzun geçerli" || no "portal sertifikası 14 gün içinde bitiyor" "scripts/gateway-cert.sh $name"
else
  [[ "$(code "$public/health")" == 200 ]] && ok "portal internetten açılıyor: $public" || no "portal internetten açılmıyor: $public" "docker logs --tail 30 hotspot-cloudflared-1"
  [[ "$(code "$public/admin")" == 404 ]] && ok "panel internete kapalı" || no "panel internetten 404 dönmüyor" "compose.yaml ve tünel ayarını kontrol edin"
fi

# The test gateway is not needed for guests of a FortiGate.
port=$(setting GUEST_IF)
if [[ -z $port ]] || { [[ $local ]] && ! docker exec hotspot-gateway-1 test -e /tmp/ready 2>/dev/null; }; then :
elif [[ "$(state gateway)" != running* ]]; then no "test ağ geçidi çalışmıyor" "docker compose --profile gateway up -d gateway"
elif docker exec hotspot-gateway-1 test -e /tmp/ready; then
  ok "AP portu ($port) test ağ geçidinde"
  [[ "$(docker exec hotspot-gateway-1 cat "/sys/class/net/$port/carrier" 2>/dev/null)" == 1 ]] && ok "AP kablosu takılı" || no "AP portunda bağlantı yok" "kabloyu ve AP'nin elektriğini kontrol edin"
  docker exec hotspot-gateway-1 nslookup "${public#https://}" "$(docker exec hotspot-gateway-1 sh -c "ip -4 -o address show dev $port" | sed -n 's/.*inet \([0-9.]*\).*/\1/p')" >/dev/null 2>&1 && ok "misafir DNS'i yanıt veriyor" || no "misafir DNS'i yanıt vermiyor" "docker logs --tail 30 hotspot-gateway-1"
else no "AP portu ($port) henüz test ağ geçidine verilmedi" "sudo scripts/gateway-attach.sh $port   (sunucu her yeniden başladığında tekrarlanır)"; fi

cert=certs/gateway/tls.crt host=$(setting GATEWAY_LOGIN_HOST)
if [[ -z $host ]]; then : # Only the test gateway keeps its certificate here.
elif [[ ! -r $cert ]]; then no "giriş sertifikası yok: $host" "scripts/init.sh"
elif [[ "$(openssl x509 -in $cert -noout -subject_hash)" == "$(openssl x509 -in $cert -noout -issuer_hash)" ]]; then
  no "giriş sertifikası geçici: $host (telefon uyarı gösterir, giriş penceresi açılmayabilir)" "Cloudflare belirtecini secrets/cloudflare_dns_token dosyasına yazın, sonra: scripts/gateway-cert.sh $host"
elif ! openssl x509 -in $cert -noout -checkend 1209600 >/dev/null; then no "giriş sertifikası 14 gün içinde bitiyor: $host" "scripts/gateway-cert.sh $host"
else ok "giriş sertifikası geçerli: $host"; fi
[[ ! -d secrets/letsencrypt/live ]] || { crontab -l 2>/dev/null | grep -q cert-renew.sh && ok "sertifika kendiliğinden yenileniyor" || no "sertifika yenileme kurulu değil" "scripts/cert-renew.sh --install"; }

[[ -n "$(find backups -name 'hotspot-*.dump' -mmin -1560 2>/dev/null)" ]] && ok "son yedek 26 saatten yeni" || no "son 26 saatte yedek yok" "docker logs --tail 30 hotspot-backup-1"
copy=$(setting BACKUP_COPY)
if [[ -z $copy ]]; then echo "BİLGİ  yedekler ve kayıtlar yalnızca bu diskte; ikinci yer için: scripts/backup-copy.sh KLASÖR"
elif [[ -f $copy/.hotspot-yedek && -n "$(find "$copy/veritabani" -name 'hotspot-*.dump' -mmin -1620 2>/dev/null)" ]]; then ok "yedeğin ikinci kopyası güncel: $copy"
else no "yedeğin ikinci kopyası eski veya diski bağlı değil: $copy" "diski bağlayın; docker logs --tail 30 hotspot-backup-1"; fi
use=$(df --output=pcent . | tail -1 | tr -dc 0-9); ((use < 90)) && ok "disk: %$use dolu" || no "disk: %$use dolu" "yer açın"
echo; ((bad)) && echo "$bad eksik var." || echo "Her şey hazır."
exit $((bad > 0))
