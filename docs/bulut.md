# Kiralık sunucuya (buluta) taşıma

Müşteride sunucu gerekmez; bütün cihazlar merkeze internetten bağlanır. Merkez ofisteki sunucu veya kiralık bir sunucu olabilir, program aynıdır.

**Sunucu:** Türkiye'de, sabit IP'li, Ubuntu 24.04, en az 2 çekirdek, 4 GB bellek, 60 GB disk; Docker ve Compose kurulu.

| Port | Ne | Kime açık |
|---|---|---|
| (tünel) | Misafir portalı | Herkese, Cloudflare üzerinden. Port açılmaz |
| TCP 2083 | RadSec (MikroTik) | İnternete; yalnızca sertifikalı cihaz |
| TCP 6514 | Trafik kaydı (FortiGate) | İnternete; yalnızca sertifikalı cihaz |
| TCP 8096 | Panel | **İnternete açılmaz.** Tailscale veya `ssh -L 8096:localhost:8096` |
| UDP 1812, 1813 | RADIUS | **İnternete açılmaz** |

## Deneme (ofis çalışmaya devam eder)

    scripts/move.sh pack ~/hotspot-tasima.enc          # ofiste; parola sorar
    # iki dosyayı (.enc ve .enc.sha256) ve scripts/move.sh dosyasını yeni sunucuya kopyalayın
    bash move.sh unpack hotspot-tasima.enc hotspot     # yeni sunucuda
    cd hotspot && nano .env                            # PANEL_BIND=127.0.0.1, GUEST_IF satırını silin
    scripts/move.sh start

Tünel başlatılmaz: aynı belirteç iki sunucuda çalışırsa misafirler rastgele birine gider. Deneme için Cloudflare'da ikinci bir tünel ve ad (örneğin `portal-deneme`) açıp belirteci `secrets/cloudflare_tunnel_token` dosyasına, adresi `PUBLIC_URL` satırına yazın; `docker compose --profile tunnel up -d`.

## Kesin geçiş

1. Yeni sunucudaki denemeyi silin (`docker compose --profile radius --profile tunnel down -v`).
2. Ofiste `docker compose --profile radius --profile tunnel stop app radius cloudflared`: bu andan sonra kayıt oluşmaz.
3. `pack`, `unpack`, `start` adımlarını yineleyin, asıl belirteçle tüneli başlatın.
4. RadSec ve trafik kaydı kullanan cihazlarda adres değişir. Baştan **DNS only bir alan adı** kullanılırsa yalnızca DNS kaydı değişir.

Paket bütün parolaları ve kişisel verileri içerir; işi bitince silin.
