# Yerel kurulum (Ubuntu Server + FortiGate)

Portal, panel, RADIUS ve kayıtlar tek bir Ubuntu sunucusunda çalışır. Misafir trafiği hiçbir dış hizmetten geçmez; internet kesilse de portal, hesap ve bilet girişi, panel ve kayıtlar çalışır (SMS internet ister).

    Misafir telefon/PC
        | WiFi (erişim noktası)
    misafir portu  10.60.0.1/24   FortiGate   wan --- internet
        |  yerel DNS: wifi.example.com  → 10.61.0.2
        |             giris.example.com → 10.60.0.1
    sunucu portu   10.61.0.1/24
        | doğrudan kablo
    ikinci ağ kartı 10.61.0.2/24  Ubuntu Server   birinci ağ kartı --- ofis ağı (panel, güncelleme)

## 1. Gerekenler

- Ubuntu Server 24.04 veya 26.04; 2 çekirdek, 4 GB bellek, 60 GB disk, **iki ağ kartı**
- FortiGate (7.2.11 sürümlü 60E üzerinde denendi), biri misafir WiFi'ı, biri sunucu kablosu için iki boş port
- Bir alan adı. İki ad kullanılır: portal için `wifi.example.com`, FortiGate giriş sayfası için `giris.example.com`. Bu adlar genel DNS'te bir yeri göstermek zorunda değildir.
- Köprü (bridge) modunda bir erişim noktası; DHCP'yi FortiGate dağıtır

## 2. Sunucu

    sudo apt update && sudo apt install -y git
    git clone https://github.com/ugur4karakus/ukhotspot.git
    cd ukhotspot
    ./kurulum.sh yerel

Betik Docker'ı kurar, adları ve FortiGate kablosunun takılı olduğu portu sorar, o porta `10.61.0.2` adresini verir (`scripts/server-link.sh`), parolaları üretir ve programı başlatır. İnternet bağlantısı olan porta dokunmaz.

## 3. Sertifika

Misafirin telefonu yalnızca genel bir otoritenin sertifikasına güvenir; kendi ürettiğiniz sertifika uyarı verir.

**Alan adı Cloudflare DNS'indeyse:** betik sorduğunda DNS belirtecini yapıştırın (My Profile > API Tokens > *Edit zone DNS*, yalnızca bu alan adı). Sertifikalar Let's Encrypt'ten alınır, portalınki kendiliğinden yenilenir. Cloudflare yalnızca bu doğrulamada kullanılır, misafir trafiği oradan geçmez.

**Kendi sertifikanız varsa:** tam zinciri ve anahtarını verin:

    SERTIFIKA=wifi-tamzincir.crt ANAHTAR=wifi.key ./kurulum.sh yerel

`giris.example.com` sertifikasını da FortiGate'e yükleyin (*System > Certificates*) ve adını 4. adımda yazın.

## 4. FortiGate

Önce **yedek alın**. Misafir portunda `10.60.0.1/24` adresi ve DHCP sunucusu hazır olmalı, DNS olarak FortiGate'in kendisi verilmeli. Aşağıda `internal1` misafir, `internal3` sunucu, `wan1` internet portudur:

    scripts/fortigate-onpremise-config.sh giris.example.com internal1 internal3 wifi.example.com -
    scripts/fortigate-config.sh giris.example.com internal1 wan1            # 7.2.11'de başına FORTIOS=7.2.11 yazın
    scripts/fortigate-radius-config.sh giris.example.com internal1 KURAL_NO 10.61.0.2

Betikler FortiGate'e bağlanmaz, `secrets/fortigate/` altına komut dosyaları yazar. CLI'a şu sırayla yapıştırın:

1. `…-yerel-hazirlik.conf`: sunucu portu, portala izin veren kural, yerel DNS adı. Port bir "virtual switch" üyesi değilse ilk bölümün hatası önemsizdir. Kural numarası 20 doluysa betiğe altıncı değer olarak boş bir numara verin.
2. `…-sertifika.conf`: giriş sayfasının sertifikası (sertifikayı betik aldıysa)
3. `giris.example.com.conf`: misafir kuralları ve genel ayarlar
4. `…-radius.conf`: RADIUS ve harici portal. `KURAL_NO`, 3. dosyadan sonra oluşan `misafir-internet` kuralının numarasıdır (*Policy & Objects*).

Dosyalar parola içerir, işiniz bitince paylaşmayın. Geri dönüş: `…-radius-geri-al.conf` ve aldığınız yedek. Ayarların anlamı: [fortigate.md](fortigate.md).

**Misafir portundaki `security-groups` içinde yalnızca `misafir-radius` olmalı.** Başka grup kalırsa FortiGate portal yerine kendi formunu gösterir.

## 5. Denetim ve ilk giriş

    scripts/status.sh

Eksikleri ve ne yapılacağını yazar, hiçbir şeyi değiştirmez. Sonra panelde *Hesap ve bilet* sayfasından bir kullanıcı açın, **mobil verisi kapalı** bir telefonu misafir WiFi'a bağlayın. Bilgisayarla deniyorsanız ofis kablosunu çıkarın, VPN'i kapatın.

SMS: panelde *Ayarlar > SMS* sayfasından sağlayıcı seçilir. Seçilmemişse kod gönderilmez, kayda yazılır.

## 6. Güvenlik

- FortiGate'te misafir ağından sunucunun ofis adresine ve 8096'ya (panel) izin veren kural yazmayın. Misafire açılan kapı yalnızca `10.61.0.2:443`'tür ve panel orada yoktur.
- Docker'ın açtığı kapılar `ufw` kurallarını atlar. Erişimi `.env` içindeki `PANEL_BIND`, `GUEST_BIND`, `RADIUS_BIND` adresleri belirler.
- 1812, 1813 ve 3799'u internete açmayın.
- `secrets/admin_password` ilk parolayı içerir. Dosyayı değiştirip `docker compose restart app` çalıştırın; en az 12 karakter.
- Yedekler `backups/` klasöründe, aynı disktedir. İkinci yer: `scripts/backup-copy.sh /mnt/KLASÖR`.

## 7. Bilinen sınır: Windows ve Chrome

Chrome 154'ten beri Windows'un ilk açtığı HTTP adresinde "güvenli bağlantıyı desteklemiyor" uyarısı çıkabilir. Uyarı portaldan önce gelir ve sunucudan kaldırılamaz; "Siteye devam et" ile portal açılır. Ayrıntı: [fortigate.md](fortigate.md).
