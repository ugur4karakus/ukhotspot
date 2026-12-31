using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace Hotspot;

/// <summary>Test only: behaves like a FortiGate captive portal, with real RADIUS packets to FreeRADIUS.</summary>
public static class GatewaySimulator
{
    private sealed record Guest(string User, string Mac, string Ip, string Session, DateTime Start);

    /// <summary>Who is signed in on the "FortiGate", by address; one of them is not a guest.</summary>
    private static readonly ConcurrentDictionary<string, (string User, string Group)> signedIn = new ConcurrentDictionary<string, (string User, string Group)>(new Dictionary<string, (string, string)> { ["10.20.0.1"] = ("misafir1-00000001", "misafir-480"), ["10.20.0.2"] = ("misafir2-00000002", "misafir-60"), ["10.20.0.3"] = ("misafir3-00000003", "misafir-60"), ["10.0.0.9"] = ("ofis-calisani", "SSLVPN") });
    public static void Map(WebApplication app)
    {
        // A time stamp authority for the end-to-end test (certs/tsa is made by tests/run.sh).
        app.MapPost("/tsa", async (HttpContext http) =>
        {
            var query = Path.GetTempFileName(); var reply = query + ".tsr";
            await using (var file = File.Create(query)) await http.Request.Body.CopyToAsync(file);
            using var run = System.Diagnostics.Process.Start("openssl", ["ts", "-reply", "-config", "/certs/tsa/tsa.cnf", "-queryfile", query, "-out", reply]);
            await run.WaitForExitAsync();
            return Results.File(await File.ReadAllBytesAsync(reply), "application/timestamp-reply");
        });
        var portal = app.Configuration["PORTAL_URL"]!;
        var self = app.Configuration["GATEWAY_ORIGINS"]!.Split(',', '|')[0];
        var secret = Encoding.UTF8.GetBytes(HotspotOptions.Secret("radius_secret"));
        var pending = new ConcurrentDictionary<string, (string Mac, string Ip)>();
        var online = new ConcurrentDictionary<string, Guest>();

        app.MapGet("/", () => Html("""
            <h1>FortiGate simülatörü</h1><p>Misafir cihazı WiFi'a bağlanmış gibi davranır.</p>
            <p><a href="/baglan">Misafir olarak bağlan (SAML, bulut)</a></p><p><a href="/baglan-radius">Misafir olarak bağlan (RADIUS, yerel ağ)</a></p>
            """));
        MapSaml(app, portal, self);
        MapSmsProviders(app);
        // The part of the FortiOS REST API that ends sessions.
        app.MapGet("/api/v2/monitor/user/firewall", (HttpRequest r) => r.Headers.Authorization != "Bearer api-anahtari" ? Results.Unauthorized()
            : Results.Json(new { results = signedIn.Select(u => new { username = u.Value.User, usergroup = new[] { new { type = "group", name = u.Value.Group } }, id = 0, ipaddr = u.Key, method = "Firewall" }) }));
        app.MapPost("/api/v2/monitor/user/firewall/deauth", (HttpRequest r, System.Text.Json.JsonElement b) =>
        {
            if (r.Headers.Authorization != "Bearer api-anahtari") return Results.Unauthorized();
            foreach (var u in b.GetProperty("users").EnumerateArray()) signedIn.TryRemove(u.GetProperty("ip").GetString()!, out _);
            return Results.Json(new { status = "success" });
        });
        app.MapGet("/baglan-radius", () =>
        {
            var magic = RandomNumberGenerator.GetHexString(16, lowercase: true);
            var b = RandomNumberGenerator.GetBytes(4);
            var mac = $"02:00:{b[0]:x2}:{b[1]:x2}:{b[2]:x2}:{b[3]:x2}";
            var ip = $"10.10.{b[2]}.{Math.Clamp((int)b[3], 2, 254)}";
            pending[magic] = (mac, ip);
            return Results.Redirect($"{portal}/?login&post={Uri.EscapeDataString(self + "/fgtauth")}&magic={magic}&usermac={mac}&apmac=02:00:00:00:00:01&apip=10.10.0.1&userip={ip}&ssid=Misafir");
        });
        _ = Task.Run(() => Disconnects(secret, online));
        app.MapGet("/radius-oturumlar", () => Results.Json(online.Values.Select(g => g.User)));
        // An interim update, as a FortiGate sends every ten minutes.
        app.MapPost("/radius-veri", async (string user, uint seconds) =>
        {
            if (online.Values.FirstOrDefault(g => g.User == user) is not { } g) return Results.NotFound();
            await Radius.Account(secret, 3, g.User, g.Mac, g.Ip, g.Session, seconds);
            return Results.NoContent();
        }).DisableAntiforgery();
        app.MapPost("/fgtauth", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (!pending.TryGetValue(form["magic"].ToString(), out var device)) return Html("<h1>Geçersiz oturum (magic)</h1>", 400);
            var user = form["username"].ToString();
            var guest = new Guest(user, device.Mac, device.Ip, RandomNumberGenerator.GetHexString(8), DateTime.UtcNow);
            var (code, timeout) = await Radius.Authenticate(secret, user, form["password"].ToString(), guest.Mac, guest.Ip);
            if (code != 2) return Html("<h1>Giriş reddedildi</h1>", 403);
            await Radius.Account(secret, 1, user, guest.Mac, guest.Ip, guest.Session, 0);
            pending.TryRemove(form["magic"].ToString(), out _);
            online[guest.Session] = guest;
            return Html($"""
                <h1>İnternete bağlandınız</h1>
                <p>Kullanıcı: {HtmlEncoder.Default.Encode(user)}<br>Oturum süresi: {timeout / 60} dakika</p>
                <form method="post" action="/cikis"><input type="hidden" name="session" value="{guest.Session}"><button>Bağlantıyı kes</button></form>
                """);
        }).DisableAntiforgery();
        // MikroTik and pfSense: other field names, the same RADIUS login.
        foreach (var (path, user, password) in new[] { ("/login", "username", "password"), ("/index.php", "auth_user", "auth_pass") })
            app.MapPost(path, async (HttpRequest request) =>
            {
                var form = await request.ReadFormAsync();
                if (path == "/index.php" && (form["accept"] == "" || request.Query["zone"] != "misafir")) return Html("<h1>Eksik alan</h1>", 400);
                var (code, timeout) = await Radius.Authenticate(secret, form[user].ToString(), form[password].ToString(), "02-00-00-00-00-09", "10.30.0.9");
                return code == 2 ? Html($"<h1>İnternete bağlandınız</h1><p>{timeout / 60} dakika</p>") : Html("<h1>Giriş reddedildi</h1>", 403);
            }).DisableAntiforgery();
        app.MapPost("/cikis", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (!online.TryRemove(form["session"].ToString(), out var g)) return Html("<h1>Oturum yok</h1>", 404);
            await Radius.Account(secret, 2, g.User, g.Mac, g.Ip, g.Session, (uint)(DateTime.UtcNow - g.Start).TotalSeconds);
            return Html("""<h1>Bağlantı kesildi</h1><p><a href="/baglan-radius">Yeniden bağlan</a></p>""");
        }).DisableAntiforgery();
    }

    private static void MapSaml(WebApplication app, string portal, string self)
    {
        var requests = new ConcurrentDictionary<string, (string Mac, string Ip)>();
        var users = new ConcurrentDictionary<string, string>();
        var http = new HttpClient { BaseAddress = new Uri("http://app:8080") };
        async Task Event(string log)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/gateway/event") { Content = new StringContent(log) };
            request.Headers.Add("X-Hotspot-Key", HotspotOptions.Secret("webhook_secret"));
            request.Headers.Add("X-Hotspot-Gateway", new Uri(self).Host);
            (await http.SendAsync(request)).EnsureSuccessStatusCode();
        }
        app.MapGet("/baglan", async () =>
        {
            var id = "_" + Guid.NewGuid().ToString("N");
            var b = RandomNumberGenerator.GetBytes(3);
            var device = (Mac: $"02:00:00:{b[0]:x2}:{b[1]:x2}:{b[2]:x2}", Ip: $"10.20.{b[1]}.{Math.Clamp((int)b[2], 2, 254)}");
            requests[id] = device;
            await Event($"date=2026-12-25 logid=\"0100026001\" type=\"event\" subtype=\"system\" logdesc=\"DHCP Ack log\" interface=\"misafir\" dhcp_msg=\"Ack\" mac=\"{device.Mac.ToUpperInvariant()}\" ip={device.Ip} lease=86400 hostname=\"telefon\"");
            var xml = $"""<samlp:AuthnRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="{id}" Version="2.0" IssueInstant="{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}" AssertionConsumerServiceURL="{self}/saml/login/"><saml:Issuer>{self}/saml/metadata/</saml:Issuer></samlp:AuthnRequest>""";
            var packed = new MemoryStream();
            using (var deflate = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.Optimal, true)) deflate.Write(Encoding.UTF8.GetBytes(xml));
            return Results.Redirect($"{portal}/saml/sso?SAMLRequest={Uri.EscapeDataString(Convert.ToBase64String(packed.ToArray()))}&RelayState={Uri.EscapeDataString("magic=" + id + "&x=ş")}");
        });
        app.MapPost("/saml/login/", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var document = Saml.Load(new MemoryStream(Convert.FromBase64String(form["SAMLResponse"].ToString())));
            var ns = new System.Xml.XmlNamespaceManager(document.NameTable);
            ns.AddNamespace("a", "urn:oasis:names:tc:SAML:2.0:assertion");
            ns.AddNamespace("d", "http://www.w3.org/2000/09/xmldsig#");
            var assertion = (System.Xml.XmlElement)document.SelectSingleNode("/*/a:Assertion", ns)!;
            string Value(string path) => assertion.SelectSingleNode(path, ns)?.InnerText ?? "";
            using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile("/certs/idp.crt");
            bool Signed(System.Xml.XmlElement element)
            {
                if (element.SelectSingleNode("d:Signature", ns) is not System.Xml.XmlElement node) return false;
                var signature = new System.Security.Cryptography.Xml.SignedXml(element);
                signature.LoadXml(node);
                return signature.CheckSignature(certificate, true) && ((System.Security.Cryptography.Xml.Reference)signature.SignedInfo!.References[0]!).Uri == "#" + element.GetAttribute("ID");
            }
            var id = Value("a:Subject/a:SubjectConfirmation/a:SubjectConfirmationData/@InResponseTo");
            var user = Value("a:AttributeStatement/a:Attribute[@Name='username']/a:AttributeValue");
            var group = Value("a:AttributeStatement/a:Attribute[@Name='group']/a:AttributeValue");
            if (!Signed(assertion) || !Signed(document.DocumentElement!)
                || Value("a:Conditions/a:AudienceRestriction/a:Audience") != self + "/saml/metadata/"
                || !group.StartsWith("misafir-")
                || form["RelayState"] != "magic=" + id + "&x=ş" || !requests.TryRemove(id, out var device))
                return Html("<h1>SAML yanıtı reddedildi</h1>", 403);
            signedIn[device.Ip] = (user, group);
            await Event($"logid=\"0102043039\" type=\"event\" subtype=\"user\" logdesc=\"Authentication logon\" srcip={device.Ip} user=\"{user}\" authserver=\"portal\" action=\"auth-logon\" status=\"logon\" msg=\"User {user} added to auth logon\"");
            var session = RandomNumberGenerator.GetHexString(8);
            users[session] = user;
            return Html($"""
                <h1>İnternete bağlandınız</h1><p>Kullanıcı: {HtmlEncoder.Default.Encode(user)}<br>Grup: {HtmlEncoder.Default.Encode(group)}</p>
                <form method="post" action="/saml/cikis"><input type="hidden" name="session" value="{session}"><button>Bağlantıyı kes</button></form>
                """);
        }).DisableAntiforgery();
        app.MapPost("/saml/cikis", async (HttpRequest request) =>
        {
            if (!users.TryRemove((await request.ReadFormAsync())["session"].ToString(), out var user)) return Html("<h1>Oturum yok</h1>", 404);
            foreach (var u in signedIn.Where(u => u.Value.User == user)) signedIn.TryRemove(u.Key, out _);
            await Event($"logid=\"0102043040\" type=\"event\" subtype=\"user\" logdesc=\"Authentication logout\" user=\"{user}\" action=\"auth-logout\" status=\"logout\"");
            return Html("""<h1>Bağlantı kesildi</h1><p><a href="/baglan">Yeniden bağlan</a></p>""");
        }).DisableAntiforgery();
    }

    /// <summary>Stands in for the SMS providers; accepts exactly the request bodies their documents show.</summary>
    private static void MapSmsProviders(WebApplication app)
    {
        void Received(string provider, string? to, string? text) => app.Logger.LogWarning("MOCK SMS {Provider} {To}: {Text}", provider, to, text);
        app.MapPost("/mock/auth/v3/token", (System.Text.Json.JsonElement b) =>
            b.GetProperty("username").GetString() == "8501234567" && b.GetProperty("password").GetString() == "dogru" && b.GetProperty("scope").GetString() == "sms"
                ? Results.Ok(new { access_token = "belirtec", expires_in = 86400 }) : Results.Json(new { code = "invalid_credentials", message = "Hatali giris" }, statusCode: 401));
        // The older API: a password instead of a key, 406 with a code when refused.
        IResult Classic(HttpRequest r, Func<IResult> next) => r.Headers.Authorization == "Basic " + Convert.ToBase64String("8501234567:dogru"u8) ? next()
            : Results.Json(new { code = "30", description = "credential error" }, statusCode: 406);
        app.MapGet("/mock/sms/rest/v2/msgheader", (HttpRequest r) => Classic(r, () => Results.Ok(new { code = "00", msgheaders = new[] { "BASLIK", "PAKETSIZ" }, description = "success" })));
        app.MapPost("/mock/sms/rest/v2/otp", (HttpRequest r, System.Text.Json.JsonElement b) => Classic(r, () =>
        {
            if (b.GetProperty("msgheader").GetString() is var header && header != "BASLIK") return Results.Json(new { code = header == "PAKETSIZ" ? "60" : "41", description = "refused" }, statusCode: 406);
            Received("netgsm", b.GetProperty("no").GetString(), b.GetProperty("msg").GetString());
            return Results.Ok(new { code = "00", jobid = "125", description = "success" });
        }));
        app.MapPost("/mock/sms/rest/v2/send", (HttpRequest r, System.Text.Json.JsonElement b) => Classic(r, () =>
        {
            Received("netgsm-eski", b.GetProperty("messages")[0].GetProperty("no").GetString(), b.GetProperty("messages")[0].GetProperty("msg").GetString());
            return Results.Ok(new { code = "00", jobid = "126", description = "queued" });
        }));
        const string key = "0b0f8a52-5f0e-4c1a-9a57-6f1f2d3c4b5a", next = "1c1f8a52-5f0e-4c1a-9a57-6f1f2d3c4b5a"; // The first key is exchanged once, as Netgsm may do.
        var current = key;
        app.MapPost("/mock/auth/v3/token/refresh", (System.Text.Json.JsonElement b) =>
        {
            if (b.GetProperty("refresh_token").GetString() != current) return Results.Json(new { code = "invalid_refresh_token" }, statusCode: 401);
            current = next;
            return Results.Ok(new { access_token = "belirtec", expires_in = 1, refresh_token = current });
        });
        app.MapPost("/mock/sms/v3/send", (HttpRequest r, System.Text.Json.JsonElement b) =>
        {
            if (r.Headers.Authorization != "Bearer belirtec") return Results.Unauthorized();
            if (b.GetProperty("sender").GetString() != "NORMAL") return Results.Json(new { code = "INSUFFICIENT_CREDIT" }, statusCode: 422);
            Received("netgsm-normal", b.GetProperty("messages")[0].GetProperty("recipient").GetString(), b.GetProperty("messages")[0].GetProperty("text").GetString());
            return Results.Json(new { jobId = "124" }, statusCode: 202);
        });
        app.MapPost("/mock/sms/v3/send/otp", (HttpRequest r, System.Text.Json.JsonElement b) =>
        {
            if (r.Headers.Authorization != "Bearer belirtec") return Results.Unauthorized();
            if (b.GetProperty("sender").GetString() is "NORMAL" or "KREDISIZ") return Results.Json(new { code = "FORBIDDEN", message = "account is not activated for this operation" }, statusCode: 403);
            Received("netgsm", b.GetProperty("recipient").GetString(), b.GetProperty("text").GetString());
            return Results.Json(new { jobId = "123" }, statusCode: b.GetProperty("sender").GetString() == "BASLIK" ? 202 : 400);
        });
        foreach (var (path, label) in new[] { ("/mock/message", "telefon"), ("/mock/3rdparty/v1/messages", "telefon-bulut") }) app.MapPost(path, (HttpRequest r, System.Text.Json.JsonElement b) =>
        {
            if (r.Headers.Authorization != "Basic " + Convert.ToBase64String("sms:dogru"u8)) return Results.Unauthorized();
            Received(label, b.GetProperty("phoneNumbers")[0].GetString(), b.GetProperty("textMessage").GetProperty("text").GetString());
            return Results.Json(new { id = "abc", state = "Pending" }, statusCode: 202);
        });
        app.MapPost("/mock/v1/send-sms/json", (System.Text.Json.JsonElement b) =>
        {
            var order = b.GetProperty("request").GetProperty("order");
            var message = order.GetProperty("message");
            if (b.GetProperty("request").GetProperty("authentication").GetProperty("hash").GetString() != "dogru")
                return Results.Json(new { response = new { status = new { code = 401, message = "Üyelik bilgileri hatalı" } } }, statusCode: 401);
            if (order.GetProperty("iys").GetString() != "0") return Results.StatusCode(400);
            Received("iletimerkezi", message.GetProperty("receipents").GetProperty("number")[0].GetString(), message.GetProperty("text").GetString());
            return Results.Ok(new { response = new { status = new { code = 200, message = "İşlem başarılı" }, order = new { id = "1" } } });
        });
        app.MapPost("/mock/v2/send.json", (System.Text.Json.JsonElement b) =>
        {
            if (b.GetProperty("password").GetString() != "dogru" || b.GetProperty("source_addr").GetString() != "BASLIK") return Results.Text("INVALID_SOURCE_ADDRESS", statusCode: 400);
            Received("verimor", b.GetProperty("messages")[0].GetProperty("dest").GetString(), b.GetProperty("messages")[0].GetProperty("msg").GetString());
            return Results.Text("20212");
        });
    }

    private static IResult Html(string body, int status = 200) => Results.Content(
        $"<!doctype html><html lang=tr><meta charset=utf-8><meta name=viewport content='width=device-width'><title>Simülatör</title><body style='font-family:sans-serif;max-width:30rem;margin:3rem auto;padding:0 1rem'>{body}",
        "text/html; charset=utf-8", statusCode: status);

    /// <summary>RFC 5176, as a FortiGate with radius-coa: ends the session of this user at this address and reports it.</summary>
    private static async Task Disconnects(byte[] secret, ConcurrentDictionary<string, Guest> online)
    {
        using var udp = new UdpClient(3799);
        while (true)
        {
            var asked = await udp.ReceiveAsync();
            var p = asked.Buffer;
            if (p.Length < 20 || p[0] != 40 || !MD5.HashData([.. p[..4], .. new byte[16], .. p[20..], .. secret]).AsSpan().SequenceEqual(p.AsSpan(4, 16))) continue;
            string user = "", ip = "";
            for (var i = 20; i + 2 <= p.Length && p[i + 1] >= 2; i += p[i + 1])
                if (p[i] == 1) user = Encoding.UTF8.GetString(p, i + 2, p[i + 1] - 2); else if (p[i] == 8) ip = new IPAddress(p.AsSpan(i + 2, 4)).ToString();
            var guest = online.Values.FirstOrDefault(g => g.User == user && g.Ip == ip);
            var reply = Radius.Packet((byte)(guest is null ? 42 : 41), new byte[16], []);
            reply[1] = p[1];
            MD5.HashData([.. reply[..4], .. p[4..20], .. secret]).CopyTo(reply, 4);
            await udp.SendAsync(reply, asked.RemoteEndPoint);
            if (guest is not null && online.TryRemove(guest.Session, out _)) await Radius.Account(secret, 2, guest.User, guest.Mac, guest.Ip, guest.Session, 60);
        }
    }
}

/// <summary>The few parts of RFC 2865/2866/3579 that the simulator needs.</summary>
internal static class Radius
{
    public static async Task<(int Code, uint Timeout)> Authenticate(byte[] secret, string user, string password, string mac, string ip)
    {
        var authenticator = RandomNumberGenerator.GetBytes(16);
        var plain = Encoding.UTF8.GetBytes(password);
        if (plain.Length > 128) return (3, 0);
        var hidden = new byte[Math.Max(16, (plain.Length + 15) / 16 * 16)];
        plain.CopyTo(hidden, 0);
        var chain = authenticator;
        for (var i = 0; i < hidden.Length; i += 16)
        {
            var pad = MD5.HashData([.. secret, .. chain]);
            for (var j = 0; j < 16; j++) hidden[i + j] ^= pad[j];
            chain = hidden[i..(i + 16)];
        }
        var packet = Packet(1, authenticator, [(80, new byte[16]), (2, hidden), .. Common(user, mac, ip)]);
        HMACMD5.HashData(secret, packet).CopyTo(packet, 22); // Message-Authenticator is the first attribute.
        var reply = await Exchange(1812, packet, secret, authenticator);
        uint timeout = 0;
        for (var i = 20; i + 2 <= reply.Length && reply[i + 1] >= 2; i += reply[i + 1])
            if (reply[i] == 27) timeout = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(i + 2));
        return (reply[0], timeout);
    }

    public static async Task Account(byte[] secret, uint status, string user, string mac, string ip, string session, uint seconds)
    {
        List<(byte, byte[])> attributes = [(40, UInt(status)), (44, Encoding.ASCII.GetBytes(session)), .. Common(user, mac, ip)];
        if (status != 1) attributes.AddRange([(46, UInt(seconds)), (42, UInt(seconds * 1000)), (43, UInt(seconds * 9000))]);
        if (status == 2) attributes.Add((49, UInt(1)));
        var packet = Packet(4, new byte[16], attributes);
        var authenticator = MD5.HashData([.. packet, .. secret]);
        authenticator.CopyTo(packet, 4);
        await Exchange(1813, packet, secret, authenticator);
    }

    private static IEnumerable<(byte, byte[])> Common(string user, string mac, string ip) =>
    [
        (1, Encoding.UTF8.GetBytes(user)), (4, IPAddress.Parse("10.10.0.1").GetAddressBytes()), (8, IPAddress.Parse(ip).GetAddressBytes()),
        (30, "Misafir"u8.ToArray()), (31, Encoding.ASCII.GetBytes(mac)), (61, UInt(19)),
    ];

    public static byte[] UInt(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    public static byte[] Packet(byte code, byte[] authenticator, IEnumerable<(byte Type, byte[] Value)> attributes)
    {
        List<byte> packet = [code, RandomNumberGenerator.GetBytes(1)[0], 0, 0, .. authenticator];
        foreach (var (type, value) in attributes) { packet.Add(type); packet.Add(checked((byte)(value.Length + 2))); packet.AddRange(value); }
        var bytes = packet.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)bytes.Length);
        return bytes;
    }

    public static async Task<byte[]> Exchange(int port, byte[] packet, byte[] secret, byte[] authenticator, string host = "radius")
    {
        using var udp = new UdpClient();
        udp.Connect(host, port);
        for (var attempt = 0; ; attempt++)
        {
            await udp.SendAsync(packet);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                var expected = MD5.HashData([.. reply[..4], .. authenticator, .. reply[20..], .. secret]);
                if (reply[1] == packet[1] && expected.AsSpan().SequenceEqual(reply.AsSpan(4, 16))) return reply;
            }
            catch (OperationCanceledException) when (attempt < 2) { }
        }
    }
}
