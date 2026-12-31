# MikroTik, pfSense ve WatchGuard

**Hiçbiri gerçek cihazda denenmedi.** Üreticilerin belgelerine (pfSense'te ayrıca kaynak koduna) göre yazıldı ve simülatörle sınandı. Önce yedek alın, ayrı bir misafir ağında deneyin.

| | Portala bağlantı | İnternet üzerinden, VPN'siz | Kayıt |
|---|---|---|---|
| FortiGate | SAML ([fortigate.md](fortigate.md)) | Evet | Giriş, çıkış, IP, MAC |
| WatchGuard | İmzalı bağlantı | Evet | Giriş ve MAC. IP gelmez, bitiş süre sınırından hesaplanır |
| MikroTik | RADIUS veya RadSec | Evet, RadSec ile (sunucuda TCP 2083 açılır) | Giriş, çıkış, IP, MAC, veri |
| pfSense | RADIUS | Hayır: aynı ağ veya VPN gerekir | Giriş, çıkış, IP, MAC, veri |

RADIUS portlarını (1812, 1813) internete açmayın. İnternet üzerinden yalnızca RadSec (TCP 2083) kullanılır.

## Ortak ayar

`.env` içinde `GATEWAY_ORIGINS`, virgülle ayrılır. Üçüncü alan markadır, yazılmazsa `fortigate`:

    https://giris-otel.example.com|Otel|mikrotik
    https://giris-okul.example.com:8003|Okul|pfsense
    http://10.0.3.1:4106|Kafe|watchguard

Adres, cihazın misafiri yönlendirdiği adresle (şema ve port dahil) birebir aynı olmalı. Sonra `docker compose up -d app`.

MikroTik ve pfSense için RADIUS: `.env` içinde `RADIUS_BIND` (sunucunun dinleyeceği adres) ve `RADIUS_CLIENT` (cihazın adresi veya ağı), sonra `docker compose --profile radius up -d radius`. Giriş adresinin sertifikası `scripts/gateway-cert.sh ADRES` ile alınır (`secrets/letsencrypt/live/ADRES/`).

## RadSec: VPN'siz RADIUS

RADIUS'u TLS ile şifreler. Yalnızca bu sunucunun verdiği sertifikayı taşıyan yönlendirici bağlanabilir. Cloudflare tüneli bu trafiği taşımaz; sunucuya doğrudan ulaşan bir adres ve modemde/güvenlik duvarında **TCP 2083** yönlendirmesi gerekir.

    scripts/radsec-cert.sh server SABIT_IP_VEYA_AD     # bir kez; birden çok adres yazılabilir
    scripts/radsec-cert.sh router otel                 # her yönlendirici için: secrets/radsec/otel/

`.env` içinde `RADSEC_BIND=0.0.0.0`, sonra:

    docker compose --profile radius up -d radius && docker compose --profile radius restart radius

- Alan adı kullanılıyorsa DNS kaydı **DNS only** (gri bulut) olmalı. Yönlendirici, yazdığınız adresi sertifikada arar; adres değişirse `server` adımı yinelenir.
- Klasördeki `.key` dosyası parola gibidir. Yönlendiriciye yükledikten sonra başka yerde bırakmayın.
- Cihaz çalınır veya müşteri ayrılırsa: `scripts/radsec-cert.sh revoke otel`, ardından RADIUS'u yeniden başlatın.
- `secrets/radsec-ca` kaybolursa bütün yönlendiricilere yeni sertifika gerekir; yedekleyin. Sertifikalar 5 yıl geçerlidir.

## MikroTik (RouterOS 7)

    scripts/connector-files.sh mikrotik giris-otel.example.com RADIUS_ADRESI HOTSPOT_PROFILI SERTIFIKA_ADI

RadSec kullanılıyorsa `RADIUS_ADRESI` yerine `radsec` yazın ve önce `secrets/radsec/AD/AD.rsc` içindeki komutları çalıştırın.

Dosyalar `secrets/connectors/` altındadır. Sertifikayı yükleyin, `login.html` dosyasını yönlendiricinin hotspot klasöründekinin yerine koyun, `.rsc` içindeki komutları çalıştırın. Komutlar profilin `login-by` değerini yalnızca `https` yapar; profili kullanan başka bir giriş yöntemi varsa önce bakın.

## pfSense

    scripts/connector-files.sh pfsense

1. **System > User Manager > Authentication Servers:** RADIUS, sunucunun adresi, `secrets/radius_secret`, kimlik doğrulama ve kayıt (1812, 1813).
2. **Services > Captive Portal**, misafir arayüzünde bir bölge. Bölge adı: harf, rakam, alt çizgi.
3. HTTPS girişini açın; sunucu adı ve sertifika giriş adresininki olsun. Port, bölge numarasına göre değişir (8001 + bölge numarası).
4. RADIUS sunucusunu giriş ve kayıt için seçin, güncellemeyi **Interim** yapın, **RADIUS Session-Timeout** kullanımını açın. Açılmazsa süre sınırı uygulanmaz.
5. Özel giriş sayfası `pfsense-portal.html`, hata sayfası `pfsense-error.html`.
6. **Allowed Hostnames:** `portal.example.com`.

## WatchGuard (Fireware)

Hotspot türü **External Guest Authentication**:

- Authentication URL: `https://portal.example.com/watchguard`
- Authentication Failure URL: `https://portal.example.com/watchguard/hata`
- Shared Secret: `secrets/watchguard_secret` (bütün Firebox'lar için aynı)

Girişten önce misafirlerin DNS'e ve portala (HTTPS) ulaşmasına izin veren bir kural gerekir. Süreyi portal bildirir; boşta kalma süresi Firebox'ın kendi ayarıdır. Firebox istek kaydını 5 dakika tutar, misafir daha uzun oyalanırsa WiFi'ı kapatıp açması gerekir. Firebox çıkışları bildirmediği için panel, erken ayrılan misafiri süre dolana kadar çevrimiçi gösterir.
