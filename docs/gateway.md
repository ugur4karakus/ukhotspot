# Test ağ geçidi (FortiGate olmadan gerçek telefonla deneme)

Sunucunun boş bir ağ portuna takılan AP'yi misafir ağına çevirir. **Yalnızca deneme içindir**, FortiGate ayarını sınamaz. FortiGate gibi davranır: giriş yapmayanı portala yollar, RADIUS ile doğrular, süre dolunca keser.

Port, kendi ağ alanı olan bir konteynere taşınır. Sunucunun ağ ayarları ve güvenlik duvarı değişmez. Misafirler iç ağlara, sunucuya ve `GATEWAY_BLOCKED_NETS` içindeki ağlara ulaşamaz.

`.env`:

    GUEST_IF=eno2                                    # AP'nin takılı olduğu port
    GATEWAY_LOGIN_HOST=giris-test.example.com    # GATEWAY_ORIGINS içinde de https://...:1003 olarak bulunmalı
    GATEWAY_BLOCKED_NETS=192.168.1.0/24             # misafirin ulaşmaması gereken diğer ağlar (boşlukla ayrılır)

Sonra:

    docker compose --profile gateway up -d --build gateway
    sudo scripts/gateway-attach.sh                   # portları ve kabloları gösterir
    sudo scripts/gateway-attach.sh eno2              # portu verir

- **AP:** access point (bridge) modu, DHCP kapalı. Misafirler 10.50.0.50-200 arası IP alır.
- **Sertifika:** `scripts/gateway-cert.sh giris-test.example.com`, çalışan ağ geçidi yeni sertifikayı on saniye içinde kendisi alır. Yoksa telefon güvenlik uyarısı gösterir, iPhone'un giriş penceresi sayfayı hiç açmayabilir. Bu ad için DNS kaydı gerekmez, ağ geçidi kendisi yanıtlar.
- **Kapatma:** `docker compose --profile gateway stop gateway gateway-port`. Port kendiliğinden sunucuya döner.
- Portu küçük `gateway-port` konteyneri tutar; ağ geçidi yeniden başlayınca port kopmaz. Sunucu yeniden başlarsa `gateway-attach.sh` yeniden çalıştırılır; o zamana kadar misafir ağı kapalı kalır.
- Portal Cloudflare IP'lerindedir; aynı IP'leri paylaşan başka siteler girişten önce açılabilir. MAC adresi taklit edilebilir. Bunlar captive portal'ların genel sınırlarıdır.

Başka markalar: [diger-markalar.md](diger-markalar.md)
