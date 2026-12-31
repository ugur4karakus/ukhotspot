#!/usr/bin/env bash
# Own certificate authority for RADIUS over TLS. The CA key stays in secrets/radsec-ca.
# Usage: scripts/radsec-cert.sh server ADDRESS [ADDRESS...]   names or IPs under which routers reach this server
#        scripts/radsec-cert.sh router NAME                   certificate and MikroTik commands for one router
#        scripts/radsec-cert.sh revoke NAME                   the router can no longer connect
# After "server" and "revoke": docker compose --profile radius up -d radius && docker compose --profile radius restart radius
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
ca=secrets/radsec-ca; pub=certs/radsec; action="${1:-}"
usage() { sed -n 3,6p "$0" >&2; exit 1; }
[[ $# -ge 2 ]] || usage
for value in "${@:2}"; do [[ "$value" =~ ^[A-Za-z0-9][A-Za-z0-9.-]{0,62}$ ]] || { echo "Invalid value: $value" >&2; exit 1; }; done
if [[ ! -f $ca/ca.key ]]; then
  [[ "$action" == server ]] || { echo "Run first: scripts/radsec-cert.sh server ADDRESS" >&2; exit 1; }
  mkdir -p $ca; : > $ca/index.txt; echo 1000 > $ca/serial; echo 1000 > $ca/crlnumber
  cat > $ca/ca.cnf <<EOF
[ca]
default_ca = own
[own]
database = $ca/index.txt
serial = $ca/serial
crlnumber = $ca/crlnumber
new_certs_dir = $ca
certificate = $ca/ca.crt
private_key = $ca/ca.key
default_md = sha256
default_days = 1825
default_crl_days = 3650
unique_subject = no
policy = any
[any]
commonName = supplied
EOF
  openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=Hotspot RadSec CA" -addext "keyUsage=critical,keyCertSign,cRLSign" -keyout $ca/ca.key -out $ca/ca.crt 2>/dev/null
fi
# RSA, because every RouterOS 7 accepts it.
issue() { # common name, extensions, key file, certificate file
  openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$1" -keyout "$3" -out $ca/request.pem 2>/dev/null
  printf '%b' "basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\n$2\n" > $ca/ext.cnf
  openssl ca -batch -notext -config $ca/ca.cnf -extfile $ca/ext.cnf -in $ca/request.pem -out "$4" 2>/dev/null
  rm $ca/request.pem $ca/ext.cnf
}
publish_crl() {
  openssl ca -gencrl -config $ca/ca.cnf -out $ca/crl.pem 2>/dev/null
  mkdir -p $pub; cat $ca/ca.crt $ca/crl.pem > $pub/ca-and-crl.pem; chmod 755 $pub; chmod 644 $pub/* # certs/ itself is 0700.
}
case "$action" in
  server)
    names=""; for a in "${@:2}"; do [[ "$a" =~ ^[0-9.]+$ ]] && names+=",IP:$a" || names+=",DNS:$a"; done
    mkdir -p $pub; issue "$2" "extendedKeyUsage=serverAuth\nsubjectAltName=${names#,}" $pub/server.key $pub/server.crt
    printf '%s' "$2" > $ca/address; publish_crl
    openssl x509 -in $pub/server.crt -noout -ext subjectAltName -enddate ;;
  router)
    [[ $# -eq 2 ]] || usage
    out=secrets/radsec/$2; [[ ! -e "$out" ]] || { echo "$out exists. Revoke the router first or choose another name." >&2; exit 1; }
    mkdir -p "$out"; issue "$2" "extendedKeyUsage=clientAuth" "$out/$2.key" "$out/$2.crt"; cp $ca/ca.crt "$out/hotspot-ca.crt"
    cat > "$out/$2.rsc" <<EOF
# Önce bu klasördeki üç sertifika dosyasını yönlendiricinin Files bölümüne yükleyin.
/certificate/import file-name=hotspot-ca.crt passphrase=""
/certificate/import file-name=$2.crt passphrase=""
/certificate/import file-name=$2.key passphrase=""
/radius/add service=hotspot protocol=radsec address=$(cat $ca/address) timeout=3s certificate=[/certificate/get [find common-name="$2"] name] comment="misafir portali"
EOF
    echo "Written: $PWD/$out" ;;
  revoke)
    [[ -f "secrets/radsec/$2/$2.crt" ]] || { echo "Unknown router: $2" >&2; exit 1; }
    openssl ca -batch -config $ca/ca.cnf -revoke "secrets/radsec/$2/$2.crt" 2>/dev/null; publish_crl
    mv "secrets/radsec/$2" "secrets/radsec/$2.revoked-$(date +%Y%m%d%H%M%S)"; echo "Revoked: $2. Restart the radius service now." ;;
  *) usage ;;
esac
