#!/usr/bin/env python3
"""Full guest flow against the running test stack (--profile test). Standard library only.
Usage: tests/e2e.py [compose project]. Creates test rows, so run it on a throwaway project."""
import http.cookiejar, json, os, re, ssl, subprocess, sys, html, random, time
import urllib.error, urllib.parse, urllib.request
os.chdir(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
PROJECT = sys.argv[1] if len(sys.argv) > 1 else "hotspot"
P = f"https://localhost:{os.environ.get('HOTSPOT_PORT', '8096')}"; S = f"https://localhost:{os.environ.get('SIM_PORT', '8097')}"
tls = ssl.create_default_context(cafile="certs/tls.crt")
failed = 0

def client():
    return urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
def call(c, url, form=None, body=None, method=None):
    data = urllib.parse.urlencode(form).encode() if form is not None else json.dumps(body).encode() if body is not None else None
    r = urllib.request.Request(url, data, {"Content-Type": "application/json"} if body is not None else {}, method=method)
    try:
        with c.open(r, timeout=40) as x: return x.status, x.read().decode(), x.url
    except urllib.error.HTTPError as e: return e.code, e.read().decode(), url
def compose(*a): return subprocess.run(["docker", "compose", "-p", PROJECT, *a], capture_output=True, text=True).stdout
def sql(q): return compose("exec", "-T", "db", "psql", "-U", "hotspot_owner", "hotspot", "-Atc", q).strip()
def fields(page): return {k: html.unescape(v) for k, v in re.findall(r'type="hidden" name="(\w+)" value="([^"]*)"', page)}
def check(name, ok, info=""):
    global failed; failed += not ok; print("OK  " if ok else "FAIL", name, "" if ok else str(info)[:600])
def code(phone): return re.findall(rf"TEST SMS {phone}: .*?kodunuz: (\d{{6}})", compose("logs", "app"))[-1]
def start(c): return call(c, S + "/baglan-radius")[1]
def new_phone(): return "5" + "".join(random.choices("0123456789", k=9))

c = client()
phone = new_phone()
page = start(c); st = fields(page)["state"]
check("gateway redirect opens the login page", "Cep telefonu" in page, page)
check("terms are required", "kabul edin" in call(c, P + "/kod", {"state": st, "phone": phone})[1])
check("foreign number refused", "Geçerli bir cep" in call(c, P + "/kod", {"state": st, "phone": "+4915112345678", "terms": "on"})[1])
page = call(c, P + "/kod", {"state": st, "phone": "0" + phone, "terms": "on"})[1]
check("code page", "Kodu yazın" in page, page); st2 = fields(page)["state"]
check("second code within a minute refused", "1 dakika" in call(c, P + "/kod", {"state": st, "phone": phone, "terms": "on"})[1])
right = code("90" + phone); wrong = f"{(int(right) + 1) % 1000000:06d}"
check("wrong code refused", "yanlış" in call(c, P + "/giris", {"state": st2, "code": wrong})[1])
page = call(c, P + "/giris", {"state": st2, "code": right})[1]; cred = fields(page)
check("right code gives a credential", "password" in cred, page)
check("credential goes to the gateway", f'action="{S}/fgtauth"' in page, page)
check("code works once", "yanlış" in call(c, P + "/giris", {"state": st2, "code": right})[1])
bad = dict(cred, password="0" * 32)
check("RADIUS refuses a wrong password", call(c, S + "/fgtauth", bad)[0] == 403)
s, page, _ = call(c, S + "/fgtauth", cred)
check("guest is online, session time from RADIUS", s == 200 and "480 dakika" in page, page)
session = fields(page).get("session")
other = fields(call(c, S + "/baglan-radius")[1]); magic2 = None
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a): return None
nr = urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls), NoRedirect)
try: nr.open(S + "/baglan-radius")
except urllib.error.HTTPError as e: loc = e.headers["Location"]; magic2 = urllib.parse.parse_qs(urllib.parse.urlparse(loc).query)["magic"][0]
check("credential cannot be replayed", call(c, S + "/fgtauth", dict(cred, magic=magic2))[0] == 403)
check("password is gone after use", sql(f"SELECT count(*) FROM access_grants WHERE username='{cred['username']}' AND password IS NULL AND used_at IS NOT NULL") == "1")
check("no password in the RADIUS log", sql("SELECT count(*) FROM radpostauth WHERE pass IS NOT NULL") == "0")

for evil in ("https://evil.example/fgtauth", S + "/other", "javascript:alert(1)", S.replace("https://", "https://x@") + "/fgtauth", "http" + S[5:] + "/fgtauth"):
    r = call(c, P + "/?login&" + urllib.parse.urlencode({"post": evil, "magic": "abc"}))[1]
    check(f"foreign gateway refused: {evil[:40]}", "kendiliğinden açılır" in r and "state" not in r, r)
page = call(c, P + "/")[1]
check("opened by hand: a button that the gateway turns into a login", 'href="http://192.0.2.1/"' in page and "İnternete bağlan" in page, page)
api = call(c, P + "/.well-known/captive-portal")[1]; auto = call(c, P + "/wifi")[1]
check("captive portal API names the page for Windows", json.loads(api) == {"captive": True, "user-portal-url": P + "/wifi"}, api)
check("the page for Windows goes to the login by itself", 'data-go' in auto and 'href="http://192.0.2.1/"' in auto and "portal.js" in auto and 'data-go' not in page, auto)
check("tampered state refused", "süresi doldu" in call(c, P + "/kod", {"state": st[:-4] + "AAAA", "phone": phone, "terms": "on"})[1])

p2 = new_phone(); st = fields(start(c))["state"]
st2 = fields(call(c, P + "/kod", {"state": st, "phone": p2, "terms": "on"})[1])["state"]; right = code("90" + p2)
for i in range(1, 6): call(c, P + "/giris", {"state": st2, "code": f"{(int(right) + i) % 1000000:06d}"})
check("code dies after five wrong tries", "yanlış" in call(c, P + "/giris", {"state": st2, "code": right})[1])

a = client()
check("panel API needs a login", call(a, P + "/admin/api/summary")[0] == 401)
check("wrong panel password", call(a, P + "/admin/api/login", body={"password": "nope"})[0] == 401)
check("panel login", call(a, P + "/admin/api/login", body={"password": open("secrets/admin_password").read()})[0] == 204)
r = json.loads(call(a, P + "/admin/api/sessions?q=" + phone)[1])
check("session is listed as online", len(r) == 1 and r[0]["online"] and r[0]["phone"] == "90" + phone, r)
name = "test" + phone[:6]
s, r, _ = call(a, P + "/admin/api/users", body={"username": name, "fullName": "Ayşe Yılmaz"}); u = json.loads(r)
check("account created with a generated password", s == 200 and len(u["password"]) == 10, r)
check("same name refused", call(a, P + "/admin/api/users", body={"username": name, "fullName": "Ayşe Yılmaz"})[0] == 409)
def user_login(pw, n=name): return call(c, P + "/kullanici", {"state": fields(start(c))["state"], "username": n, "password": pw, "terms": "on"})[1]
page = call(c, P + "/yontem", {"state": fields(start(c))["state"], "to": "kullanici"})[1]
check("switch to the account form", "Kullanıcı girişi" in page, page)
check("unknown account refused", "yanlış" in user_login("whatever1", "nobody"))
check("wrong account password refused", "yanlış" in user_login("whatever1"))
s, page, _ = call(c, S + "/fgtauth", fields(user_login(u["password"])))
check("account goes online", s == 200 and name in page, page)
r = json.loads(call(a, P + "/admin/api/sessions?q=" + urllib.parse.quote("yılmaz"))[1])
check("session found by name", any(x["person"] == "Ayşe Yılmaz" for x in r), r)
call(a, P + f"/admin/api/users/{name}", body={"enabled": False}, method="PUT")
check("closed account refused", "yanlış" in user_login(u["password"]))
call(a, P + f"/admin/api/users/{name}", body={"enabled": True}, method="PUT")
u = json.loads(call(a, P + f"/admin/api/users/{name}/password", body={})[1])
check("new password works", "Doğrulandı" in user_login(u["password"]))
for _ in range(5): user_login("whatever1")
check("account locks after five failures", "yanlış" in user_login(u["password"]))
p3 = new_phone()
check("block a number", call(a, P + "/admin/api/blocked", body={"phone": p3, "reason": "test"})[0] == 204)
check("blocked number refused", "başvurun" in call(c, P + "/kod", {"state": st, "phone": p3, "terms": "on"})[1])
s, page, _ = call(c, S + "/cikis", {"session": session})
r = json.loads(call(a, P + "/admin/api/sessions?q=" + phone)[1])
check("disconnect is recorded", s == 200 and r[0]["stop"] and not r[0]["online"], r)
pub = compose("exec", "-T", "app", "bash", "-c", r"for p in /admin /admin/api/login /admin/gorunum /admin.html /ADMIN.js /; do exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET %s HTTP/1.0\r\n\r\n' $p >&3; head -1 <&3; done")
check("tunnel port has the portal but no panel", [l.split()[1] for l in pub.splitlines()] == ["404", "404", "404", "404", "404", "200"], pub)

raw = compose("exec", "-T", "app", "bash", "-c", r"exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET /kosullar HTTP/1.0\r\nX-Forwarded-Proto: http\r\n\r\n' >&3; cat <&3")
check("plain http is redirected to https", " 308 " in raw and "https://" in raw and "/kosullar" in raw, raw)

# Cloud mode: SAML login, webhook events, SMS providers
page = call(c, S + "/baglan")[1]
check("SAML request opens the login page", "Cep telefonu" in page, page)
p4 = new_phone(); page = call(c, P + "/kod", {"state": fields(page)["state"], "phone": p4, "terms": "on"})[1]
page = call(c, P + "/giris", {"state": fields(page)["state"], "code": code("90" + p4)})[1]; answer = fields(page)
check("signed answer goes to the gateway", f'action="{S}/saml/login/"' in page and "SAMLResponse" in answer and "ş" in answer["RelayState"], page)
import base64
forged = base64.b64encode(base64.b64decode(answer["SAMLResponse"]).replace(p4.encode(), b"5000000000")).decode()
check("forged answer refused by the gateway", call(c, S + "/saml/login/", dict(answer, SAMLResponse=forged))[0] == 403)
s, page, _ = call(c, S + "/saml/login/", answer)
check("guest is online by SAML", s == 200 and p4 in page, page)
r = json.loads(call(a, P + "/admin/api/sessions?q=" + p4)[1])
check("events added IP and MAC", len(r) == 1 and r[0]["online"] and r[0]["ip"].startswith("10.20.") and r[0]["mac"].startswith("02:00:00"), r)
call(c, S + "/saml/cikis", {"session": fields(page)["session"]})
r = json.loads(call(a, P + "/admin/api/sessions?q=" + p4)[1])
check("logout event ends the session", bool(r[0]["stop"]), r)
check("events need the key", call(c, P + "/gateway/event", {"logid": "0102043040"})[0] == 401)
import zlib
def request(issuer, acs):
    x = f'<p:AuthnRequest xmlns:p="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:a="urn:oasis:names:tc:SAML:2.0:assertion" ID="_1" AssertionConsumerServiceURL="{acs}"><a:Issuer>{issuer}</a:Issuer></p:AuthnRequest>'
    z = zlib.compressobj(9, zlib.DEFLATED, -15); d = z.compress(x.encode()) + z.flush()
    return call(c, P + "/saml/sso?" + urllib.parse.urlencode({"SAMLRequest": base64.b64encode(d).decode()}))[1]
check("own gateway's request accepted", "state" in request(S + "/saml/metadata", S + "/saml/login"))
check("foreign SAML gateway refused", "Geçersiz istek" in request("https://evil.example/saml/metadata", "https://evil.example/saml/login"))
check("foreign answer address refused", "Geçersiz istek" in request(S + "/saml/metadata", "https://evil.example/saml/login"))
if PROJECT != "hotspot":
    raw = compose("exec", "-T", "app", "bash", "-c", r"""exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET /?post=%s&magic=ab HTTP/1.0\r\n\r\n' '""" + S + r"""/fgtauth' >&3; cat <&3""")
    check("no SMS option for the internet in test mode", "Kullanıcı girişi" in raw and "SMS kodu ile" not in raw, raw)
    key = "0b0f8a52-5f0e-4c1a-9a57-6f1f2d3c4b5a"
    def netgsm(password, sender):
        call(a, P + "/admin/api/sms", body={"provider": "netgsm", "user": "8501234567", "password": password, "sender": sender}, method="PUT")
        s, r, _ = call(a, P + "/admin/api/sms/test", body={"phone": phone}); return s, r
    s, r = netgsm(key.replace("0b", "0c", 1), "NORMAL"); check("netgsm: wrong API key is explained", s == 400 and "API anahtarı geçersiz" in json.loads(r)["error"], r)
    s, r = netgsm(key, "NORMAL"); check("netgsm: API key, ordinary SMS without the OTP service", s == 204 and compose("logs", "gateway-sim").count("MOCK SMS netgsm-normal") == 1, r)
    time.sleep(1.5); s, r = netgsm("", "NORMAL"); check("netgsm: an exchanged API key is kept", s == 204, r)
    s, r = netgsm("", "KREDISIZ"); check("netgsm: both refusals are shown", s == 400 and "OTP:" in json.loads(r)["error"] and "Normal SMS 422" in json.loads(r)["error"], r)
    s, r = netgsm("dogru", "PAKETSIZ"); check("netgsm: password, ordinary SMS without the OTP package", s == 204 and compose("logs", "gateway-sim").count("MOCK SMS netgsm-eski") == 1, r)
    s, r = netgsm("dogru", "YOK"); check("netgsm: unknown header is explained", s == 400 and "başlığı bu hesapta kayıtlı değil" in json.loads(r)["error"], r)
    s, r, _ = call(a, P + "/admin/api/sms/check"); check("netgsm: account checked without a message", s == 200 and json.loads(r)["headers"] == ["BASLIK", "PAKETSIZ"], r)
    s, r = netgsm("yanlis", "BASLIK"); s2, r2, _ = call(a, P + "/admin/api/sms/check"); check("netgsm: wrong password is explained", s == s2 == 400 and "kod 30" in json.loads(r)["error"] and "kod 30" in json.loads(r2)["error"], r + r2)
    def tel(password, address, user="sms"):
        saved, r, _ = call(a, P + "/admin/api/sms", body={"provider": "telefon", "user": user, "password": password, "sender": address}, method="PUT")
        s, r, _ = call(a, P + "/admin/api/sms/test", body={"phone": phone}) if saved == 204 else (0, r, 0); return saved, s, r
    check("telephone: only an address in the network", all(tel("dogru", x)[0] == 400 for x in ("kotu.example:8080", "10.0.0.5:8080/x", "127.0.0.1:8080", "5", "[::1]:80")))
    check("telephone: wrong password is explained", (lambda r: r[1] == 400 and "kullanıcı adı veya parola yanlış" in json.loads(r[2])["error"])(tel("yanlis", "10.0.0.5")))
    check("telephone: message handed over", tel("dogru", "10.0.0.5")[1] == 204 and f"MOCK SMS telefon +90{phone}: Misafir WiFi deneme" in compose("logs", "gateway-sim") and json.loads(call(a, P + "/admin/api/sms")[1])["sender"] == "10.0.0.5:8080")
    check("telephone: without an address through the app's cloud", tel("dogru", "")[1] == 204 and f"MOCK SMS telefon-bulut +90{phone}: " in compose("logs", "gateway-sim")); tel("dogru", "10.0.0.5")
    check("telephone: a new address needs the password again", tel("", "10.0.0.5:8080")[0] == 204 and tel("", "10.0.0.6")[0] == 400)
    q = new_phone(); page = call(c, P + "/kod", {"state": fields(start(c))["state"], "phone": q, "terms": "on"})[1]
    check("telephone: code is sent", "Kodu yazın" in page and re.search(rf"MOCK SMS telefon \+90{q}: Misafir WiFi kodunuz: \d{{6}}", compose("logs", "gateway-sim")), page)
    for provider, user, to in (("netgsm", "8501234567", ""), ("iletimerkezi", "anahtar", "90"), ("verimor", "908501234567", "90")):
        sms = {"provider": provider, "user": user, "password": "yanlis", "sender": "BASLIK"}
        call(a, P + "/admin/api/sms", body=sms, method="PUT")
        s, r, _ = call(a, P + "/admin/api/sms/test", body={"phone": phone})
        check(f"{provider}: wrong password is reported", s == 400 and "error" in json.loads(r), r)
        call(a, P + "/admin/api/sms", body=dict(sms, password="dogru"), method="PUT")
        call(a, P + "/admin/api/sms", body=dict(sms, password=""), method="PUT")
        q = new_phone(); page = call(c, P + "/kod", {"state": fields(start(c))["state"], "phone": q, "terms": "on"})[1]
        logs = compose("logs", "gateway-sim")
        check(f"{provider}: code is sent", "Kodu yazın" in page and re.search(rf"MOCK SMS {provider} {re.escape(to + q if to else q[-10:])}: Misafir WiFi kodunuz: \d{{6}}", logs), page + logs[-500:])
    def relay(key, path, body, auth=None, to="netgsm"):
        data = json.dumps(body if to != "netgsm" else {"path": path, "body": json.dumps(body), **({"authorization": auth} if auth else {})}).encode()
        try:
            with client().open(urllib.request.Request(P + "/relay/" + to, data, {"Content-Type": "application/json", "X-Relay-Key": key}), timeout=40) as x: return x.status, x.read().decode(), x.headers.get("X-Relay")
        except urllib.error.HTTPError as e: return e.code, e.read().decode(), e.headers.get("X-Relay")
    K, login, message = "relay-deneme-anahtari-0123456789abcdef", {"username": "8501234567", "password": "dogru", "scope": "sms"}, {"sender": "BASLIK", "text": "gecit denemesi", "recipient": "+905301112233"}
    check("relay: closed without the key", relay("yanlis", "/auth/v3/token", login)[0] == 404)
    check("relay: only the Netgsm addresses, only a bearer token", relay(K, "/v2/send.json", {})[0] == 400 and relay(K, "@kotu.example/x", {})[0] == 400 and relay(K, "/sms/v3/send/otp", message, "Basic YTpi")[0] == 400)
    s1, r1, h1 = relay(K, "/auth/v3/token", login); s2, r2, _ = relay(K, "/sms/v3/send/otp", message, "Bearer belirtec")
    check("relay: login and message reach Netgsm", s1 == 200 and h1 == "netgsm" and "belirtec" in r1 and s2 == 202 and "gecit denemesi" in compose("logs", "gateway-sim"), (s1, r1, s2, r2))
    check("relay: API key and ordinary SMS addresses are open", all(relay(K, x, {})[2] == "netgsm" for x in ("/auth/v3/token/refresh", "/sms/v3/send")))
    check("relay: Netgsm's refusal is passed on", relay(K, "/auth/v3/token", dict(login, password="x"))[0] == 401)
    drop = lambda body, key=K: relay(key, None, body, to="disconnect")
    check("disconnect: closed without the key, needs a target", drop({"all": True}, "yanlis")[0] == 404 and drop({"users": []})[0] == 400 and drop({})[0] == 400)
    s1, r1, h1 = drop({"users": ["misafir2-00000002", "ofis-calisani", "olmayan-1"]})
    check("disconnect: one guest, never an office user", s1 == 200 and h1 == "fortigate" and json.loads(r1) == {"dropped": ["misafir2-00000002"], "open": []}, (s1, r1))
    s1, r1, _ = drop({"all": True}); s2, r2, _ = drop({"all": True})
    check("disconnect: all guests", sorted(x for x in json.loads(r1)["dropped"] if x.startswith("misafir")) == ["misafir1-00000001", "misafir3-00000003"] and json.loads(r2)["dropped"] == [], (r1, r2))
    check("password is not returned", "dogru" not in call(a, P + "/admin/api/sms")[1])
    check("password is encrypted in the database", sql("SELECT count(*) FROM settings WHERE position('dogru'::bytea in value) > 0") == "0" and sql("SELECT count(*) FROM settings WHERE key = 'sms'") == "1")
    call(a, P + "/admin/api/sms", body={"provider": ""}, method="PUT")
    sql(f"DELETE FROM radacct WHERE nasporttype = 'SAML'")

# Vouchers, time groups, gateway names
s, r, _ = call(a, P + "/admin/api/vouchers", body={"count": 2, "label": "Oda 12", "minutes": 60, "maxLogins": 1}); codes = json.loads(r).get("codes", [])
check("two vouchers created", s == 200 and len(set(codes)) == 2, r)
def voucher(v): return call(c, P + "/bilet", {"state": fields(call(c, S + "/baglan")[1])["state"], "voucher": v, "terms": "on"})[1]
check("wrong voucher refused", "geçersiz" in voucher("AAAA-AAAA"))
s, page, _ = call(c, S + "/saml/login/", fields(voucher(codes[0][:4].lower() + "-" + codes[0][4:])))
check("voucher goes online in the one-hour group", s == 200 and "misafir-60<" in page, page)
check("voucher logins are counted", "geçersiz" in voucher(codes[0]))
call(a, P + "/admin/api/vouchers/" + codes[1], method="DELETE")
check("cancelled voucher refused", "geçersiz" in voucher(codes[1]))
r = json.loads(call(a, P + "/admin/api/sessions?q=Oda")[1])
check("session shows voucher and gateway name", len(r) == 1 and "Oda 12" in r[0]["person"] and r[0]["site"] in ("Merkez", "localhost"), r)
if PROJECT != "hotspot": sql("DELETE FROM radacct WHERE nasporttype = 'SAML'")

# Other makes
MT = {"login": S + "/login", "mac": "AA:BB:CC:00:11:22", "ip": "10.30.0.9", "dst": "http://example.com/a?b=1&c=ş"}
PF = {"action": S + "/index.php?zone=misafir", "mac": "aa:bb:cc:00:11:22", "ip": "10.30.0.9", "redirurl": "http://example.com/"}
WG = {"xtm": "http://10.0.3.1:4106/wgcgi.cgi", "action": "hotspot_auth", "ts": "1344238620", "sn": "70AB02716F745", "mac": "9C:4E:36:30:2D:26", "redirect": "http://example.com/?a=1&b=2"}
def visit_page(path, q): return call(c, P + path + "?" + urllib.parse.urlencode(q))[1]
other = json.loads(call(a, P + "/admin/api/vouchers", body={"count": 1, "label": "Marka testi", "minutes": 240, "maxLogins": 9})[1])["codes"][0]
def other_login(path, q): return call(c, P + "/bilet", {"state": fields(visit_page(path, q))["state"], "voucher": other, "terms": "on"})[1]
page = other_login("/mikrotik", MT); f = fields(page)
check("mikrotik: posted to the router with its fields", f'action="{S}/login"' in page and set(f) == {"username", "password", "dst", "popup"} and f["dst"] == MT["dst"], page)
s, r, _ = call(c, S + "/login", f); check("mikrotik: online with the time limit", s == 200 and re.search("2(39|40) dakika", r), r)
check("mikrotik: credential works once", call(c, S + "/login", f)[0] == 403)
check("mikrotik: refusal is explained", "kabul etmedi" in visit_page("/mikrotik", dict(MT, error="no")))
page = other_login("/pfsense", PF); f = fields(page)
check("pfsense: posted to the zone with its fields", f'action="{S}/index.php?zone=misafir"' in page and set(f) == {"auth_user", "auth_pass", "accept", "zone", "redirurl"}, page)
s, r, _ = call(c, S + "/index.php?zone=misafir", f); check("pfsense: online with the time limit", s == 200 and re.search("2(39|40) dakika", r), r)
page = other_login("/watchguard", WG); found = re.search(r'content="0;url=([^"]*)"', page)
link = html.unescape(found[1]) if found else ""; q = dict(urllib.parse.parse_qsl(urllib.parse.urlparse(link).query))
secret = open("secrets/watchguard_secret").read().strip()
check("watchguard: link goes to the Firebox", link.startswith(WG["xtm"] + "?") and q["success"] == "1" and q["ts"] == WG["ts"] and q["redirect"] == WG["redirect"] and 14300 < int(q["sess_timeout"]) <= 14400, page)
import hashlib
check("watchguard: checksum follows the documented formula", q.get("sig") == hashlib.sha1("".join([WG["ts"], WG["sn"], WG["mac"], "1", q.get("sess_timeout", ""), q.get("idle_timeout", ""), secret]).encode()).hexdigest(), link)
r = json.loads(call(a, P + "/admin/api/sessions?q=Marka")[1])
check("watchguard: session recorded with MAC and site", any(x["site"] == "Kafe" and x["mac"] == WG["mac"].lower() and x["online"] for x in r), r)
for path, q in (("/mikrotik", dict(MT, login="https://evil.example/login")), ("/mikrotik", dict(MT, login=S + "/fgtauth")), ("/pfsense", dict(PF, action="https://evil.example/index.php?zone=x")),
                ("/pfsense", dict(PF, action=S + '/index.php?zone=a"b')), ("/watchguard", dict(WG, xtm="http://evil.example/wgcgi.cgi")), ("/watchguard", dict(WG, xtm=S + "/wgcgi.cgi")), ("/watchguard", dict(WG, sn="a&b"))):
    check(f"{path[1:]}: foreign or malformed request refused", "Geçersiz istek" in visit_page(path, q))
check("script address is not passed on", "javascript" not in other_login("/mikrotik", dict(MT, dst="javascript:alert(1)")))

# Look, languages, reports
import http.client, struct, zlib as z2
def raw(path, language=None, data=None, method=None, c=c, kind=None):
    h = {**({"Accept-Language": language} if language else {}), **({"Content-Type": kind} if kind else {})}
    try:
        with c.open(urllib.request.Request(P + path, data, h, method=method), timeout=40) as x: return x.status, x.read(), x.headers
    except urllib.error.HTTPError as e: return e.code, e.read(), e.headers
first = "/?" + urllib.parse.urlencode({"login": "", "post": S + "/fgtauth", "magic": "abc123"})
def texts(page): return {t.strip() for t in re.findall(r">([^<>]+)<", page) if t.strip()}
pages = {l: raw(first, l, c=client())[1].decode() for l in ("tr-TR,tr;q=0.9", "en-GB", "de-DE", "ru", "ar-SA", "fr-FR")}
tr = texts(pages["tr-TR,tr;q=0.9"]); names = {"Misafir WiFi", "Türkçe", "English", "Deutsch", "Русский", "العربية"}
check("languages: Turkish phone gets Turkish", "Cep telefonu" in tr)
for l in ("en-GB", "de-DE", "ru", "ar-SA", "fr-FR"): check(f"languages: nothing Turkish left for {l}", not (texts(pages[l]) & tr) - names, (texts(pages[l]) & tr) - names)
check("languages: other languages get English, Arabic runs right to left", "Mobile number" in pages["fr-FR"] and '<html lang="ar" dir="rtl">' in pages["ar-SA"])
g = client(); page = call(g, P + "/yontem", {"state": fields(pages["en-GB"])["state"], "to": "bilet", "dil": "de"})[1]
check("languages: chosen by hand and remembered", "Gutscheincode" in page and "Nutzungsbedingungen" in call(g, P + "/yontem", {"state": fields(page)["state"], "to": "kullanici"})[1], page)
check("languages: errors are translated", "ungültig, abgelaufen" in call(g, P + "/bilet", {"state": fields(page)["state"], "voucher": "AAAA-AAAA", "terms": "on"})[1])
source = open("src/Portal.cs").read() + open("src/Core.cs").read(); words = open("src/Languages.cs").read()
messages = re.findall(r'(?:Again\(|Refusal\(|now == "rejected" \? |" : |Page\((?:ways, )?Seal\(\w+\), (?:visit\.Phone, )?|Agree = |return \(null, )"([^"]{12,})"', source)
check("languages: every message has a translation", len(messages) > 15 and all(f'["{m}"]' in words for m in messages), [m for m in messages if f'["{m}"]' not in words])
for bad in ({"name": "A", "color": ""}, {"name": "Otel", "color": "red;}"}, {"name": "Otel", "color": "#0b6b5d", "welcome": "x" * 201}): check(f"look: refused {str(bad)[:45]}", call(a, P + "/admin/api/brand", body=bad, method="PUT")[0] == 400)
check("look: saved", call(a, P + "/admin/api/brand", body={"name": "Otel <b>Deniz</b>", "color": "#ffdd00", "welcome": "Hoş geldiniz & iyi tatiller"}, method="PUT")[0] == 204)
def chunk(k, d): return struct.pack("!I", len(d)) + k + d + struct.pack("!I", z2.crc32(k + d))
png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack("!2I5B", 1, 1, 8, 2, 0, 0, 0)) + chunk(b"IDAT", z2.compress(bytes(4))) + chunk(b"IEND", b"") + os.urandom(150_000)
check("look: a script is not a logo", raw("/admin/api/logo", data=b"<svg onload=alert(1)>", method="PUT", c=a, kind="image/png")[0] == 400)
check("look: too large a logo refused", raw("/admin/api/logo", data=png + bytes(80_000), method="PUT", c=a, kind="image/png")[0] in (400, 413))
check("look: logo saved", raw("/admin/api/logo", data=png, method="PUT", c=a, kind="image/png")[0] == 204)
check("look: needs a login", raw("/admin/api/logo", data=png, method="PUT", c=client(), kind="image/png")[0] == 401)
page = raw(first)[1].decode(); s, image, h = raw("/logo")
check("look: page shows name, welcome and logo, escaped", "Otel &lt;b&gt;Deniz" in page and "Hoş geldiniz &amp; iyi" in page and 'src="/logo"' in page and s == 200 and image == png and h["Content-Type"] == "image/png", page)
check("look: dark text on a light button", raw("/marka.css")[1] == b":root{--brand:#ffdd00;--onbrand:#000;--deep:.3}", raw("/marka.css"))
picture = png + bytes(300_000)
check("look: unknown theme or logo size refused", [call(a, P + "/admin/api/brand", body={"name": "Otel", "color": "", "welcome": "", **x}, method="PUT")[0] for x in ({"theme": "x\"onload="}, {"logoSize": "dev"})] == [400] * 2)
def put_picture(d):
    try: return raw("/admin/api/background", data=d, method="PUT", c=a, kind="image/png")[0]
    except urllib.error.URLError: return 413  # The server refuses by size and hangs up while the file is still being sent.
check("look: background saved, too large or not a picture refused", put_picture(picture) == 204 and put_picture(b"<svg>") == 400 and put_picture(picture + bytes(200_000)) in (400, 413) and raw("/arkaplan")[1] == picture)
check("look: the picture shows in its own theme only", "/arkaplan" not in raw(first)[1].decode() and 'class="tema-sade"' in raw(first)[1].decode())
call(a, P + "/admin/api/brand", body={"name": "Otel", "color": "#ffdd00", "welcome": "", "theme": "foto", "logoSize": "buyuk"}, method="PUT"); page = raw(first)[1].decode(); at = re.search(r'src="(/arkaplan\?v=[0-9a-f]{12})"', page)
check("look: theme, logo size and background on the page", 'class="tema-foto"' in page and 'class="logo buyuk"' in page and at and raw(at[1])[1] == picture, page)
s, data, h = raw("/admin/api/preview?name=Taslak&color=%23112233&theme=koyu&logoSize=kucuk&welcome=", c=a); shown = data.decode()
check("look: preview shows what is not saved, in a frame of the panel only", s == 200 and "Taslak" in shown and "tema-koyu" in shown and "renk=112233" in shown and h["X-Frame-Options"] == "SAMEORIGIN" and "frame-ancestors 'self'" in h["Content-Security-Policy"] and "Taslak" not in raw(first)[1].decode(), h)
check("look: preview needs a login, colour is checked", raw("/admin/api/preview", c=client())[0] == 401 and b"112233" in raw("/marka.css?renk=112233")[1] and b"url" not in raw("/marka.css?renk=url(x)")[1])
check("look: panel login page gets name and logo only", json.loads(raw("/admin/gorunum", c=client())[1]) == {"name": "Otel", "logo": True})
check("look: guest pages cannot be framed", raw(first)[2]["X-Frame-Options"] == "DENY")
check("look: background removed", raw("/admin/api/background", method="DELETE", c=a)[0] == 204 and raw("/arkaplan")[0] == 404)
check("look: logo removed, name back", raw("/admin/api/logo", method="DELETE", c=a)[0] == 204 and raw("/logo")[0] == 404 and call(a, P + "/admin/api/brand", body={"name": "Misafir WiFi", "color": "", "welcome": ""}, method="PUT")[0] == 204)
day = sql("SELECT (now() AT TIME ZONE 'Europe/Istanbul')::date"); span = f"?from={day}&to={day}"
r = json.loads(call(a, P + "/admin/api/report" + span)[1]); n = int(sql("SELECT count(*) FROM radacct"))
check("report: parts add up to the total", r["total"]["sessions"] >= 4 and all(sum(x["sessions"] for x in r[k]) == r["total"]["sessions"] for k in ("days", "hours", "sites", "methods")), r)
check("report: login methods", {"SMS", "Kullanıcı adı"} <= {x["label"] for x in r["methods"]}, r["methods"])
s, data, h = raw("/admin/api/report.csv" + span, c=a); text = data.decode("utf-8-sig")
check("report: file for Excel", s == 200 and data[:3] == b"\xef\xbb\xbf" and text.startswith('"Başladı";"Bitti"') and phone in text and "Ayşe Yılmaz" in text, text[:300])
check("report: needs a login and a sane range", call(client(), P + "/admin/api/report.csv" + span)[0] == 401 and call(a, P + "/admin/api/report?from=2020-01-01&to=2026-01-01")[0] == 400)

# Time, speed, quota and landing page
def rules(**more): return call(a, P + "/admin/api/policy", body={"minutes": 480, "redirect": "", "downMbps": 0, "upMbps": 0, "quotaMb": 0, **more}, method="PUT")
bad = [{"minutes": 45}, {"redirect": "javascript:alert(1)"}, {"redirect": "ftp://ornek.com"}, {"redirect": "https://a@ornek.com"}, {"downMbps": -1}, {"upMbps": 5000}, {"quotaMb": 5}]
check("policy: wrong values refused", [rules(site="Otel", **x)[0] for x in bad] == [400] * len(bad))
check("policy: saved for one branch", rules(site="Otel", minutes=120, redirect="www.ornek.com/hosgeldiniz", downMbps=10, upMbps=2, quotaMb=5000)[0] == 204 and rules(site="Merkez", minutes=30, redirect="https://www.ornek.com/m")[0] == 204)
r = json.loads(call(a, P + "/admin/api/policy?site=Otel")[1]); g = json.loads(call(a, P + "/admin/api/policy")[1])
check("policy: read back, the general one unchanged", r == {"minutes": 120, "redirect": "https://www.ornek.com/hosgeldiniz", "downMbps": 10, "upMbps": 2, "quotaMb": 5000, "own": True, "methods": ["sms", "kullanici", "bilet"], "askName": False, "askReference": False, "word": "", "approval": False, "wait": 15} and g["minutes"] == 480 and not g["redirect"], (r, g))
user = json.loads(call(a, P + "/admin/api/users", body={"username": "kural", "fullName": "Kural Deneme", "password": "kural-parola"})[1])
def policy_login(page): return call(c, P + "/kullanici", {"state": fields(page)["state"], "username": "kural", "password": "kural-parola", "terms": "on"})[1]
f = fields(policy_login(visit_page("/mikrotik", MT)))
got = dict(x.split("|") for x in sql(f"SELECT attribute||'|'||value FROM radius_reply WHERE username = '{f['username']}'").splitlines())
check("policy: carried by RADIUS", got.get("Session-Timeout") == "7200" and got.get("WISPr-Bandwidth-Max-Down") == "10000000" and got.get("WISPr-Bandwidth-Max-Up") == "2000000" and got.get("Mikrotik-Rate-Limit") == "2000k/10000k"
      and int(got["Mikrotik-Total-Limit"]) + (int(got["Mikrotik-Total-Limit-Gigawords"]) << 32) == 5_000_000_000 and got.get("pfSense-Max-Total-Octets") == "4294967295", got)
check("policy: landing page goes to the router", f["dst"] == "https://www.ornek.com/hosgeldiniz" and call(c, S + "/login", f)[0] == 200, f)
page = policy_login(call(c, S + "/baglan-radius")[1])
check("policy: landing page goes to a FortiGate on the local network", fields(page).get("4Tredir") == "https://www.ornek.com/m", page)
s, page, _ = call(c, S + "/saml/login/", fields(policy_login(call(c, S + "/baglan")[1]))); check("policy: time limit chooses the FortiGate group", "misafir-30<" in page, page)
sql(f"INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, acctstarttime, acctstoptime, acctinputoctets, acctoutputoctets) VALUES ('kota', 'kota', 'kural-00000000', '10.0.0.1', now(), now(), 4999500000, 1)")
check("policy: used up quota is explained", "hakkınız doldu" in policy_login(visit_page("/mikrotik", MT)))
sql("UPDATE radacct SET username = 'kurall-00000000' WHERE acctuniqueid = 'kota'"); check("policy: other people's traffic does not count", "Doğrulandı" in policy_login(visit_page("/mikrotik", MT)))
sql("DELETE FROM radacct WHERE acctuniqueid = 'kota' OR username LIKE 'kural-%'"); call(a, P + "/admin/api/users/kural", method="DELETE")
for x in ("Otel", "Merkez"): call(a, P + "/admin/api/policy?site=" + x, method="DELETE")
check("policy: branch back to the general rules", json.loads(call(a, P + "/admin/api/policy?site=Otel")[1]) == g)

# Poster
r = json.loads(call(a, P + "/admin/api/poster?" + urllib.parse.urlencode({"ssid": 'Otel;"1"', "password": "gizli,parola"}))[1])
check("poster: codes for WiFi and portal", r["address"] == P[8:] and all(r[k]["size"] >= 29 and r[k]["path"].startswith("M4 4h1v1h-1z") for k in ("wifi", "portal")), str(r)[:300])
check("poster: short password and long name refused", [call(a, P + "/admin/api/poster?" + x)[0] for x in ("ssid=Otel&password=kisa", "ssid=" + "x" * 33)] == [400, 400])
sql("INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, acctstarttime, callingstationid) VALUES ('mac1', 'mac1', 'mac1', '10.0.0.1', now(), '02-80-69-5C-90-D6')")
check("radius: MAC address in one form", sql("SELECT callingstationid FROM radacct WHERE acctuniqueid = 'mac1'") == "02:80:69:5c:90:d6"); sql("DELETE FROM radacct WHERE acctuniqueid = 'mac1'")

# A FortiGate with external portal and RADIUS: sessions end by Disconnect-Request, and the portal holds the daily quota.
def by_radius(name):
    call(a, P + "/admin/api/users", body={"username": name, "fullName": "Radius Deneme"}); w = json.loads(call(a, P + f"/admin/api/users/{name}/password", body={})[1])["password"]
    d = client(); st = fields(call(d, S + "/baglan-radius")[1])["state"]
    st = fields(call(d, P + "/yontem", {"state": st, "to": "kullanici"})[1])["state"]
    cr = fields(call(d, P + "/kullanici", {"state": st, "username": name, "password": w, "terms": "on"})[1])
    return cr["username"], call(d, S + "/fgtauth", cr)[0]
on_gateway = lambda: json.loads(call(c, S + "/radius-oturumlar")[1])
who, s = by_radius("radkapat"); row = lambda u: next(x for x in json.loads(call(a, P + "/admin/api/sessions?q=")[1]) if x["username"] == u)
check("radius: session can be ended from the panel", s == 200 and who in on_gateway() and row(who)["closable"] and row(who)["online"], row(who))
r = call(a, P + "/admin/api/sessions/disconnect", body={"usernames": [who]}); time.sleep(1)
check("radius: the gateway ends it", r[0] == 200 and json.loads(r[1])["closed"] == 1 and who not in on_gateway() and not row(who)["online"], r)
check("radius: ended once, one record", sql(f"SELECT count(*) || ' ' || count(acctstoptime) FROM radacct WHERE username = '{who}'") == "1 1")
rules(site="Merkez", minutes=60, quotaMb=50)
full, s = by_radius("radkota"); less, s2 = by_radius("radkota2")
v = [call(c, S + f"/radius-veri?user={u}&seconds={n}", {"x": "1"})[0] for u, n in ((full, 6000), (less, 1000))]
end = time.time() + 45
while time.time() < end and full in on_gateway(): time.sleep(2)
check("radius: used up quota ends the session, others stay", s == s2 == 200 and v == [204, 204] and full not in on_gateway() and less in on_gateway(), (s, s2, v, on_gateway()))
call(a, P + "/admin/api/sessions/disconnect", body={"usernames": [less]}); call(a, P + "/admin/api/policy?site=Merkez", method="DELETE")
# Sessions the gateway has lost: no stop ever came.
def lost(name, news, started="1 hour"):
    sql(f"""INSERT INTO access_grants (username, gateway, site, terms_version, session_seconds, expires_at) VALUES ('{name}', '{S}/fgtauth', 'Merkez', 'x', 7200, now());
        INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, framedipaddress, nasporttype, acctstarttime, acctupdatetime)
        VALUES ('{name}', '{name}', '{name}', '10.10.0.1', '10.99.0.8', 'Wireless-802.11', now() - interval '{started}', now() - interval '{news}')""")
lost("radkayip", "40 minutes"); lost("radtaze", "5 minutes")
v = [call(a, P + "/admin/api/sessions/disconnect", body={"usernames": [x]})[0] for x in ("radkayip", "radtaze")]
check("radius: a session the gateway has lost is closed in the records, a fresh one is not", v == [200, 400] and sql("SELECT string_agg(username, ',') FROM radacct WHERE username IN ('radkayip', 'radtaze') AND acctstoptime IS NULL") == "radtaze", v)
sql("DELETE FROM radacct WHERE username LIKE 'rad%'; DELETE FROM access_grants WHERE username IN ('radkayip', 'radtaze')")
for x in ("radkapat", "radkota", "radkota2"): call(a, P + "/admin/api/users/" + x, method="DELETE")

# Branch staff
s, r, _ = call(a, P + "/admin/api/staff", body={"username": "otelci", "fullName": "Otel Görevlisi", "sites": ["Otel"]}); person = json.loads(r)
check("staff: account created", s == 200 and len(person["password"]) == 14, r)
check("staff: unknown branch, no branch and the name admin refused", [call(a, P + "/admin/api/staff", body={"username": u, "fullName": "Biri", "sites": x})[0] for u, x in (("biri", ["Yok"]), ("biri", []), ("admin", ["Otel"]))] == [400] * 3)
b = client()
check("staff: wrong password and unknown name refused", [call(b, P + "/admin/api/login", body={"username": u, "password": w})[0] for u, w in (("otelci", "yanlis"), ("kimse", "yanlis"), ("otelci", ""), ("otelci", open("secrets/admin_password").read()))] == [401] * 4)
check("staff: login", call(b, P + "/admin/api/login", body=person)[0] == 204)
r = json.loads(call(b, P + "/admin/api/summary")[1]); check("staff: sees only the own branch name", r["staff"] and r["sites"] == ["Otel"], r)
seen = json.loads(call(b, P + "/admin/api/sessions")[1]); every = json.loads(call(a, P + "/admin/api/sessions")[1])
check("staff: sessions of the own branch only", len(seen) == sum(x["site"] == "Otel" for x in every) and all(x["site"] == "Otel" for x in seen) and len(every) > len(seen), seen)
closed = [("GET", x) for x in ("codes", "poster?ssid=x", "sms", "sms/check", "blocked", "users", "logs", "logs/2026-01-01", "status", "staff", "brand", "preview", "policy", "traffic?day=2026-01-01&q=abc", "traffic/days", "traffic/2026-01-01/dosya", "texts", "entry", "audit", "allowed", "logs/2026-01-01/verify")] + [("PUT", "entry"), ("PUT", "texts"), ("POST", "allowed"), ("DELETE", "allowed/x")] + [("PUT", "brand"), ("PUT", "policy"), ("PUT", "logo"), ("PUT", "background"), ("PUT", "sms"), ("PUT", "users/x"), ("POST", "users"), ("POST", "staff"), ("POST", "blocked"), ("POST", "sms/test"), ("POST", "staff/otelci/password"), ("POST", "users/x/password"), ("DELETE", "logo"), ("DELETE", "background"), ("DELETE", "brand?site=Otel"), ("DELETE", "policy?site=Otel"), ("DELETE", "users/x"), ("DELETE", "blocked/x"), ("DELETE", "staff/otelci")]
got = {f"{m} {x}": call(b, P + "/admin/api/" + x, body={} if m in ("PUT", "POST") else None, method=m)[0] for m, x in closed}
check("staff: everything else is closed", set(got.values()) == {403}, {k: v for k, v in got.items() if v != 403})
# Every address of the panel must be in the list above or known to be open to staff: a new one cannot slip through.
routes = set(re.findall(r'(api|office|branch)\.Map(Get|Put|Post|Delete)\("(/[^"]+)"', "".join(open("src/" + f).read() for f in [x for x in os.listdir("src") if x.endswith(".cs")])))
open_to_staff = {(m, x) for g, m, x in routes if g == "branch"}
check("staff: open addresses are the expected ones", open_to_staff == {("Post", "/logout"), ("Get", "/summary"), ("Get", "/sessions"), ("Get", "/vouchers"), ("Post", "/vouchers"), ("Delete", "/vouchers/{code}"), ("Get", "/report"), ("Get", "/report.csv"), ("Get", "/approvals"), ("Post", "/approvals/{id}"), ("Post", "/sessions/disconnect"), ("Post", "/account/password")} and all(any(m.upper() == k and re.fullmatch(re.sub(r"\{\w+\}", "[^/]+", x[1:]), p.split("?")[0]) for k, p in closed) for g, m, x in routes if g != "branch"), sorted(routes))
def make(who, **more): return call(who, P + "/admin/api/vouchers", body={"count": 1, "label": "Şube bileti", "minutes": 60, "maxLogins": 5, **more})
check("staff: vouchers only for the own branch", make(b)[0] == 400 and make(b, site="Merkez")[0] == 400 and make(a, site="Yok")[0] == 400)
own = json.loads(make(b, site="Otel")[1])["codes"][0]; foreign = json.loads(make(a, site="Merkez")[1])["codes"][0]
check("staff: sees and cancels only own vouchers", [x["code"] for x in json.loads(call(b, P + "/admin/api/vouchers")[1])] == [own] and call(b, P + "/admin/api/vouchers/" + foreign, method="DELETE")[0] == 204 and sql(f"SELECT cancelled FROM vouchers WHERE code = '{foreign}'") == "f")
def mt_login(v): return call(c, P + "/bilet", {"state": fields(visit_page("/mikrotik", MT))["state"], "voucher": v, "terms": "on"})[1]
check("voucher works in its own branch only", "Doğrulandı" in mt_login(own) and "geçersiz" in mt_login(foreign) and "geçersiz" in voucher(own))
rb = json.loads(call(b, P + "/admin/api/report" + span)[1]); text = raw("/admin/api/report.csv" + span, c=b)[1].decode("utf-8-sig")
check("staff: report and file have the own branch only", {x["label"] for x in rb["sites"]} == {"Otel"} and rb["total"]["sessions"] >= len(seen) > 0 and phone not in text and all(x["person"] in text for x in seen), (rb, text[:400]))
call(a, P + "/admin/api/brand", body={"name": "Otel Deniz", "color": "#112233", "welcome": "", "site": "Otel"}, method="PUT"); raw("/admin/api/logo?site=Otel", data=png, method="PUT", c=a, kind="image/png")
page = visit_page("/mikrotik", MT); later = call(c, P + "/yontem", {"state": fields(page)["state"], "to": "bilet"})[1]
check("look: a branch has its own", all("Otel Deniz" in x and 'src="/logo?sube=Otel"' in x and "/marka.css?sube=Otel" in x for x in (page, later)) and b"#112233" in raw("/marka.css?sube=Otel")[1] and raw("/logo?sube=Otel")[1] == png, page)
check("look: other branches keep the general one", "Otel Deniz" not in raw(first)[1].decode() and raw("/logo")[0] == 404 and raw("/marka.css?sube=Yok")[1] == b"")
call(a, P + "/admin/api/brand?site=Otel", method="DELETE"); check("look: branch back to the general one", "Otel Deniz" not in visit_page("/mikrotik", MT) and raw("/logo?sube=Otel")[0] == 404)
call(a, P + "/admin/api/staff/otelci", method="DELETE"); check("staff: a removed account is out at once", call(b, P + "/admin/api/sessions")[0] == 401)
if PROJECT != "hotspot": sql(f"DELETE FROM radacct WHERE username LIKE 'bilet-{own.lower()}%'")

# Pages after FortiLogger: ways to log in, questions, approval, lists, roles, closing sessions, texts, administrators' log
def patient(*a, **k):  # Logins share a limit of ten per minute.
    for _ in range(14):
        r = call(*a, **k)
        if r[0] != 429: break
        time.sleep(5)
    return r
mark = sql("SELECT coalesce(max(radacctid), 0) FROM radacct")
def get(who, x): return json.loads(call(who, P + "/admin/api/" + x)[1])
def saml(): return call(c, S + "/baglan")[1]
def ask(page, number, **more): return call(c, P + "/kod", {"state": fields(page)["state"], "phone": number, "terms": "on", **more})[1]
def answer_code(page, number): return call(c, P + "/giris", {"state": fields(page)["state"], "code": code("90" + number)})[1]
def poll(page): return call(c, P + "/bekle", {"state": fields(page)["state"]})[1]
check("rules: wrong ways, waiting time and word refused", [rules(site="Merkez", **x)[0] for x in ({"methods": []}, {"methods": ["sms", "sms"]}, {"methods": ["x"]}, {"wait": 7}, {"word": "x" * 41})] == [400] * 5)
rules(site="Merkez", methods=["bilet", "kullanici"]); page = saml()
check("rules: the first way opens, a closed one is not offered", "Bilet ile giriş" in page and "SMS kodu ile" not in page and "Kullanıcı adı ile" in page, page)
check("rules: a closed way cannot be used", "Bilet ile giriş" in ask(page, new_phone()) and "Bilet ile giriş" in call(c, P + "/yontem", {"state": fields(page)["state"], "to": "sms"})[1])
rules(site="Merkez", askName=True, askReference=True, word="Işık", approval=True, wait=5); page = saml(); g1 = new_phone(); full = {"name": " Zeynep  Çağlar ", "reference": "Muhasebe", "word": "ıŞIK"}
check("rules: the form asks for name, visit and word", all(x in page for x in ('name="name"', 'name="reference"', 'name="word"')), page)
check("rules: each answer is checked", ["Adınızı ve" in ask(page, g1, **{**full, "name": "Zeynep"}), "Kimi ziyarete geldiğinizi" in ask(page, g1, **{**full, "reference": ""}), "Gizli kelime yanlış" in ask(page, g1, **{**full, "word": "isik"})] == [True] * 3)
wait = answer_code(ask(page, g1, **full), g1)
check("approval: a right code leads to the waiting page", "Onay bekleniyor" in wait and "Onay bekleniyor" in poll(wait), wait)
mine = lambda: next(x for x in get(a, "approvals") if x["phone"] == "90" + g1)
q = mine(); check("approval: the panel shows who waits", q["state"] == "waiting" and q["person"] == "Zeynep Çağlar" and q["reference"] == "Muhasebe" and q["site"] == "Merkez" and get(a, "summary")["counts"]["pending"] == 1, q)
def decide(who, id, **x): return call(who, P + "/admin/api/approvals/" + id, body=x)[0]
check("approval: only listed times, an unknown request refused", [decide(a, q["id"], approve=True, minutes=7), decide(a, q["id"]), decide(a, "0" * 8 + "-0000-0000-0000-" + "0" * 12, approve=False)] == [400] * 3)
check("approval: yes, once", decide(a, q["id"], approve=True, minutes=120) == 204 and decide(a, q["id"], approve=False) == 400)
page = poll(wait); s, inside, _ = call(c, S + "/saml/login/", fields(page))
check("approval: the guest goes online for the chosen time", s == 200 and "misafir-120<" in inside, inside)
check("approval: the page works once", "zamanında" in poll(wait))
r = get(a, "sessions?q=zeynep&state=online"); check("session: name, visit, way, approver and time are kept", len(r) == 1 and (r[0]["person"], r[0]["reference"], r[0]["method"], r[0]["approvedBy"], r[0]["seconds"]) == ("Zeynep Çağlar", "Muhasebe", "SMS", "admin", 7200), r)
z = r[0]; check("sessions: search by MAC, IP, way, branch and state", all(any(x["username"] == z["username"] for x in get(a, "sessions?" + u)) == want for u, want in ((f"q={z['mac'].replace(':', '-').upper()}", 1), (f"q={z['ip']}", 1), ("method=SMS&site=Merkez", 1), ("method=Bilet", 0), ("site=Otel", 0), ("state=offline", 0))), z)
sql("UPDATE otp_challenges SET created_at = created_at - interval '2 minutes'")
check("approval: the same guest does not wait twice", "Doğrulandı" in answer_code(ask(saml(), g1, **full), g1))
g2, g3 = new_phone(), new_phone(); wait = answer_code(ask(saml(), g2, **full), g2); decide(a, next(x for x in get(a, "approvals") if x["phone"] == "90" + g2)["id"], approve=False)
check("approval: no is told to the guest", "onaylamadı" in poll(wait))
def lists(kind, **x): return call(a, P + "/admin/api/" + kind, body=x)[0]
check("white list: several numbers, wrong ones refused", lists("allowed", phone=f"0{g3}, {new_phone()}", note="Personel") == 204 and lists("allowed", phone=f"{g3},123") == 400 and len(get(a, "allowed")) == 2)
check("white list: no waiting, the code is still asked for", "Doğrulandı" in answer_code(ask(saml(), g3, **full), g3))
check("lists: black beats white", lists("blocked", phone=g3, reason="x") == 204 and len(get(a, "allowed")) == 1 and lists("allowed", phone=g3) == 400 and "başvurun" in ask(saml(), g3, **full))
wait = answer_code(ask(saml(), g4 := new_phone(), **full), g4); lists("blocked", phone=g4); decide(a, next(x for x in get(a, "approvals") if x["phone"] == "90" + g4)["id"], approve=True, minutes=60)
check("approval: a number blocked meanwhile stays out", "zamanında" in poll(wait))
call(a, P + "/admin/api/policy?site=Merkez", method="DELETE")
# A blocked device: refused at once where the gateway names it, closed after the login on a FortiGate.
page = visit_page("/mikrotik", MT); mac = MT["mac"].lower()
check("black list: a device, in any spelling", lists("blocked", mac=mac.replace(":", "-").upper(), reason="cihaz") == 204 and lists("blocked", mac="02:00") == 400 and any(x["mac"] == mac for x in get(a, "blocked")))
check("black list: the device gets no code and no login", "Bu cihaz" in ask(page, new_phone()) and "Bu cihaz" in call(c, P + "/bilet", {"state": fields(page)["state"], "voucher": "ABCDEFGH", "terms": "on"})[1])
call(a, P + "/admin/api/blocked/" + mac, method="DELETE"); check("black list: device taken off", "Kodu yazın" in ask(page, new_phone()))
def online(number): page = answer_code(ask(saml(), number), number); call(c, S + "/saml/login/", fields(page)); return get(a, "sessions?q=" + number)[0]
o1, o2, o3 = online(new_phone()), online(new_phone()), online(new_phone())
def close(who, **x): return call(who, P + "/admin/api/sessions/disconnect", body=x)
check("close: one session", close(a, usernames=[o1["username"]])[0] == 200 and [get(a, "sessions?q=" + x["phone"][2:])[0]["online"] for x in (o1, o2)] == [False, True])
check("close: nothing chosen, unknown or already closed", [close(a)[0], close(a, usernames=[])[0], close(a, usernames=["yok"])[0], close(a, usernames=[o1["username"]])[0]] == [400] * 4)
lists("blocked", mac=o2["mac"]); key = {"X-Hotspot-Key": open("secrets/webhook_secret").read().strip(), "X-Hotspot-Gateway": "localhost"}
urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls)).open(urllib.request.Request(P + "/gateway/event", f'logid="0102043039" srcip={o2["ip"]} user="{o2["username"]}"'.encode(), key)).close()
check("black list: a FortiGate guest is closed as soon as the device is known", get(a, "sessions?q=" + o2["phone"][2:])[0]["online"] is False)
# Roles
people = {}
for name, role in (("mudur", "ofis"), ("ikinci", "super"), ("merkezci", "hotspot")):
    s, r, _ = call(a, P + "/admin/api/staff", body={"username": name, "fullName": "Panel Kişisi", "role": role, "sites": ["Kafe"] if role == "hotspot" else []}); people[name] = (client(), json.loads(r)); patient(people[name][0], P + "/admin/api/login", body=people[name][1])
m, k, h = (people[x][0] for x in ("mudur", "ikinci", "merkezci"))
check("roles: unknown role refused", call(a, P + "/admin/api/staff", body={"username": "biri", "fullName": "Biri Kişi", "role": "root"})[0] == 400)
check("roles: office sees every branch but no settings", get(m, "summary")["role"] == "ofis" and get(m, "summary")["sites"] == get(a, "summary")["sites"] and [call(m, P + "/admin/api/" + x)[0] for x in ("sessions", "users", "codes", "blocked", "allowed", "logs", "status", "traffic/days", "sms", "policy", "brand", "texts", "staff", "audit", "preview")] == [200] * 8 + [403] * 7)
check("roles: a second super administrator may do everything", [call(k, P + "/admin/api/" + x)[0] for x in ("sms", "policy", "staff", "audit")] == [200] * 4)
check("roles: a branch cannot close or approve for others", close(h, usernames=[o3["username"]])[0] == 400 and close(h, all=True)[0] == 400 and get(h, "approvals") == [] and decide(h, q["id"], approve=False) == 400 and get(a, "sessions?q=" + o3["phone"][2:])[0]["online"])
pw = people["merkezci"][1]["password"]
check("own password: the old one and a length are needed", [patient(h, P + "/admin/api/account/password", body=x)[0] for x in ({"old": "x", "password": "yeni-parola-1"}, {"old": pw, "password": "kisa"})] == [400] * 2 and patient(a, P + "/admin/api/account/password", body={"old": "x", "password": "yeni-parola-1"})[0] == 400)
check("own password: changed, open sessions end", patient(h, P + "/admin/api/account/password", body={"old": pw, "password": "yeni-parola-1"})[0] == 204 and call(h, P + "/admin/api/summary")[0] == 401)
check("close: every session at once", close(a, all=True)[0] == 200 and get(a, "sessions?q=" + o3["phone"][2:])[0]["online"] is False)
# Texts
def words(**x): return call(a, P + "/admin/api/texts", body={"sms": "", "tr": "", "en": "", **x}, method="PUT")[0]
check("texts: SMS without a place for the code, too long, English only refused", [words(sms="Kodunuz yok"), words(sms="#KOD#" + "x" * 150), words(en="Terms")] == [400] * 3)
check("texts: saved", words(sms="Deniz Otel kodunuz: #KOD#", tr="Birinci paragraf\n<b>\n\n# Başlık\nİkinci", en="First") == 204)
page = call(c, P + "/kosullar")[1]; version = get(a, "texts")["version"]; g5 = new_phone(); page2 = answer_code(ask(saml(), g5), g5)
check("texts: guests see the own terms, marks are not HTML", "Birinci paragraf\n&lt;b&gt;" in page and "<h2>Başlık</h2>" in page and "TASLAK" not in page, page)
check("texts: the SMS has the own wording, the login names the version", "Doğrulandı" in page2 and "Deniz Otel" in compose("logs", "--tail", "200", "app") and version != "2026-12" and sql(f"SELECT terms_version FROM access_grants WHERE phone = '90{g5}'") == version and sql(f"SELECT count(*) FROM settings WHERE key = 'terms:{version}'") == "1", version)
shown = {x: call(a, P + "/admin/api/preview?dil=en&sayfa=" + x)[1] for x in ("sms", "mesaj", "kod", "kullanici", "bilet", "onay", "kosullar")}
check("preview: every page, in the chosen language", all(w in shown[x] for x, w in (("sms", "Mobile number"), ("mesaj", "Deniz Otel kodunuz: 482913"), ("kod", "Enter the code"), ("kullanici", "Account login"), ("bilet", "Voucher login"), ("onay", "Waiting for approval"), ("kosullar", "First"))), shown)
words(); check("texts: back to the built-in ones", "TASLAK" in call(c, P + "/kosullar")[1] and get(a, "texts")["version"] == "2026-12")
# Reports by filter, administrators' log
r = get(a, "report" + span + "&site=Merkez&method=SMS"); full_report = get(a, "report" + span)
check("report: filters, busiest guests and devices, SMS", {x["label"] for x in r["sites"]} == {"Merkez"} and {x["label"] for x in r["methods"]} == {"SMS"} and r["sms"] is None and any(x["name"] == "Zeynep Çağlar" for x in r["people"]) and r["devices"] and full_report["total"]["people"] >= len(full_report["people"]) > 5 and full_report["sms"][0]["asked"] >= full_report["sms"][0]["verified"] > 0, r)
log = get(a, "audit"); lines = [(x["who"], x["action"], x["ok"], x["detail"]) for x in log]; text = json.dumps(log, ensure_ascii=False)
def logged(who, action, ok, part): return any(w == who and t == action and o == ok and part in d for w, t, o, d in lines)
check("log: who did what", all(logged(*x) for x in (("admin", "Misafir onayı", True, "90" + g1), ("admin", "Oturum kapatma", True, "hepsi: evet"), ("merkezci", "Oturum kapatma", False, "Kapatılacak"), ("admin", "Panel kullanıcısı ekleme", True, "rol: ofis"), ("merkezci", "Panele giriş", True, ""), ("admin", "Oturum dosyası indirme", True, "başlangıç"), ("admin", "Metinler", True, ""))), lines[:12])
check("log: no password or secret word in it", not any(x in text for x in (pw, "yeni-parola-1", "Işık", people["mudur"][1]["password"], open("secrets/admin_password").read())))
check("log: search, and it cannot be changed", all("Misafir onayı" == x["action"] for x in get(a, "audit?q=" + urllib.parse.quote("misafir onay"))) and get(a, "audit?to=2020-01-01") == [] and call(a, P + "/admin/api/audit", method="DELETE")[0] == 405)
r = get(a, "status")["setup"]; check("dashboard: setup steps", {x["name"]: x["ok"] for x in r}["Oturum kapatma"] and not {x["name"]: x["ok"] for x in r}["Koşullar ve KVKK metni"] and len(r) == 10, r)
for x in people: call(a, P + "/admin/api/staff/" + x, method="DELETE")
sql(f"DELETE FROM blocked_macs; DELETE FROM approvals; DELETE FROM radacct WHERE radacctid > {mark} AND (nasporttype = 'SAML' OR username LIKE '90%')")

# Status page
r = json.loads(call(a, P + "/admin/api/status")[1]); steps = [(x["ok"], x["text"]) for x in r["steps"]]
import datetime
times = [datetime.datetime.fromisoformat(x["at"]) for x in r["steps"]]  # As text the order differs: trailing zeros are left out.
def has(ok, text): return any(o == ok and t.startswith(text) for o, t in steps)
check("status needs a login", call(c, P + "/admin/api/status")[0] == 401)
check("status: steps in time order, newest first", len(steps) > 20 and times == sorted(times, reverse=True), times)
for ok, text in ((True, "Doğrulandı"), (True, "FortiGate oturumu açtı (10.20."), (True, "Giriş sayfası açıldı"), (True, "RADIUS onayladı"), (True, "İnternet açıldı"), (False, "Bilet geçersiz"), (False, "Ağ geçidi girişi kabul etmedi"), (False, "/watchguard isteği reddedildi")):
    check(f"status: shows '{text}'", has(ok, text), steps)
check("status: steps carry no phone number", not any(p in json.dumps(r["steps"]) for p in (phone, p2, p3, p4)), steps)
checks = {x["name"]: x["ok"] for x in r["checks"]}
check("status: SMS test mode and temporary certificate are reported", len(checks) == 10 and not any(checks[x] for x in ("SMS", "Test ağ geçidinin sertifikası")), r["checks"])
check("status: local portal with its certificate, encryption and gateway link", all(checks[x] for x in ("Portal yerel ağda açılıyor", "Giriş şifrelemesi", "FortiGate bağlantısı")) and r["setup"][0]["ok"], r["checks"])
kinds = {x["name"]: x for x in r["gateways"]}
check("status: gateways with last page and login", kinds["Otel"]["kind"] == "mikrotik" and kinds["Otel"]["visit"] and kinds["Kafe"]["visit"], r["gateways"])

# Guests' port in the local network. After the status page, which shows only the latest 150 steps.
def local_guests():
    G = f"https://localhost:{os.environ['GUEST_PORT']}"
    local = urllib.request.build_opener(urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile="certs/portal/root.crt")))
    s, page, _ = call(local, G + "/")
    check("guests' port: whole certificate chain, portal opens", s == 200 and "İnternete bağlan" in page, page)
    check("guests' port: no panel, no relay", [call(local, G + p)[0] for p in ("/admin", "/ADMIN.js", "/admin/api/login", "/admin/api/summary", "/relay/netgsm")] == [404] * 5)
    def capport(): return json.loads(call(local, G + "/.well-known/captive-portal")[1])
    check("captive portal API before the login", capport() == {"captive": True, "user-portal-url": P + "/wifi"}, capport())
    me = re.findall(r"API asked by: (\S+) captive", compose("logs", "app"))[-1]
    def fake_login(ip, started="1 minute", news="1 minute"):
        sql(f"""DELETE FROM radacct WHERE username = 'capport'; DELETE FROM access_grants WHERE username = 'capport';
            INSERT INTO access_grants (username, gateway, terms_version, session_seconds, expires_at, quota_bytes) VALUES ('capport', 'x', 'x', 3600, now(), 5000000);
            INSERT INTO radacct (acctsessionid, acctuniqueid, username, nasipaddress, framedipaddress, acctstarttime, acctupdatetime, acctinputoctets, acctoutputoctets)
            VALUES ('capport', 'capport', 'capport', '10.0.0.1', '{ip}', now() - interval '{started}', now() - interval '{news}', 1000000, 1500000)""")
    fake_login(me); r = capport()
    check("captive portal API after the login: time and quota left", r["captive"] is False and 3500 < r["seconds-remaining"] <= 3540 and r["bytes-remaining"] == 2500000, r)
    fake_login("10.99.0.9"); check("captive portal API: another device's login does not count", capport()["captive"] is True)
    fake_login(me, "2 hours"); check("captive portal API: time is over", capport()["captive"] is True)
    fake_login(me, "50 minutes", "40 minutes"); check("captive portal API: gateway silent for too long", capport()["captive"] is True)
    fake_login(me); sql("UPDATE radacct SET acctstoptime = now() WHERE username = 'capport'"); check("captive portal API: session closed", capport()["captive"] is True)
    fake_login(me); raw = compose("exec", "-T", "app", "bash", "-c", r"exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET /.well-known/captive-portal HTTP/1.0\r\nCF-Connecting-IP: " + me + r"\r\n\r\n' >&3; cat <&3")
    check("captive portal API through the tunnel stays captive", '"captive":true' in raw, raw)
    sql("DELETE FROM radacct WHERE username = 'capport'; DELETE FROM access_grants WHERE username = 'capport'")
    H = f"http://localhost:{os.environ['GUEST_HTTP_PORT']}"
    def head(path, data=None):
        try:
            with nr.open(urllib.request.Request(H + path, data)) as x: return x.status, None, dict(x.headers)
        except urllib.error.HTTPError as e: return e.code, e.headers["Location"], dict(e.headers)
    def entry(scheme): return call(a, P + "/admin/api/entry", body={"scheme": scheme}, method="PUT")[0]
    check("plain port: leads to HTTPS, also a form", head("/?a=1&b=2")[:2] == (307, P + "/?a=1&b=2") and head("/kod", b"x=1")[0] == 307, head("/?a=1&b=2"))
    check("plain port: only the administrator switches it", call(client(), P + "/admin/api/entry", body={"scheme": "http"}, method="PUT")[0] == 401 and entry("ftp") == 400 and entry("http") == 204)
    s, _, h = head("/"); check("status: warns while the portal is on HTTP", [x["ok"] for x in get(a, "status")["checks"] if x["name"] == "Giriş şifrelemesi"] == [False])
    check("plain port: portal opens without TLS and without HSTS", s == 200 and "Strict-Transport-Security" not in h, (s, h))
    check("plain port: no panel, relay or gateway events", [head(p)[0] for p in ("/admin", "/ADMIN.js", "/admin/api/login", "/relay/netgsm", "/gateway/event")] == [404] * 5)
    user = "duz" + new_phone(); pw = json.loads(call(a, P + "/admin/api/users", body={"username": user, "fullName": "Düz Deneme"})[1])["password"]
    try: nr.open(S + "/baglan-radius")
    except urllib.error.HTTPError as e: query = urllib.parse.urlparse(e.headers["Location"]).query
    page = call(c, H + "/?" + query)[1]
    page = call(c, H + "/yontem", {"state": fields(page)["state"], "to": "kullanici"})[1]
    page = call(c, H + "/kullanici", {"state": fields(page)["state"], "username": user, "password": pw, "terms": "on"})[1]
    check("plain port: the login goes on to the gateway over HTTPS", f'action="{S}/fgtauth"' in page, page)
    s, page, _ = call(c, S + "/fgtauth", fields(page)); check("plain port: guest is online", s == 200 and user in page, page)
    check("plain port: switch is in the log, back to HTTPS", "bağlantı: http" in call(a, P + "/admin/api/audit")[1] and entry("https") == 204 and head("/")[0] == 307)
    sql(f"DELETE FROM radacct WHERE username LIKE '{user}%'; DELETE FROM access_grants WHERE username LIKE '{user}%'")
if os.path.exists("certs/portal/root.crt"): local_guests()

# Move the sessions to the past and let the job seal those days.
if PROJECT != "hotspot":
    import time
    for _ in range(90):  # The gateway test runs at the same time and needs the portal until it ends.
        if os.path.exists("gateway.done") or "WAIT_GATEWAY" not in os.environ: break
        time.sleep(1)
    sql(f"DELETE FROM radacct WHERE nasporttype = 'WatchGuard' OR username LIKE 'bilet-{other.lower()}%'")
    sql("UPDATE radacct SET acctstarttime = acctstarttime - interval '2 days', acctstoptime = acctstoptime - interval '1 day' WHERE NOT coalesce(framedipaddress << '10.50.0.0/15', false)")  # The rows of the gateway and RadSec tests stay today.
    old = [(datetime.date.today() - datetime.timedelta(days=n)).isoformat() for n in (5, 3)]  # Unsealed traffic files, with a day without traffic between them.
    for n, d in enumerate(old): open(f"logs/trafik-{d}.csv", "w").write("bitis,cihaz\n" + f"{d}T10:00:00+03:00,otel,ziyaretci\n" * (n + 2))
    lost("radkesik", "150 minutes", "3 hours"); lost("radsuruyor", "1 minute", "3 hours"); lost("radacik", "50 minutes")
    g = client(); waiting = fields(start(g))["state"]
    compose("restart", "app"); compose("up", "-d", "--wait", "app")
    import hashlib, time; time.sleep(4)
    check("restart: the administrator stays signed in", call(a, P + "/admin/api/summary")[0] == 200)
    check("restart: a guest's open login page still works", "kabul edin" in call(g, P + "/kod", {"state": waiting, "phone": new_phone()})[1])
    check("restart: the keys are sealed in the database", sql("SELECT count(*) > 0 AND bool_and(position('masterKey'::bytea IN value) = 0) FROM settings WHERE key LIKE 'oturum-anahtari:%'") == "t")
    v = sql("SELECT string_agg(username || ' ' || coalesce(acctterminatecause || ' ' || extract(epoch FROM acctstoptime - acctstarttime)::int, '-'), ',' ORDER BY username) FROM radacct WHERE username IN ('radkesik', 'radsuruyor', 'radacik')")
    check("records: a lost session ends at its time limit, a reporting or unfinished one stays", v == "radacik -,radkesik Assumed-Timeout 7200,radsuruyor -", v)
    r = [x.split("|") for x in sql("SELECT day, row_count, prev_sha256, sha256 FROM log_seals ORDER BY day").splitlines()]
    files = [compose("exec", "-T", "app", "cat", f"/logs/hotspot-{x[0]}.csv").encode() for x in r]
    # Shortly after midnight the lost sessions from above belong to yesterday as well.
    rows = [f.decode().splitlines()[2:] for f in files]
    check("finished days are sealed", [len([x for x in day if ",rad" not in x]) for day in rows] == [2, 2] and [x[1] for x in r] == [str(len(day)) for day in rows], rows)
    check("hash chain is valid", bool(r) and all(hashlib.sha256(f).hexdigest() == x[3] and x[2].encode() in f for f, x in zip(files, r)) and r[1][2] == r[0][3], r)
    check("log names the guest", b"90" + phone.encode() in files[0] and "Ayşe Yılmaz".encode() in files[0], files[:1])
    a = client(); call(a, P + "/admin/api/login", body={"password": open("secrets/admin_password").read()})
    for _ in range(20):
        t = json.loads(call(a, P + "/admin/api/traffic/days")[1])
        if len(t) == 2 and all(x["stamped"] for x in t) and all(os.path.exists(f"logs/hotspot-{x[0]}.csv.tsr") for x in r): break
        time.sleep(1)
    import gzip
    seals = [open(f"logs/trafik-{d}.muhur.txt", "rb").read() for d in old]; packed = [open(f"logs/trafik-{d}.csv.gz", "rb").read() for d in old]
    check("traffic: finished days packed and sealed in a chain", [x["rows"] for x in t] == [3, 2] and hashlib.sha256(seals[0]).hexdigest().encode() in seals[1] and all(hashlib.sha256(p).hexdigest().encode() in s for p, s in zip(packed, seals)) and not os.path.exists(f"logs/trafik-{old[0]}.csv"), t)
    check("traffic: packed days can be searched and downloaded", len(json.loads(call(a, P + f"/admin/api/traffic?day={old[0]}&q=ziyaretci")[1])["rows"]) == 2 and gzip.decompress(raw(f"/admin/api/traffic/{old[0]}/dosya", c=a)[1]).count(b"\n") == 3)
    check("traffic: files need a login", raw(f"/admin/api/traffic/{old[0]}/dosya", c=client())[0] == 401)
    def sound(d): return json.loads(call(a, P + f"/admin/api/logs/{d}/verify")[1])
    check("5651: the panel finds the closed days sound", all(sound(x[0])["ok"] for x in r) and call(a, P + "/admin/api/logs/2020-01-01/verify")[0] == 404)
    def stamp_ok(f): return subprocess.run(["openssl", "ts", "-verify", "-data", f, "-in", f + ".tsr", "-CAfile", "certs/tsa/ca.crt"], capture_output=True, text=True)
    files = [f"logs/hotspot-{x[0]}.csv" for x in r] + [f"logs/trafik-{d}.muhur.txt" for d in old]
    check("time stamps are valid by openssl's own check", all("Verification: OK" in stamp_ok(f).stdout + stamp_ok(f).stderr for f in files), [stamp_ok(f).stderr for f in files])
    open(files[0], "a").write("sonradan"); check("a changed file no longer matches its stamp", stamp_ok(files[0]).returncode != 0)
    check("5651: the panel reports a changed file", sound(r[0][0])["ok"] is False and sound(r[1][0])["ok"], sound(r[0][0]))
    # The second copy of the backups (deploy/backup.sh). kopya/ stands for the other disk.
    def copy_state(): return {x["name"]: x for x in json.loads(call(a, P + "/admin/api/status")[1])["checks"]}
    def backup(): return compose("exec", "-T", "backup", "sh", "/backup.sh", "once")
    v = copy_state(); check("backup: the panel knows the dump, and that the other disk is missing", v["Yedek"]["ok"] and not v["Yedeğin ikinci kopyası"]["ok"] and "bağlı değil" in v["Yedeğin ikinci kopyası"]["text"] and os.listdir("kopya") == [], v)
    sealed = [f"hotspot-{x[0]}.csv" for x in r]; good = open(f"logs/{sealed[1]}", "rb").read()
    open(files[0], "wb").write(open(files[0], "rb").read()[:-len("sonradan")])
    open("kopya/.hotspot-yedek", "w").close(); os.makedirs("kopya/kayitlar"); open("kopya/kayitlar/trafik-2020-01-01.csv.gz", "w").close(); open("kopya/kayitlar/baska.txt", "w").close()
    open("logs/trafik-2099-01-01.csv", "w").write("bir\n"); backup()
    kept = sorted(os.listdir("kopya/kayitlar")); wanted = sorted([f for f in os.listdir("logs") if f.startswith(("hotspot-", "trafik-"))] + ["baska.txt"])
    v = copy_state()["Yedeğin ikinci kopyası"]
    check("backup: dumps and every log file are on the other disk, expired days are not", v["ok"] and kept == wanted and all(open(f"kopya/kayitlar/{f}", "rb").read() == open(f"logs/{f}", "rb").read() for f in kept if f != "baska.txt") and sorted(os.listdir("kopya/veritabani")) == sorted(f for f in os.listdir("backups") if f.endswith(".dump")), (v, kept, wanted))
    open("logs/trafik-2099-01-01.csv", "a").write("iki\n"); open(f"logs/{sealed[1]}", "wb").write(b"X" + good[1:]); backup()
    v = copy_state()["Yedeğin ikinci kopyası"]
    check("backup: a closed day changed later is reported and its copy stays", not v["ok"] and sealed[1] in v["text"] and sealed[0] not in v["text"] and open(f"kopya/kayitlar/{sealed[1]}", "rb").read() == good, v)
    check("backup: the open traffic file grows in the copy", open("kopya/kayitlar/trafik-2099-01-01.csv").read() == "bir\niki\n")
    open(f"logs/{sealed[1]}", "wb").write(good); os.rename("logs/trafik-2099-01-01.csv", "logs/trafik-2099-01-01.csv.gz"); backup()
    check("backup: the packed file replaces the open one, and the report ends", copy_state()["Yedeğin ikinci kopyası"]["ok"] and [f for f in os.listdir("kopya/kayitlar") if "2099" in f] == ["trafik-2099-01-01.csv.gz"], copy_state())
    # A new password in the file has to end the sessions, now that they outlive a restart.
    open("secrets/admin_password", "w").write("yeni-ana-parola-1"); compose("restart", "app"); compose("up", "-d", "--wait", "app")
    check("restart: a new main password ends the old sessions", call(a, P + "/admin/api/summary")[0] == 401 and call(client(), P + "/admin/api/login", body={"password": "yeni-ana-parola-1"})[0] == 204)
print(f"\n{failed} failed"); sys.exit(bool(failed))
