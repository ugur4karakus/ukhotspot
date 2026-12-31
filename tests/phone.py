"""Runs in the "phone" container: a guest behind the test gateway. Arguments: account name, password."""
import html, os, re, socket, ssl, subprocess, sys, time, urllib.error, urllib.parse, urllib.request
user, password = sys.argv[1:3]; failed = 0
def check(name, ok, info=""):
    global failed; failed += not ok; print("OK  " if ok else "FAIL", "gateway:", name, "" if ok else str(info)[:500], flush=True)
def sh(*a): return subprocess.run(a, capture_output=True, text=True)
if sys.argv[3:] != ["kurallar"]:
    sh("ip", "address", "flush", "dev", "eth0")
    open("/tmp/dhcp", "w").write('#!/bin/sh\n[ "$1" = bound ] || exit 0\nip address add $ip/$mask dev eth0\nip route replace default via $router\necho "$dns" >/tmp/dns\n'); os.chmod("/tmp/dhcp", 0o755)
    r = sh("udhcpc", "-i", "eth0", "-n", "-q", "-t", "5", "-s", "/tmp/dhcp"); r2 = sh("ip", "-4", "address", "show", "eth0").stdout
    check("DHCP gives an address", re.search(r"10\.50\.0\.(\d+)/24", r2), r.stderr + r2)
    check("the gateway is the DNS server", open("/tmp/dns").read().strip() == "10.50.0.1")
    open("/etc/resolv.conf", "w").write("nameserver 10.50.0.1\n")
tls = ssl._create_unverified_context()
class Stay(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a): return None
opener = urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls), Stay)
def call(url, form=None):
    try:
        with opener.open(url, urllib.parse.urlencode(form).encode() if form else None, timeout=20) as x: return x.status, x.read().decode("utf-8", "replace"), ""
    except urllib.error.HTTPError as e: return e.code, e.read().decode("utf-8", "replace"), e.headers.get("Location", "")
    except OSError as e: return 0, repr(e), ""
def tcp(host, port):
    try: socket.create_connection((host, port), 4).close(); return True
    except OSError: return False
def fields(page): return {k: html.unescape(v) for k, v in re.findall(r'type="?hidden"? name="?(\w+)"? value="?([^">]*)', page)}
def login():
    location = call("http://connectivitycheck.gstatic.com/generate_204")[2]
    page = call(location)[1]
    page = call("https://app:8443/yontem", {"state": fields(page)["state"], "to": "kullanici"})[1]
    page = call("https://app:8443/kullanici", {"state": fields(page)["state"], "username": user, "password": password, "terms": "on"})[1]
    return location, page

login_url = "https://giris-test.example.com:1003"
if sys.argv[3:] == ["kurallar"]:
    # Second run, still online from the first one. The rules now: 16 Mbps down, 15 MB a day, a landing page.
    call(login_url + "/cikis", fields(call(login_url + "/")[1]))
    s, page, location = call(login_url + "/fgtauth", fields(login()[1]))
    check("the landing page opens after the login", s == 303 and location == "https://www.ornek.com/", (s, page, location))
    def load(n):
        for source in ("https://cachefly.cachefly.net/10mb.test", "https://proof.ovh.net/files/10Mb.dat"):
            t = time.time(); got = 0; free = n // 2; counted = 0
            try:
                with urllib.request.urlopen(source, context=tls, timeout=8) as x:
                    while got < n and (part := x.read(min(65536, n - got))):
                        got += len(part)
                        # nftables lets one second and the burst pass at full speed (2.4 MB at 16 Mbps): measure after that.
                        if counted == 0 and got >= free: t = time.time(); counted = got
            except OSError as e: print("     ", source, repr(e), got, flush=True)
            if got: return got, (got - counted) * 8 / 1e6 / max(time.time() - t, .01)
        return 0, 0
    got, speed = load(6_000_000)
    check("the speed limit holds", got == 6_000_000 and 6 < speed < 20, (got, speed)); print("     ", round(speed, 1), "Mbps", flush=True)
    load(10_400_000); end = time.time() + 20
    while time.time() < end and tcp("1.1.1.1", 443): time.sleep(2)
    check("the daily quota ends the session", not tcp("1.1.1.1", 443))
    check("no new login on a used up quota", "hakkınız doldu" in login()[1])
    sys.exit(failed > 0)
if sys.argv[3:] == ["tekrar"]: sys.exit(call(login_url + "/fgtauth", fields(login()[1]))[0] != 200)
s, body, location = call("http://connectivitycheck.gstatic.com/generate_204")
check("the phone's test page leads to the portal", s == 302 and location.startswith("https://app:8443/?login&"), (s, body, location))
check("no internet before login", not tcp("1.1.1.1", 443))
check("other DNS servers are not reachable", "10.50.0.1" in sh("nslookup", "giris-test.example.com", "1.1.1.1").stdout)
location, page = login(); answer = fields(page)
check("portal accepts the gateway", 'action="https://giris-test.example.com:1003/fgtauth"' in page, page)
login_url = "https://giris-test.example.com:1003"
check("foreign magic refused", call(login_url + "/fgtauth", dict(answer, magic="0" * 32))[0] == 400)
check("wrong credential refused", call(login_url + "/fgtauth", dict(answer, password="0" * 32))[0] == 403)
check("still no internet", not tcp("1.1.1.1", 443))
s, page, _ = call(login_url + "/fgtauth", answer)
check("login opens the internet", s == 200 and "bağlandınız" in page and tcp("1.1.1.1", 443), page)
check("the phone sees a working connection", call("http://connectivitycheck.gstatic.com/generate_204")[0] == 204)
check("credential works once", call(login_url + "/fgtauth", answer)[0] in (400, 403))
for name, target in (("the server's Docker network", ("172.17.0.1", 22)), ("the office network", (os.environ["LAN_HOST"], 22))):
    check(f"guests cannot reach {name}", not tcp(*target))
keep = socket.create_connection(("1.1.1.1", 80), 5)
check("logout needs the key", call(login_url + "/cikis", {"key": "x"})[0] == 403 and tcp("1.1.1.1", 443))
check("logout closes the internet", call(login_url + "/cikis", fields(page))[0] == 200 and not tcp("1.1.1.1", 443))
keep.settimeout(4)
try: keep.sendall(b"HEAD / HTTP/1.0\r\n\r\n"); data = keep.recv(50)
except OSError: data = b""
check("open connections end too", data == b"", data)
page = call(login_url + "/fgtauth", fields(login()[1]))
check("second login works", page[0] == 200 and tcp("1.1.1.1", 443), page)
sys.exit(failed > 0)
