using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;

namespace Hotspot;

public static class Admin
{
    public sealed record Login(string? Password, string? Username = null);
    public sealed record NewUser(string? Username, string? FullName, string? Password, DateOnly? ValidUntil);
    public sealed record UserState(bool Enabled);
    public sealed record SmsSettings(string? Provider, string? User, string? Password, string? Sender);
    public sealed record TestSms(string? Phone);
    public sealed record NewVouchers(int Count, string? Label, int Minutes, int MaxLogins, string? Site = null);
    public sealed record Block(string? Phone, string? Reason, string? Mac = null);
    public sealed record Allow(string? Phone, string? Note);

    // An open session that sent no interim update for this long is not counted as online.
    private const string Online = "coalesce(a.acctstoptime IS NULL AND coalesce(a.acctupdatetime, a.acctstarttime) > now() - CASE WHEN a.nasporttype IN ('SAML', 'WatchGuard') THEN interval '1 day' ELSE interval '30 minutes' END, false)";
    internal const string Method = "(CASE WHEN g.phone IS NOT NULL THEN 'SMS' WHEN a.username LIKE 'bilet-%' THEN 'Bilet' ELSE 'Kullanıcı adı' END)";
    internal const string Mine = "(@sites::text[] IS NULL OR g.site = ANY(@sites::text[]))";
    private const string SessionFilter = """
        (@q = '' OR replace(lower(a.callingstationid), '-', ':') = replace(lower(@q), '-', ':') OR host(a.framedipaddress) = @q OR (@digits <> '' AND g.phone LIKE '%' || @digits || '%') OR strpos(lower(coalesce(g.person, '') || ' ' || coalesce(g.reference, '') || ' ' || coalesce(a.username, '')), lower(@q)) > 0)
        AND (@from::date IS NULL OR a.acctstarttime >= @from::date::timestamp AT TIME ZONE 'Europe/Istanbul')
        AND (@to::date IS NULL OR a.acctstarttime < (@to::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul')
        """;

    public static void AddLoginLimit(RateLimiterOptions o) =>
        // One shared window: the panel has one account and the proxy hides client addresses.
        o.AddPolicy("login", _ => RateLimitPartition.GetFixedWindowLimiter("login",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    public static void Map(WebApplication app)
    {
        app.MapGet("/admin", (HttpContext http, IWebHostEnvironment env) =>
        {
            http.Response.Headers.ContentSecurityPolicy += "; frame-src 'self'"; // The preview of the guest page.
            return Results.File(Path.Combine(env.WebRootPath, "admin.html"), "text/html; charset=utf-8");
        });
        // Before the login: only what every guest sees as well.
        app.MapGet("/admin/gorunum", async (Brands brands) => await brands.Get() is var b ? Results.Ok(new { name = b.Name, logo = b.Logo }) : null);

        app.MapPost("/admin/api/login", async (Login login, HttpContext http, HotspotOptions options, Db db, Audit audit) =>
        {
            var name = (login.Username ?? "").Trim().ToLowerInvariant();
            if (name == "") name = Staff.Root;
            byte[]? stored = null;
            var right = name == Staff.Root ? CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(login.Password ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(options.AdminPassword)))
                : (stored = await Staff.Check(db, name, login.Password ?? "")) is not null;
            await audit.Write(name, http, right, "Panele giriş", right ? "" : "Kullanıcı adı veya parola yanlış");
            if (!right) return Results.Unauthorized();
            await Staff.SignIn(http, name, name == Staff.Root ? Staff.RootHash(options) : stored);
            return Results.NoContent();
        }).RequireRateLimiting("login");

        // Who may do what: "api" super administrators only, "office" administrators of every branch too, "branch" everybody with an account.
        // Everything in "branch" must respect Staff.Sites.
        RouteGroupBuilder For(params string[] roles) => app.MapGroup("/admin/api").RequireAuthorization().AddEndpointFilter(Staff.Only(roles)).AddEndpointFilter(Audit.Filter);
        var api = For(Staff.Super);
        var office = For(Staff.Super, Staff.Office);
        var branch = For(Staff.Super, Staff.Office, Staff.Branch);
        Staff.Map(api, branch);
        branch.MapPost("/logout", async (HttpContext http) => { await http.SignOutAsync(); return Results.NoContent(); });

        branch.MapGet("/summary", async (HttpContext http, Db db, HotspotOptions options, Sms sms, Brands brands, GuestDisconnect disconnect) => Results.Ok(new
        {
            site = (await brands.Get()).Name,
            staff = Staff.Who(http).Role != Staff.Super,
            role = Staff.Who(http).Role,
            name = Staff.Who(http).Name,
            disconnect = disconnect.Ready,
            languages = Languages.All.Select(l => new[] { l.Code, l.Name }),
            sites = Staff.Sites(http) ?? options.Gateways.Select(g => g.Name).Distinct().ToArray(),
            smsTestMode = await sms.Config() is null,
            smsDailyLimit = options.SmsDailyLimit,
            counts = (await db.Rows($"""
                SELECT (SELECT count(*) FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE {Online} AND {Mine}) AS online,
                       (SELECT count(*) FROM radacct a LEFT JOIN access_grants g ON g.username = a.username WHERE a.acctstarttime >= date_trunc('day', now(), 'Europe/Istanbul') AND {Mine}) AS today,
                       (SELECT count(*) FROM approvals g WHERE decision IS NULL AND expires_at > now() AND {Mine}) AS pending,
                       (SELECT count(*) FROM otp_challenges WHERE created_at > now() - interval '1 day') AS sms,
                       (SELECT count(*) FROM radpostauth WHERE reply <> 'Access-Accept' AND authdate > now() - interval '1 day') AS rejected
                """, ("sites", Staff.Sites(http))))[0],
        }));

        office.MapGet("/status", async (Status status) => Results.Ok(await status.Read()));

        Policies.Map(api);
        Texts.Map(api);
        Entry.Map(api);
        Audit.Map(api);
        Reports.Map(branch);
        Approvals.Map(branch);
        GuestDisconnect.Map(branch);
        TrafficLog.Map(office);
        Poster.Map(office);

        api.MapGet("/brand", async (string? site, Brands brands) => await brands.Get(site) is var b ? Results.Ok(new
        {
            name = b.Name, color = b.Color, welcome = b.Welcome, logo = b.Logo, own = b.Own, theme = b.Theme, logoSize = b.LogoSize, background = b.Background != "",
        }) : null);
        api.MapPut("/brand", async (Look look, Brands brands) =>
            await brands.Save(look) is { } wrong ? Results.BadRequest(new { error = wrong }) : Results.NoContent());
        api.MapDelete("/brand", async (string site, Brands brands) => { await brands.Reset(site); return Results.NoContent(); });
        // The guest page with values that are not saved yet, for the frame in the panel.
        api.MapGet("/preview", async ([AsParameters] Look look, string? sayfa, string? dil, HttpContext http, Brands brands) =>
        {
            http.Response.Headers.XFrameOptions = "SAMEORIGIN";
            http.Response.Headers.ContentSecurityPolicy = http.Response.Headers.ContentSecurityPolicy.ToString().Replace("frame-ancestors 'none'", "frame-ancestors 'self'");
            return await Portal.Preview(http, await brands.Draft(look), look.Site, sayfa, dil);
        });
        api.MapPut("/logo", (string? site, HttpRequest request, Brands brands, CancellationToken ct) => SaveImage(Brands.LogoKind, site, request, brands, ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(Brands.MaxLogo));
        api.MapPut("/background", (string? site, HttpRequest request, Brands brands, CancellationToken ct) => SaveImage(Brands.BackgroundKind, site, request, brands, ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(Brands.MaxBackground));
        api.MapDelete("/logo", async (string? site, Brands brands) => { await brands.RemoveImage(Brands.LogoKind, site); return Results.NoContent(); });
        api.MapDelete("/background", async (string? site, Brands brands) => { await brands.RemoveImage(Brands.BackgroundKind, site); return Results.NoContent(); });

        branch.MapGet("/sessions", async (HttpContext http, Db db, GuestDisconnect disconnect, string? q, DateOnly? from, DateOnly? to, string? site, string? method, string? state) => await db.Rows($"""
            SELECT g.phone, g.person, g.reference, g.approved_by AS "approvedBy", {Method} AS method, g.session_seconds AS seconds, {disconnect.Closable} AS closable, a.username, g.site, a.callingstationid AS mac, host(a.framedipaddress) AS ip, g.ssid, a.acctstarttime AS start, a.acctstoptime AS stop,
                   ({Online}) AS online, coalesce(a.acctinputoctets, 0) + coalesce(a.acctoutputoctets, 0) AS bytes
            FROM radacct a LEFT JOIN access_grants g ON g.username = a.username
            WHERE {SessionFilter} AND {Mine} AND (@site::text IS NULL OR g.site = @site::text) AND (@method::text IS NULL OR {Method} = @method::text) AND (@online::boolean IS NULL OR {Online} = @online::boolean) ORDER BY a.acctstarttime DESC NULLS LAST LIMIT 200
            """, ("q", (q ?? "").Trim()), ("digits", Digits(q)), ("from", from?.ToString("yyyy-MM-dd")), ("to", to?.ToString("yyyy-MM-dd")), ("sites", Staff.Sites(http)),
            ("site", site is "" ? null : site), ("method", method is "" ? null : method), ("online", state switch { "online" => true, "offline" => false, _ => null })));

        office.MapGet("/codes", async (Db db) => await db.Rows("""
            SELECT phone, client_mac AS mac, sms_status AS sms, attempts, created_at AS created, verified_at AS verified
            FROM otp_challenges ORDER BY created_at DESC LIMIT 100
            """));

        branch.MapGet("/vouchers", async (HttpContext http, Db db) => await db.Rows($"""
            SELECT code, label, site, minutes, max_logins AS "maxLogins", logins, first_used AS "firstUsed", created_at AS created,
                   CASE WHEN cancelled THEN 'cancelled' WHEN first_used IS NULL AND created_at < now() - make_interval(days => @days) THEN 'expired'
                        WHEN first_used IS NULL THEN 'new' WHEN first_used + make_interval(mins => minutes) < now() THEN 'expired'
                        WHEN logins >= max_logins THEN 'used' ELSE 'active' END AS state
            FROM vouchers g WHERE {Mine} ORDER BY created_at DESC, code LIMIT 500
            """, ("days", Vouchers.UnusedDays), ("sites", Staff.Sites(http))));
        branch.MapPost("/vouchers", async (HttpContext http, HotspotOptions options, NewVouchers v, Vouchers vouchers) =>
        {
            var label = (v.Label ?? "").Trim();
            if (v.Count is < 1 or > 200 || v.MaxLogins is < 1 or > 20 || !Grants.Limits.Contains(v.Minutes) || label.Length is < 2 or > 100)
                return Results.BadRequest(new { error = "1-200 bilet, 1-20 giriş hakkı ve kime verildiğini anlatan bir açıklama yazın." });
            var site = string.IsNullOrEmpty(v.Site) ? null : v.Site;
            if (Staff.Sites(http) is { } mine ? site is null || !mine.Contains(site) : site is not null && options.Gateways.All(g => g.Name != site))
                return Results.BadRequest(new { error = "Biletin geçerli olacağı şubeyi seçin." });
            return Results.Ok(new { codes = await vouchers.Create(v.Count, label, v.Minutes, v.MaxLogins, site) });
        });
        branch.MapDelete("/vouchers/{code}", async (HttpContext http, string code, Db db) =>
        {
            await db.Exec($"UPDATE vouchers g SET cancelled = true WHERE code = @c AND {Mine}", ("c", code), ("sites", Staff.Sites(http)));
            return Results.NoContent();
        });

        api.MapGet("/sms", async (Sms sms) => await sms.Config() is { } c
            ? Results.Ok(new { provider = c.Provider, user = c.User, sender = c.Sender }) : Results.Ok(new { provider = "", user = "", sender = "" }));
        api.MapPut("/sms", async (SmsSettings s, Sms sms) =>
        {
            if (string.IsNullOrEmpty(s.Provider)) { await sms.Save(null); return Results.NoContent(); }
            string user = (s.User ?? "").Trim(), sender = (s.Sender ?? "").Trim(), password = s.Password ?? "";
            // An empty password keeps the saved one, for the same account only.
            if (password == "" && await sms.Config() is { } old && old.Provider == s.Provider && old.User == user && (s.Provider != "telefon" || old.Sender == Sms.TelephoneAddress(sender))) password = old.Password;
            if (s.Provider == "telefon")
            {
                if (user == "" || password == "" || user.Length > 200 || password.Length > 200 || Sms.TelephoneAddress(sender) is not { } address)
                    return Results.BadRequest(new { error = "Uygulamada yazan kullanıcı adını, parolayı ve telefonun ağ adresini yazın. Örnek adres: 192.168.1.50:8080" });
                await sms.Save(new SmsConfig(s.Provider, user, password, address));
                return Results.NoContent();
            }
            if (!Sms.Providers.Contains(s.Provider) || user == "" || password == "" || sender.Length is 0 or > 11 || user.Length > 200 || password.Length > 200)
                return Results.BadRequest(new { error = "Sağlayıcı, kullanıcı, parola ve en fazla 11 karakterlik onaylı SMS başlığını yazın." });
            await sms.Save(new SmsConfig(s.Provider, user, password, sender));
            return Results.NoContent();
        });
        api.MapGet("/sms/check", async (Sms sms, CancellationToken ct) =>
        {
            try { return Results.Ok(new { headers = await sms.Headers(ct), sender = (await sms.Config())?.Sender }); }
            catch (SmsException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return Results.BadRequest(new { error = "SMS sağlayıcısına ulaşılamadı." }); }
        });
        api.MapPost("/sms/test", async (TestSms test, Sms sms, HotspotOptions options, CancellationToken ct) =>
        {
            if (Otp.NormalizePhone(test.Phone) is not { } phone) return Results.BadRequest(new { error = "Geçerli bir cep telefonu numarası yazın." });
            try { await sms.Send(phone, $"{options.SiteName} deneme mesaji. {DateTime.UtcNow:HH:mm:ss}", ct); return Results.NoContent(); }
            catch (SmsException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return Results.BadRequest(new { error = "SMS sağlayıcısına ulaşılamadı." }); }
        });

        office.MapGet("/blocked", async (Db db) => await db.Rows("""
            SELECT phone, NULL AS mac, reason, created_at AS created FROM blocked_phones UNION ALL SELECT NULL, mac, reason, created_at FROM blocked_macs ORDER BY created DESC LIMIT 1000
            """));
        office.MapPost("/blocked", async (Block block, Db db) =>
        {
            var reason = (block.Reason ?? "").Trim(); if (reason.Length > 200) reason = reason[..200];
            if (!string.IsNullOrWhiteSpace(block.Mac))
            {
                if (Portal.Mac(block.Mac.Trim()) is not { } mac) return Results.BadRequest(new { error = "MAC adresini 02:00:00:00:00:01 biçiminde yazın." });
                await db.Exec("INSERT INTO blocked_macs (mac, reason) VALUES (@m, @r) ON CONFLICT (mac) DO UPDATE SET reason = excluded.reason", ("m", mac), ("r", reason));
                return Results.NoContent();
            }
            if (Phones(block.Phone) is not { } phones) return Results.BadRequest(new { error = "Geçerli cep telefonu numaraları yazın." });
            await db.Exec("""
                WITH gone AS (DELETE FROM allowed_phones WHERE phone = ANY(@p))
                INSERT INTO blocked_phones (phone, reason) SELECT unnest(@p), @r ON CONFLICT (phone) DO UPDATE SET reason = excluded.reason
                """, ("p", phones), ("r", reason));
            return Results.NoContent();
        });
        office.MapDelete("/blocked/{key}", async (string key, Db db) =>
        {
            await db.Exec("DELETE FROM blocked_phones WHERE phone = @k", ("k", key));
            await db.Exec("DELETE FROM blocked_macs WHERE mac = @k", ("k", key));
            return Results.NoContent();
        });

        office.MapGet("/allowed", async (Db db) => await db.Rows("SELECT phone, note, created_at AS created FROM allowed_phones ORDER BY created_at DESC LIMIT 1000"));
        office.MapPost("/allowed", async (Allow allow, Db db) =>
        {
            if (Phones(allow.Phone) is not { } phones) return Results.BadRequest(new { error = "Geçerli cep telefonu numaraları yazın." });
            if (await db.Scalar<bool>("SELECT EXISTS (SELECT 1 FROM blocked_phones WHERE phone = ANY(@p))", ("p", phones))) return Results.BadRequest(new { error = "Numara kara listede. Önce oradan çıkarın." });
            var note = (allow.Note ?? "").Trim();
            await db.Exec("INSERT INTO allowed_phones (phone, note) SELECT unnest(@p), @n ON CONFLICT (phone) DO UPDATE SET note = excluded.note", ("p", phones), ("n", note.Length > 200 ? note[..200] : note));
            return Results.NoContent();
        });
        office.MapDelete("/allowed/{phone}", async (string phone, Db db) =>
        {
            await db.Exec("DELETE FROM allowed_phones WHERE phone = @p", ("p", phone));
            return Results.NoContent();
        });

        office.MapGet("/users", async (Db db) => await db.Rows("""
            SELECT username, full_name AS "fullName", enabled, valid_until AS "validUntil", created_at AS created FROM local_users ORDER BY created_at DESC
            """));
        office.MapPost("/users", async (NewUser user, Db db) =>
        {
            if (Users.NormalizeName(user.Username) is not { } name)
                return Results.BadRequest(new { error = "Kullanıcı adı 3-32 karakter olmalı; küçük harf, rakam, nokta ve alt çizgi kullanın." });
            var fullName = (user.FullName ?? "").Trim();
            if (fullName.Length is < 3 or > 100) return Results.BadRequest(new { error = "Ad soyad yazın. Kayıtlarda kişiyi bu tanımlar." });
            var password = string.IsNullOrEmpty(user.Password) ? Users.NewPassword() : user.Password;
            if (password.Length is < 8 or > 128) return Results.BadRequest(new { error = "Parola en az 8 karakter olmalı." });
            // Valid through the end of the chosen day in Türkiye.
            var added = await db.Exec("""
                INSERT INTO local_users (username, full_name, password_hash, valid_until)
                VALUES (@u, @n, @h, (@until::date + 1)::timestamp AT TIME ZONE 'Europe/Istanbul') ON CONFLICT DO NOTHING
                """, ("u", name), ("n", fullName), ("h", Users.Protect(password)), ("until", user.ValidUntil?.ToString("yyyy-MM-dd")));
            return added == 1 ? Results.Ok(new { username = name, password }) : Results.Conflict(new { error = "Bu kullanıcı adı zaten var." });
        });
        office.MapPut("/users/{name}", async (string name, UserState state, Db db) =>
            await db.Exec("UPDATE local_users SET enabled = @e WHERE username = @u", ("e", state.Enabled), ("u", name)) == 1 ? Results.NoContent() : Results.NotFound());
        office.MapPost("/users/{name}/password", async (string name, Db db) =>
        {
            var password = Users.NewPassword();
            return await db.Exec("UPDATE local_users SET password_hash = @h, failures = 0 WHERE username = @u", ("h", Users.Protect(password)), ("u", name)) == 1
                ? Results.Ok(new { username = name, password }) : Results.NotFound();
        });
        office.MapDelete("/users/{name}", async (string name, Db db) =>
        {
            await db.Exec("DELETE FROM local_users WHERE username = @u", ("u", name));
            return Results.NoContent();
        });

        office.MapGet("/logs", async (Db db) => await db.Rows("SELECT day, row_count AS rows, sha256 FROM log_seals ORDER BY day DESC LIMIT 1000"));
        office.MapGet("/logs/{day}", (DateOnly day) =>
        {
            var path = DailyLogs.PathFor(day);
            return File.Exists(path) ? Results.File(path, "text/csv; charset=utf-8", Path.GetFileName(path)) : Results.NotFound();
        });
        office.MapGet("/logs/{day}/verify", async (DateOnly day, Db db) => await DailyLogs.Verify(db, day) is var (ok, text) ? Results.Ok(new { ok, text }) : Results.NotFound());
    }

    /// <summary>One number or several, separated by commas or lines; null when one of them is wrong.</summary>
    private static string[]? Phones(string? text)
    {
        var all = (text ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Otp.NormalizePhone).Distinct().ToArray();
        return all.Length is > 0 and <= 200 && all.All(p => p is not null) ? all.OfType<string>().ToArray() : null;
    }

    private static string Digits(string? text)
    {
        var digits = new string((text ?? "").Where(char.IsAsciiDigit).Take(15).ToArray());
        return digits.StartsWith('0') ? digits.TrimStart('0') : digits;
    }

    private static async Task<IResult> SaveImage(string kind, string? site, HttpRequest request, Brands brands, CancellationToken ct)
    {
        if (request.ContentLength is not { } length || length > Brands.Max(kind)) return Results.BadRequest(new { error = Brands.TooLarge(kind) });
        using var image = new MemoryStream();
        await request.Body.CopyToAsync(image, ct);
        return await brands.SaveImage(kind, image.ToArray(), site) is { } wrong ? Results.BadRequest(new { error = wrong }) : Results.NoContent();
    }
}
