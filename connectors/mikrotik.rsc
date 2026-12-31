# Önce: ayrı bir misafir ağında çalışan hotspot (/ip/hotspot/setup), yüklenmiş sertifika "@CERT@", hotspot klasörüne kopyalanmış login.html
/radius/add service=hotspot address=@RADIUS@ secret="@SECRET@" timeout=3s comment="misafir portali"
/ip/hotspot/profile/set [find name="@PROFILE@"] dns-name=@HOST@ ssl-certificate="@CERT@" login-by=https use-radius=yes radius-accounting=yes radius-interim-update=received
/ip/hotspot/walled-garden/add dst-host=@PORTALHOST@ comment="misafir portali"
