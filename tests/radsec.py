#!/usr/bin/env python3
"""RADIUS over TLS like a MikroTik on the internet. Runs in the throwaway folder of tests/run.sh. Usage: tests/radsec.py PROJECT"""
import hashlib, hmac, html, http.cookiejar, json, os, re, socket, ssl, struct, subprocess, sys, urllib.error, urllib.parse, urllib.request
P = f"https://localhost:{os.environ['HOTSPOT_PORT']}"; S = f"https://localhost:{os.environ['SIM_PORT']}"; PORT = int(os.environ["RADSEC_PORT"]); failed = 0
def check(name, ok, info=""):
    global failed; failed += not ok; print("OK  " if ok else "FAIL", "radsec:", name, "" if ok else str(info)[:500], flush=True)
web = urllib.request.build_opener(urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile="certs/tls.crt")), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
def call(path, form=None, body=None):
    data = urllib.parse.urlencode(form).encode() if form else json.dumps(body).encode() if body else None
    with web.open(urllib.request.Request(P + path, data, {"Content-Type": "application/json"} if body else {}), timeout=30) as r: return r.read().decode()
def fields(page): return {k: html.unescape(v) for k, v in re.findall(r'type="hidden" name="(\w+)" value="([^"]*)"', page)}
def attr(t, v): return bytes([t, len(v) + 2]) + v
def num(t, v): return attr(t, struct.pack("!I", v))
def connect(cert=None, version=None):
    c = ssl.create_default_context(cafile="secrets/radsec-ca/ca.crt")
    if version: c.minimum_version = c.maximum_version = version
    if cert: c.load_cert_chain(*cert)
    return c.wrap_socket(socket.create_connection(("localhost", PORT), 10), server_hostname="localhost")
def exchange(s, packet):
    s.sendall(packet); reply = b""
    while len(reply) < 20 or len(reply) < struct.unpack("!H", reply[2:4])[0]:
        part = s.recv(4096)
        if not part: raise OSError("connection closed")
        reply += part
    if hashlib.md5(reply[:4] + packet[4:20] + reply[20:] + b"radsec").digest() != reply[4:20]: raise OSError("bad answer")
    return reply
def common(user): return attr(1, user.encode()) + attr(4, bytes([192, 168, 88, 1])) + attr(8, bytes([10, 51, 0, 9])) + attr(31, b"AA:BB:CC:00:11:22") + num(61, 19)
def login(s, user, password):
    nonce = os.urandom(16); plain = password.encode(); plain += bytes(-len(plain) % 16); hidden = b""; chain = nonce
    for i in range(0, len(plain), 16):
        chain = bytes(a ^ b for a, b in zip(plain[i:i + 16], hashlib.md5(b"radsec" + chain).digest())); hidden += chain
    body = attr(80, bytes(16)) + attr(2, hidden) + common(user); p = bytearray(struct.pack("!BBH", 1, 7, 20 + len(body)) + nonce + body)
    p[22:38] = hmac.new(b"radsec", p, "md5").digest(); return exchange(s, bytes(p))
def account(s, user, status):
    body = num(40, status) + attr(44, b"radsec-1") + common(user) + (num(46, 60) + num(42, 1000) + num(43, 2000) + num(49, 1) if status == 2 else b"")
    head = struct.pack("!BBH", 4, status, 20 + len(body)); return exchange(s, head + hashlib.md5(head + bytes(16) + body + b"radsec").digest() + body)
def refused(**k):
    try:
        with connect(**k) as s: login(s, "x", "y")
        return False
    except OSError: return True

good = ("secrets/radsec/otel/otel.crt", "secrets/radsec/otel/otel.key")
call("/admin/api/login", body={"password": open("secrets/admin_password").read()})
code = json.loads(call("/admin/api/vouchers", body={"count": 1, "label": "RadSec", "minutes": 240, "maxLogins": 5}))["codes"][0]
def credential():
    page = call("/mikrotik?" + urllib.parse.urlencode({"login": S + "/login", "mac": "AA:BB:CC:00:11:22", "ip": "10.51.0.9"}))
    return fields(call("/bilet", {"state": fields(page)["state"], "voucher": code, "terms": "on"}))
for name, version in (("1.2", ssl.TLSVersion.TLSv1_2), ("1.3", ssl.TLSVersion.TLSv1_3)):
    f = credential()
    with connect(good, version) as s:
        check(f"wrong password refused (TLS {name})", login(s, f["username"], "0" * 32)[0] == 3)
        r = login(s, f["username"], f["password"]); check(f"login accepted with a time limit (TLS {name})", r[0] == 2 and b"\x1b\x06" in r, r)
        if name == "1.3": check("accounting is answered", account(s, f["username"], 1)[0] == 5 and account(s, f["username"], 2)[0] == 5)
row = subprocess.run(["docker", "compose", "-p", sys.argv[1], "exec", "-T", "db", "psql", "-U", "hotspot_owner", "hotspot", "-Atc",
    "SELECT acctinputoctets, acctoutputoctets, acctstoptime IS NOT NULL FROM radacct WHERE framedipaddress = '10.51.0.9'"], capture_output=True, text=True).stdout.strip()
check("session recorded with traffic and end", row == "1000|2000|t", row)
check("no certificate: refused", refused())
subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-subj", "/CN=otel", "-keyout", "fremd.key", "-out", "fremd.crt"], capture_output=True, check=True)
check("certificate of someone else: refused", refused(cert=("fremd.crt", "fremd.key")))
check("revoked router: refused", refused(cert=("eski-kopya/eski.crt", "eski-kopya/eski.key")))
check("the server certificate cannot act as a router", refused(cert=("certs/radsec/server.crt", "certs/radsec/server.key")))
stranger = [socket.create_connection(("localhost", PORT), 5) for _ in range(5)]
f = credential()
with connect(good) as s: check("silent strangers do not block routers", login(s, f["username"], f["password"])[0] == 2)
sys.exit(failed > 0)
