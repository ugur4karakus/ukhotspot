using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace Hotspot;

/// <summary>
/// Guest pages. MikroTik, pfSense and WatchGuard are in Connectors.cs; this describes FortiGate. Cloud mode: the gateway sends the guest to /saml/sso and gets a
/// signed SAML response back through the browser. Local mode with RADIUS: the gateway opens
/// /?login&amp;post=https://gateway:1003/fgtauth&amp;magic=...&amp;usermac=...&amp;userip=...&amp;ssid=... and expects
/// username, password and magic to be posted back to it by the guest's browser.
/// Plain forms, because the sign-in windows of phones are limited browsers.
/// </summary>
public static partial class Portal
{
    private const string SiteKey = "site";

    public static void Map(WebApplication app)
    {
        var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("visit").ToTimeLimitedDataProtector();
        var options = app.Services.GetRequiredService<HotspotOptions>();
        var trail = app.Services.GetRequiredService<Trail>();
        var grants = app.Services.GetRequiredService<Grants>();
        var policies = app.Services.GetRequiredService<Policies>();
        var sms = app.Services.GetRequiredService<Sms>();

        string Seal(Visit v) => protector.Protect(JsonSerializer.Serialize(v), TimeSpan.FromMinutes(30));
        var current = app.Services.GetRequiredService<IHttpContextAccessor>();
        Visit? Open(string? state)
        {
            try
            {
                var visit = state is null ? null : JsonSerializer.Deserialize<Visit>(protector.Unprotect(state));
                current.HttpContext!.Items[SiteKey] = visit?.Site; // The page takes the look of this branch.
                return visit;
            }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or FormatException) { return null; }
        }

        // Before every step of a login: a blocked device gets no SMS either. After it: the login was right, but the daily quota is used up.
        async ValueTask<object?> Gate(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var visit = Open(context.HttpContext.Request.Form["state"]);
            IResult Blocked()
            {
                trail.Add(visit!, false, "Cihaz kara listede");
                return Refusal("Bu cihaz ile bağlantı kurulamıyor. Lütfen işletmeye başvurun.");
            }
            if (visit is not null && await grants.Blocked(visit)) return Blocked();
            try { return await next(context); }
            catch (DeviceBlocked) { return Blocked(); }
            catch (QuotaReached)
            {
                if (visit is not null) trail.Add(visit, false, "Günlük kota dolmuş");
                return Page("<h1>Günlük internet hakkınız doldu</h1><p>Yarın yeniden bağlanabilirsiniz.</p>");
            }
        }

        void Verified(Visit visit) => trail.Add(visit, true, "Doğrulandı, telefon ağ geçidine yönlendirildi");

        // In test mode nobody receives a code, so guests from the internet only get the account form.
        async Task<Ways> WaysOf(HttpContext http, Visit visit)
        {
            var rules = (await policies.Get(visit.Site)).Policy;
            return new(rules, rules.Usable(http.Connection.LocalPort == Ports.Private || await sms.Config() is not null));
        }
        // The form of the wanted way; when it is not offered, the first one.
        async Task<IResult> Show(HttpContext http, Visit visit, string? wanted = null, string? error = null)
        {
            var ways = await WaysOf(http, visit);
            visit = visit with { Challenge = null, Phone = null, Person = null, Reference = null, Approval = null };
            return (ways.Methods.Contains(wanted) ? wanted : ways.Methods[0]) switch
            {
                Policy.Sms => PhonePage(ways, Seal(visit), error),
                Policy.Voucher => VoucherPage(ways, Seal(visit), error),
                _ => UserPage(ways, Seal(visit), error),
            };
        }
        async Task<IResult> First(HttpContext http, Visit visit, string? error = null)
        {
            var origin = new Uri(visit.Post).GetLeftPart(UriPartial.Authority);
            visit = visit with { Site = options.Gateways.First(g => g.Kind == visit.Kind && g.Origin.Equals(origin, StringComparison.OrdinalIgnoreCase)).Name };
            http.Items[SiteKey] = visit.Site;
            if (error is null) trail.Opened(visit); else trail.Add(visit, false, "Ağ geçidi girişi kabul etmedi");
            return await Show(http, visit, null, error);
        }

        // Any plain http request makes the gateway send the guest to the login. 192.0.2.1 is a documentation address (RFC 5737):
        // nobody owns it, and Chrome shows no HTTPS-First warning for addresses that are not public.
        const string ByHand = """
            <h1>WiFi girişi</h1>
            <p>Bu sayfa, misafir WiFi ağına bağlandığınızda kendiliğinden açılır.</p>
            <p>Misafir WiFi ağına bağlıysanız giriş için düğmeye basın.</p>
            <a class="button" href="http://192.0.2.1/" rel="noreferrer">İnternete bağlan</a>
            <p class="hint">Sayfa açılmıyorsa zaten bağlı olabilirsiniz veya misafir WiFi ağında değilsiniz.</p>
            """;
        // Captive Portal API (RFC 8908); DHCP option 114 can give its address to devices. In the local network the device is known by its
        // address (the gateway must not translate it). Through the tunnel all guests have one public address: the answer is always "captive".
        app.MapGet("/.well-known/captive-portal", async (HttpContext http, Db db, ILoggerFactory logs) =>
        {
            var log = logs.CreateLogger("Hotspot.CaptivePortalApi");
            var agent = new string(http.Request.Headers.UserAgent.ToString().Where(c => c is >= ' ' and <= '~').Take(120).ToArray());
            var ip = http.Connection.LocalPort == Ports.Public ? null : ClientAddress(http);
            http.Response.Headers.CacheControl = "private, no-store";
            var answer = new Dictionary<string, object> { ["captive"] = true, ["user-portal-url"] = options.PublicUrl + "/wifi" };
            try
            {
                // The gateway reports every ten minutes; a session without news for 25 has ended unnoticed. SAML sessions have no such reports.
                if (ip is not null && (await db.Rows("""
                    SELECT floor(g.session_seconds - extract(epoch FROM now() - a.acctstarttime))::bigint AS seconds,
                           greatest(0, g.quota_bytes - coalesce(a.acctinputoctets, 0) - coalesce(a.acctoutputoctets, 0))::bigint AS bytes
                    FROM radacct a JOIN access_grants g ON g.username = a.username
                    WHERE a.framedipaddress = @ip::inet AND a.acctstoptime IS NULL AND a.acctstarttime + make_interval(secs => g.session_seconds) > now()
                      AND (a.nasporttype = 'SAML' OR a.acctupdatetime > now() - interval '25 minutes')
                    ORDER BY a.acctstarttime DESC LIMIT 1
                    """, ("ip", ip))).FirstOrDefault() is { } session)
                {
                    answer = new() { ["captive"] = false, ["seconds-remaining"] = session["seconds"]! };
                    if (session["bytes"] is { } bytes) answer["bytes-remaining"] = bytes;
                }
            }
            catch (Npgsql.NpgsqlException e)
            {
                log.LogWarning("Captive portal API: {Error}", e.Message);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); // Better no answer than a wrong one.
            }
            log.LogInformation("Captive portal API asked by: {Ip} captive={Captive} {Agent}", ip, answer["captive"], agent);
            return Results.Text(JsonSerializer.Serialize(answer), "application/captive+json");
        });
        app.MapGet("/wifi", () => Page(ByHand.Replace("<a class", "<a data-go class") + """<script src="/portal.js"></script>"""));

        app.MapGet("/", async (HttpRequest request) =>
        {
            var q = request.Query;
            string post = q["post"].ToString(), magic = q["magic"].ToString();
            if (!IsGateway(post, options) || !MagicPattern().IsMatch(magic))
            {
                if (post != "") trail.Refuse($"Tanınmayan ağ geçidi: {post}. GATEWAY_ORIGINS ayarında yok.");
                return Page(ByHand);
            }
            string? mac = Mac(q["usermac"]), ip = Ip(q["userip"]);
            var ssid = q["ssid"].ToString() is { Length: > 0 and <= 64 } s && !s.Any(char.IsControl) ? s : null;
            return await First(request.HttpContext, new Visit(post, magic, mac, ip, ssid));
        });

        IResult Refused(string text)
        {
            trail.Refuse(text);
            return Page("<h1>Geçersiz istek</h1><p>WiFi'ı kapatıp yeniden açın.</p>");
        }
        async Task<IResult> Other(HttpContext http, Visit? visit) => visit is null
            ? Refused($"{http.Request.Path} isteği reddedildi: ağ geçidi GATEWAY_ORIGINS ayarında yok veya parametreler eksik.")
            : await First(http, visit, http.Request.Query["error"].ToString() is { Length: > 0 } ? "Ağ geçidi girişi kabul etmedi. Yeniden deneyin." : null);
        app.MapGet("/mikrotik", Task<IResult> (HttpContext http) => Other(http, Connectors.MikroTik(http.Request.Query, options)));
        app.MapGet("/pfsense", Task<IResult> (HttpContext http) => Other(http, Connectors.PfSense(http.Request.Query, options)));
        app.MapGet("/watchguard", Task<IResult> (HttpContext http) => Other(http, Connectors.WatchGuard(http.Request.Query, options, ClientAddress(http))));
        app.MapGet("/watchguard/hata", () => Page("<h1>Bağlantı kurulamadı</h1><p>Girişin süresi dolmuş olabilir. WiFi'ı kapatıp yeniden açın ve tekrar deneyin.</p>"));

        app.MapGet("/saml/sso", async (HttpContext http, Saml saml) =>
        {
            var visit = saml.ReadRequest(http.Request.Query["SAMLRequest"], http.Request.Query["RelayState"], ClientAddress(http));
            return visit is null ? Refused("SAML isteği reddedildi: FortiGate'in adresi GATEWAY_ORIGINS ayarındakiyle aynı değil.") : await First(http, visit);
        });
        app.MapGet("/saml/metadata", (Saml saml) => Results.Text(saml.Metadata(), "application/samlmetadata+xml"));
        app.MapGet("/saml/slo", () => Page("<h1>Bağlantı kapatıldı</h1>"));

        app.MapPost("/kod", async (HttpContext http, [FromForm] string? state, [FromForm] string? phone, [FromForm] string? terms, [FromForm] string? name, [FromForm] string? reference, [FromForm] string? word, Otp otp, CancellationToken ct) =>
        {
            if (Open(state) is not { } visit) return Expired();
            var ways = await WaysOf(http, visit);
            if (!ways.Methods.Contains(Policy.Sms)) return await Show(http, visit);
            var clean = visit with { Challenge = null, Phone = null };
            IResult Again(string error) => PhonePage(ways, Seal(clean), error, phone, name, reference);
            if (terms != "on") return Again(Agree);
            // "Send a new code" posts the number only: the rest was checked before and is in the state.
            if (visit.Challenge is null)
            {
                clean = clean with { Person = ways.Rules.AskName ? Tidy(name) : null, Reference = ways.Rules.AskReference ? Tidy(reference) : null };
                if (ways.Rules.AskName && !(clean.Person!.Length is >= 5 and <= 100 && NamePattern().IsMatch(clean.Person))) return Again("Adınızı ve soyadınızı yazın.");
                if (ways.Rules.AskReference && (clean.Reference!.Length is < 2 or > 100 || clean.Reference.Any(char.IsControl))) return Again("Kimi ziyarete geldiğinizi yazın.");
                if (!ways.Rules.Knows(word)) { trail.Add(visit, false, "Gizli kelime yanlış"); return Again("Gizli kelime yanlış. İşletmeye sorun."); }
            }
            if (Otp.NormalizePhone(phone) is not { } number) return Again("Geçerli bir cep telefonu numarası yazın. Örnek: 0532 123 45 67");
            var (id, error) = await otp.Start(number, clean, ct);
            trail.Add(visit, id is not null, id is not null ? "SMS kodu gönderildi" : $"SMS kodu gönderilmedi: {error}");
            return id is not null ? CodePage(Seal(clean with { Challenge = id, Phone = number }), number, null)
                : visit is { Challenge: not null, Phone: not null } ? CodePage(Seal(visit), visit.Phone, error) : Again(error!);
        }).DisableAntiforgery().AddEndpointFilter(Gate); // The sealed state plays that role.

        app.MapPost("/giris", async ([FromForm] string? state, [FromForm] string? code, Otp otp, Approvals approvals, Saml saml) =>
        {
            if (Open(state) is not { Challenge: not null, Phone: not null } visit) return Expired();
            var digits = new string((code ?? "").Where(char.IsAsciiDigit).Take(7).ToArray());
            if (digits.Length != 6) return CodePage(Seal(visit), visit.Phone, "Kod 6 haneli olmalı.");
            if (!await otp.Verify(visit, digits))
            {
                trail.Add(visit, false, "SMS kodu yanlış veya süresi dolmuş");
                return CodePage(Seal(visit), visit.Phone, "Kod yanlış veya süresi dolmuş. Tekrar deneyin ya da yeni kod isteyin.");
            }
            var (credential, waiting) = await approvals.Open(visit);
            if (credential is not null) { Verified(visit); return Connect(saml, visit, credential); }
            trail.Add(visit, true, "Numara doğrulandı, işletmenin onayı bekleniyor");
            return WaitPage(Seal(visit with { Challenge = null, Phone = null, Approval = waiting }));
        }).DisableAntiforgery().AddEndpointFilter(Gate);

        // The waiting page asks again every few seconds. The state is sealed, so there is nothing to guess.
        app.MapPost("/bekle", async ([FromForm] string? state, Approvals approvals, Saml saml) =>
        {
            if (Open(state) is not { Approval: not null } visit) return Expired();
            var (credential, now) = await approvals.Check(visit);
            if (credential is not null) { Verified(visit); return Connect(saml, visit, credential); }
            return now == "waiting" ? WaitPage(Seal(visit))
                : Refusal(now == "rejected" ? "İşletme bağlantı isteğinizi onaylamadı." : "İsteğiniz zamanında yanıtlanmadı. WiFi'ı kapatıp yeniden açın ve tekrar deneyin.");
        }).DisableAntiforgery().AddEndpointFilter(Gate);

        app.MapPost("/kullanici", async ([FromForm] string? state, [FromForm] string? username, [FromForm] string? password, [FromForm] string? terms, Users users, Saml saml, HttpContext http) =>
        {
            if (Open(state) is not { } visit) return Expired();
            var ways = await WaysOf(http, visit);
            if (!ways.Methods.Contains(Policy.Account)) return await Show(http, visit);
            if (terms != "on") return UserPage(ways, Seal(visit), Agree, username);
            if (await users.SignIn(visit, username, password) is { } credential) { Verified(visit); return Connect(saml, visit, credential); }
            trail.Add(visit, false, "Kullanıcı adı veya parola yanlış, ya da hesap kapalı");
            return UserPage(ways, Seal(visit), "Kullanıcı adı veya parola yanlış. 5 hatalı denemeden sonra hesap 5 dakika kilitlenir.", username);
        }).DisableAntiforgery().RequireRateLimiting("hashing").AddEndpointFilter(Gate);

        app.MapPost("/bilet", async ([FromForm] string? state, [FromForm] string? voucher, [FromForm] string? terms, Vouchers vouchers, Saml saml, HttpContext http) =>
        {
            if (Open(state) is not { } visit) return Expired();
            var ways = await WaysOf(http, visit);
            if (!ways.Methods.Contains(Policy.Voucher)) return await Show(http, visit);
            if (terms != "on") return VoucherPage(ways, Seal(visit), Agree, voucher);
            if (await vouchers.SignIn(visit, voucher) is { } credential) { Verified(visit); return Connect(saml, visit, credential); }
            trail.Add(visit, false, "Bilet geçersiz, süresi dolmuş veya giriş hakkı bitmiş");
            return VoucherPage(ways, Seal(visit), "Bilet kodu geçersiz, süresi dolmuş veya giriş hakkı bitmiş.", voucher);
        }).DisableAntiforgery().AddEndpointFilter(Gate);

        // Switches between the forms without losing the gateway's parameters.
        app.MapPost("/yontem", async ([FromForm] string? state, [FromForm] string? to, [FromForm] string? dil, HttpContext http) =>
        {
            Languages.Choose(http, dil);
            return Open(state) is { } visit ? await Show(http, visit, to) : Expired();
        }).DisableAntiforgery();

        app.MapGet("/kosullar", async (HttpContext http, Brands brands, Texts texts) => TermsPage(options, (await brands.Get()).Name, await texts.Get(), Languages.Of(http) == "tr"));
        app.MapGet("/marka.css", async (string? sube, string? renk, Brands brands) =>
            Results.Text(Brands.Css(renk is not null && Brands.IsColor("#" + renk) ? "#" + renk : (await brands.Get(sube)).Color), "text/css"));
        app.MapGet("/arkaplan", async (string? sube, HttpContext http, Brands brands) =>
        {
            if (await brands.Image(Brands.BackgroundKind, sube) is not { } picture) return Results.NotFound();
            http.Response.Headers.CacheControl = "public, max-age=86400"; // The page asks with a version, so a new picture shows at once.
            return Results.Bytes(picture.Image, picture.Type);
        });
        app.MapGet("/logo", async (string? sube, Brands brands) => await brands.Image(Brands.LogoKind, sube) is { } logo ? Results.Bytes(logo.Image, logo.Type) : Results.NotFound());
    }

    /// <summary>Credentials are only ever posted to a configured gateway.</summary>
    private static bool IsGateway(string post, HotspotOptions options) =>
        Uri.TryCreate(post, UriKind.Absolute, out var uri) && uri.UserInfo == "" && uri.AbsolutePath == "/fgtauth"
        && Known(uri, Gateway.FortiGate, options);

    internal static bool Known(Uri uri, string kind, HotspotOptions options) =>
        options.Gateways.Any(g => g.Kind == kind && g.Origin.Equals(uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase));
    internal static string? Mac(string? text) => text is not null && MacPattern().IsMatch(text) ? text.ToLowerInvariant().Replace('-', ':') : null;
    internal static string? Ip(string? text) => IPAddress.TryParse(text, out var address) ? address.ToString() : null;
    // Only the tunnel reaches the public port, so its client address header can be trusted there.
    private static string? ClientAddress(HttpContext http) =>
        Ip(http.Connection.LocalPort == Ports.Public ? http.Request.Headers["CF-Connecting-IP"].ToString() : http.Connection.RemoteIpAddress?.ToString());

    private static IResult Expired() => Page("""
        <h1>Oturumun süresi doldu</h1>
        <p>WiFi'ı kapatıp yeniden açın; giriş sayfası tekrar gelecek.</p>
        """);

    private static IResult Connect(Saml saml, Visit visit, Credential credential)
    {
        // With SAML the relay state belongs to the FortiGate; there the page is set on its interface (scripts/fortigate-config.sh).
        if (credential.Redirect != "" && visit.Kind != Gateway.FortiGate) visit = visit with { Relay = credential.Redirect };
        if (visit.Kind == Gateway.WatchGuard)
        {
            // A link instead of a form: Fireboxes often use plain http here, and browsers warn about such forms. The link works once.
            var link = E(Connectors.WatchGuardLink(visit, credential.Seconds, HotspotOptions.Secret("watchguard_secret")));
            return Page($"""
                <meta http-equiv="refresh" content="0;url={link}">
                <h1>Doğrulandı</h1>
                <p>İnternete bağlanıyorsunuz. Sayfa ilerlemezse <a href="{link}">buraya dokunun</a>.</p>
                """);
        }
        (string Name, string Value)[] fields = visit.Kind != Gateway.FortiGate ? Connectors.Fields(visit, credential) : visit.Audience is null
            ? [("magic", visit.Magic), ("username", credential.User), ("password", credential.Password), .. credential.Redirect == "" ? [] : new[] { ("4Tredir", credential.Redirect) }]
            : visit.Relay is null
                ? [("SAMLResponse", saml.Respond(visit, credential.User, credential.Group))]
                : [("SAMLResponse", saml.Respond(visit, credential.User, credential.Group)), ("RelayState", visit.Relay)];
        var hidden = string.Concat(fields.Select(f => $"<input type=\"hidden\" name=\"{f.Name}\" value=\"{E(f.Value)}\">"));
        return Page($"""
            <h1>Doğrulandı</h1>
            <p>İnternete bağlanıyorsunuz. Sayfa ilerlemezse düğmeye dokunun.</p>
            <form method="post" action="{E(visit.Post)}" data-auto>
              {hidden}
              <button>İnternete bağlan</button>
            </form>
            <script src="/portal.js"></script>
            """, gatewayForm: true);
    }

    /// <summary>The rules of the guest's branch and the ways to log in that work there now.</summary>
    private sealed record Ways(Policy Rules, string[] Methods);
    private const string Agree = "Devam etmek için kullanım koşullarını kabul edin.";
    private static string Tidy(string? text) => string.Join(' ', (text ?? "").Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
    private static IResult Refusal(string text) => Page($"<h1>Bağlantı açılmadı</h1><p>{text}</p>");

    private const string TermsBox = """
        <label class="check"><input type="checkbox" name="terms" required>
          <span><a href="/kosullar" target="_blank" rel="noopener">Kullanım koşullarını ve aydınlatma metnini</a> okudum, kabul ediyorum.</span></label>
        """;

    private static string Switch(string state, string to, string label) => $"""
        <form method="post" action="/yontem" class="again">
          <input type="hidden" name="state" value="{E(state)}"><input type="hidden" name="to" value="{to}">
          <button class="link">{label}</button>
        </form>
        """;

    private static string OtherWays(Ways ways, string state, string current) => ways.Methods.Length < 2 ? "" : $"""
        <div class="ways">
        {string.Concat(ways.Methods.Where(m => m != current).Select(m => Switch(state, m, m switch { Policy.Sms => "SMS kodu ile gir", Policy.Voucher => "Bilet kodu ile gir", _ => "Kullanıcı adı ile gir" })))}
        </div>
        """;
    private static string Line(string name, string label, string? value, string more) =>
        $"""<label for="{name}">{label}</label><input id="{name}" name="{name}" class="line" value="{E(value ?? "")}" required {more}>""";

    private static IResult UserPage(Ways ways, string state, string? error, string? username = null) => Page($"""
        <h1>Kullanıcı girişi</h1>
        <p>İşletmenin size verdiği kullanıcı adı ve parolayı yazın.</p>
        {Error(error)}
        <form method="post" action="/kullanici">
          <input type="hidden" name="state" value="{E(state)}">
          <label for="username">Kullanıcı adı</label>
          <input id="username" name="username" autocomplete="username" autocapitalize="none" spellcheck="false" maxlength="32" required value="{E(username ?? "")}">
          <label for="password">Parola</label>
          <input id="password" name="password" type="password" autocomplete="current-password" maxlength="128" required>
          {TermsBox}
          <button>Bağlan</button>
        </form>
        {OtherWays(ways, state, Policy.Account)}
        {LanguageButtons(state, "kullanici")}
        """, welcome: true);

    private static IResult VoucherPage(Ways ways, string state, string? error, string? voucher = null) => Page($"""
        <h1>Bilet ile giriş</h1>
        <p>İşletmenin verdiği 8 karakterlik kodu yazın.</p>
        {Error(error)}
        <form method="post" action="/bilet">
          <input type="hidden" name="state" value="{E(state)}">
          <label for="voucher">Bilet kodu</label>
          <input id="voucher" class="code" name="voucher" autocomplete="off" autocapitalize="characters" spellcheck="false" maxlength="9" required value="{E(voucher ?? "")}">
          {TermsBox}
          <button>Bağlan</button>
        </form>
        {OtherWays(ways, state, Policy.Voucher)}
        {LanguageButtons(state, "bilet")}
        """, welcome: true);

    private static IResult PhonePage(Ways ways, string state, string? error, string? phone = null, string? name = null, string? reference = null) => Page($"""
        <h1>İnternete bağlanın</h1>
        <p>Telefonunuza 6 haneli bir kod göndereceğiz.</p>
        {Error(error)}
        <form method="post" action="/kod">
          <input type="hidden" name="state" value="{E(state)}">
          {(ways.Rules.AskName ? Line("name", "Ad soyad", name, "autocomplete=\"name\" maxlength=\"100\"") : "")}
          <label for="phone">Cep telefonu</label>
          <input id="phone" name="phone" type="tel" inputmode="tel" autocomplete="tel" placeholder="05XX XXX XX XX" maxlength="25" required value="{E(phone ?? "")}">
          {(ways.Rules.AskReference ? Line("reference", "Kimi ziyarete geldiniz?", reference, "maxlength=\"100\"") : "")}
          {(ways.Rules.Word != "" ? Line("word", "Gizli kelime", "", "autocomplete=\"off\" autocapitalize=\"none\" maxlength=\"40\"") : "")}
          {TermsBox}
          <button>Kod gönder</button>
        </form>
        {OtherWays(ways, state, Policy.Sms)}
        {LanguageButtons(state, "sms")}
        """, welcome: true);

    private static IResult CodePage(string state, string phone, string? error) => Page($"""
        <h1>Kodu yazın</h1>
        <p><strong>0{phone[2..5]} {phone[5..8]} {phone[8..10]} {phone[10..]}</strong> numarasına gelen kodu yazın. Kod 3 dakika geçerlidir.</p>
        {Error(error)}
        <form method="post" action="/giris">
          <input type="hidden" name="state" value="{E(state)}">
          <label for="code">Doğrulama kodu</label>
          <input id="code" class="code" name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]*" required autofocus>
          <button>Bağlan</button>
        </form>
        <form method="post" action="/kod" class="again">
          <input type="hidden" name="state" value="{E(state)}">
          <input type="hidden" name="phone" value="{E(phone)}">
          <input type="hidden" name="terms" value="on">
          <button class="link">Yeni kod gönder</button>
        </form>
        """);

    private static IResult WaitPage(string state) => Page($"""
        <h1>Onay bekleniyor</h1>
        <p>Numaranız doğrulandı. İşletme bağlantınızı onaylayınca internet açılır. Bu sayfayı kapatmayın.</p>
        <div class="wait" aria-hidden="true"><i></i><i></i><i></i></div>
        <form method="post" action="/bekle" data-wait>
          <input type="hidden" name="state" value="{E(state)}">
          <button>Şimdi kontrol et</button>
        </form>
        <script src="/portal.js"></script>
        """);

    /// <summary>The venue's own text, else the draft. In other languages the English one, when there is one.</summary>
    private static IResult TermsPage(HotspotOptions options, string name, Wording own, bool turkish) => Page(
        own.Tr == "" ? turkish ? Terms(options, name) : EnglishTerms(options, name)
        : turkish || own.En == "" ? "<h1>Kullanım koşulları ve aydınlatma metni</h1>" + Written(own.Tr) : "<h1>Terms of use and privacy notice</h1>" + Written(own.En));

    // An empty line begins a paragraph, "# " a heading.
    private static string Written(string text) => string.Concat(text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('\n')).Select(p =>
    {
        if (!p.StartsWith("# ")) return $"<p class=\"text\">{E(p)}</p>";
        var lines = p.Split('\n', 2);
        return $"<h2>{E(lines[0][2..])}</h2>" + (lines.Length > 1 ? $"<p class=\"text\">{E(lines[1])}</p>" : "");
    })).Replace("&#xA;", "\n");

    private static string Terms(HotspotOptions options, string name) => $"""
        <h1>Kullanım koşulları ve aydınlatma metni</h1>
        <p class="error">TASLAK: Yayına almadan önce işletmenin hukuk danışmanı tarafından gözden geçirilmelidir.</p>
        <h2>Koşullar</h2>
        <p>Bağlantıyı yasalara uygun kullanmayı, başkalarına zarar verecek veya ağın işleyişini bozacak işlemler yapmamayı kabul edersiniz.</p>
        <h2>Hangi veriler, neden</h2>
        <p>{E(name)}, 5651 sayılı Kanun kapsamındaki yükümlülükler için cep telefonu numaranızı, cihazınızın MAC ve IP adresini, bağlantı başlangıç ve bitiş zamanlarını ve aktarılan veri miktarını kaydeder. İşletmenin açtığı bir hesapla girerseniz telefon numarası yerine adınız ve kullanıcı adınız kaydedilir.</p>
        <h2>Saklama</h2>
        <p>Kayıtlar {options.RetentionDays} gün saklanır, ardından silinir. Yetkili makamların yasal talepleri dışında paylaşılmaz. Kodun iletilmesi için numaranız SMS hizmet sağlayıcısına aktarılır.</p>
        <h2>Haklarınız</h2>
        <p>6698 sayılı Kanun'un 11. maddesindeki haklarınız için işletmeye başvurabilirsiniz.</p>
        """;

    // For every language but Turkish. The Turkish text is the binding one.
    private static string EnglishTerms(HotspotOptions options, string name) => $"""
        <h1>Terms of use and privacy notice</h1>
        <p class="error">DRAFT: to be reviewed by the venue's legal adviser before use. The Turkish text is binding.</p>
        <h2>Terms</h2>
        <p>You agree to use the connection lawfully and not to harm others or disturb the network.</p>
        <h2>Which data, and why</h2>
        <p>To meet its duties under Turkish Law No. 5651, {E(name)} records your mobile number, the MAC and IP address of your device, the start and end of your connection and the amount of data. If you log in with an account from the venue, your name and user name are recorded instead of a phone number.</p>
        <h2>Storage</h2>
        <p>Records are kept for {options.RetentionDays} days and then deleted. They are shared only on lawful request of the authorities. Your number is passed to an SMS provider to deliver the code.</p>
        <h2>Your rights</h2>
        <p>Contact the venue to use your rights under Article 11 of Law No. 6698 (KVKK).</p>
        """;

    private static string LanguageButtons(string state, string to) => $"""
        <form method="post" action="/yontem" class="languages">
          <input type="hidden" name="state" value="{E(state)}"><input type="hidden" name="to" value="{to}">
          {string.Concat(Languages.All.Select(l => $"<button class=\"link\" name=\"dil\" value=\"{l.Code}\" lang=\"{l.Code}\">{l.Name}</button>"))}
        </form>
        """;

    private static string Error(string? message) => message is null ? "" : $"""<p class="error" role="alert">{E(message)}</p>""";
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(System.Text.Unicode.UnicodeRanges.All); // Keeps Turkish letters readable.
    internal static string E(string value) => Encoder.Encode(value);

    /// <summary>One of the guest pages, or the message on the phone, with a look that is not saved yet. The forms lead nowhere: there is no visit behind them.</summary>
    internal static async Task<IResult> Preview(HttpContext http, Brand look, string? site, string? which, string? language)
    {
        http.Items[LookKey] = look; http.Items[SiteKey] = site; Languages.Show(http, language);
        T Service<T>() where T : notnull => http.RequestServices.GetRequiredService<T>();
        var rules = (await Service<Policies>().Get(site)).Policy; var ways = new Ways(rules, rules.Usable(sms: true));
        switch (which)
        {
            case "mesaj":
                var c = await Service<Sms>().Config();
                var from = c is null ? "SMS başlığı" : c.Provider == "telefon" ? "Telefonun kendi numarası" : c.Sender;
                return Page($"""<div class="message"><p class="from">{E(from)}</p><p class="bubble">{E(Sms.Ascii(await Service<Texts>().Code("482913")))}</p><p class="when">Şimdi</p></div>""");
            case "kod": return CodePage("", "905321234567", null);
            case "kullanici": return UserPage(ways, "", null);
            case "bilet": return VoucherPage(ways, "", null);
            case "onay": return WaitPage("");
            case "kosullar": return TermsPage(Service<HotspotOptions>(), look.Name, await Service<Texts>().Get(), Languages.Of(http) == "tr");
            default: return PhonePage(ways, "", null);
        }
    }
    private const string LookKey = "look";

    private static IResult Page(string body, bool gatewayForm = false, bool welcome = false) => new HtmlPage(body, gatewayForm, welcome);

    private const string WifiMark = """<svg class="mark" viewBox="0 0 24 24" aria-hidden="true"><path d="M2 9a15 15 0 0 1 20 0M5.2 12.6a10 10 0 0 1 13.6 0M8.5 16.1a5 5 0 0 1 7 0"/><circle cx="12" cy="19.6" r="1.1"/></svg>""";

    private sealed class HtmlPage(string body, bool gatewayForm, bool welcome) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            // Browsers apply form-action to the redirects after the post as well, and the gateway sends
            // the guest on to any site. The target itself was checked by IsGateway.
            if (gatewayForm)
                context.Response.Headers.ContentSecurityPolicy = context.Response.Headers.ContentSecurityPolicy.ToString()
                    .Replace("form-action 'self'", "form-action https: http:");
            var draft = context.Items[LookKey] as Brand;
            var brand = draft ?? await context.RequestServices.GetRequiredService<Brands>().Get(context.Items[SiteKey] as string);
            var query = brand.Own ? "?sube=" + Uri.EscapeDataString((string)context.Items[SiteKey]!) : "";
            var color = draft is null ? query : "?renk=" + brand.Color.TrimStart('#');
            var picture = brand.Theme == "foto" && brand.Background != "" ? $"<img class=\"back\" src=\"/arkaplan{(query == "" ? "?" : query + "&amp;")}v={brand.Background}\" alt=\"\">" : "";
            var language = Languages.Of(context);
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync($"""
                <!doctype html>
                <html lang="{language}"{(language == "ar" ? " dir=\"rtl\"" : "")}><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
                <title>{E(brand.Name)}</title><link rel="stylesheet" href="/portal.css">{(brand.Color == "" ? "" : $"<link rel=\"stylesheet\" href=\"/marka.css{color}\">")}</head>
                <body class="tema-{brand.Theme}">{picture}<main><header>{(brand.Logo ? $"<img class=\"logo {brand.LogoSize}\" src=\"/logo{query}\" alt=\"\">" : WifiMark)}<p class="site">{E(brand.Name)}</p></header>
                {(welcome && brand.Welcome != "" ? $"<p class=\"welcome\">{E(brand.Welcome)}</p>" : "")}
                <div class="body">{Languages.Translate(body, language)}</div>
                </main></body></html>
                """);
        }
    }

    [GeneratedRegex(@"\A[0-9a-zA-Z]{1,128}\z")] private static partial Regex MagicPattern();
    [GeneratedRegex(@"\A[\p{L}\p{M}.'’-]+( [\p{L}\p{M}.'’-]+)+\z")] private static partial Regex NamePattern();
    [GeneratedRegex(@"\A([0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\z")] private static partial Regex MacPattern();
}
