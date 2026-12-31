# Trafik kaydı ve zaman damgası

FortiGate, misafirlerin biten her bağlantısını sunucuya TLS ile gönderir: kullanıcı, MAC, iç IP, hedef IP ve port, gerçek (NAT) IP ve port, süre, veri. Site adları ve içerik kaydedilmez. Gerçek 60E 31 Aralık 2026'da bağlandı (`syslogd`, kablo üzerinden 10.61.0.2); gerçek misafir kaydı henüz görülmedi. MikroTik, pfSense ve WatchGuard için henüz yok.

## Kurulum

1. Sunucunun FortiGate'ten ulaşılan adresi (sabit IP veya **DNS only** alan adı) ve **TCP 6514** yönlendirmesi gerekir. Cloudflare tüneli bu trafiği taşımaz.
2. Sertifika (RadSec ile ortaktır, yapıldıysa atlayın): `scripts/radsec-cert.sh server ADRES`
3. `.env` içinde `TRAFFIC_BIND` (kabloda `10.61.0.2`, internetten geliyorsa `0.0.0.0`) ve `TRAFFIC_INTERFACES=internal1` (misafir portları; başka porttan, örneğin ofisten gelen trafik yazılmaz), sonra `docker compose up -d app`
4. FortiGate başına: `scripts/fortigate-traffic.sh merkez internal1` → `secrets/fortigate/merkez-trafik.conf`, CLI'a yapıştırılır. FortiOS 7.2.11 CA'yı web API'nin `cmdb` yolundan kabul etmedi; *System > Certificates > Import > CA* ile yüklendi (`CA_Cert_1`). Syslog zaten kullanılıyorsa üçüncü değer olarak `syslogd2` yazın.
5. Misafir kuralında `logtraffic all` açık olmalı (`fortigate-config.sh` bunu yazar).

Panelde *Sistem > Sistem durumu* gönderen cihazları, *Kayıtlar (5651) > Trafik kaydı* sayfası kayıtları gösterir. Yalnızca bu sunucunun sertifikasını taşıyan cihaz gönderebilir; iptal: `scripts/radsec-cert.sh revoke AD`, en geç bir dakika içinde etkilidir.

## Dosyalar

`logs/trafik-GÜN.csv`; gün bitince `.csv.gz` ve `.muhur.txt` olur. Mühür, dosyanın ve bir önceki mührün SHA-256 özetini içerir. En az 730 gün saklanır. Bağlantı başına sıkıştırılmadan yaklaşık 170 bayt yer tutar. Diskte 1 GB'tan az yer kalırsa yazma durur ve panel uyarır. **Bu dosyalar veritabanı yedeğinde yoktur**, `logs/` klasörünü ayrıca kopyalayın.

## Zaman damgası

`.env` içinde `TSA_URL` (RFC 3161 adresi), gerekiyorsa `secrets/tsa_login` içinde `KULLANICI:PAROLA` (HTTP Basic), sonra `docker compose up -d app`. Kapatılan her gün için kuruma yalnızca dosyanın özeti gider, damga `.tsr` olarak saklanır. Kendine özgü giriş yöntemi kullanan kurumlar (KamuSM gibi) için ek geliştirme gerekebilir.

Doğrulama: `openssl ts -verify -data DOSYA -in DOSYA.tsr -CAfile KURUMUN_KOK_SERTIFIKASI`

Hangi kayıtların ve hangi damganın gerektiğini hukukçuya onaylatın.
