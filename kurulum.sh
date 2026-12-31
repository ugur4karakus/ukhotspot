#!/usr/bin/env bash
# UKHotspot'u Ubuntu Server'a kurar. Yeniden çalıştırılabilir: parolalar ve kayıtlar korunur, yalnızca sorulan ayarlar değişir.
# Kullanım: ./kurulum.sh deneme       tek bilgisayarda, FortiGate taklidiyle
#           ./kurulum.sh yerel        portal bu sunucuda, FortiGate'e kabloyla bağlı (docs/on-premise.md)
#           ./kurulum.sh cloudflare   portal Cloudflare tüneliyle internette (docs/cloudflare.md)
# Sorular ortam değişkeniyle de yanıtlanabilir: SITE_NAME="Deniz Otel" PORTAL=wifi.example.com ... ./kurulum.sh yerel
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
mode="${1:-}"
[[ "$mode" =~ ^(deneme|yerel|cloudflare)$ ]] || { sed -n '2,7s/^# \?//p' "$0"; exit 2; }
say() { printf '\n\033[1m%s\033[0m\n' "$*"; }
stop() { printf '\nDURDU: %s\n' "$*" >&2; exit 1; }
[[ $EUID -ne 0 ]] || stop "root ile değil, sudo yetkisi olan normal bir kullanıcıyla çalıştırın."
. /etc/os-release; [[ "$ID" == ubuntu ]] || stop "Bu betik Ubuntu Server içindir (bu sistem: $PRETTY_NAME)."
(($(df --output=avail -k . | tail -1) > 6000000)) || stop "Diskte en az 6 GB boş yer gerekir."

# ---- Docker
if ! command -v docker >/dev/null || ! docker compose version >/dev/null 2>&1 || ! docker buildx version >/dev/null 2>&1; then
  say "Docker kuruluyor"
  if command -v docker >/dev/null && ! dpkg -s docker.io >/dev/null 2>&1; then stop "Docker var ama 'docker compose' veya 'buildx' eklentisi yok. Docker'ı kurduğunuz kaynaktan eklentileri de kurun."; fi
  sudo apt-get update -qq
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -yqq docker.io docker-compose-v2 docker-buildx openssl curl cron iputils-ping python3 >/dev/null
  sudo systemctl enable --now docker >/dev/null 2>&1
fi
if ! docker info >/dev/null 2>&1; then
  sudo docker info >/dev/null 2>&1 || stop "Docker çalışmıyor: sudo systemctl status docker"
  [[ -z "${KURULUM_YENIDEN:-}" ]] || stop "Docker'a erişilemiyor. Oturumu kapatıp yeniden açın, sonra betiği yine çalıştırın."
  sudo usermod -aG docker "$USER"
  export KURULUM_YENIDEN=1; exec sg docker -c "$(printf '%q ' "$PWD/kurulum.sh" "$mode")" # The new group counts at once.
fi

# ---- Settings
scripts/init.sh >/dev/null
current() { sed -n "s/^$1=//p" .env | tail -1; }
put() { sed -i "/^$1=/d" .env; printf '%s=%s\n' "$1" "$2" >> .env; }
# ask VARIABLE QUESTION DEFAULT PATTERN
ask() {
  local value="${!1:-}"
  if [[ -z "$value" ]]; then
    if [[ -t 0 ]]; then read -rp "$2${3:+ [$3]}: " value; fi
    value="${value:-$3}"
  fi
  [[ "$value" =~ $4 ]] || stop "$2: geçersiz değer '$value'"
  printf -v "$1" '%s' "$value"
}
name='^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$' ip='^[0-9]{1,3}(\.[0-9]{1,3}){3}$'
profiles=()
if [[ $mode == deneme ]]; then profiles=(--profile test); put PUBLIC_URL https://localhost:8096
else
  say "Ayarlar"
  ask SITE_NAME "İşletmenin adı" "$(current SITE_NAME)" '^[^$"'\''\\#]{2,60}$'
  ask PORTAL "Portalın adı, örneğin $([[ $mode == yerel ]] && echo wifi || echo portal).example.com" "" "$name"
  ask GIRIS "FortiGate giriş sayfasının adı, örneğin giris.example.com" "" "$name"
  [[ "$PORTAL" != "$GIRIS" ]] || stop "Portal ve FortiGate giriş sayfası ayrı adlar olmalı."
  ask PANEL "Yönetim paneli ofis ağından açılsın mı? (e/h; h: yalnızca bu sunucudan)" h '^[eh]$'
  put SITE_NAME "$SITE_NAME"; put PUBLIC_URL "https://$PORTAL"; put GATEWAY_ORIGINS "https://$GIRIS:1003|Merkez"
  put PANEL_BIND "$([[ $PANEL == e ]] && echo 0.0.0.0 || echo 127.0.0.1)"
fi

if [[ $mode == yerel ]]; then
  if [[ -z "${SUNUCU_IP:-}" ]]; then
    echo; echo "Bu sunucunun ağ portları:"; ip -br link | awk '$1 !~ /^(lo|docker|br-|veth)/ {print "  " $1, $2}'
    ask PORT "FortiGate'e giden kablonun takılı olduğu port (internet portu değil)" "" '^[a-z0-9]+$'
    sudo scripts/server-link.sh "$PORT"
  fi
  # The scripts for server and FortiGate use these two addresses on the cable.
  ask SUNUCU_IP "Sunucunun kablodaki adresi" 10.61.0.2 "$ip"; ask FORTIGATE_IP "FortiGate'in kablodaki adresi" 10.61.0.1 "$ip"
  put PORTAL_HOST "$PORTAL"; put GUEST_BIND "$SUNUCU_IP"; put GUEST_PORT 443; put GUEST_HTTP_PORT 80
  put RADIUS_BIND "$SUNUCU_IP"; put RADIUS_FORTIGATE "$FORTIGATE_IP"; put RADIUS_DISCONNECT "$FORTIGATE_IP"
  put COMPOSE_PROFILES radius
fi

# ---- Certificates. A guest's phone trusts public authorities only; the name need not lead to this server.
if [[ $mode != deneme ]]; then
  if [[ -n "${SERTIFIKA:-}" && $mode == yerel ]]; then
    openssl x509 -in "$SERTIFIKA" -noout -checkhost "$PORTAL" | grep -q 'does match' || stop "$SERTIFIKA, $PORTAL adına ait değil."
    [[ "$(openssl x509 -in "$SERTIFIKA" -noout -pubkey)" == "$(openssl pkey -in "${ANAHTAR:?ANAHTAR=dosya.key de verin}" -pubout)" ]] || stop "Sertifika ve anahtar birbirine ait değil."
    mkdir -p certs/portal; install -m 600 "$SERTIFIKA" certs/portal/tls.crt; install -m 600 "$ANAHTAR" certs/portal/tls.key
  else
    if [[ ! -s secrets/cloudflare_dns_token && -t 0 ]]; then
      echo; echo "Sertifikalar Let's Encrypt'ten DNS doğrulamasıyla alınır. Alan adınız Cloudflare DNS'indeyse yetkisi yalnızca"
      echo "Zone > DNS > Edit olan bir API belirteci yapıştırın. Yoksa boş bırakın; sertifika sonra da eklenebilir."
      read -rsp "Cloudflare DNS belirteci: " token; echo; [[ -z "$token" ]] || (umask 077; printf '%s' "$token" > secrets/cloudflare_dns_token)
    fi
    if [[ -s secrets/cloudflare_dns_token ]]; then
      say "Sertifikalar alınıyor (birkaç dakika sürebilir)"
      if [[ $mode == yerel ]]; then scripts/gateway-cert.sh "$PORTAL"; fi
      scripts/gateway-cert.sh "$GIRIS"; scripts/cert-renew.sh --install
    fi
  fi
  if [[ $mode == cloudflare ]]; then
    if [[ ! -s secrets/cloudflare_tunnel_token ]]; then
      [[ -t 0 ]] && { read -rsp "Cloudflare tünel belirteci (docs/cloudflare.md, 2. adım): " token; echo; } || token=
      [[ -n "$token" ]] || stop "Tünel belirteci gerekli. secrets/cloudflare_tunnel_token dosyasına yazıp betiği yeniden çalıştırın."
      printf '%s' "$token" > secrets/cloudflare_tunnel_token; chmod 644 secrets/cloudflare_tunnel_token # The directory is 0700.
    fi
    put COMPOSE_PROFILES tunnel
    sed -i -E '/^(PORTAL_HOST|GUEST_BIND|GUEST_PORT|GUEST_HTTP_PORT|RADIUS_FORTIGATE|RADIUS_DISCONNECT|RADIUS_BIND)=/d' .env # From a local installation.
  fi
fi

# ---- Start
say "Program derleniyor ve başlatılıyor (ilk seferde 5-10 dakika)"
docker compose "${profiles[@]}" up -d --build --wait --quiet-pull || { docker compose "${profiles[@]}" logs --tail 30; stop "Başlatılamadı, yukarıdaki kayda bakın."; }
code=$(curl -ks -m 10 -o /dev/null -w '%{http_code}' https://localhost:8096/health) || true
[[ "$code" == 200 ]] || stop "Portal yanıt vermiyor (kod $code): docker compose logs --tail 30 app"

missing=
if [[ $mode == cloudflare ]]; then
  echo "Tünel deneniyor: https://$PORTAL"
  for _ in $(seq 12); do code=$(curl -s -m 5 -o /dev/null -w '%{http_code}' "https://$PORTAL/health") || true; [[ "$code" == 200 ]] && break; sleep 5; done
  [[ "$code" == 200 ]] || missing="portal internetten açılmıyor (kod $code). Belirteci ve tüneldeki http://app:8080 adresini kontrol edin: docker compose logs --tail 20 cloudflared"
elif [[ $mode == yerel && ! -f certs/portal/tls.crt ]]; then missing="portal sertifikası yok, misafir sayfası açılmaz. docs/on-premise.md, 3. adım"; fi

say "$([[ -z "$missing" ]] && echo Kuruldu || echo "Program çalışıyor, ama kurulum bitmedi")"
[[ -z "$missing" ]] || echo "EKSİK          : $missing"
echo "Yönetim paneli : https://$([[ "$(current PANEL_BIND)" == 0.0.0.0 ]] && hostname -I | cut -d' ' -f1 || echo localhost):8096/admin   (kullanıcı adı boş; tarayıcı ilk girişte sertifika uyarısı verir)"
echo "Panel parolası : cat $PWD/secrets/admin_password"
case $mode in
  deneme) echo "Deneme girişi  : https://localhost:8097 (FortiGate taklidi). SMS gitmez, kod kayda yazılır: docker compose logs app | grep 'TEST SMS'" ;;
  yerel) echo "Sıradaki adım  : FortiGate ayarı, docs/on-premise.md, 4. adım. Denetim: scripts/status.sh" ;;
  cloudflare) echo "Sıradaki adım  : FortiGate ayarı, docs/cloudflare.md, 4. adım. Denetim: scripts/status.sh" ;;
esac
[[ -z "${KURULUM_YENIDEN:-}" ]] || echo "Not            : docker komutları için oturumu bir kez kapatıp açın."
