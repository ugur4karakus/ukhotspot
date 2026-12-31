#!/usr/bin/env bash
# Keeps a second copy of the backups and log files in FOLDER: a mounted NAS share or a USB disk. Usage: scripts/backup-copy.sh FOLDER | off
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $# == 1 ]] || { sed -n 2p "$0" >&2; exit 2; }
if [[ $1 == off ]]; then sed -i '/^BACKUP_COPY=/d' .env; docker compose up -d --no-deps backup; echo "İkinci kopya kapatıldı; kopyalanmış dosyalara dokunulmadı."; exit; fi
to=$(realpath -e "$1") || { echo "Klasör yok: $1" >&2; exit 1; }
[[ "$to" =~ ^/[A-Za-z0-9._/-]+$ ]] || { echo "Klasör yolunda boşluk veya özel karakter olmasın: $to" >&2; exit 1; }
[[ -d "$to" ]] || { echo "Klasör değil: $to" >&2; exit 1; }
if [[ "$(stat -c %d "$to")" == "$(stat -c %d backups)" ]]; then echo "$to bu sunucunun kendi diskinde. Disk bozulursa kopya da gider; önce NAS'ı veya USB diski bağlayın." >&2; exit 1; fi
date -u +%FT%TZ > "$to/.hotspot-yedek" || { echo "$to yazılamıyor. Paylaşımı uid=$(id -u) ile bağlayın." >&2; exit 1; }
sed -i '/^BACKUP_COPY=/d' .env; echo "BACKUP_COPY=$to" >> .env
docker compose up -d --no-deps backup; docker compose exec -T backup sh /backup.sh once
ls "$to/veritabani" | tail -1 | grep . && echo "Tamam. Kopyalar: $to" || { echo "Kopya oluşmadı: docker compose logs --tail 20 backup" >&2; exit 1; }
