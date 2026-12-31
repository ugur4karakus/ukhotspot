#!/usr/bin/env python3
"""Plays FortiGates that send their traffic log over TLS. Usage: tests/traffic.py (called by tests/run.sh)"""
import http.cookiejar, json, os, socket, ssl, sys, time, urllib.error, urllib.parse, urllib.request
os.chdir(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
PORT = int(os.environ["TRAFFIC_PORT"]); api = f"https://localhost:{os.environ['HOTSPOT_PORT']}/admin/api/"; failed = 0
def check(name, ok, info=""):
    global failed; failed += not ok; print("OK  " if ok else "FAIL", "traffic:", name, "" if ok else str(info)[:600], flush=True)
web = urllib.request.build_opener(urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile="certs/tls.crt")), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
def call(path, body=None):
    try:
        with web.open(urllib.request.Request(api + path, json.dumps(body).encode() if body else None, {"Content-Type": "application/json"}), timeout=30) as r: return r.status, r.read()
    except urllib.error.HTTPError as e: return e.code, e.read()
def connect(cert=None, key=None, version=None):
    c = ssl.create_default_context(cafile="secrets/radsec-ca/ca.crt")
    if cert: c.load_cert_chain(cert, key)
    if version: c.minimum_version = c.maximum_version = version
    s = c.wrap_socket(socket.create_connection(("localhost", PORT), 10), server_hostname="localhost"); s.settimeout(5); return s
def router(name, folder="secrets/radsec"): return f"{folder}/{name}/{name}.crt", f"{folder}/{name}/{name}.key"
def line(n, action="close", kind="forward", user="905321112233-0a1b2c3d", target="93.184.216.34", more=""):
    return (f'<189>date=2026-12-26 time=10:00:00 devname="FG40F" devid="FGT40F" eventtime={time.time_ns()} tz="+0300" logid="0000000013" type="traffic" subtype="{kind}" level="notice" vd="root" '
            f'srcip=10.60.0.{n} srcport=50{n:03d} srcintf="lan3" dstip={target} dstport=443 dstintf="wan1" sessionid={n} proto=6 action="{action}" policyid=9 service="HTTPS" trandisp="snat" '
            f'transip=203.0.113.7 transport=61{n:03d} duration=12 sentbyte=1200 rcvdbyte=34000 user="{user}" group="misafir-60" srcmac="AA:BB:CC:00:00:{n:02x}"{more}').encode()
def counted(m): return str(len(m)).encode() + b" " + m
day = time.strftime("%Y-%m-%d", time.gmtime(time.time() + 3 * 3600))
def find(q, d=day):
    s, r = call(f"traffic?day={d}&q={urllib.parse.quote(q)}"); return json.loads(r) if s == 200 else (s, r)
def until(q, n):
    for _ in range(30):
        r = find(q)
        if len(r["rows"]) >= n: break
        time.sleep(.3)
    return r["rows"]

check("search needs a login", call(f"traffic?day={day}&q=10.60")[0] == 401)
call("login", {"password": open("secrets/admin_password").read()})
a = connect(*router("otel"), ssl.TLSVersion.TLSv1_2)
stream = b"".join(map(counted, [line(1), line(2, target="2001:db8::5"), line(3, action="deny"), line(4, action="start"), line(5, kind="local"), b'<189>type="event" subtype="user" user="x"', line(10).replace(b'srcintf="lan3"', b'srcintf="internal"'), line(6, user='=cmd|"')]))
for i in range(0, len(stream), 700): a.sendall(stream[i:i + 700]); time.sleep(.01)  # Messages arrive in pieces.
rows = until("10.60.0.", 3); by = {r[4]: r for r in rows}
check("finished connections of guests are recorded, others and the office are not", set(by) == {"10.60.0.1", "10.60.0.2", "10.60.0.6"}, rows)
check("record has guest, device, target, public address and port", by.get("10.60.0.1", [])[1:] == ["otel", "905321112233-0a1b2c3d", "aa:bb:cc:00:00:01", "10.60.0.1", "50001", "93.184.216.34", "443", "203.0.113.7", "61001", "6", "12", "1200", "34000"], rows)
b = connect(*router("otel"), ssl.TLSVersion.TLSv1_3); b.sendall(line(7) + b"\n" + line(8) + b"\n")
check("line feed framing and TLS 1.3 work too, several connections at once", len(until("10.60.0.7", 1)) == 1 and len(until("10.60.0.8", 1)) == 1)
check("found by phone as people write it", len(find("0532 111 22 33")["rows"]) >= 4 and len(find("AA:BB:CC:00:00:01")["rows"]) == 1)
check("short or broken searches refused", find("1")[0] == 400 and find("a,b,c")[0] == 400 and find("10.60", "2020-01-01")["rows"] == [])
def refused(name, make):
    try:
        s = make(); s.sendall(counted(line(66))); time.sleep(.5); s.sendall(counted(line(66))); s.recv(1); ok = True  # Closed or reset.
    except (ssl.SSLError, ConnectionError, OSError) as e: ok = not isinstance(e, TimeoutError)
    check(f"{name} refused", ok and not find("10.60.0.66")["rows"])
refused("sender without a certificate", connect)
refused("revoked certificate", lambda: connect(*router("eski", ".") if os.path.isdir("eski") else ("eski-kopya/eski.crt", "eski-kopya/eski.key")))
refused("the server's own certificate", lambda: connect("certs/radsec/server.crt", "certs/radsec/server.key"))
refused("foreign certificate", lambda: connect("certs/tls.crt", "certs/tls.key"))
c = connect(*router("otel")); c.sendall(b"999999 " + b"x" * 1000); closed = False
try: closed = c.recv(1) == b""
except (ConnectionError, ssl.SSLError): closed = True
except TimeoutError: pass
check("garbage ends only its own connection", closed and (a.sendall(counted(line(9))) or len(until("10.60.0.9", 1)) == 1))
start = time.time(); n = 20_000; block = b"".join(counted(line(100 + i % 100, target="198.51.100.9")) for i in range(n)); b2 = connect(*router("otel")); b2.settimeout(60); b2.sendall(block)
got = 0
for _ in range(100):
    got = open(f"logs/trafik-{day}.csv").read().count("198.51.100.9")
    if got >= n: break
    time.sleep(.3)
check(f"{n} records in a burst, none lost ({time.time() - start:.0f} s)", got == n, got)
check("search stops at 500 rows", (lambda r: len(r["rows"]) == 500 and r["more"])(find("198.51.100.9")))
s = json.loads(call("status")[1]); check("status names the sender", any(x["name"] == "Trafik kaydı" and x["ok"] and "otel" in x["text"] for x in s["checks"]), s["checks"])
sys.exit(failed > 0)
