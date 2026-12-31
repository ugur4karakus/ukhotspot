"""Small captive portal gateway for trying the portal with a real access point and phones, without a FortiGate.
Runs in its own network namespace: scripts/gateway-attach.sh moves one network port of the server into it.
Speaks the same browser protocol as a FortiGate with RADIUS. The time limit is enforced by the kernel (nftables timeouts)."""
import hashlib, hmac, html, http.server, ipaddress, json, os, secrets, signal, socket, ssl, struct, subprocess, sys, threading, time
import urllib.parse

env = os.environ
IF = env["GUEST_IF"]; NET = ipaddress.ip_interface(env.get("GUEST_ADDRESS", "10.50.0.1/24")); ME = str(NET.ip)
HOST = env["LOGIN_HOST"]; PORT = 1003; SSID = env.get("GUEST_SSID", "Misafir-Test")
PORTAL = urllib.parse.urlparse(env["PORTAL_URL"]); PORTAL_PORT = PORTAL.port or 443
BLOCKED = ", ".join(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "169.254.0.0/16", "127.0.0.0/8", "224.0.0.0/3"]
                    + env.get("BLOCKED_NETS", "").split())
IDLE = 1800; INTERIM = 300
RADIUS = env.get("RADIUS_HOST", "radius"); SECRET = open("/run/secrets/radius_secret", "rb").read().strip()

# The checks of the online sets come before any "established" rule, so open connections end with the session.
RULES = f"""
table inet hotspot {{
  set portal {{ type ipv4_addr; flags timeout; timeout 1h; }}
  set online {{ type ether_addr . ipv4_addr; flags timeout; counter; }}
  set online_ip {{ type ipv4_addr; flags timeout; counter; }}
  map down {{ type ipv4_addr : limit; }}
  map up {{ type ipv4_addr : limit; }}
  set blocked {{ type ipv4_addr; flags interval; auto-merge; elements = {{ {BLOCKED} }}; }}
  chain prerouting {{ type nat hook prerouting priority dstnat;
    iifname != "{IF}" accept
    meta l4proto {{ tcp, udp }} th dport 53 redirect to :53
    ether saddr . ip saddr != @online tcp dport 80 redirect to :8080
  }}
  chain postrouting {{ type nat hook postrouting priority srcnat;
    iifname "{IF}" oifname != "{IF}" masquerade
  }}
  chain input {{ type filter hook input priority filter; policy drop;
    iifname "lo" accept
    iifname != "{IF}" ct state established,related accept
    iifname != "{IF}" drop
    udp dport {{ 53, 67 }} accept
    tcp dport {{ 53, 8080, {PORT} }} accept
    icmp type echo-request limit rate 20/second accept
  }}
  chain forward {{ type filter hook forward priority filter; policy drop;
    iifname "{IF}" oifname "{IF}" drop
    iifname "{IF}" ip daddr @portal tcp dport {PORTAL_PORT} accept
    iifname "{IF}" ip daddr @blocked drop
    iifname "{IF}" limit name ip saddr map @up drop
    oifname "{IF}" limit name ip daddr map @down drop
    iifname "{IF}" ether saddr . ip saddr @online accept
    iifname "{IF}" meta l4proto tcp reject with tcp reset
    iifname "{IF}" reject
    oifname "{IF}" ip saddr @portal tcp sport {PORTAL_PORT} ct state established accept
    oifname "{IF}" ct state established,related ip daddr @online_ip accept
  }}
}}
"""

def nft(script, check=True): return subprocess.run(["nft", "-f", "-"], input=script, text=True, check=check, capture_output=not check)
def log(*a): print(time.strftime("%H:%M:%S"), *a, flush=True)

# --- RADIUS (RFC 2865, 2866, 3579) ---
def attr(t, v): return bytes([t, len(v) + 2]) + v
def num(t, v): return attr(t, struct.pack("!I", v & 0xFFFFFFFF))
def common(user, mac, ip):
    return (attr(1, user.encode()) + attr(4, NET.ip.packed) + attr(8, ipaddress.ip_address(ip).packed)
            + attr(30, SSID.encode()) + attr(31, mac.encode()) + attr(32, HOST.encode()) + num(61, 19))
def exchange(port, packet):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.connect((RADIUS, port)); s.settimeout(3)
        for _ in range(3):
            s.send(packet)
            try: reply = s.recv(4096)
            except OSError: continue
            good = hashlib.md5(reply[:4] + packet[4:20] + reply[20:] + SECRET).digest()
            if len(reply) >= 20 and reply[1] == packet[1] and hmac.compare_digest(good, reply[4:20]): return reply
    raise OSError("RADIUS does not answer")
def authenticate(user, password, mac, ip):
    """What the portal allows this guest: seconds online, bits per second and bytes. None when refused."""
    nonce = secrets.token_bytes(16); plain = password.encode(); plain += bytes(-len(plain) % 16 or (0 if plain else 16))
    hidden = b""; chain = nonce
    for i in range(0, len(plain), 16):
        chain = bytes(a ^ b for a, b in zip(plain[i:i + 16], hashlib.md5(SECRET + chain).digest())); hidden += chain
    body = attr(80, bytes(16)) + attr(2, hidden) + common(user, mac, ip)
    packet = bytearray(struct.pack("!BBH", 1, secrets.randbelow(256), 20 + len(body)) + nonce + body)
    packet[22:38] = hmac.new(SECRET, packet, "md5").digest()
    reply = exchange(1812, bytes(packet))
    if reply[0] != 2: return None
    i = 20; got = {}
    while i + 2 <= len(reply) and reply[i + 1] >= 2:
        value = reply[i + 2:i + reply[i + 1]]
        if reply[i] == 27: got["seconds"] = struct.unpack("!I", value)[0]
        elif reply[i] == 26 and len(value) == 10: got[struct.unpack("!IB", value[:5])] = struct.unpack("!I", value[6:])[0]
        i += reply[i + 1]
    # WISPr 7 and 8: upload and download speed. MikroTik 17 and 18: total bytes, low and high part.
    total = got.get((14988, 17), 0) + (got.get((14988, 18), 0) << 32)
    return {"seconds": got["seconds"], "up": got.get((14122, 7), 0), "down": got.get((14122, 8), 0), "quota": total} if got.get("seconds") else None  # Without a time limit nobody goes online.
def account(status, s, cause=None):
    up, down = s["up"], s["down"]
    body = num(40, status) + attr(44, s["id"].encode()) + common(s["user"], s["mac"], s["ip"])
    if status != 1: body += (num(46, int(time.time() - s["start"])) + num(42, up) + num(43, down) + num(52, up >> 32) + num(53, down >> 32))
    if cause: body += num(49, cause)
    head = struct.pack("!BBH", 4, secrets.randbelow(256), 20 + len(body))
    try: exchange(1813, head + hashlib.md5(head + bytes(16) + body + SECRET).digest() + body)
    except OSError as e: log("accounting:", e)

# --- Sessions, one per device address ---
lock = threading.RLock(); pending = {}; online = {}

def mac_of(ip):
    out = subprocess.run(["ip", "-j", "neigh", "show", ip, "dev", IF], capture_output=True, text=True).stdout
    return next((n["lladdr"].lower() for n in json.loads(out or "[]") if "lladdr" in n), None)
def visit(ip):
    mac = mac_of(ip)
    if not mac: return None
    with lock:
        old = pending.get(ip)
        if not old or old["mac"] != mac or old["until"] < time.time() + 1800:
            pending[ip] = old = {"mac": mac, "magic": secrets.token_hex(16), "until": time.time() + 3600}
        return old
def counters():
    result = {}
    for name in ("online", "online_ip"):
        out = json.loads(subprocess.run(["nft", "-j", "list", "set", "inet", "hotspot", name], capture_output=True, text=True, check=True).stdout)
        for item in out["nftables"]:
            for e in item.get("set", {}).get("elem", []):
                value = e["elem"]["val"]; ip = value["concat"][1] if isinstance(value, dict) else value
                result.setdefault(ip, {})[name] = e["elem"]["counter"]["bytes"]
    return result
def measure(s, now):
    c = now.get(s["ip"], {}); up, down = c.get("online", s["up"]), c.get("online_ip", s["down"])
    if up != s["up"]: s["seen"] = time.time()
    s["up"], s["down"] = up, down
def limits(ip, may):
    """A rate limit per device and direction. What comes faster is dropped, so the sender slows down."""
    name = ip.replace(".", "_"); script = ""
    for way in ("up", "down"):
        if may[way]:
            rate = may[way] // 8
            script += (f"add limit inet hotspot {way}_{name} {{ rate over {rate} bytes/second burst {max(rate // 5, 64000)} bytes ; }}\n"
                       f"add element inet hotspot {way} {{ {ip} : \"{way}_{name}\" }}\n")
    if script: nft(script)
def begin(user, mac, ip, may):
    seconds = may["seconds"]
    with lock:
        end(ip, 1); limits(ip, may)
        nft(f"add element inet hotspot online {{ {mac} . {ip} timeout {seconds}s }}\nadd element inet hotspot online_ip {{ {ip} timeout {seconds}s }}\n")
        s = online[ip] = {"id": secrets.token_hex(8), "user": user, "mac": mac, "ip": ip, "start": time.time(), "until": time.time() + seconds,
                          "seen": time.time(), "sent": time.time(), "up": 0, "down": 0, "quota": may["quota"], "key": secrets.token_hex(16)}
    account(1, s); log("online:", ip, mac, f"{seconds // 60} min")
    return s
def end(ip, cause):
    with lock:
        s = online.pop(ip, None)
        if not s: return
        measure(s, counters())
        # Separate calls: an element whose time ran out is already gone.
        nft(f"delete element inet hotspot online {{ {s['mac']} . {ip} }}", check=False)
        nft(f"delete element inet hotspot online_ip {{ {ip} }}", check=False)
        for way in ("up", "down"):
            nft(f"delete element inet hotspot {way} {{ {ip} }}", check=False); nft(f"delete limit inet hotspot {way}_{ip.replace('.', '_')}", check=False)
    account(2, s, cause); log("offline:", ip, "cause", cause)
def watch(context, stamp):
    while True:
        time.sleep(5)
        try:  # A renewed certificate is used without a restart, which would take the network port away.
            if (now := os.stat("/cert/tls.crt").st_mtime) != stamp:
                ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain("/cert/tls.crt", "/cert/tls.key")  # Half-written: keep the old one, try again.
                context.load_cert_chain("/cert/tls.crt", "/cert/tls.key"); stamp = now; log("certificate reloaded")
        except (OSError, ssl.SSLError) as e: log("certificate:", e)
        try:
            with lock:
                now = counters(); t = time.time(); rows = list(online.values())
                for s in rows: measure(s, now)
            for s in rows:
                if t >= s["until"]: end(s["ip"], 5)
                elif s["quota"] and s["up"] + s["down"] >= s["quota"]: end(s["ip"], 10)
                elif t - s["seen"] > IDLE: end(s["ip"], 4)
                elif t - s["sent"] > INTERIM: s["sent"] = t; account(3, s)
        except Exception as e: log("watch:", repr(e))

# --- Pages ---
class Handler(http.server.BaseHTTPRequestHandler):
    timeout = 15
    def log_message(self, *a): pass
    def reply(self, status, body="", location=None):
        data = ("<!doctype html><html lang=tr><meta charset=utf-8><meta name=viewport content='width=device-width'><title>WiFi</title>"
                f"<body style='font-family:sans-serif;max-width:30rem;margin:3rem auto;padding:0 1rem'>{body}").encode()
        self.send_response(status)
        if location: self.send_header("Location", location)
        self.send_header("Content-Type", "text/html; charset=utf-8"); self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store"); self.send_header("Connection", "close")
        self.end_headers(); self.wfile.write(data); self.close_connection = True
    def to_portal(self):
        ip = self.client_address[0]; v = visit(ip)
        if not v: return self.reply(503, "<h1>Cihaz tanınamadı</h1><p>WiFi'ı kapatıp yeniden açın.</p>")
        q = urllib.parse.urlencode({"post": f"https://{HOST}:{PORT}/fgtauth", "magic": v["magic"], "usermac": v["mac"], "userip": ip, "ssid": SSID})
        self.reply(302, location=f"{env['PORTAL_URL'].rstrip('/')}/?login&{q}")

class Intercept(Handler):
    def do_GET(self): self.to_portal()
    do_HEAD = do_POST = do_GET

class Login(Handler):
    def setup(self):
        self.request.settimeout(self.timeout); self.request.do_handshake(); super().setup()
    def do_GET(self):
        s = online.get(self.client_address[0])
        if not s: return self.to_portal()
        self.status(s)
    def status(self, s):
        self.reply(200, f"<h1>İnternete bağlandınız</h1><p>Kullanıcı: {html.escape(s['user'])}<br>Kalan süre: {max(0, int(s['until'] - time.time())) // 60} dakika</p>"
                   f"<form method=post action=/cikis><input type=hidden name=key value={s['key']}><button>Bağlantıyı kes</button></form>")
    def do_POST(self):
        length = self.headers.get("Content-Length", "")
        if not length.isdigit() or int(length) > 8192: return self.reply(400, "<h1>Geçersiz istek</h1>")
        form = dict(urllib.parse.parse_qsl(self.rfile.read(int(length)).decode("utf-8", "replace"))); ip = self.client_address[0]
        if self.path == "/cikis":
            s = online.get(ip)
            if not s or not hmac.compare_digest(form.get("key", "").encode(), s["key"].encode()): return self.reply(403, "<h1>Oturum yok</h1>")
            end(ip, 1); return self.reply(200, "<h1>Bağlantı kesildi</h1>")
        if self.path != "/fgtauth": return self.reply(404, "<h1>Sayfa yok</h1>")
        user, password, v = form.get("username", ""), form.get("password", ""), pending.get(ip)
        # The login only counts for the device that was sent to the portal.
        if not v or v["until"] < time.time() or not hmac.compare_digest(form.get("magic", "").encode(), v["magic"].encode()) or mac_of(ip) != v["mac"]:
            return self.reply(400, "<h1>Oturum geçersiz</h1><p>WiFi'ı kapatıp yeniden açın.</p>")
        if not 0 < len(user.encode()) < 200 or not 0 < len(password.encode()) <= 128: return self.reply(403, "<h1>Giriş reddedildi</h1>")
        try: may = authenticate(user, password, v["mac"], ip)
        except OSError as e: log("login:", e); return self.reply(503, "<h1>Şu anda giriş yapılamıyor</h1>")
        if not may: log("refused:", ip); return self.reply(403, "<h1>Giriş reddedildi</h1>")
        with lock: pending.pop(ip, None)
        s = begin(user, v["mac"], ip, may)
        # The credential was good for one login, so this address comes from the portal, not from a link somebody made up.
        to = form.get("4Tredir", "")
        if urllib.parse.urlparse(to).scheme in ("http", "https") and to.isascii() and to.isprintable() and " " not in to: return self.reply(303, location=to)
        self.status(s)

class Server(http.server.ThreadingHTTPServer):
    daemon_threads = True
    def handle_error(self, request, address): pass  # Broken handshakes of phones that check for a portal.

def main():
    nft("table inet hotspot\ndelete table inet hotspot\n" + RULES)  # In place before the port arrives. Docker's own tables stay.
    log("waiting for port", IF)
    while not os.path.exists(f"/sys/class/net/{IF}"): time.sleep(1)
    subprocess.run(["ip", "address", "flush", "dev", IF], check=True)
    subprocess.run(["ip", "address", "add", str(NET), "dev", IF], check=True)
    subprocess.run(["ip", "link", "set", IF, "up"], check=True)
    hosts = list(NET.network.hosts())
    dns = subprocess.Popen(["dnsmasq", "--keep-in-foreground", "--log-facility=-", "--user=dnsmasq", "--conf-file=/dev/null", "--pid-file=/tmp/dnsmasq.pid", "--no-hosts", "--no-ping",
        f"--interface={IF}", "--except-interface=lo", "--bind-interfaces", f"--dhcp-range={hosts[49]},{hosts[199]},1h", "--dhcp-authoritative", "--dhcp-leasefile=/tmp/leases",
        "--quiet-dhcp", f"--address=/{HOST}/{ME}", f"--nftset=/{PORTAL.hostname}/4#inet#hotspot#portal", "--filter-AAAA", "--cache-size=0", "--max-ttl=300"])
    stamp = os.stat("/cert/tls.crt").st_mtime
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); context.load_cert_chain("/cert/tls.crt", "/cert/tls.key")
    secure = Server((ME, PORT), Login)
    secure.socket = context.wrap_socket(secure.socket, server_side=True, do_handshake_on_connect=False)
    for target in (Server((ME, 8080), Intercept).serve_forever, secure.serve_forever, lambda: watch(context, stamp)): threading.Thread(target=target, daemon=True).start()
    open("/tmp/ready", "w").close(); log("ready on", IF, NET, "login", f"https://{HOST}:{PORT}")
    def stop(*_):
        for ip in list(online): end(ip, 11)
        dns.terminate(); os._exit(0)
    signal.signal(signal.SIGTERM, stop)
    while dns.poll() is None: time.sleep(1)
    sys.exit("dnsmasq ended")

main()
