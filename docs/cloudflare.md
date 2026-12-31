# Cloudflare ile kurulum (Ubuntu Server + Cloudflare Tunnel)

Portal Ubuntu sunucusunda çalışır, misafirler ona Cloudflare üzerinden ulaşır. Sunucuda **hiçbir port açılmaz**, sabit IP gerekmez; sunucu ofiste, başka bir şubede veya kiralık olabilir. FortiGate girişi SAML ile onaylar, VPN gerekmez.

    Misafir → FortiGate → internet → Cloudflare → tünel → Ubuntu Server
                   ↑ imzalı onay, misafirin tarayıcısıyla ↵

İnternet kesilirse portal da kesilir. Kesintide de çalışması gerekiyorsa [yerel kurulumu](on-premise.md) seçin.

## 1. Gerekenler

- Ubuntu Server 24.04 veya 26.04; 2 çekirdek, 4 GB bellek, 60 GB disk
- DNS'i Cloudflare'da olan bir alan adı (ücretsiz plan yeter)
- İki ad: portal için `portal.example.com`, FortiGate giriş sayfası için `giris.example.com`
- FortiGate (betikler FortiOS 7.2 ve 7.4 içindir)

## 2. Cloudflare

**Tünel:** Zero Trust panelinde *Networks* altındaki tünel sayfasından yeni bir **Cloudflared** tüneli oluşturun.

1. Gösterilen kurulum komutunu çalıştırmayın; içindeki uzun belirteci (`eyJ…`) kopyalayın.
2. *Public hostname* ekleyin: ad `portal.example.com`, hizmet türü **HTTP**, adres **`app:8080`**.

`app`, Docker içindeki programın adıdır. 8080 kapısında yalnızca misafir portalı vardır, yönetim paneli internete çıkmaz. Bu ada Cloudflare Access veya "bot" sınaması koymayın; giriş penceresi açılmaz.

**DNS belirteci:** *My Profile > API Tokens > Edit zone DNS* şablonu, yalnızca bu alan adı. FortiGate giriş sayfasının Let's Encrypt sertifikası için kullanılır.

**DNS kaydı:** `giris.example.com` için A kaydı, FortiGate'in misafir ağındaki adresi (örneğin `10.60.0.1`), **DNS only** (gri bulut).

## 3. Sunucu

    sudo apt update && sudo apt install -y git
    git clone https://github.com/ugur4karakus/ukhotspot.git
    cd ukhotspot
    ./kurulum.sh cloudflare

Betik Docker'ı kurar, adları ve iki belirteci sorar, FortiGate sertifikasını alır, programı ve tüneli başlatır. Belirteçler `secrets/` klasöründe kalır.

Denetim: `https://portal.example.com/health` 200, `https://portal.example.com/admin` 404 vermeli.

## 4. FortiGate

Önce **yedek alın**. Misafir portunda adres ve DHCP sunucusu hazır olmalı. `internal1` misafir, `wan1` internet portudur:

    scripts/fortigate-config.sh giris.example.com internal1 wan1            # 7.2.11'de başına FORTIOS=7.2.11 yazın

CLI'a önce `secrets/fortigate/giris.example.com-sertifika.conf`, sonra `giris.example.com.conf` yapıştırılır. Dosyalar gizli anahtar içerir. Ayrıntılar, birden çok şube ve sorun giderme: [fortigate.md](fortigate.md).

Sertifika sunucuda kendiliğinden yenilenir, ama FortiGate'e 90 günde bir elle yüklenir.

## 5. Panel ve ilk giriş

Panel internete kapalıdır. Kurulumda ofis ağına açmadıysanız kendi bilgisayarınızdan:

    ssh -L 8096:localhost:8096 KULLANICI@SUNUCU       # sonra https://localhost:8096/admin

Panelden bir kullanıcı açın, mobil verisi kapalı bir telefonla misafir WiFi'a bağlanın. `scripts/status.sh` eksikleri yazar.

## Yerel kurulumdan farkı

| | Yerel | Cloudflare |
|---|---|---|
| İnternet kesilince portal | Çalışır | Çalışmaz |
| Sunucu nerede | FortiGate'e kabloyla bağlı | Her yerde |
| Girişi onaylayan | RADIUS | SAML |
| Veri miktarı, günlük kota | Var | Yok |
| Süre sınırı | Saniyesine kadar | Yedi gruptan biri (en az 30 dakika) |
| Panelden oturum kapatma | Hazır | FortiGate'te sınırlı API hesabı ister |
