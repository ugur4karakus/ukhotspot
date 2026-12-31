# UKHotspot

FortiGate için kendi sunucunuzda çalışan misafir WiFi portalı. Misafir SMS kodu, kullanıcı adı veya biletle girer; siz panelden yönetirsiniz. Ubuntu Server üzerine tek betikle kurulur.

![Misafir giriş sayfası](docs/img/giris-bilgisayar.png)

![Telefonda giriş: SMS, kod, kullanıcı adı, koyu görünüm](docs/img/giris-telefon.png)

## Neler var

- **Giriş:** SMS kodu, kullanıcı adı, bilet; istenirse işletme onayı. Türkçe, İngilizce, Almanca, Rusça, Arapça
- **Görünüm:** beş tema, kendi logonuz, renginiz ve karşılama yazınız; panelde canlı önizleme; WiFi afişi (QR)
- **Yönetim:** bağlı misafirler, oturum kapatma, süre, hız ve günlük kota, kara ve beyaz liste, şubeler, üç yetki düzeyi, raporlar
- **Kayıt:** günlük bağlantı dosyaları ve FortiGate trafik kaydı, SHA-256 özet zinciri, RFC 3161 zaman damgası, en az 730 gün saklama
- **SMS:** Netgsm, İleti Merkezi, Verimor veya bir Android telefon

![Yönetim paneli](docs/img/panel.png)

## Kurulum

Ubuntu Server 24.04 veya 26.04, 2 çekirdek, 4 GB bellek. Betik Docker'ı da kurar.

    sudo apt update && sudo apt install -y git
    git clone https://github.com/ugur4karakus/ukhotspot.git
    cd ukhotspot

| Yol | Ne zaman | Komut | Adım adım |
|---|---|---|---|
| **Deneme** | Donanımsız bakmak için; FortiGate taklidi içerir | `./kurulum.sh deneme` | aşağıda |
| **Yerel** | Sunucu FortiGate'in yanında; internet kesilse de portal çalışsın | `./kurulum.sh yerel` | [docs/on-premise.md](docs/on-premise.md) |
| **Cloudflare** | Sunucu başka yerde veya sabit IP yok | `./kurulum.sh cloudflare` | [docs/cloudflare.md](docs/cloudflare.md) |

**Deneme:** kurulumdan sonra `https://localhost:8097` misafirin göreceği akışı, `https://localhost:8096/admin` paneli açar. Parola `secrets/admin_password` dosyasındadır, kullanıcı adı boş bırakılır. SMS gitmez, kod kayda yazılır: `docker compose logs app | grep "TEST SMS"`. Sunucuya uzaktan bakıyorsanız: `ssh -L 8096:localhost:8096 -L 8097:localhost:8097 SUNUCU`.

## Günlük kullanım

    scripts/status.sh                         # eksikleri ve ne yapılacağını yazar, hiçbir şeyi değiştirmez
    git pull && docker compose up -d --build  # güncelleme (yerel ve Cloudflare kurulumu)
    tests/run.sh                              # ayrı bir kopyada uçtan uca test

**Yedek:** veritabanı her gün `backups/` klasörüne yazılır. NAS veya USB diski bağlayıp bir kez `scripts/backup-copy.sh /mnt/KLASÖR` çalıştırırsanız yedekler ve kayıt dosyaları saatte bir oraya da kopyalanır. Kopyalar kişisel veri içerir, şifreli değildir. `secrets/` ve `certs/` için `scripts/move.sh pack DOSYA` şifreli paket yapar.

**Yedekten dönme** (o tarihten sonraki kayıtları siler):

    docker compose stop app radius
    docker compose exec -T db pg_restore --clean --if-exists --single-transaction -U hotspot_owner -d hotspot < backups/DOSYA.dump
    docker compose up -d

## Belgeler

- [FortiGate ayarları](docs/fortigate.md), Chrome uyarısı, birden çok şube
- [MikroTik, pfSense, WatchGuard](docs/diger-markalar.md)
- [Trafik kaydı ve zaman damgası](docs/trafik-kaydi.md)
- [Başka sunucuya taşıma](docs/bulut.md)
- [FortiGate olmadan gerçek telefonla deneme](docs/gateway.md)

## Ne kadar denendi

- FortiGate 60E (FortiOS 7.2.11) ile gerçek telefon ve Windows girişi, SAML ve RADIUS yollarının ikisinde de yapıldı.
- Süre sonunda kapanma ve günlük kota yalnızca FortiGate taklidiyle sınandı. SMS sağlayıcıları gerçek hesapla doğrulanmadı.
- MikroTik, pfSense ve WatchGuard gerçek cihazda denenmedi.

## Hukuk

5651 ve KVKK yükümlülükleri işletmenindir. Hazır koşullar ve aydınlatma metni **taslaktır**; yayına almadan önce hukukçunuza onaylatın. Özet zinciri resmî zaman damgası yerine geçmez.
