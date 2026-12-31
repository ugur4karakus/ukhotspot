# FortiGate ayarı (bulut modu, VPN yok)

**60E (FortiOS 7.2.11) üzerine 28 Aralık 2026'da kuruldu.** 7.2.11'de betik `FORTIOS=7.2.11` ile çalıştırılır (`require-signed-resp-and-asrt` o sürümde yok). WAN portu özel adres kullanmayan bir ofis ağındaysa ağ beşinci değer olarak verilir, misafirler oraya erişemez. Önce yedek alın.

## Nasıl çalışır

1. Misafir WiFi'a bağlanır, FortiGate giriş sayfası için onu `https://portal.example.com` adresine yollar (SAML).
2. Misafir SMS koduyla veya kullanıcı adıyla girer.
3. Portal imzalı bir yanıt verir. Yanıtı misafirin tarayıcısı FortiGate'e taşır, FortiGate interneti açar.
4. FortiGate giriş, çıkış ve DHCP olaylarını HTTPS ile portala bildirir.

FortiGate yalnızca dışarıya HTTPS açar. Sunucuda açık port, VPN veya RADIUS gerekmez.

## Gerekenler

- **FortiGate giriş adresi için sertifika**, örneğin `giris.example.com`. DNS kaydı FortiGate'in misafir ağındaki IP'sini göstermeli ve Cloudflare'da **DNS only** (gri bulut) olmalı. Sertifika (Let's Encrypt, DNS doğrulaması) `scripts/gateway-cert.sh giris.example.com` ile alınır; `secrets/cloudflare_dns_token` dosyasında yalnızca bu alan adına DNS düzenleme yetkisi olan bir Cloudflare belirteci ister. Sertifika olmazsa misafir güvenlik uyarısı görür.
- FortiGate'in saati doğru olmalı (NTP). Yanıt 5 dakika geçerlidir.

Sunucuda `.env`: `GATEWAY_ORIGINS=https://giris.example.com:1003`, sonra `docker compose up -d`.

## Kurulum

Komutları sunucudaki betik hazırlar (sertifika ve olay anahtarı içinde gelir):

    scripts/fortigate-config.sh giris.example.com MISAFIR_ARAYUZU wan   # 40F: misafir portu lan3, internet portu wan

Çıktı `secrets/fortigate/giris.example.com.conf` dosyasıdır; gizli tutun. Sıra: önce `gateway-cert.sh`, sonra bu betik (sertifika adını kendisi bulur). CLI'a da önce `giris.example.com-sertifika.conf`, sonra bu dosya yapıştırılır.

Sertifika 90 günden kısa sürelidir. Sunucuda kendiliğinden yenilenir (`cert-renew.sh`), ama FortiGate'e elle yüklenir: CLI'a `-sertifika.conf`, ardından `-sertifika-degistir.conf` yapıştırılır. Komut adları FortiOS **7.2.14 ve 7.4.14** CLI belgeleriyle karşılaştırıldı, cihazda denenmedi.

- **Değişen genel ayarlar:** `auth-cert`, `auth-secure-http`, `auth-type http` (girişten önce açılan HTTPS sitelerinde araya girip sertifika uyarısı vermesin diye), `auth-timeout-type hard-timeout` ve `portal-addr` bütün güvenlik duvarı kullanıcılarını etkiler. SSL VPN veya başka bir captive portal varsa önce mevcut değerlere bakın.
- **Süreler:** portal, kalan süreye göre `misafir-30` ile `misafir-1440` arasındaki yedi gruptan birini bildirir; süreyi FortiGate'teki `authtimeout` uygular. En kısa süre 30 dakikadır. Hız sınırı ve giriş sonrası site paneldeki genel kurallardan betiğe yazılır; panelde değişirse betik yeniden çalıştırılır.
- **SSID düzeyinde captive portal** (tünel modlu FortiAP) kullanılıyorsa: 7.2.14'te VAP'ta `set security captive-portal`; 7.4.14'te ayrı ayar olarak `set captive-portal enable`. Betik arayüz düzeyini kullanır, bu her marka erişim noktasıyla çalışır.
- **Kurallar:** Yeni kurallar listenin sonuna eklenir. Üstte misafir arayüzünü kapsayan bir kural varsa sırayı düzeltin. Harici DNS kullanılıyorsa onun için de `captive-portal-exempt` açık bir kural gerekir. Portal adresi Cloudflare IP'lerine çözülür; bu kural aynı IP'leri paylaşan başka siteleri de girişten önce açabilir.
- **Olaylar:** 43039 giriş, 43040 çıkış, 26001 DHCP. Gelmezse giriş yine çalışır, ama kayıtta iç IP ve MAC boş kalır, bitiş zamanı süre sınırından hesaplanır (`Assumed-Timeout`).

## Chrome "güvenli bağlantıyı desteklemiyor" uyarısı

Chrome 154'ten beri HTTP adreslerinde varsayılan olarak sorar. Windows, girişten önce tarayıcıda `http://www.msftconnecttest.com/redirect` adresini açar; Chrome bunu HTTPS'e çevirir, girişten önce HTTPS kapalı olduğu için uyarı çıkar. Uyarı portalın sertifikasıyla ilgili değildir ve o sekmede sunucudan kaldırılamaz (sahte sertifika gerekir).

- **Uyarısız yol:** misafir `https://portal.example.com` adresini açar (QR kod, afiş) ve "İnternete bağlan" düğmesine basar. Düğme `http://192.0.2.1/` adresine gider; FortiGate bunu her HTTP isteği gibi girişe yönlendirir. Chrome, internete açık olmayan adreslerde uyarı göstermez. Windows'un açtığı adres, düğme ve izin listesi 29 Aralık 2026'da güncel Chrome 159'da (Linux, taklit ağ) varsayılan ayarlarla denendi; gerçek FortiGate ve Windows 11'de düğme henüz denenmedi.
- **Şirketin yönettiği bilgisayarlar:** Chrome politikası `HttpAllowlist` içine `www.msftconnecttest.com` eklenir. Hazır dosya: `docs/windows/chrome-wifi-uyarisi.reg` (yönetici olarak açılır; geri alma dosyası yanında).
- **Denendi, işe yaramadı (29 Aralık 2026):** DHCP seçeneği 114 (yalnızca `MSFT 5.0`) 60E'ye eklendi; bağlanan Windows bilgisayar portalın adresini sormadı, uyarı aynı kaldı. FortiGate'in seçeneği gerçekten gönderip göndermediği doğrulanamadı. Ayar geri alındı.
- NCSI adreslerini girişten önce serbest bırakmayın: Windows internet var sanır, giriş sayfasını açmaz. Chrome 159 ile taklit ağda denendi: elle yazılan sitede ERR_TIMED_OUT çıkıyor, giriş ekranı kendiliğinden gelmiyor.

- **Edge uyarmaz:** Edge 159 (Linux, taklit ağ, varsayılan ayarlar) Windows'un açtığı adresten uyarısız giriş sayfasına geçti (29 Aralık 2026). Gerçek Windows'ta denenmedi.
- **DNS veya 443 ile çözülmez (29 Aralık 2026):** Chrome istisnayı adresin adına bakarak verir, çözüldüğü IP'ye bakmaz (Chromium kaynak kodu). Microsoft'un adresi HTTPS'te kendi adına ait olmayan bir sertifika sunuyor; 443'ü girişten önce açmak da uyarıyı kaldırmaz.

## Birden çok FortiGate

Her cihazın kendi giriş adresi olur. `.env`:

    GATEWAY_ORIGINS=https://giris.example.com:1003|Merkez,https://giris2.example.com:1003|Şube

Ardından `docker compose up -d` ve her adres için betik bir kez çalıştırılır. Panel ve günlük kayıtlar şube adını gösterir.

Sorun giderme: `diagnose debug application samld -1` ve `diagnose debug enable`.

## Kayıtlar

Bu modda aktarılan veri miktarı gelmez. Ziyaret edilen adreslerin trafik ve NAT kaydı ayrıca kurulur: [trafik-kaydi.md](trafik-kaydi.md). Günlük dosyaların özet zinciri resmî zaman damgası değildir. 5651 ve KVKK gerekleri için hukukçu onayı alın.

## Yerel ağ seçeneği: harici portal ve RADIUS

> Durum (29 Aralık 2026): 60E (7.2.11) bu yola geçirildi. Gerçek cihazda doğrulananlar: giriş (telefon ve Windows), MAC, IP, 10 dakikalık veri kaydı ve panelden oturum kapatma (2-3 saniye). Kota ve süre sonunda kapanma yalnızca taklit FortiGate ile denendi.

FortiGate bu sunucuyla aynı ağdaysa kullanılabilir. Akış:

1. FortiGate misafiri `https://portal.example.com/?login&post=…/fgtauth&magic=…&usermac=…&userip=…` adresine yollar.
2. Misafir portalda doğrulanır (SMS, hesap, bilet, onay). Portal iki dakika geçerli, tek kullanımlık bir ad ve parola üretir.
3. Tarayıcı bunları `magic` ile birlikte HTTPS üzerinden FortiGate'e (`https://giris…:1003/fgtauth`) gönderir.
4. FortiGate RADIUS ile sorar; yanıttaki `Session-Timeout` kalan süredir. İnternet açılır.

| | SAML | Harici portal ve RADIUS |
|---|---|---|
| Sunucu nerede | Her yerde | FortiGate ile aynı ağda |
| MAC adresi | Olay bildirimiyle, sonradan | Girişten önce; kara liste baştan engeller |
| Süre | Yedi gruptan biri | Saniyesine kadar |
| Veri miktarı, günlük kota | Yok | 10 dakikada bir; kota dolunca oturum kapatılır (en çok 10 dakikalık aşım) |
| Panelden oturum kapatma | API hesabı gerekir | RADIUS Disconnect ile, hesap gerekmez |

Hız sınırı iki yolda da FortiGate'teki `misafir-hiz` ile uygulanır. Chrome uyarısı iki yolda da aynıdır: FortiGate yönlendirmeden önce çıkar.

Sunucuda `.env`, sonra `docker compose --profile radius up -d --build`:

    RADIUS_BIND=192.168.1.10         # bu sunucunun FortiGate'e bakan adresi
    RADIUS_FORTIGATE=192.168.1.2    # yalnızca bu cihaz sorabilir
    RADIUS_DISCONNECT=192.168.1.2   # oturum kapatma ve kota, UDP 3799

FortiGate'te önce yedek alın, SAML kurulumu dursun, sonra:

    scripts/fortigate-radius-config.sh giris.example.com internal1 4 192.168.1.10   # 4: misafir-internet kuralının numarası

Betik iki dosya yazar: `…-radius.conf` ve `…-radius-geri-al.conf`. SAML'e dönmek için geri alma dosyası yapıştırılır: `security-external-web` silinir, arayüze SAML grupları geri konur.

**Arayüzdeki `security-groups` içinde yalnızca `misafir-radius` olmalı.** SAML grupları da kalırsa 7.2.11 harici portal yerine kendi giriş formunu gösterir (29 Aralık 2026'da 60E'de görüldü). Kuraldaki (`misafir-internet`) gruplar kalabilir; açık SAML oturumları sürer.

Cihazda bakılacaklar: giriş, MAC ve IP'nin panelde görünmesi, 10 dakika sonra veri miktarı, panelden kapatma, süre sonunda kapanma. Sorun giderme: `diagnose debug application fnbamd -1`, oturum kapatma için `diagnose debug application radius-das 255`. 1812, 1813 ve 3799'u internete açmayın.
